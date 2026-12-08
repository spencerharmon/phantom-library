using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.State;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// Makes playback start on the right tracks under the original-language policy: for each
/// materialised item it writes the validation's <see cref="StreamSelection"/> (original-language
/// audio; English subtitles for non-English originals, subtitles off for English ones) into every
/// user's remembered audio/subtitle selection, which Jellyfin applies before its own defaults
/// (RememberAudioSelections / RememberSubtitleSelections). Applied once per materialised source,
/// so a later manual track change by the user sticks.
/// </summary>
public sealed class StreamSelectionApplier : IHostedService, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);
    private static readonly Regex FuseHashSuffix = new(@"_([0-9a-fA-F]{8})\.[A-Za-z0-9]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly PhantomDb _db;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userData;
    private readonly ILogger<StreamSelectionApplier> _logger;
    private readonly IMaterialiser _materialiser;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    /// <summary>Initializes a new instance of the <see cref="StreamSelectionApplier"/> class.</summary>
    /// <param name="db">Phantom DB.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="userManager">User manager.</param>
    /// <param name="userData">User data manager.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="materialiser">Materialiser whose finished materialisations trigger an immediate pass.</param>
    public StreamSelectionApplier(PhantomDb db, ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userData, ILogger<StreamSelectionApplier> logger, IMaterialiser materialiser)
    {
        _materialiser = materialiser ?? throw new ArgumentNullException(nameof(materialiser));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _userData = userData ?? throw new ArgumentNullException(nameof(userData));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        _materialiser.LifecycleChanged += OnLifecycleChanged;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _materialiser.LifecycleChanged -= OnLifecycleChanged;
        if (_cts is null || _loop is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts?.Dispose();
        _runLock.Dispose();
    }

    // Apply as soon as a materialisation finishes so the remembered selection is in place before
    // the user's next PlaybackInfo (a retry or the next episode), not up to one interval later.
    private void OnLifecycleChanged(object? sender, MaterialisationLifecycleEvent e)
    {
        if (e.Phase != MaterialisationLifecyclePhase.Finished || e.Outcome?.Status != MaterialisationStatus.Success || _cts is null)
        {
            return;
        }

        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await ApplyAllAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Immediate track-selection pass after materialisation failed");
            }
        }, CancellationToken.None);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ApplyAllAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Applying original-language track selections failed; retrying in {Interval}", Interval);
                }

                await Task.Delay(Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task<int> ApplyAllAsync(CancellationToken ct)
    {
        await _runLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ApplyAllCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task<int> ApplyAllCoreAsync(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var applied = 0;
        foreach (var type in new[] { "movie", "episode" })
        {
            foreach (var row in await _db.ListMaterialisedStateAsync(type, ct).ConfigureAwait(false))
            {
                var hash = await ServedHashAsync(row, cfg, ct).ConfigureAwait(false);
                if (hash is null)
                {
                    continue;
                }

                var markerKey = string.Create(CultureInfo.InvariantCulture, $"stream-selection-applied/v1/{row.Type}/{row.TmdbId}/{row.Season}/{row.Episode}");
                if (string.Equals(await _db.GetMetaAsync(markerKey, ct).ConfigureAwait(false), hash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var selection = await StreamSelection.LoadAsync(_db, hash, ct).ConfigureAwait(false);
                if (selection is null)
                {
                    continue;
                }

                var item = row.Type == "movie"
                    ? _libraryManager.GetItemById(_libraryManager.GetNewItemId(ChannelItemId.ForMovie(row.TmdbId).Encode() + ChannelIds.MoviesName + "16", typeof(Movie)))
                    : _libraryManager.GetItemById(_libraryManager.GetNewItemId(ChannelItemId.ForEpisode(row.TmdbId, row.Season, row.Episode).Encode() + ChannelIds.ShowsName + "16", typeof(Episode)));
                if (item is null)
                {
                    continue;
                }

                foreach (var user in _userManager.GetUsers())
                {
                    var data = _userData.GetUserData(user, item);
                    if (data is null)
                    {
                        continue;
                    }

                    data.AudioStreamIndex = selection.AudioStreamIndex;
                    if (selection.SubtitleStreamIndex.HasValue)
                    {
                        data.SubtitleStreamIndex = selection.SubtitleStreamIndex;
                    }

                    _userData.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserData, ct);
                }

                await _db.SetMetaAsync(markerKey, hash, ct).ConfigureAwait(false);
                applied++;
                _logger.LogInformation(
                    "Original-language tracks set for {Type}/{Tmdb} s{Season}e{Episode} ({Language}): audio #{Audio}, subtitles {Subtitle}",
                    row.Type, row.TmdbId, row.Season, row.Episode, selection.OriginalLanguage, selection.AudioStreamIndex,
                    selection.SubtitleStreamIndex is { } s ? (s < 0 ? "off" : "#" + s.ToString(CultureInfo.InvariantCulture)) : "unchanged (English dub available)");
            }
        }

        return applied;
    }

    private async Task<string?> ServedHashAsync(MaterialisedStateRow row, PluginConfiguration cfg, CancellationToken ct)
    {
        var source = await _db.GetMaterialisedSourceAsync(row, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(source?.InfoHash))
        {
            return source!.InfoHash;
        }

        var m = FuseHashSuffix.Match(row.FusePath ?? string.Empty);
        if (!m.Success)
        {
            return null;
        }

        var candidates = await _db.ListSourceCandidatesAsync(row.TmdbId, row.Type, row.Season, row.Episode, cfg.SourcePickerPreset, includeExpired: true, ct).ConfigureAwait(false);
        return candidates.FirstOrDefault(c => c.InfoHash is { Length: 40 } h && h.EndsWith(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase))?.InfoHash;
    }
}
