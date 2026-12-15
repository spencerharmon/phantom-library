using System;
using System.IO;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Jellyfin.Plugin.PhantomLibrary.Clients;
using Jellyfin.Plugin.PhantomLibrary.Library;
using Jellyfin.Plugin.PhantomLibrary.Materialisation;
using Jellyfin.Plugin.PhantomLibrary.Playback;
using Jellyfin.Plugin.PhantomLibrary.Scheduled;
using Jellyfin.Plugin.PhantomLibrary.Sources;
using Jellyfin.Plugin.PhantomLibrary.State;
using Jellyfin.Plugin.PhantomLibrary.State.Db;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PhantomLibrary;

/// <summary>
/// Wires Phantom Library services into Jellyfin's DI container.
///
/// Stage 2.1: the file-on-disk phantom architecture has been deleted.
/// Channel skeletons + DI wiring for the new architecture arrive in
/// Stage 2.4 per <c>docs/plans/channel-handoff.md</c>.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc/>
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);
        ArgumentNullException.ThrowIfNull(applicationHost);

        // TMDB
        serviceCollection.AddSingleton<ITmdbApiKeyProvider, PluginConfigTmdbApiKeyProvider>();
        serviceCollection.AddHttpClient<ITmdbClient, TmdbClient>(c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin.Plugin.PhantomLibrary/0.2.0");
            c.Timeout = TimeSpan.FromSeconds(15);
        });

        // Phantom DB (singleton, lazily ensures schema on first use). SQLite is
        // the compiled-in default; PHANTOM_POSTGRES_HOST opts into the shared
        // Postgres logical DB backend (p4-phantomdb-postgres-provider) — see
        // PhantomDbOptions.
        serviceCollection.AddSingleton(sp =>
        {
            var postgresConnectionString = PhantomDbOptions.TryBuildPostgresConnectionString();
            if (postgresConnectionString is not null)
            {
                return PhantomDb.CreatePostgres(postgresConnectionString);
            }

            var paths = sp.GetRequiredService<IApplicationPaths>();
            var dbPath = Path.Combine(paths.PluginConfigurationsPath, "PhantomLibrary", "phantom.db");
            return new PhantomDb(dbPath);
        });

        // Gostream
        serviceCollection.AddSingleton<GostreamHeavyLimiter>();
        serviceCollection.AddHttpClient<IGostreamClient, GostreamClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin.Plugin.PhantomLibrary/0.2.0");
        });

        // p14-player-stats-overlay: maps the playing item to its materialised
        // info-hash + source metadata and proxies gostream /api/library/stats
        // server-side (PhantomLibraryPlayerStatsController). Stateless; per-call
        // cost is a few indexed reads + one bounded gostream GET.
        serviceCollection.AddSingleton<Playback.PlayerStatsService>();
        serviceCollection.AddHttpClient<YouTubeEmbedChecker>(c => c.Timeout = TimeSpan.FromSeconds(5));
        serviceCollection.AddSingleton<TrailerService>();

        // Indexers — registered as IIndexerClient in the order Prowlarr → Torrentio.
        // p13-parallel-indexer-search: the discovered Prowlarr indexer list is a
        // process-wide TTL cache (ProwlarrClient itself is a transient typed client).
        serviceCollection.AddSingleton<IndexerHealthStore>();
        serviceCollection.AddSingleton<IndexerHealthGate>();
        serviceCollection.AddSingleton<ProwlarrIndexerDirectory>();
        serviceCollection.AddHttpClient<ProwlarrClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler
        {
            AllowAutoRedirect = false,
        });
        serviceCollection.AddHttpClient<TorrentioClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(30);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin.Plugin.PhantomLibrary/0.2.0");
        });
        serviceCollection.AddTransient<IIndexerClient>(sp => sp.GetRequiredService<ProwlarrClient>());
        serviceCollection.AddTransient<IIndexerClient>(sp => sp.GetRequiredService<TorrentioClient>());

        // Materialisation pipeline (Stage 4.2 rewrite — full tuple
        // signature, MagnetSelector + TmdbExternalIdResolver,
        // IChannelItemRefreshManager hand-off, in-flight sweeper).
        serviceCollection.AddSingleton<QualityScorer>();
        // Degenerate-query guard title repair (p13-degenerate-query-guard).
        serviceCollection.AddSingleton<IQueryTitleRepairSource, TmdbQueryTitleRepairSource>();
        // p13-parallel-indexer-search: past-budget indexer results land in the
        // magnet cache through this sink.
        serviceCollection.AddSingleton<ILateIndexerResultSink, MagnetCacheLateResultWriter>();
        serviceCollection.AddSingleton<MagnetSelector>();
        serviceCollection.AddSingleton<TmdbExternalIdResolver>();
        serviceCollection.AddSingleton<MagnetCacheBuilder>();
        serviceCollection.AddSingleton<PhantomSourceManager>();
        serviceCollection.AddSingleton<IItemActionProvider, PhantomItemActionProvider>();
        serviceCollection.AddSingleton<IMaterialiser, Materialiser>();
        serviceCollection.AddHostedService<MaterialiseInFlightSweeper>();
        // Re-verifies every materialised item's served source against the current validation policy.
        serviceCollection.AddHostedService<MaterialisedSourceAuditor>();
        // Original-language policy: start playback on the original audio (+ English subtitles for foreign originals).
        serviceCollection.AddHostedService<StreamSelectionApplier>();
        serviceCollection.AddSingleton<MaterialisationQueue>();
        serviceCollection.AddSingleton<IMaterialisationQueue>(sp => sp.GetRequiredService<MaterialisationQueue>());
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<MaterialisationQueue>());

        // Channel-arch listeners. Heavy autopilot logic lands in
        // Stage 5.2; the listeners wired here forward to ISeriesAutopilot
        // and fire-and-forget materialise via IMaterialiser.
        serviceCollection.AddHostedService<UserDataSavedListener>();
        serviceCollection.AddHostedService<PlaybackTriggerListener>();
        serviceCollection.AddHostedService<RecentlyPlayedSyncListener>();
        serviceCollection.AddHostedService<EvictionSweeper>();
        serviceCollection.AddHostedService<AvailabilityProbeWorker>();
        serviceCollection.AddHostedService<MagnetCacheBackgroundSweepWorker>();
        // The CONSUMER that drains magnet_cache_jobs in priority order
        // (ttfb-magnet-cache-drain-worker): without it both producers above
        // enqueue rows nothing ever processes, so opportunistic prefetch has
        // zero effect on materialise TTFB.
        serviceCollection.AddHostedService<MagnetCacheDrainWorker>();

        // home-shelves-basitem-warmup: keep the channel-item BaseItem cache
        // populated so the Home shelves (PhantomLibraryShelvesController) always
        // resolve their cards. The folderless curated-rows redesign removed the
        // browse traffic that used to keep this cache warm; this worker
        // reproduces the root browse on a timer + at startup.
        serviceCollection.AddHostedService<ChannelBaseItemWarmupWorker>();

        // ROI Priority 0.5 (dht-swarm-health): real DHT swarm measurement of
        // available candidates via the standalone swarm-health service, and the
        // Peers ranking it feeds. Inert while SwarmHealthServiceUrl is empty.
        serviceCollection.AddHttpClient<Swarm.SwarmHealthClient>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(90);
        });
        // p05-baseitem-writeback: bounded keyset reader over Jellyfin's own BaseItems
        // (IDbContextFactory<JellyfinDbContext> is registered by the server) feeding the
        // worker's resumable full-catalogue Peers score sweep.
        serviceCollection.AddSingleton<Swarm.IChannelScorePager, Swarm.JellyfinChannelScorePager>();
        serviceCollection.AddHostedService<SwarmHealthWorker>();
        // DHT swarm sizes from bitmagnet for source ranking (inert while BitmagnetGraphqlUrl is empty).
        serviceCollection.AddHttpClient<Swarm.BitmagnetClient>(c => c.Timeout = TimeSpan.FromSeconds(15));
        // Keep materialised items' torrents pinned (loaded + connected) in gostream.
        serviceCollection.AddHostedService<GostreamPinWorker>();

        // Catalogue-loss observability (2026-12-05): count/log Phantom items Jellyfin removes
        // (ERROR on a mass removal) and log 404s for item/playback requests, naming the Phantom
        // item when it was one Jellyfin removed recently.
        serviceCollection.AddSingleton<Diagnostics.PhantomRemovalLedger>();
        serviceCollection.AddHostedService<Diagnostics.CatalogueRemovalMonitor>();
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Diagnostics.MissingItemRequestLoggerStartupFilter>();
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Diagnostics.PlaybackErrorObserverStartupFilter>();

        // User-driven TMDB import on search; streaming-service / network shelves.
        serviceCollection.AddSingleton<SearchImportService>();
        serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Search.SearchImportStartupFilter>();
        serviceCollection.AddSingleton<ProviderCollectionStore>();
        serviceCollection.AddSingleton<ShelfPinStore>();
        serviceCollection.AddHostedService<ProviderCollectionRefresher>();
        serviceCollection.AddHostedService<GenreBackfillWorker>();
        serviceCollection.AddHostedService<HomePreloadWorker>();

        // SeriesAutopilot (stage-2.1 stub; rewritten in Stage 5.2).
        serviceCollection.AddSingleton<SeriesAutopilot>();
        serviceCollection.AddSingleton<ISeriesAutopilot>(sp => sp.GetRequiredService<SeriesAutopilot>());
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<SeriesAutopilot>());

        // TMDB read-through cache (survives the rewrite; used by upcoming
        // channel + suggestions code).
        serviceCollection.AddSingleton<CachedTmdbReader>();

        // Favourite → TMDB similar/recommendations catalogue ingestor.
        // Event-driven (UserDataSavedListener) + admin-triggerable
        // (PhantomLibraryController). Reuses CachedTmdbReader's 24h cache.
        serviceCollection.AddSingleton<IFavouriteRecommendationIngestor, FavouriteRecommendationIngestor>();

        // SplashSourceProvider — lazily extracts the embedded splash.mp4
        // on first CreateMediaSource() call (synchronous, idempotent),
        // so it's on disk before any channel emits a MediaSourceInfo
        // pointing at it.
        serviceCollection.AddSingleton<SplashSourceProvider>();

        // ChannelStateProvider — backs IChannel.DataVersion for each
        // phantom channel and lets background tasks bump invalidation
        // markers (persisted via plugin_meta so they survive restart).
        serviceCollection.AddSingleton<ChannelStateProvider>();

        // GostreamFilesystemEnumerator — walks the gostream FUSE mount
        // for orphan files the movies/shows channel surfaces alongside
        // discovery + materialised items.
        serviceCollection.AddSingleton<GostreamFilesystemEnumerator>();

        // Native-client phantom playback opener. Emits/opens RequiresOpening
        // sources so TV/mobile clients show native loading while materialise
        // completes, then start the real gostream file.
        serviceCollection.AddSingleton<PhantomMaterialisingMediaSourceProvider>();
        serviceCollection.AddSingleton<IMediaSourceProvider>(sp => sp.GetRequiredService<PhantomMaterialisingMediaSourceProvider>());

        // Channels.
        serviceCollection.AddSingleton<IChannel, PhantomMoviesChannel>();
        serviceCollection.AddSingleton<IChannel, PhantomShowsChannel>();

        // Scheduled tasks.
        serviceCollection.AddSingleton<IScheduledTask, DiscoveryRefreshTask>();

        // P5 baseline metrics: OTLP exporter for the user-facing browse-flow
        // latency histograms. Endpoint resolved from config/env (never baked).
        serviceCollection.AddHostedService<Diagnostics.PhantomMetricsExporter>();
    }
}
