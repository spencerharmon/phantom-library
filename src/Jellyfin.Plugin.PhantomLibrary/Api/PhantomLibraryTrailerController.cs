using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.PhantomLibrary.Api;

/// <summary>Trailer button support: the injected script plus a per-item trailer lookup.</summary>
[ApiController]
[Route("Plugins/PhantomLibrary")]
[Produces("application/json")]
public sealed class PhantomLibraryTrailerController : ControllerBase
{
    internal const string ScriptResource = "Jellyfin.Plugin.PhantomLibrary.Configuration.phantomTrailer.js";

    private readonly TrailerService _trailers;

    /// <summary>Initializes a new instance of the <see cref="PhantomLibraryTrailerController"/> class.</summary>
    public PhantomLibraryTrailerController(TrailerService trailers)
    {
        _trailers = trailers ?? throw new ArgumentNullException(nameof(trailers));
    }

    /// <summary>Serves the trailer-button shim (anonymous, like badges.js; bootstrapped by badges.js).</summary>
    [HttpGet("trailer.js")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult TrailerScript()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(ScriptResource);
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "text/javascript");
    }

    /// <summary>The item's trailer (YouTube key only), or <c>available=false</c>.</summary>
    [HttpGet("Trailer/{itemId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<TrailerResponse>> ForItem([FromRoute] Guid itemId, CancellationToken ct = default)
    {
        var trailer = await _trailers.GetForItemAsync(itemId, ct).ConfigureAwait(false);
        Response.Headers.CacheControl = "private, max-age=3600";
        return Ok(trailer is null
            ? new TrailerResponse(false, null, null)
            : new TrailerResponse(true, trailer.YouTubeKey, trailer.Name));
    }
}

/// <summary>Trailer lookup result.</summary>
/// <param name="Available">Whether the item has a playable trailer.</param>
/// <param name="YouTubeKey">YouTube video id.</param>
/// <param name="Name">Trailer title from TMDB.</param>
public sealed record TrailerResponse(bool Available, string? YouTubeKey, string? Name);
