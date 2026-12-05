using System;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.PhantomLibrary.Materialisation;

/// <summary>
/// Runs <see cref="MaterialisedItemRecovery"/> before Jellyfin's
/// <c>MediaInfoController</c> PlaybackInfo actions compute sources. Core
/// filters sources by the requested <c>MediaSourceId</c> BEFORE AutoOpen, so a
/// client that selected the materialised source (its id is the item id) would
/// otherwise get either the dead file or NoCompatibleStream. When that exact
/// selection no longer exists and the rebuilt item's single source is the
/// Phantom opener, the selection is mapped to the opener: it is the same
/// logical version of the same item, and AutoOpen then re-materialises it.
/// </summary>
public sealed class PlaybackInfoRecoveryFilter : IAsyncActionFilter
{
    private const string MediaSourceIdArgument = "mediaSourceId";

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly MaterialisedItemRecovery _recovery;
    private readonly ILogger<PlaybackInfoRecoveryFilter> _logger;

    public PlaybackInfoRecoveryFilter(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        MaterialisedItemRecovery recovery,
        ILogger<PlaybackInfoRecoveryFilter> logger)
    {
        _libraryManager = libraryManager ?? throw new ArgumentNullException(nameof(libraryManager));
        _mediaSourceManager = mediaSourceManager ?? throw new ArgumentNullException(nameof(mediaSourceManager));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (IsPlaybackInfo(context.ActionDescriptor as ControllerActionDescriptor)
            && context.ActionArguments.TryGetValue("itemId", out var raw)
            && raw is Guid itemId
            && _libraryManager.GetItemById(itemId) is { } item)
        {
            var ct = context.HttpContext.RequestAborted;
            if (await _recovery.EnsureLiveAsync(item, "access", ct).ConfigureAwait(false))
            {
                // The refresh updates the repository; read back what core will read.
                item = _libraryManager.GetItemById(itemId) ?? item;
            }

            var requested = RequestedSourceId(context);
            if (requested is not null
                && Guid.TryParse(requested, out var requestedId)
                && requestedId == item.Id
                && !System.IO.File.Exists(item.Path ?? string.Empty))
            {
                var current = await _mediaSourceManager.GetPlaybackMediaSources(item, null, false, false, ct).ConfigureAwait(false);
                var replacement = MaterialisedItemRecovery.ReplacementSourceId(item.Id, requested, current);
                if (replacement is not null)
                {
                    // Query wins over body in the controller (mediaSourceId ??= dto.MediaSourceId).
                    context.ActionArguments[MediaSourceIdArgument] = replacement;
                    _logger.LogInformation(
                        "[MaterialisedFiles] mapped stale MediaSourceId {Requested} of {ExternalId} to its re-materialising opener {Replacement}",
                        requested, item.ExternalId, replacement);
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    internal static bool IsPlaybackInfo(ControllerActionDescriptor? action)
        => action is not null
           && string.Equals(action.ControllerName, "MediaInfo", StringComparison.Ordinal)
           && action.ActionName is "GetPlaybackInfo" or "GetPostedPlaybackInfo";

    private static string? RequestedSourceId(ActionExecutingContext context)
    {
        if (context.ActionArguments.TryGetValue(MediaSourceIdArgument, out var query) && query is string q && !string.IsNullOrWhiteSpace(q))
        {
            return q;
        }

        // PlaybackInfoDto lives in Jellyfin.Api, which plugins do not reference.
        if (context.ActionArguments.TryGetValue("playbackInfoDto", out var dto) && dto is not null)
        {
            return dto.GetType().GetProperty("MediaSourceId")?.GetValue(dto) as string is { Length: > 0 } body ? body : null;
        }

        return null;
    }
}

/// <summary>Registers <see cref="PlaybackInfoRecoveryFilter"/> on Jellyfin's MVC pipeline.</summary>
public sealed class PlaybackInfoRecoveryMvcOptions : IConfigureOptions<MvcOptions>
{
    public void Configure(MvcOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Filters.Add<PlaybackInfoRecoveryFilter>();
    }
}
