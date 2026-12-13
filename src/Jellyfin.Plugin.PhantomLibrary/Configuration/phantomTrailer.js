/*
 * phantomTrailer.js — gives movie / series / season items (phantom channel
 * items and materialised library items) a Trailer when TMDB lists a YouTube
 * trailer for the title.
 *
 * Instead of drawing its own button/player, it attaches the trailer to the item
 * as a standard Jellyfin remote trailer (item.RemoteTrailers) when the details
 * page loads the item. jellyfin-web then shows its own Trailer button and plays
 * it in its built-in YouTube player with the normal player OSD (seek bar,
 * pause, remote/gamepad controls) — identical on browser, mobile apps and TV.
 *
 * Loaded by badges.js (or directly via
 *   <script src="/Plugins/PhantomLibrary/trailer.js" defer></script>).
 *
 * Contract:
 *   - Nothing autoplays: Jellyfin only plays the trailer when the user presses
 *     its Trailer button.
 *   - No trailer -> no button. Items that already have trailers are untouched.
 *   - One GET /Plugins/PhantomLibrary/Trailer/{itemId} per item (memoised);
 *     only item-detail loads (ApiClient.getItem) trigger it, never browsing.
 */
(function () {
    'use strict';
    if (window.__phantomTrailerLoaded) { return; }
    window.__phantomTrailerLoaded = true;

    var TAG = '[PhantomTrailer]';
    var TYPES = { Movie: true, Series: true, Season: true };
    var LOOKUP_WAIT_MS = 2500;
    var lookups = {};

    function log() {
        if (window.__phantomTrailerDebug) {
            console.log.apply(console, [TAG].concat([].slice.call(arguments)));
        }
    }

    function getApiClient() {
        if (window.ApiClient) { return window.ApiClient; }
        if (window.connectionManager && window.connectionManager.currentApiClient) {
            return window.connectionManager.currentApiClient();
        }
        return null;
    }

    function lookup(api, itemId) {
        var id = String(itemId).replace(/-/g, '').toLowerCase();
        if (lookups[id]) { return lookups[id]; }
        var p = Promise.resolve(api.ajax({
            type: 'GET',
            url: api.getUrl('Plugins/PhantomLibrary/Trailer/' + id),
            dataType: 'json'
        })).then(function (r) {
            var available = r && (r.Available || r.available);
            var key = r && (r.YouTubeKey || r.youTubeKey);
            if (!available || !key || !/^[A-Za-z0-9_-]{1,32}$/.test(key)) { return null; }
            return { key: key, name: (r.Name || r.name || null) };
        }).catch(function (e) {
            log('lookup failed', id, e);
            delete lookups[id];
            return null;
        });
        lookups[id] = p;
        return p;
    }

    function hasTrailers(item) {
        return !!(item.LocalTrailerCount || (item.RemoteTrailers && item.RemoteTrailers.length));
    }

    function enrich(api, item) {
        if (!item || !item.Id || !TYPES[item.Type] || hasTrailers(item)) { return item; }
        var timeout = new Promise(function (resolve) { window.setTimeout(resolve, LOOKUP_WAIT_MS, null); });
        return Promise.race([lookup(api, item.Id), timeout]).then(function (trailer) {
            if (trailer && !hasTrailers(item)) {
                item.RemoteTrailers = [{
                    Url: 'https://www.youtube.com/watch?v=' + trailer.key,
                    Name: trailer.name || ((item.Name || '') + ' Trailer')
                }];
                log('trailer attached', item.Id, trailer.key);
            }
            return item;
        });
    }

    function patch() {
        var api = getApiClient();
        // Stay the OUTERMOST getItem wrapper: phantomKebab.js also wraps getItem
        // and answers channel items from its cache without calling inner wrappers.
        if (!api || typeof api.getItem !== 'function' || api.getItem.__phantomTrailer
            || typeof api.ajax !== 'function' || typeof api.getUrl !== 'function') {
            return;
        }
        var originalGetItem = api.getItem;
        var wrapped = function () {
            return Promise.resolve(originalGetItem.apply(this, arguments)).then(function (item) {
                return enrich(api, item);
            });
        };
        wrapped.__phantomTrailer = true;
        api.getItem = wrapped;
        log('ApiClient.getItem patched');
    }

    /* Jellyfin for Xbox registers a native video player (window.UwpNativeVideoPlayer)
     * whose canPlayUrl() accepts every URL at a higher priority than jellyfin-web's
     * YouTube player, so trailers are handed to the console media player and never
     * start. Make it decline YouTube URLs; everything else still plays natively. */
    function patchXboxNativePlayer() {
        var factory = window.UwpNativeVideoPlayer;
        if (typeof factory !== 'function' || factory.__phantomTrailer) { return; }
        factory.__phantomTrailer = true;
        Promise.resolve(factory()).then(function (PlayerClass) {
            var proto = PlayerClass && PlayerClass.prototype;
            if (!proto || typeof proto.canPlayUrl !== 'function' || proto.__phantomTrailer) { return; }
            var original = proto.canPlayUrl;
            proto.canPlayUrl = function (url) {
                if (/^https?:\/\/([a-z0-9-]+\.)*youtube\.com\//i.test(String(url || ''))) { return false; }
                return original.apply(this, arguments);
            };
            proto.__phantomTrailer = true;
            log('Xbox native player: YouTube trailers routed to the web YouTube player');
        }).catch(function (e) { log('Xbox native player patch failed', e); });
    }

    /* Jellyfin for Xbox's pre-play intercept (window.UwpXboxHdmiSetupPlugin) calls
     * apiClient.getItem(item.Id) for any item without MediaSources. Remote trailers
     * have no Id, so getItem throws 'null itemId', the intercept rejects and
     * jellyfin-web silently abandons playback. Skip the intercept for Id-less
     * (URL-only) items; it only sets up the HDMI mode from server media streams,
     * which such items don't have. */
    function patchXboxIntercept() {
        var factory = window.UwpXboxHdmiSetupPlugin;
        if (typeof factory !== 'function' || factory.__phantomTrailer) { return; }
        factory.__phantomTrailer = true;
        Promise.resolve(factory()).then(function (PluginClass) {
            var proto = PluginClass && PluginClass.prototype;
            if (!proto || typeof proto.intercept !== 'function' || proto.__phantomTrailer) { return; }
            var original = proto.intercept;
            proto.intercept = function (options) {
                var item = options && options.item;
                if (item && !item.Id && item.Url) { return Promise.resolve(); }
                return original.apply(this, arguments);
            };
            proto.__phantomTrailer = true;
            log('Xbox pre-play intercept: URL-only items skipped');
        }).catch(function (e) { log('Xbox intercept patch failed', e); });
    }

    function start() {
        patchXboxIntercept();
        patchXboxNativePlayer();
        patch();
        window.addEventListener('hashchange', patch);
        // ApiClient appears after login / server selection; keep checking cheaply.
        window.setInterval(function () { patchXboxIntercept(); patchXboxNativePlayer(); patch(); }, 1000);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();
