/* Phantom Library — Home-screen Netflix-style shelves.
 *
 * Injected into jellyfin-web/index.html by the fork image (the same
 * mechanism as phantomKebab.js / phantomBadges.js — Jellyfin 10.11.x
 * BrandingOptions exposes CustomCss but no CustomJs, so a plugin-served
 * <script> is baked into index.html before </body>):
 *
 *     <script src="/Plugins/PhantomLibrary/shelves.js" defer></script>
 *
 * Renders the plugin's curated categories as titled horizontal scroll rows at
 * the top of the Home screen. Each category now yields a SEPARATE Movies rail
 * and TV rail (server-side, home-shelves-split-tv-movie), and the server
 * returns a per-user CURATED SUBSET of those rails ranked by what the user
 * normally watches (home-shelves-per-user-curation). A Movies/TV filter toggle
 * (persisted per browser) lets the user restrict the Home page to one media
 * type. Each card navigates to the item's native detail page
 * (#/details?id=<guid>), whose Play button drives the materialise-on-play path.
 *
 * Server endpoint: GET /Plugins/PhantomLibrary/Shelves
 *   response: { "Rows": [ { "Key", "Category", "Title", "MediaType"("Movie"|"Series"),
 *                           "Items": [ { "Id", "Name", "ImageUrl", "Type" } ] } ] }
 * Bounded (row-size capped, O(recent)) — never an O(catalogue) Home scan.
 *
 * Full-page shelves: every shelf title carries a "See all" link to
 * #/home?phantomShelf=<rail key>. With that parameter the Home sections are
 * hidden and the shelf's full, uncapped membership is shown as a paged grid
 * (GET /Plugins/PhantomLibrary/Shelves/Full?key=&includeUnavailable=&startIndex=&limit=),
 * with an "Include unavailable" toggle — the only list surface besides search
 * that shows titles with no confirmed source. It is a real history entry, so
 * Back (and the Xbox B button) returns to Home and details pages return to it.
 * Authentication: any logged-in Jellyfin user (the host's DefaultPolicy).
 *
 * No external dependencies. No build step. Pure browser JS.
 */
(function () {
    'use strict';

    var TAG = '[PhantomLibrary/shelves]';
    var SENTINEL_ID = 'phantom-shelves';         // our injected container id
    var HOME_CONTAINER = '.homeSectionsContainer'; // exists only on the Home view
    var REINJECT_DEBOUNCE_MS = 200;
    var CACHE_TTL_MS = 60 * 1000;                 // reuse the payload across quick re-nav
    var FILTER_KEY = 'phantom-shelves-filter';    // 'all' | 'movie' | 'tv'
    var FULL_ID = 'phantom-shelf-full';           // full-page shelf container id
    var FULL_PARAM = 'phantomShelf';
    var UNAVAILABLE_KEY = 'phantom-shelf-include-unavailable';
    var FULL_PAGE_SIZE = 100;

    function log() { try { console.log.apply(console, [TAG].concat([].slice.call(arguments))); } catch (e) {} }
    function warn() { try { console.warn.apply(console, [TAG].concat([].slice.call(arguments))); } catch (e) {} }

    /* jellyfin-web keeps several page instances in the DOM; only the one whose
     * .page is not hidden is on screen. */
    function homeContainer() {
        var all = document.querySelectorAll(HOME_CONTAINER);
        for (var i = 0; i < all.length; i++) {
            var page = all[i].closest ? all[i].closest('.page') : null;
            if (!page || !page.classList.contains('hide')) { return all[i]; }
        }
        return null;
    }

    function getApiClient() {
        if (window.ApiClient) { return window.ApiClient; }
        if (window.connectionManager && window.connectionManager.currentApiClient) {
            return window.connectionManager.currentApiClient();
        }
        return null;
    }

    /* Persisted Movies/TV filter (per browser). */
    function getFilter() {
        try {
            var v = window.localStorage.getItem(FILTER_KEY);
            if (v === 'movie' || v === 'tv') { return v; }
        } catch (e) {}
        return 'all';
    }

    function setFilter(v) {
        try { window.localStorage.setItem(FILTER_KEY, v); } catch (e) {}
    }

    /* MediaType ("Movie"|"Series") -> filter token ('movie'|'tv'). */
    function mediaToken(mediaType) { return mediaType === 'Series' ? 'tv' : 'movie'; }
    function mediaLabel(mediaType) { return mediaType === 'Series' ? 'TV' : 'Movies'; }

    /* In-session cache of the shelves payload (short TTL). */
    var payloadCache = null;
    var payloadCacheAt = 0;
    var inFlight = null;

    function fetchShelves() {
        var now = Date.now();
        if (payloadCache && (now - payloadCacheAt) < CACHE_TTL_MS) {
            return Promise.resolve(payloadCache);
        }
        if (inFlight) { return inFlight; }
        var api = getApiClient();
        if (!api) { return Promise.reject(new Error('no ApiClient')); }
        var url = api.getUrl('Plugins/PhantomLibrary/Shelves');
        inFlight = api.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (result) {
            payloadCache = result;
            payloadCacheAt = Date.now();
            inFlight = null;
            return result;
        }, function (err) {
            inFlight = null;
            throw err;
        });
        return inFlight;
    }

    function ensureStyles() {
        if (document.getElementById('phantom-shelves-css')) { return; }
        var css = '' +
            '#' + SENTINEL_ID + ' { margin: 0 0 1em 0; }' +
            '#' + SENTINEL_ID + ' .phantomShelfFilter {' +
            '  display: flex; gap: .4em; margin: .2em 3.3% 1.1em; }' +
            '#' + SENTINEL_ID + ' .phantomShelfFilterBtn {' +
            '  appearance: none; border: 1px solid rgba(255,255,255,.25); background: transparent;' +
            '  color: inherit; font: inherit; font-size: .82em; padding: .32em .95em;' +
            '  border-radius: 2em; cursor: pointer; opacity: .78; transition: all .12s ease; }' +
            '#' + SENTINEL_ID + ' .phantomShelfFilterBtn:hover { opacity: 1; }' +
            '#' + SENTINEL_ID + ' .phantomShelfFilterBtn.is-active {' +
            '  background: #00a4dc; border-color: #00a4dc; color: #fff; opacity: 1; font-weight: 600; }' +
            '#' + SENTINEL_ID + ' .phantomShelfRow { margin: 0 0 1.6em 0; }' +
            '#' + SENTINEL_ID + ' .phantomShelfRow.is-hidden { display: none; }' +
            '#' + SENTINEL_ID + ' .phantomShelfTitle {' +
            '  margin: 0 0 .4em 3.3%; font-size: 1.25em; font-weight: 600;' +
            '  display: flex; align-items: baseline; gap: .5em; }' +
            '#' + SENTINEL_ID + ' .phantomShelfType {' +
            '  font-size: .58em; font-weight: 600; letter-spacing: .04em; text-transform: uppercase;' +
            '  padding: .18em .55em; border-radius: 1em; opacity: .9; }' +
            '#' + SENTINEL_ID + ' .phantomShelfType--movie { background: rgba(0,164,220,.22); color: #4fc3e8; }' +
            '#' + SENTINEL_ID + ' .phantomShelfType--tv { background: rgba(170,120,255,.22); color: #b79bff; }' +
            '#' + SENTINEL_ID + ' .phantomShelfScroller {' +
            '  display: flex; flex-wrap: nowrap; overflow-x: auto; overflow-y: hidden;' +
            '  gap: .6em; padding: .2em 3.3%; scroll-behavior: smooth;' +
            '  scrollbar-width: thin; -webkit-overflow-scrolling: touch; }' +
            '#' + SENTINEL_ID + ' .phantomCard {' +
            '  flex: 0 0 auto; width: 8.6em; text-decoration: none; color: inherit;' +
            '  display: block; }' +
            '#' + SENTINEL_ID + ' .phantomCardPoster {' +
            '  width: 100%; aspect-ratio: 2 / 3; border-radius: .35em;' +
            '  background: #23262e center/cover no-repeat; box-shadow: 0 2px 6px rgba(0,0,0,.4);' +
            '  transition: transform .12s ease; }' +
            '#' + SENTINEL_ID + ' .phantomCard:hover .phantomCardPoster { transform: scale(1.045); }' +
            '#' + SENTINEL_ID + ' .phantomShelfEmpty {' +
            '  margin: .4em 3.3% 0; opacity: .6; font-size: .9em; }' +
            '#' + SENTINEL_ID + ' .phantomCardName {' +
            '  margin: .3em 0 0; font-size: .82em; line-height: 1.2; opacity: .85;' +
            '  overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }' +
            '#' + SENTINEL_ID + ' .phantomShelfMore {' +
            '  margin-left: auto; margin-right: 3.3%; font-size: .62em; font-weight: 600; color: inherit;' +
            '  opacity: .75; text-decoration: none; padding: .2em .6em; border-radius: 1em; }' +
            '#' + SENTINEL_ID + ' .phantomShelfMore:hover, #' + SENTINEL_ID + ' .phantomShelfMore:focus { opacity: 1; background: rgba(255,255,255,.12); }' +
            '#' + FULL_ID + ' { padding: .5em 3.3% 3em; }' +
            '#' + FULL_ID + ' .phantomFullHeader { display: flex; flex-wrap: wrap; align-items: center; gap: .7em; margin: 0 0 1em; }' +
            '#' + FULL_ID + ' .phantomFullTitle { font-size: 1.6em; font-weight: 600; margin: 0; }' +
            '#' + FULL_ID + ' .phantomFullCount { opacity: .65; font-size: .9em; }' +
            '#' + FULL_ID + ' .phantomFullBtn {' +
            '  appearance: none; border: 1px solid rgba(255,255,255,.25); background: transparent; color: inherit;' +
            '  font: inherit; font-size: .85em; padding: .35em 1em; border-radius: 2em; cursor: pointer; }' +
            '#' + FULL_ID + ' .phantomFullBtn:focus, #' + FULL_ID + ' .phantomFullBtn:hover { background: rgba(255,255,255,.12); }' +
            '#' + FULL_ID + ' .phantomFullBtn[aria-pressed="true"] { background: #00a4dc; border-color: #00a4dc; color: #fff; }' +
            '#' + FULL_ID + ' .phantomShelfType { font-size: .62em; font-weight: 600; text-transform: uppercase; padding: .18em .55em; border-radius: 1em; }' +
            '#' + FULL_ID + ' .phantomShelfType--movie { background: rgba(0,164,220,.22); color: #4fc3e8; }' +
            '#' + FULL_ID + ' .phantomShelfType--tv { background: rgba(170,120,255,.22); color: #b79bff; }' +
            '#' + FULL_ID + ' .phantomFullGrid { display: grid; grid-template-columns: repeat(auto-fill, minmax(8.6em, 1fr)); gap: 1em .7em; }' +
            '#' + FULL_ID + ' .phantomCard { display: block; text-decoration: none; color: inherit; position: relative; }' +
            '#' + FULL_ID + ' .phantomCardPoster { width: 100%; aspect-ratio: 2 / 3; border-radius: .35em;' +
            '  background: #23262e center/cover no-repeat; box-shadow: 0 2px 6px rgba(0,0,0,.4); }' +
            '#' + FULL_ID + ' .phantomCard:focus .phantomCardPoster { outline: 3px solid #00a4dc; outline-offset: 2px; }' +
            '#' + FULL_ID + ' .phantomCardName { margin: .3em 0 0; font-size: .82em; line-height: 1.2; opacity: .85;' +
            '  overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }' +
            '#' + FULL_ID + ' .phantomCardState { position: absolute; top: .4em; left: .4em; font-size: .62em; font-weight: 700;' +
            '  text-transform: uppercase; padding: .15em .5em; border-radius: .3em; background: rgba(180,40,40,.9); color: #fff; }' +
            '#' + FULL_ID + ' .phantomFullStatus { margin: 1.5em 0; opacity: .65; text-align: center; }';
        var style = document.createElement('style');
        style.id = 'phantom-shelves-css';
        style.textContent = css;
        document.head.appendChild(style);
    }

    function serverId() {
        var api = getApiClient();
        try { return api && api.serverId ? api.serverId() : null; } catch (e) { return null; }
    }

    function detailsHref(id) {
        var sid = serverId();
        var href = '#/details?id=' + encodeURIComponent(id);
        if (sid) { href += '&serverId=' + encodeURIComponent(sid); }
        return href;
    }

    /* Cards are ~140-180px wide: TMDB w342 is plenty and ~half the decoded size of w500. */
    function cardImageUrl(url) {
        return String(url).replace(/(\/\/image\.tmdb\.org\/t\/p\/)w500\//, '$1w342/');
    }

    /* Poster loader. Hundreds of full-size posters decoded at once exceed the
     * graphics memory of constrained clients (Xbox app WebView), which then
     * silently drops some. Only rows near the viewport, and only cards near the
     * visible part of their scroller, get their image; far-away ones release it. */
    var hasIO = typeof window.IntersectionObserver === 'function';
    var rowObserver = hasIO ? new IntersectionObserver(function (entries) {
        for (var i = 0; i < entries.length; i++) {
            entries[i].target.__phantomNear = entries[i].isIntersecting;
            refreshRow(entries[i].target);
        }
    }, { rootMargin: '75% 0px' }) : null;

    function setPoster(poster, on) {
        var src = poster.getAttribute('data-src');
        if (!src) { return; }
        var want = on ? 'url("' + src.replace(/"/g, '%22') + '")' : '';
        if (poster.style.backgroundImage !== want) { poster.style.backgroundImage = want; }
    }

    function refreshRow(section) {
        var cards = section.querySelectorAll('.phantomCard');
        for (var i = 0; i < cards.length; i++) {
            var poster = cards[i].firstChild;
            if (poster) { setPoster(poster, !!section.__phantomNear && !!cards[i].__phantomInWindow); }
        }
    }

    function watchRow(section, scroller) {
        if (!hasIO) {
            var all = section.querySelectorAll('.phantomCardPoster');
            for (var i = 0; i < all.length; i++) { setPoster(all[i], true); }
            return;
        }
        var cardObserver = new IntersectionObserver(function (entries) {
            for (var j = 0; j < entries.length; j++) {
                entries[j].target.__phantomInWindow = entries[j].isIntersecting;
                var poster = entries[j].target.firstChild;
                if (poster) { setPoster(poster, !!section.__phantomNear && entries[j].isIntersecting); }
            }
        }, { root: scroller, rootMargin: '0px 50%' });
        var cards = scroller.querySelectorAll('.phantomCard');
        for (var k = 0; k < cards.length; k++) { cardObserver.observe(cards[k]); }
        rowObserver.observe(section);
    }

    function buildCard(item) {
        var a = document.createElement('a');
        a.className = 'phantomCard';
        a.href = detailsHref(item.Id);
        a.setAttribute('title', item.Name || '');
        a.setAttribute('data-phantom-type', item.Type || '');

        var poster = document.createElement('div');
        poster.className = 'phantomCardPoster';
        if (item.ImageUrl) {
            // Decoded lazily by the poster loader below (see watchRow).
            poster.setAttribute('data-src', cardImageUrl(item.ImageUrl));
        }
        a.appendChild(poster);

        var name = document.createElement('div');
        name.className = 'phantomCardName';
        name.textContent = item.Name || '';
        a.appendChild(name);
        return a;
    }

    function buildRow(row) {
        if (!row || !row.Items || !row.Items.length) { return null; }
        var token = mediaToken(row.MediaType);
        var section = document.createElement('div');
        section.className = 'phantomShelfRow';
        section.setAttribute('data-phantom-row', row.Key || '');
        section.setAttribute('data-media-type', token);

        var title = document.createElement('h2');
        title.className = 'phantomShelfTitle';
        var titleText = document.createElement('span');
        titleText.textContent = row.Title || '';
        title.appendChild(titleText);
        // Persistent Movies/TV pill so the two type variants of a category are
        // never ambiguous even in the unfiltered "All" view.
        var typeChip = document.createElement('span');
        typeChip.className = 'phantomShelfType phantomShelfType--' + token;
        typeChip.textContent = mediaLabel(row.MediaType);
        title.appendChild(typeChip);
        if (row.Key) {
            var more = document.createElement('a');
            more.className = 'phantomShelfMore';
            more.href = fullHref(row.Key);
            more.textContent = 'See all \u203a';
            more.setAttribute('aria-label', 'See all ' + (row.Title || '') + ' ' + mediaLabel(row.MediaType));
            title.appendChild(more);
        }
        section.appendChild(title);

        var scroller = document.createElement('div');
        scroller.className = 'phantomShelfScroller';
        for (var i = 0; i < row.Items.length; i++) {
            scroller.appendChild(buildCard(row.Items[i]));
        }
        section.appendChild(scroller);
        watchRow(section, scroller);
        return section;
    }

    /* Show/hide rails to match the active filter; report how many are visible. */
    function applyFilter(wrap, filter) {
        var rows = wrap.querySelectorAll('.phantomShelfRow');
        var visible = 0;
        for (var i = 0; i < rows.length; i++) {
            var t = rows[i].getAttribute('data-media-type');
            var show = filter === 'all' || t === filter;
            if (show) { rows[i].classList.remove('is-hidden'); visible++; }
            else { rows[i].classList.add('is-hidden'); }
        }
        var empty = wrap.querySelector('.phantomShelfEmpty');
        if (empty) { empty.style.display = visible === 0 ? '' : 'none'; }
        return visible;
    }

    function buildFilterBar(wrap) {
        var bar = document.createElement('div');
        bar.className = 'phantomShelfFilter';
        var current = getFilter();
        var opts = [['all', 'All'], ['movie', 'Movies'], ['tv', 'TV']];
        var buttons = [];

        function activate(val) {
            setFilter(val);
            for (var b = 0; b < buttons.length; b++) {
                if (buttons[b].getAttribute('data-filter') === val) { buttons[b].classList.add('is-active'); }
                else { buttons[b].classList.remove('is-active'); }
            }
            applyFilter(wrap, val);
        }

        for (var i = 0; i < opts.length; i++) {
            (function (val, label) {
                var btn = document.createElement('button');
                btn.type = 'button';
                btn.className = 'phantomShelfFilterBtn' + (val === current ? ' is-active' : '');
                btn.setAttribute('data-filter', val);
                btn.textContent = label;
                btn.addEventListener('click', function () { activate(val); });
                buttons.push(btn);
                bar.appendChild(btn);
            })(opts[i][0], opts[i][1]);
        }
        return bar;
    }

    function render(container, payload) {
        // Idempotent: never inject twice into the same container.
        if (container.querySelector('#' + SENTINEL_ID)) { return; }
        var rows = (payload && payload.Rows) || [];
        if (!rows.length) { return; }

        ensureStyles();
        var wrap = document.createElement('div');
        wrap.id = SENTINEL_ID;

        // Filter toggle leads the block.
        wrap.appendChild(buildFilterBar(wrap));

        var built = 0;
        var hasMovie = false;
        var hasTv = false;
        for (var i = 0; i < rows.length; i++) {
            var el = buildRow(rows[i]);
            if (el) {
                wrap.appendChild(el);
                built++;
                if (el.getAttribute('data-media-type') === 'tv') { hasTv = true; } else { hasMovie = true; }
            }
        }
        if (!built) { return; }

        // Empty-state note shown only when the active filter hides everything.
        var empty = document.createElement('div');
        empty.className = 'phantomShelfEmpty';
        empty.style.display = 'none';
        empty.textContent = 'No shelves for this filter.';
        wrap.appendChild(empty);

        // Hide the toggle entirely if only one media type is present (nothing to filter).
        if (!(hasMovie && hasTv)) {
            var bar = wrap.querySelector('.phantomShelfFilter');
            if (bar) { bar.style.display = 'none'; }
        }

        // Insert above the native home sections (Continue Watching / Next Up /
        // Latest) so the curated shelves lead the Home screen.
        container.insertBefore(wrap, container.firstChild);
        applyFilter(wrap, getFilter());
        log('rendered', built, 'shelves');
    }

    /* ---------------- Full-page shelf ---------------- */

    function fullHref(key) {
        return '#/home?' + FULL_PARAM + '=' + encodeURIComponent(key);
    }

    /* The requested full-page rail key, or null when Home is shown normally. */
    function currentFullKey() {
        var hash = window.location.hash || '';
        if (!/^#!?\/home(\.html)?([?&]|$)/.test(hash)) { return null; }
        var m = hash.match(new RegExp('[?&]' + FULL_PARAM + '=([^&]+)'));
        if (!m) { return null; }
        try { return decodeURIComponent(m[1]); } catch (e) { return null; }
    }

    function getIncludeUnavailable() {
        try { return window.localStorage.getItem(UNAVAILABLE_KEY) === 'true'; } catch (e) { return false; }
    }

    function setIncludeUnavailable(v) {
        try { window.localStorage.setItem(UNAVAILABLE_KEY, v ? 'true' : 'false'); } catch (e) {}
    }

    function scrollingElement() { return document.scrollingElement || document.documentElement; }

    /* Loaded pages per (key, toggle) so Back from a details page re-renders instantly. */
    var fullCache = {};
    var fullPosterObserver = hasIO ? new IntersectionObserver(function (entries) {
        for (var i = 0; i < entries.length; i++) {
            var poster = entries[i].target.firstChild;
            if (poster) { setPoster(poster, entries[i].isIntersecting); }
        }
    }, { rootMargin: '100% 0px' }) : null;

    function fetchFullPage(key, includeUnavailable, startIndex) {
        var api = getApiClient();
        if (!api) { return Promise.reject(new Error('no ApiClient')); }
        var url = api.getUrl('Plugins/PhantomLibrary/Shelves/Full', {
            key: key,
            includeUnavailable: includeUnavailable ? 'true' : 'false',
            startIndex: startIndex,
            limit: FULL_PAGE_SIZE
        });
        return api.ajax({ type: 'GET', url: url, dataType: 'json' });
    }

    function buildFullCard(item) {
        var a = buildCard(item);
        if (item.State) {
            var badge = document.createElement('span');
            badge.className = 'phantomCardState';
            badge.textContent = item.State === 'unknown' ? 'Unknown' : 'Unavailable';
            a.appendChild(badge);
        }
        a.addEventListener('click', function () {
            try { window.sessionStorage.setItem('phantom-shelf-scroll:' + currentFullKey(), String(scrollingElement().scrollTop)); } catch (e) {}
        });
        if (fullPosterObserver) { fullPosterObserver.observe(a); } else { setPoster(a.firstChild, true); }
        return a;
    }

    function removeFull() {
        var full = document.getElementById(FULL_ID);
        if (full) {
            if (full.__phantomSentinelObserver) { full.__phantomSentinelObserver.disconnect(); }
            full.parentNode.removeChild(full);
        }
        var containers = document.querySelectorAll(HOME_CONTAINER);
        for (var i = 0; i < containers.length; i++) {
            if (containers[i].__phantomHiddenForFull) {
                containers[i].style.display = '';
                containers[i].__phantomHiddenForFull = false;
            }
        }
    }

    function renderFull(container, key) {
        var existing = document.getElementById(FULL_ID);
        var unavailable = getIncludeUnavailable();
        if (existing && existing.getAttribute('data-key') === key
            && existing.getAttribute('data-unavailable') === String(unavailable)
            && existing.parentNode === container.parentNode) {
            return;
        }
        removeFull();
        ensureStyles();

        var cacheKey = key + '|' + unavailable;
        var state = fullCache[cacheKey] || (fullCache[cacheKey] = { items: [], total: null, title: null, mediaType: null, loading: null });

        var full = document.createElement('div');
        full.id = FULL_ID;
        full.setAttribute('data-key', key);
        full.setAttribute('data-unavailable', String(unavailable));

        var header = document.createElement('div');
        header.className = 'phantomFullHeader';
        var back = document.createElement('button');
        back.type = 'button';
        back.className = 'phantomFullBtn';
        back.textContent = '\u2039 Back';
        back.addEventListener('click', function () {
            if (window.history.length > 1) { window.history.back(); } else { window.location.hash = '#/home'; }
        });
        header.appendChild(back);
        var title = document.createElement('h1');
        title.className = 'phantomFullTitle';
        header.appendChild(title);
        var chip = document.createElement('span');
        chip.className = 'phantomShelfType';
        header.appendChild(chip);
        var count = document.createElement('span');
        count.className = 'phantomFullCount';
        header.appendChild(count);
        var toggle = document.createElement('button');
        toggle.type = 'button';
        toggle.className = 'phantomFullBtn';
        toggle.textContent = 'Include unavailable';
        toggle.setAttribute('aria-pressed', unavailable ? 'true' : 'false');
        toggle.addEventListener('click', function () {
            setIncludeUnavailable(!getIncludeUnavailable());
            var live = homeContainer();
            if (live) { renderFull(live, key); }
        });
        header.appendChild(toggle);
        full.appendChild(header);

        var grid = document.createElement('div');
        grid.className = 'phantomFullGrid';
        full.appendChild(grid);
        var status = document.createElement('div');
        status.className = 'phantomFullStatus';
        full.appendChild(status);

        function updateHeader() {
            title.textContent = state.title || 'Shelf';
            var token = mediaToken(state.mediaType);
            chip.className = 'phantomShelfType phantomShelfType--' + token;
            chip.textContent = state.mediaType ? mediaLabel(state.mediaType) : '';
            count.textContent = state.total === null ? '' : state.total + (state.total === 1 ? ' title' : ' titles');
        }

        function appendItems(items) {
            for (var i = 0; i < items.length; i++) { grid.appendChild(buildFullCard(items[i])); }
        }

        function done() { return state.total !== null && state.items.length >= state.total; }

        function loadMore() {
            if (state.loading || done() || !document.body.contains(full)) { return state.loading; }
            status.textContent = 'Loading\u2026';
            state.loading = fetchFullPage(key, unavailable, state.items.length).then(function (page) {
                state.loading = null;
                state.title = page.Title;
                state.mediaType = page.MediaType;
                state.total = page.TotalRecordCount;
                var items = page.Items || [];
                state.items = state.items.concat(items);
                if (document.body.contains(full)) {
                    updateHeader();
                    appendItems(items);
                    status.textContent = state.total === 0
                        ? (unavailable ? 'Nothing here yet.' : 'Nothing playable here yet \u2014 try Include unavailable.')
                        : '';
                }
                if (items.length === 0) { state.total = state.items.length; }
            }, function (err) {
                state.loading = null;
                status.textContent = 'Could not load this shelf.';
                warn('full shelf fetch failed', err);
            });
            return state.loading;
        }

        container.__phantomHiddenForFull = true;
        container.style.display = 'none';
        container.parentNode.insertBefore(full, container);

        if (state.items.length) {
            updateHeader();
            appendItems(state.items);
            try {
                var saved = window.sessionStorage.getItem('phantom-shelf-scroll:' + key);
                if (saved !== null) {
                    window.sessionStorage.removeItem('phantom-shelf-scroll:' + key);
                    scrollingElement().scrollTop = parseInt(saved, 10) || 0;
                }
            } catch (e) {}
        } else {
            scrollingElement().scrollTop = 0;
        }

        if (hasIO) {
            var sentinelObserver = new IntersectionObserver(function (entries) {
                if (entries[0] && entries[0].isIntersecting) { loadMore(); }
            }, { rootMargin: '0px 0px 150% 0px' });
            sentinelObserver.observe(status);
            full.__phantomSentinelObserver = sentinelObserver;
        }
        if (!state.items.length || !hasIO) { loadMore(); }
        try { back.focus({ preventScroll: true }); } catch (e) {}
    }

    var reinjectTimer = null;
    function maybeInject() {
        var container = homeContainer();
        var fullKey = currentFullKey();
        if (!container || !fullKey) { removeFull(); }
        if (!container) { return; }                       // not on Home
        if (fullKey) { renderFull(container, fullKey); return; }
        if (container.querySelector('#' + SENTINEL_ID)) { return; } // already done
        fetchShelves().then(function (payload) {
            // Re-resolve the container: the SPA may have re-rendered Home while
            // the request was in flight.
            var live = homeContainer();
            if (live) { render(live, payload); }
        }, function (err) {
            warn('shelves fetch failed', err);
        });
    }

    function scheduleInject() {
        if (reinjectTimer) { return; }
        reinjectTimer = setTimeout(function () {
            reinjectTimer = null;
            maybeInject();
        }, REINJECT_DEBOUNCE_MS);
    }

    function start() {
        // Initial attempt (covers a direct Home load).
        scheduleInject();

        // The SPA swaps views without a full reload; watch for the Home
        // container (re)appearing and re-inject. Bounded work: we bail
        // immediately once our sentinel is present.
        var observer = new MutationObserver(function () { scheduleInject(); });
        observer.observe(document.body, { childList: true, subtree: true });

        // Hash navigation back to Home.
        window.addEventListener('hashchange', function () { scheduleInject(); });

        log('shelves shim started');
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();
