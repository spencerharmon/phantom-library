/* Phantom Library — list-view + detail-page badge overlay.
 *
 * Loaded via Custom JS in Jellyfin's branding settings, alongside
 * phantomKebab.js:
 *
 *     <script src="/Plugins/PhantomLibrary/badges.js" defer></script>
 *
 * Decorates Jellyfin UI with a small badge identifying items as
 * Phantom / Materialised / Unavailable. Items absent from the
 * plugin's phantom_items table (regular library content, gostream-
 * direct items, anything not registered as a phantom) are left
 * untouched.
 *
 * Badge placement
 * ---------------
 * Three placement contexts, each with its own DOM strategy:
 *
 *   1. Card grids (.card[data-id], e.g. Home, library posters):
 *      bottom-left corner of .cardImageContainer. Deliberately NOT
 *      inside .cardOverlayContainer so the hover overlay (favorite,
 *      mark-played, play buttons) renders on top and the badge does
 *      not block hover interactions on rest, and the badge is hidden
 *      under the overlay during hover.
 *
 *   2. List rows (.listItem[data-id], e.g. Episodes pane):
 *      bottom-left over .listItemImage when the row has an image
 *      thumbnail. Rows without an image are skipped (we deliberately
 *      do not stamp the badge onto the title text — that was the
 *      original v0.1 attempt and was unreadable).
 *
 *   3. Detail page (#/details?id=<guid>): exactly ONE inline pill
 *      appended to the .itemMiscInfo-primary metadata strip (next to
 *      rating / runtime / year). The detail page contains many
 *      [data-id] elements that reference the same item id (the page
 *      header, play button, favorite button, etc.); decorating each
 *      one duplicated the badge over the user-data buttons. This
 *      pass treats the misc-info strip as the single canonical
 *      insertion point and ignores everything else on the detail
 *      page.
 *
 * Server endpoint: POST /Plugins/PhantomLibrary/States
 *   request:  { "ids": ["<guid32>", ...] }
 *   response: { "<guid32>": "Phantom" | "Virtual" | "Materialised" | "Unavailable", ... }
 * Only GUIDs present in phantom_items are returned. Authentication: any
 * logged-in Jellyfin user (the host's DefaultPolicy).
 *
 * No external dependencies. No build step. Pure browser JS.
 */
(function () {
    'use strict';

    var TAG = '[PhantomLibrary/badges]';
    var DECORATED_ATTR = 'data-phantom-badge';        // value = state once applied
    var DETAIL_ATTR = 'data-phantom-detail-badge';    // misc-info strip marker (value = guid32)
    var DEBOUNCE_MS = 120;
    var POLL_MS = 3000;
    var POLL_MAX_MS = 10 * 60 * 1000;
    var BATCH_LIMIT = 400;                            // server splits at 500; keep margin
    var GUID_RE = /^[0-9a-fA-F]{32}$|^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;

    /* In-session cache: guid (32-hex, lowercase) → state string or null
     * (null = looked up, not a phantom). Avoids re-querying as cards
     * scroll in and out. */
    var stateCache = Object.create(null);

    /* Pending DOM elements awaiting decoration, keyed by guid. */
    var pending = Object.create(null);
    var pendingTimer = null;

    /* States that can change while visible. guid → first poll timestamp. */
    var watched = Object.create(null);
    var pollTimer = null;

    /* Pending detail-page injections: guid → true when we still need
     * to decorate the misc-info strip for that detail page. */
    var pendingDetail = Object.create(null);

    function warn() {
        console.warn.apply(console, [TAG].concat([].slice.call(arguments)));
    }

    function log() {
        // Quiet by default; flip to console.log for debugging.
        // console.log.apply(console, [TAG].concat([].slice.call(arguments)));
    }

    function getApiClient() {
        if (window.ApiClient) {
            return window.ApiClient;
        }
        if (window.connectionManager && window.connectionManager.currentApiClient) {
            return window.connectionManager.currentApiClient();
        }
        return null;
    }

    function normaliseGuid(s) {
        if (!s) return null;
        if (!GUID_RE.test(s)) return null;
        return s.replace(/-/g, '').toLowerCase();
    }

    /* Extract the current detail page item id from the URL hash.
     * Jellyfin detail URLs are #/details?id=<guid>&... */
    function currentDetailItemId() {
        var hash = window.location.hash || '';
        if (hash.indexOf('/details') === -1) return null;
        var m = hash.match(/[?&]id=([0-9a-fA-F-]{32,36})/);
        return m ? normaliseGuid(m[1]) : null;
    }

    /* Inject the CSS rules once. */
    function ensureStyles() {
        if (document.getElementById('phantom-library-badge-css')) return;
        var css = '' +
            /* Corner badge (cards + list-item images). Positioned
             * bottom-left so it sits clear of the play button
             * (bottom-right) and user-data buttons (top-right). z-index
             * deliberately low so .cardOverlayContainer (z=2) covers it
             * on hover, and pointer-events: none so it never steals
             * clicks from the underlying image link. */
            '.phantom-badge {' +
            '  position: absolute;' +
            '  bottom: 6px;' +
            '  left: 6px;' +
            '  z-index: 1;' +
            '  padding: 2px 6px;' +
            '  font-size: 10px;' +
            '  font-weight: 600;' +
            '  line-height: 1.2;' +
            '  letter-spacing: 0.4px;' +
            '  text-transform: uppercase;' +
            '  border-radius: 3px;' +
            '  color: #fff;' +
            '  background: rgba(124, 58, 237, 0.92);' + /* violet */
            '  box-shadow: 0 1px 2px rgba(0,0,0,0.4);' +
            '  pointer-events: none;' +
            '  user-select: none;' +
            '}' +
            '.phantom-badge.phantom-state-Materialised {' +
            '  background: rgba(16, 185, 129, 0.92);' + /* emerald */
            '}' +
            '.phantom-badge.phantom-state-Materialising {' +
            '  background: rgba(245, 158, 11, 0.94);' + /* amber */
            '}' +
            '.phantom-badge.phantom-state-Unavailable {' +
            '  background: rgba(107, 114, 128, 0.92);' + /* slate-gray */
            '}' +
            /* Inline pill for the detail-page misc-info strip. Stays
             * in normal flow so it sits next to the rating / runtime
             * spans. */
            '.phantom-badge--inline {' +
            '  position: static;' +
            '  display: inline-flex;' +
            '  align-items: center;' +
            '  margin: 0 0.6em;' +
            '  vertical-align: middle;' +
            '  pointer-events: auto;' +
            '  cursor: default;' +
            '}';
        var style = document.createElement('style');
        style.id = 'phantom-library-badge-css';
        style.type = 'text/css';
        style.appendChild(document.createTextNode(css));
        document.head.appendChild(style);
    }

    function labelFor(state) {
        switch (state) {
            case 'Materialised':
                return 'Materialised';
            case 'Materialising':
                return 'Materialising';
            case 'Unavailable':
                return 'Unavailable';
            case 'Phantom':
            case 'Virtual':
            default:
                return 'Phantom';
        }
    }

    function isTransitionState(state) {
        return state === 'Phantom' || state === 'Virtual' || state === 'Materialising';
    }

    function watchGuid(guid, state) {
        if (!guid || !isTransitionState(state)) {
            return;
        }

        if (!watched[guid]) {
            watched[guid] = Date.now();
        }

        schedulePoll();
    }

    function unwatchGuid(guid) {
        if (guid && watched[guid]) {
            delete watched[guid];
        }
    }

    function makeBadge(state, inline) {
        var badge = document.createElement('span');
        badge.setAttribute('data-phantom-state', state);
        badge.className = 'phantom-badge phantom-state-' + state +
            (inline ? ' phantom-badge--inline' : '');
        badge.textContent = labelFor(state);
        badge.title = 'Phantom Library: ' + labelFor(state);
        return badge;
    }

    function removeBadge(el) {
        var stale = el.querySelectorAll(':scope .phantom-badge');
        for (var i = 0; i < stale.length; i++) stale[i].remove();
        el.removeAttribute(DECORATED_ATTR);
    }

    /* Place a corner badge on a card or list-item element. */
    function placeBadge(el, state) {
        // Already decorated with the right state? Skip.
        var current = el.getAttribute(DECORATED_ATTR);
        if (current === state) return;

        // Remove any stale badge before reinserting (handles state
        // transitions, e.g. Phantom → Materialised after install).
        removeBadge(el);

        var host = null;
        if (el.classList && el.classList.contains('card')) {
            // Inside .cardImageContainer but NOT .cardOverlayContainer:
            // the overlay holds the user-data + play buttons and must
            // stay visually on top during hover. We pick the first
            // .cardImageContainer that isn't itself the overlay.
            var containers = el.querySelectorAll(':scope .cardImageContainer');
            for (var j = 0; j < containers.length; j++) {
                var c = containers[j];
                if (c.classList.contains('cardOverlayContainer')) continue;
                if (c.closest('.cardOverlayContainer')) continue;
                host = c;
                break;
            }
        } else if (el.classList && el.classList.contains('listItem')) {
            // Only decorate when there is an image thumbnail; injecting
            // anything into .listItemBody overlaps the title text and
            // is what the previous revision got wrong.
            host = el.querySelector(':scope .listItemImage');
        }

        if (!host) {
            // No suitable host — record the lookup result so we don't
            // re-evaluate this element repeatedly, but don't draw.
            el.setAttribute(DECORATED_ATTR, state);
            watchGuid(normaliseGuid(el.getAttribute('data-id')), state);
            return;
        }

        // Ensure host can anchor an absolutely positioned child.
        var pos = window.getComputedStyle(host).position;
        if (pos === 'static' || !pos) {
            host.style.position = 'relative';
        }
        host.appendChild(makeBadge(state, /*inline*/ false));
        el.setAttribute(DECORATED_ATTR, state);
        var guid = normaliseGuid(el.getAttribute('data-id'));
        watchGuid(guid, state);
    }

    function removeDetailBadge(guid) {
        var strips = document.querySelectorAll('[' + DETAIL_ATTR + '="' + guid + '"]');
        for (var i = 0; i < strips.length; i++) {
            var prior = strips[i].querySelectorAll(':scope > .phantom-badge--inline');
            for (var j = 0; j < prior.length; j++) prior[j].remove();
            strips[i].removeAttribute(DETAIL_ATTR);
        }
    }

    function detailBadgeMatches(strip, guid, state) {
        if (strip.getAttribute(DETAIL_ATTR) !== guid) {
            return false;
        }

        var badge = strip.querySelector(':scope > .phantom-badge--inline');
        return !!badge && badge.getAttribute('data-phantom-state') === state;
    }

    /* Place a single inline badge into the detail-page misc-info
     * strip for the given guid. Returns true on successful injection,
     * false if the strip is not yet in the DOM. Idempotent by guid+state:
     * the MutationObserver fires for our own badge insertion, so replacing
     * an unchanged badge here creates an infinite render/mutation loop. */
    function placeDetailBadge(guid, state) {
        // Find a misc-info strip that is currently visible and tagged
        // for this guid (or untagged). Jellyfin keeps detail pages
        // mounted under .page.itemDetailPage; only the active one has
        // .is-active so we restrict our search to active pages to
        // avoid decorating stale background pages.
        var pages = document.querySelectorAll('.page.itemDetailPage:not(.hide), .itemDetailPage:not(.hide)');
        var found = false;
        for (var p = 0; p < pages.length; p++) {
            var page = pages[p];
            var strip = page.querySelector('.itemMiscInfo-primary')
                || page.querySelector('.itemMiscInfo.itemMiscInfo-primary')
                || page.querySelector('.itemMiscInfo');
            if (!strip) continue;

            if (detailBadgeMatches(strip, guid, state)) {
                found = true;
                continue;
            }

            // Wipe any prior badge on this strip (stale guid, stale state,
            // or Jellyfin re-render) before injecting.
            var prior = strip.querySelectorAll(':scope > .phantom-badge--inline');
            for (var q = 0; q < prior.length; q++) prior[q].remove();

            strip.appendChild(makeBadge(state, /*inline*/ true));
            strip.setAttribute(DETAIL_ATTR, guid);
            watchGuid(guid, state);
            found = true;
        }
        return found;
    }

    /* Walks a subtree and collects every card / list-item with a
     * GUID-shaped data-id. Deliberately narrow: we do NOT scoop
     * arbitrary [data-id] elements (action buttons, emby-userdata
     * controls, etc.) — those share the detail page's item id and
     * caused the duplicate-badge-over-buttons bug. */
    function collectCandidates(root, sink) {
        if (!root || root.nodeType !== 1) return;
        var SEL = '.card[data-id], .listItem[data-id]';
        if (root.matches && root.matches(SEL)) {
            sink.push(root);
        }
        if (root.querySelectorAll) {
            var nodes = root.querySelectorAll(SEL);
            for (var i = 0; i < nodes.length; i++) {
                sink.push(nodes[i]);
            }
        }
    }

    /* Queue candidate elements for batched lookup + decoration. */
    function process(els) {
        var needFetch = false;
        for (var i = 0; i < els.length; i++) {
            var el = els[i];
            var raw = el.getAttribute('data-id');
            var guid = normaliseGuid(raw);
            if (!guid) continue;
            var existing = el.getAttribute(DECORATED_ATTR);
            if (guid in stateCache) {
                var cached = stateCache[guid];
                if (cached && existing !== cached) {
                    placeBadge(el, cached);
                } else if (!cached && existing) {
                    // Was decorated, but state is now "no phantom" —
                    // strip it. (Rare; cache resets on reload.)
                    removeBadge(el);
                }
                continue;
            }
            if (!pending[guid]) pending[guid] = [];
            pending[guid].push(el);
            needFetch = true;
        }
        if (needFetch) scheduleFlush();
    }

    /* Try to decorate the current detail page; queues a lookup if
     * the state isn't cached yet. */
    function processDetail() {
        var guid = currentDetailItemId();
        if (!guid) return;
        if (guid in stateCache) {
            var state = stateCache[guid];
            if (state) {
                placeDetailBadge(guid, state);
            }
            return;
        }
        pendingDetail[guid] = true;
        // Push into the regular pending bucket so it joins the next
        // batched POST.
        if (!pending[guid]) pending[guid] = [];
        scheduleFlush();
    }

    function scheduleFlush() {
        if (pendingTimer) return;
        pendingTimer = setTimeout(flush, DEBOUNCE_MS);
    }

    function flush() {
        pendingTimer = null;
        var ids = Object.keys(pending);
        if (ids.length === 0) return;

        var api = getApiClient();
        if (!api) {
            pendingTimer = setTimeout(flush, 500);
            return;
        }

        for (var i = 0; i < ids.length; i += BATCH_LIMIT) {
            var chunk = ids.slice(i, i + BATCH_LIMIT);
            sendBatch(api, chunk);
        }
        pending = Object.create(null);
    }

    function visibleElementsForGuid(guid) {
        var result = [];
        var nodes = document.querySelectorAll('.card[data-id], .listItem[data-id]');
        for (var i = 0; i < nodes.length; i++) {
            if (normaliseGuid(nodes[i].getAttribute('data-id')) === guid) {
                result.push(nodes[i]);
            }
        }
        return result;
    }

    function applyState(guid, state, els) {
        stateCache[guid] = state;
        if (isTransitionState(state)) {
            watchGuid(guid, state);
        } else {
            unwatchGuid(guid);
        }

        var targets = els || visibleElementsForGuid(guid);
        for (var j = 0; j < targets.length; j++) {
            if (!targets[j].isConnected) continue;
            if (state) {
                placeBadge(targets[j], state);
            } else {
                removeBadge(targets[j]);
            }
        }

        if (state) {
            if (pendingDetail[guid]) {
                if (placeDetailBadge(guid, state)) {
                    delete pendingDetail[guid];
                }
            } else if (currentDetailItemId() === guid) {
                placeDetailBadge(guid, state);
            }
        } else {
            removeDetailBadge(guid);
            delete pendingDetail[guid];
        }
    }

    function sendBatch(api, chunk) {
        // Snapshot the pending element lists per id before clearing.
        var snapshot = Object.create(null);
        for (var i = 0; i < chunk.length; i++) {
            snapshot[chunk[i]] = (pending[chunk[i]] || []).slice();
        }

        requestStates(api, chunk, function (g, state) {
            applyState(g, state, snapshot[g] || []);
        });
    }

    function requestStates(api, chunk, onState) {
        var url = api.getUrl('Plugins/PhantomLibrary/States');
        api.ajax({
            type: 'POST',
            url: url,
            contentType: 'application/json',
            data: JSON.stringify({ ids: chunk }),
            dataType: 'json'
        }).then(function (result) {
            if (!result || typeof result !== 'object') {
                warn('unexpected /States response', result);
                return;
            }
            for (var i = 0; i < chunk.length; i++) {
                var g = chunk[i];
                var state = Object.prototype.hasOwnProperty.call(result, g) ? result[g] : null;
                onState(g, state);
            }
        }, function (err) {
            warn('states lookup failed', err);
        });
    }

    function schedulePoll() {
        if (pollTimer) return;
        pollTimer = setTimeout(pollWatched, POLL_MS);
    }

    function pollWatched() {
        pollTimer = null;
        var now = Date.now();
        var currentDetail = currentDetailItemId();
        var ids = Object.keys(watched).filter(function (guid) {
            if (now - watched[guid] > POLL_MAX_MS) {
                delete watched[guid];
                return false;
            }
            if (visibleElementsForGuid(guid).length > 0 || currentDetail === guid) {
                return true;
            }

            // No visible owner remains. Drop watch; MutationObserver/process()
            // will re-add if card/detail becomes visible again.
            delete watched[guid];
            return false;
        });
        if (ids.length === 0) return;

        var api = getApiClient();
        if (!api) {
            schedulePoll();
            return;
        }

        for (var i = 0; i < ids.length; i += BATCH_LIMIT) {
            requestStates(api, ids.slice(i, i + BATCH_LIMIT), function (g, state) {
                applyState(g, state, visibleElementsForGuid(g));
            });
        }

        if (Object.keys(watched).length > 0) {
            schedulePoll();
        }
    }

    /* Initial sweep + body-wide MutationObserver for new cards as the
     * user scrolls / navigates. */
    function start() {
        ensureStyles();

        var initial = [];
        collectCandidates(document.body, initial);
        if (initial.length) process(initial);
        processDetail();

        var observer = new MutationObserver(function (mutations) {
            var batch = [];
            var sawSubtreeChange = false;
            for (var i = 0; i < mutations.length; i++) {
                var m = mutations[i];
                if (m.type === 'childList') {
                    var added = m.addedNodes;
                    var relevant = false;
                    for (var j = 0; j < added.length; j++) {
                        if (added[j].nodeType !== 1) continue;
                        if (added[j].classList && added[j].classList.contains('phantom-badge')) {
                            continue;
                        }
                        relevant = true;
                        collectCandidates(added[j], batch);
                    }
                    if (relevant) {
                        sawSubtreeChange = true;
                    }
                } else if (m.type === 'attributes' && m.attributeName === 'data-id') {
                    // data-id rewritten on an existing card (Jellyfin
                    // recycles card DOM nodes). Re-evaluate.
                    if (m.target && m.target.nodeType === 1) {
                        m.target.removeAttribute(DECORATED_ATTR);
                        var oldBadge = m.target.querySelectorAll(':scope .phantom-badge');
                        for (var k = 0; k < oldBadge.length; k++) oldBadge[k].remove();
                        batch.push(m.target);
                    }
                }
            }
            if (batch.length) process(batch);
            // Detail page may have just rendered or transitioned —
            // re-attempt detail-badge placement on any DOM mutation.
            if (sawSubtreeChange) processDetail();
        });
        observer.observe(document.body, {
            childList: true,
            subtree: true,
            attributes: true,
            attributeFilter: ['data-id']
        });

        // Hash navigation: re-trigger detail placement (and forget
        // the previous page's pending entry so we don't try to
        // decorate a strip that's been torn down).
        window.addEventListener('hashchange', function () {
            processDetail();
        });

        log('observer started');
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();

/* Phantom Library — DHT swarm "Peers" presentation (ROI Priority 0.5).
 *
 * The server writes each phantom movie/series's measured DHT swarm size into
 * the BaseItem CriticRating (live: peers capped at 100, unmeasured: 0.5,
 * dead: 0), because the web list view only sorts by built-in fields. This
 * script makes that legible:
 *   - on the Phantom Movies / Phantom Shows channel pages, the critic-rating
 *     sort option ("Critics rating" in en-us) and the "Sort by" button read
 *     "Peers (DHT)";
 *   - on a phantom item's detail page (one the badge overlay above marked),
 *     the critic-rating tomato is replaced by "N peers" (hidden when unmeasured).
 */
(function () {
    'use strict';

    var CHANNELS = ['80089d10394fb545b5e4d7d56a872393', '40ab6e9af516a84f46dcea7140855d88'];
    // jellyfin-web en-us: CriticRating = "Critics rating", OptionCriticRating = "Critics Rating".
    var FROM = /Critics?\s+[Rr]ating/g;
    var TO = 'Peers (DHT)';
    var DONE_ATTR = 'data-phantom-peers';

    var TITLES = ['Phantom Movies', 'Phantom Shows'];

    function onPhantomChannelPage() {
        var h = (window.location.hash || '').toLowerCase().replace(/-/g, '');
        for (var i = 0; i < CHANNELS.length; i++) {
            if (h.indexOf(CHANNELS[i]) !== -1) return true;
        }
        // Fallback: the page header names the channel.
        var title = document.querySelector('.pageTitle, .headerTitle');
        var text = title ? (title.textContent || '').trim() : '';
        return TITLES.indexOf(text) !== -1;
    }

    function relabelSort(root) {
        if (!onPhantomChannelPage()) return;
        var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);
        var node;
        while ((node = walker.nextNode())) {
            if (node.nodeValue && FROM.test(node.nodeValue)) {
                FROM.lastIndex = 0;
                node.nodeValue = node.nodeValue.replace(FROM, TO);
            }
            FROM.lastIndex = 0;
        }
    }

    function decorateDetail() {
        if (!document.querySelector('[data-phantom-detail-badge]')) return;
        var els = document.querySelectorAll('.mediaInfoCriticRating:not([' + DONE_ATTR + '])');
        for (var i = 0; i < els.length; i++) {
            var el = els[i];
            var value = parseFloat((el.textContent || '').replace(/[^0-9.]/g, ''));
            el.setAttribute(DONE_ATTR, '1');
            if (isNaN(value) || value < 1 && value > 0) {
                el.style.display = 'none';
                continue;
            }
            el.classList.remove('mediaInfoCriticRatingFresh', 'mediaInfoCriticRatingRotten');
            el.style.backgroundImage = 'none';
            el.style.paddingLeft = '0';
            el.title = 'DHT swarm peers (measured)';
            el.textContent = Math.round(value) + (value >= 100 ? '+' : '') + ' peers';
        }
    }

    function sweep(root) {
        try {
            relabelSort(root || document.body);
            decorateDetail();
        } catch (e) {
            console.debug('[PhantomLibrary/peers]', e);
        }
    }

    function start() {
        sweep(document.body);
        new MutationObserver(function (mutations) {
            for (var i = 0; i < mutations.length; i++) {
                var added = mutations[i].addedNodes;
                for (var j = 0; j < added.length; j++) {
                    if (added[j].nodeType === 1) sweep(added[j]);
                }
            }
            decorateDetail();
        }).observe(document.body, { childList: true, subtree: true });
        window.addEventListener('hashchange', function () { sweep(document.body); });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();

/* p14-player-stats-overlay: bootstrap the in-player stream stats overlay.
 * Every deployed jellyfin-web index.html already carries the badges.js tag
 * (the fork image + install.sh inject it), so loading playerstats.js from here
 * ships the overlay without requiring a new <script> tag. If a dedicated
 * playerstats.js tag is also present, the overlay's own load guard
 * (window.__phantomPlayerStatsLoaded) makes the second load a no-op. */
(function () {
    'use strict';
    if (window.__phantomPlayerStatsLoaded || document.getElementById('phantom-player-stats-script')) return;
    var src = '/Plugins/PhantomLibrary/playerstats.js';
    try {
        var cur = document.currentScript && document.currentScript.src;
        if (cur && /\/Plugins\/PhantomLibrary\/badges\.js(\?|$)/.test(cur)) {
            src = cur.replace(/badges\.js(\?.*)?$/, 'playerstats.js');
        }
    } catch (e) { /* keep root-relative default */ }
    var s = document.createElement('script');
    s.id = 'phantom-player-stats-script';
    s.src = src;
    s.defer = true;
    (document.head || document.body || document.documentElement).appendChild(s);
})();

/* Trailer button: bootstrap trailer.js the same way as playerstats.js so the
 * existing badges.js index.html injection ships it without a new tag. */
(function () {
    'use strict';
    if (window.__phantomTrailerLoaded || document.getElementById('phantom-trailer-script')) return;
    var src = '/Plugins/PhantomLibrary/trailer.js';
    try {
        var cur = document.currentScript && document.currentScript.src;
        if (cur && /\/Plugins\/PhantomLibrary\/badges\.js(\?|$)/.test(cur)) {
            src = cur.replace(/badges\.js(\?.*)?$/, 'trailer.js');
        }
    } catch (e) { /* keep root-relative default */ }
    var s = document.createElement('script');
    s.id = 'phantom-trailer-script';
    s.src = src;
    s.defer = true;
    (document.head || document.body || document.documentElement).appendChild(s);
})();

/* Client error reporting: JS errors, unhandled promise rejections and <video> media errors are
 * posted to POST /Plugins/PhantomLibrary/ClientErrors (counted as phantom_client_errors_total and
 * logged as "ClientError client_report" for automated investigation). Runs in every client that
 * loads jellyfin-web (browsers, the Xbox UWP WebView). Native players (Jellyfin for Android's
 * ExoPlayer) are covered server-side by PlaybackErrorObserver instead. Deduplicated (same error at
 * most once a minute) and capped per page load; never throws into the page. */
(function () {
    'use strict';
    if (window.__phantomClientErrorsLoaded) return;
    window.__phantomClientErrorsLoaded = true;

    var MAX_PER_PAGE = 25;
    var DEDUPE_MS = 60000;
    var sent = 0;
    var recent = {};
    var IGNORE = /ResizeObserver loop|^Script error\.?$|AbortError|The play\(\) request was interrupted/i;

    function apiClient() {
        if (window.ApiClient) return window.ApiClient;
        try { return window.connectionManager && window.connectionManager.currentApiClient(); } catch (e) { return null; }
    }

    function param(str, name) {
        var m = new RegExp('[?&]' + name + '=([^&#]+)', 'i').exec(str || '');
        return m ? decodeURIComponent(m[1]) : null;
    }

    function currentVideoSrc() {
        var v = document.querySelector('video.htmlvideoplayer') || document.querySelector('video');
        return v ? (v.currentSrc || v.src || '') : '';
    }

    function report(kind, message, stack, extra) {
        try {
            message = String(message || '').slice(0, 1000);
            if (!message || IGNORE.test(message)) return;
            var key = kind + '|' + message;
            var now = Date.now();
            if (recent[key] && now - recent[key] < DEDUPE_MS) return;
            recent[key] = now;
            if (sent >= MAX_PER_PAGE) return;
            var api = apiClient();
            if (!api || !api.ajax || !api.getUrl) return;
            sent++;
            var src = currentVideoSrc();
            var body = {
                Kind: kind,
                Message: message,
                Stack: stack ? String(stack).slice(0, 4000) : null,
                Url: String(window.location.hash || window.location.pathname).slice(0, 300),
                ItemId: param(window.location.hash, 'id') || (/\/(?:Videos|Audio)\/([0-9a-f-]{32,36})\//i.exec(src) || [])[1] || null,
                MediaSourceId: param(src, 'MediaSourceId'),
                MediaErrorCode: extra && extra.code ? extra.code : null,
                UserAgent: String(navigator.userAgent || '').slice(0, 300)
            };
            api.ajax({
                type: 'POST',
                url: api.getUrl('Plugins/PhantomLibrary/ClientErrors'),
                data: JSON.stringify(body),
                contentType: 'application/json'
            }).catch(function () { /* reporting must never cascade */ });
        } catch (e) { /* never throw from the reporter */ }
    }

    window.addEventListener('error', function (e) {
        var t = e && e.target;
        if (t && (t.tagName === 'VIDEO' || t.tagName === 'AUDIO' || t.tagName === 'SOURCE')) {
            var el = t.tagName === 'SOURCE' ? t.parentNode : t;
            var err = el && el.error;
            report('media_error', 'media element error' + (err ? ' code ' + err.code + (err.message ? ': ' + err.message : '') : ''),
                (el && (el.currentSrc || el.src) || '').replace(/([?&](?:api_key|ApiKey)=)[^&]*/gi, '$1REDACTED').slice(0, 500),
                { code: err ? err.code : null });
            return;
        }
        if (e && e.message) {
            report('js_error', e.message, (e.error && e.error.stack) || ((e.filename || '') + ':' + (e.lineno || 0) + ':' + (e.colno || 0)));
        }
    }, true);

    window.addEventListener('unhandledrejection', function (e) {
        var r = e && e.reason;
        var msg = r && (r.message || r.statusText || (r.status ? 'HTTP ' + r.status : null)) || String(r);
        report('unhandled_rejection', msg, r && r.stack);
    });

    window.__phantomClientErrors = { report: report };
})();

/* Xbox (jellyfin-uwp WebView / Xbox browser) stability.
 * 1. Navigation rate limit: holding the D-pad / thumbstick floods key repeats; each step makes
 *    the WebView decode and release card images faster than its small graphics memory copes,
 *    and the screen starts glitching. Repeated navigation keys closer than NAV_INTERVAL_MS
 *    (default 150, per device: localStorage 'phantomXbox.navIntervalMs') are dropped; single
 *    presses always pass, and nothing is limited while a video is playing.
 * 2. Release graphics memory when the app is backgrounded (quit to Home / suspend): every
 *    card image is unloaded, and when the app comes back after RELOAD_AFTER_MS the page is
 *    reloaded so the WebView rebuilds its graphics state from scratch. */
(function () {
    'use strict';
    var ua = navigator.userAgent || '';
    var isXbox = /xbox/i.test(ua) || typeof window.UwpNativeVideoPlayer === 'function'
        || typeof window.UwpXboxHdmiSetupPlugin === 'function';
    if (!isXbox || window.__phantomXboxStability) return;
    window.__phantomXboxStability = true;

    var NAV_KEYS = /^(Arrow(Up|Down|Left|Right)|PageUp|PageDown|Gamepad(DPad|LeftThumbstick|RightThumbstick)(Up|Down|Left|Right))$/;
    var RELOAD_AFTER_MS = 30000;
    function navInterval() {
        try {
            var v = parseInt(window.localStorage.getItem('phantomXbox.navIntervalMs'), 10);
            if (v >= 0 && v <= 2000) return v;
        } catch (e) { /* default */ }
        return 150;
    }
    function playing() {
        var v = document.querySelector('video');
        return !!(v && !v.paused) || /^#!?\/video/i.test(window.location.hash || '');
    }

    var last = 0;
    var dropped = 0;
    window.addEventListener('keydown', function (e) {
        // Input means the user is here: clear a hidden state no visible event reported.
        if (hiddenAt && document.visibilityState !== 'hidden') onVisible();
        if (!NAV_KEYS.test(e.key || '') || playing()) return;
        var now = Date.now();
        // e.repeat is unreliable for synthetic gamepad keys: rate-limit any burst.
        if (now - last < navInterval()) {
            dropped++;
            e.preventDefault();
            e.stopImmediatePropagation();
            return;
        }
        last = now;
    }, true);

    var wheelLast = 0;
    window.addEventListener('wheel', function (e) {
        if (playing()) return;
        var now = Date.now();
        if (now - wheelLast < 40) { e.preventDefault(); e.stopImmediatePropagation(); return; }
        wheelLast = now;
    }, { capture: true, passive: false });

    var hiddenAt = 0;
    function unloadImages() {
        var els = document.querySelectorAll('[style*="background-image"]');
        for (var i = 0; i < els.length; i++) {
            if (els[i].closest && els[i].closest('.videoPlayerContainer')) continue;
            if (!els[i].hasAttribute('data-phantom-bg')) {
                els[i].setAttribute('data-phantom-bg', els[i].style.backgroundImage);
            }
            els[i].style.backgroundImage = 'none';
        }
        var imgs = document.querySelectorAll('img[src]');
        for (var j = 0; j < imgs.length; j++) {
            imgs[j].setAttribute('data-phantom-src', imgs[j].getAttribute('src'));
            imgs[j].removeAttribute('src');
        }
    }
    function restoreImages() {
        var els = document.querySelectorAll('[data-phantom-bg]');
        for (var i = 0; i < els.length; i++) {
            els[i].style.backgroundImage = els[i].getAttribute('data-phantom-bg');
            els[i].removeAttribute('data-phantom-bg');
        }
        var imgs = document.querySelectorAll('img[data-phantom-src]');
        for (var j = 0; j < imgs.length; j++) {
            imgs[j].setAttribute('src', imgs[j].getAttribute('data-phantom-src'));
            imgs[j].removeAttribute('data-phantom-src');
        }
    }
    function onHidden() {
        if (playing()) return;
        if (!hiddenAt) hiddenAt = Date.now();
        unloadImages();
    }
    function onVisible() {
        if (!hiddenAt) return;
        var away = Date.now() - hiddenAt;
        hiddenAt = 0;
        if (away >= RELOAD_AFTER_MS) {
            window.location.reload();
            return;
        }
        restoreImages();
    }
    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'hidden') onHidden(); else onVisible();
    });
    window.addEventListener('pagehide', onHidden);
    document.addEventListener('freeze', onHidden);
    document.addEventListener('resume', onVisible);
    window.addEventListener('pageshow', function (e) { if (e.persisted) onVisible(); });

    window.__phantomXbox = {
        dropped: function () { return dropped; },
        state: function () { return { hiddenAt: hiddenAt, playing: playing(), interval: navInterval() }; },
        unloadImages: unloadImages,
        restoreImages: restoreImages,
        simulateHidden: onHidden,
        simulateVisible: function (awayMs) { if (hiddenAt) { hiddenAt = Date.now() - (awayMs || 0); } onVisible(); },
        reloadForTest: function () { return RELOAD_AFTER_MS; }
    };
})();
