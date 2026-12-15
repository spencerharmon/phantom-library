using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Api;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PhantomLibrary.Scheduled;

/// <summary>
/// Keeps every recently active user's Home and full-page shelves built, so neither ever waits on
/// a cold build (Home ~4 s, a full shelf up to ~8 s). Gentle by design: users are processed one
/// at a time and each user's three builds (Home, movie shelves, TV shelves) run sequentially with
/// a pause between them — at most one preload build runs at any moment, never concurrently with
/// itself. Each user is rebuilt at most once per ShelvesRebuildHours (default 12 h).
/// </summary>
public sealed class HomePreloadWorker : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    // Rounds are frequent but cheap: a user is only rebuilt once their cached shelves are older
    // than ShelvesRebuildHours (default 12 h).
    private static readonly TimeSpan Round = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ActiveWithin = TimeSpan.FromDays(30);

    private readonly IServiceProvider _services;
    private readonly IUserManager _users;
    private readonly ILogger<HomePreloadWorker> _logger;

    /// <summary>Initializes a new instance of the <see cref="HomePreloadWorker"/> class.</summary>
    public HomePreloadWorker(IServiceProvider services, IUserManager users, ILogger<HomePreloadWorker> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken).ConfigureAwait(false);

            // Streaming-service / network shelves come from the collection refresher, which needs
            // a few minutes after startup; preloading before it settles would cache shelves
            // without them. Wait until membership has been unchanged for a minute (max 15 min).
            var collections = _services.GetRequiredService<Library.ProviderCollectionStore>();
            var waitedUntil = DateTime.UtcNow + TimeSpan.FromMinutes(15);
            while (DateTime.UtcNow < waitedUntil
                && (collections.Version == 0 || DateTime.UtcNow - collections.ChangedAt < TimeSpan.FromMinutes(1)))
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                var started = DateTimeOffset.UtcNow;
                var users = _users.GetUsers()
                    .Where(u => u.LastActivityDate is null || DateTime.UtcNow - u.LastActivityDate.Value < ActiveWithin)
                    .Select(u => u.Id)
                    .ToList();
                var shelves = ActivatorUtilities.CreateInstance<PhantomLibraryShelvesController>(_services);
                foreach (var userId in users)
                {
                    try
                    {
                        await shelves.PreloadAsync(userId, Gap, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Home preload failed for user {UserId}", userId);
                    }

                    await Task.Delay(Gap, stoppingToken).ConfigureAwait(false);
                }

                _logger.LogInformation("Home preload: {Users} users in {Seconds:F0} s", users.Count, (DateTimeOffset.UtcNow - started).TotalSeconds);
                var wait = Round - (DateTimeOffset.UtcNow - started);
                await Task.Delay(wait > TimeSpan.FromMinutes(1) ? wait : TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
