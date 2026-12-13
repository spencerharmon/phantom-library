using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Configuration;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.PhantomLibrary.Search;

/// <summary>
/// Runs the user-driven TMDB import (<see cref="SearchImportService"/>) in front of Jellyfin's
/// own search requests — <c>GET /Items</c>, <c>/Users/{id}/Items</c> and <c>/Search/Hints</c>
/// with a <c>searchTerm</c> — waiting up to <c>SearchImportWaitMilliseconds</c> so newly
/// imported titles are already Jellyfin items when the search runs. Requests without
/// credentials are passed straight through (no TMDB calls for anonymous traffic).
/// </summary>
public sealed partial class SearchImportMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SearchImportService _import;
    private readonly Func<PluginConfiguration> _config;

    /// <summary>Initializes a new instance of the <see cref="SearchImportMiddleware"/> class.</summary>
    public SearchImportMiddleware(RequestDelegate next, SearchImportService import)
        : this(next, import, () => Plugin.Instance?.Configuration ?? new PluginConfiguration())
    {
    }

    internal SearchImportMiddleware(RequestDelegate next, SearchImportService import, Func<PluginConfiguration> config)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _import = import ?? throw new ArgumentNullException(nameof(import));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>Middleware entry point.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var term = SearchTermOf(context.Request);
        if (term is not null)
        {
            var wait = TimeSpan.FromMilliseconds(Math.Clamp(_config().SearchImportWaitMilliseconds, 0, 30_000));
            try
            {
                await _import.ImportAsync(term, wait, context.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Import problems never break the user's search; the service logs them.
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    /// <summary>The search term when <paramref name="request"/> is an authenticated search, else null.</summary>
    internal static string? SearchTermOf(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) || !IsSearchPath(request.Path.Value))
        {
            return null;
        }

        var term = request.Query["searchTerm"].ToString();
        if (string.IsNullOrWhiteSpace(term) || !HasCredentials(request))
        {
            return null;
        }

        return term;
    }

    internal static bool IsSearchPath(string? path)
        => !string.IsNullOrEmpty(path) && SearchPathRegex().IsMatch(path);

    private static bool HasCredentials(HttpRequest request)
        => request.Headers.ContainsKey("Authorization")
            || request.Headers.ContainsKey("X-Emby-Authorization")
            || request.Headers.ContainsKey("X-Emby-Token")
            || request.Headers.ContainsKey("X-MediaBrowser-Token")
            || request.Query.ContainsKey("api_key")
            || request.Query.ContainsKey("ApiKey");

    [GeneratedRegex(@"^/(?:Users/[0-9a-fA-F-]{32,36}/Items|Items|Search/Hints)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SearchPathRegex();
}

/// <summary>Registers <see cref="SearchImportMiddleware"/> at the front of the pipeline.</summary>
public sealed class SearchImportStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseMiddleware<SearchImportMiddleware>();
            next(app);
        };
}
