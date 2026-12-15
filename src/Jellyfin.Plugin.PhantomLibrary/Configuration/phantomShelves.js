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
    var BROWSE_PARAM = 'phantomBrowse';         // 'genres' | 'channels'
    var UNAVAILABLE_KEY = 'phantom-shelf-include-unavailable';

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

    /* Last Home payload persisted per user, so a fresh app/page load draws the shelves at once
     * (stale-while-revalidate): the stored copy renders immediately, a background fetch
     * refreshes it, and the fresh rows replace it when they differ and the user is still at
     * the top of Home. */
    var STORE_MAX_AGE_MS = 24 * 60 * 60 * 1000;
    function storeKey() {
        var api = getApiClient();
        var uid = api && api.getCurrentUserId && api.getCurrentUserId();
        return uid ? 'phantomShelves.payload:' + uid : null;
    }
    function readStored() {
        try {
            var k = storeKey();
            var raw = k && window.localStorage.getItem(k);
            if (!raw) { return null; }
            var v = JSON.parse(raw);
            return v && v.data && Date.now() - v.at < STORE_MAX_AGE_MS ? v.data : null;
        } catch (e) { return null; }
    }
    function writeStored(data) {
        try {
            var k = storeKey();
            if (k) { window.localStorage.setItem(k, JSON.stringify({ at: Date.now(), data: data })); }
        } catch (e) { /* quota / private mode: in-memory cache still works */ }
    }
    function clearStored() {
        try { var k = storeKey(); if (k) { window.localStorage.removeItem(k); } } catch (e) {}
    }
    function rowKeys(payload) {
        return ((payload && payload.Rows) || []).map(function (r) { return r.Key + ':' + (r.Items || []).length; }).join('|');
    }

    function fetchFresh() {
        if (inFlight) { return inFlight; }
        var api = getApiClient();
        if (!api) { return Promise.reject(new Error('no ApiClient')); }
        var url = api.getUrl('Plugins/PhantomLibrary/Shelves');
        inFlight = api.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (result) {
            payloadCache = result;
            payloadCacheAt = Date.now();
            inFlight = null;
            writeStored(result);
            return result;
        }, function (err) {
            inFlight = null;
            throw err;
        });
        return inFlight;
    }

    function fetchShelves() {
        var now = Date.now();
        if (payloadCache && (now - payloadCacheAt) < CACHE_TTL_MS) {
            return Promise.resolve(payloadCache);
        }
        var stored = payloadCache ? null : readStored();
        if (stored) {
            payloadCache = stored;
            payloadCacheAt = 0;                      // stale: revalidate below
            fetchFresh().then(function (fresh) {
                if (rowKeys(fresh) === rowKeys(stored)) { return; }
                var live = homeContainer();
                var sentinel = live && live.querySelector('#' + SENTINEL_ID);
                if (sentinel && scrollingElement().scrollTop < 100 && !currentFullKey() && !currentBrowseKind()) {
                    sentinel.parentNode.removeChild(sentinel);
                    render(live, fresh);
                }
            }, function (err) { warn('shelves revalidate failed', err); });
            return Promise.resolve(stored);
        }
        return fetchFresh();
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
            '#' + FULL_ID + ' .phantomFullCanvas { position: relative; width: 100%; }' +
            '#' + FULL_ID + ' .phantomCard { display: block; text-decoration: none; color: inherit; position: absolute; }' +
            '#' + FULL_ID + ' .phantomCardPoster { width: 100%; aspect-ratio: 2 / 3; border-radius: .35em;' +
            '  background: #23262e center/cover no-repeat; box-shadow: 0 2px 6px rgba(0,0,0,.4); }' +
            '#' + FULL_ID + ' .phantomCard:focus .phantomCardPoster { outline: 3px solid #00a4dc; outline-offset: 2px; }' +
            '#' + FULL_ID + ' .phantomCardName { margin: .3em 0 0; font-size: .82em; line-height: 1.2; opacity: .85;' +
            '  overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }' +
            '#' + FULL_ID + ' .phantomCardState { position: absolute; top: .4em; left: .4em; font-size: .62em; font-weight: 700;' +
            '  text-transform: uppercase; padding: .15em .5em; border-radius: .3em; background: rgba(180,40,40,.9); color: #fff; }' +
            '#' + FULL_ID + ' .phantomFullStatus { margin: 1.5em 0; opacity: .65; text-align: center; }' +
            '#' + SENTINEL_ID + ' .phantomShelfNav { margin-left: auto; display: flex; gap: .4em; }' +
            '#' + SENTINEL_ID + ' .phantomShelfNav a { text-decoration: none; }' +
            '#' + FULL_ID + ' .phantomBrowseGrid { display: grid; grid-template-columns: repeat(auto-fill, minmax(11em, 1fr)); gap: 1.1em .8em; }' +
            '#' + FULL_ID + ' .phantomBrowseTile { position: relative; }' +
            '#' + FULL_ID + ' .phantomBrowseTile a { display: block; color: inherit; text-decoration: none; }' +
            '#' + FULL_ID + ' .phantomBrowseTile .phantomCardPoster { aspect-ratio: 16 / 9; background-position: center 30%; }' +
            '#' + FULL_ID + ' .phantomBrowseTile a:focus .phantomCardPoster { outline: 3px solid #00a4dc; outline-offset: 2px; }' +
            '#' + FULL_ID + ' .phantomBrowseName { margin: .35em 0 0; font-weight: 600; }' +
            '#' + FULL_ID + ' .phantomBrowseMeta { font-size: .8em; opacity: .7; display: flex; gap: .4em; align-items: center; }' +
            '#' + FULL_ID + ' .phantomPinBtn { position: absolute; top: .35em; right: .35em; appearance: none; border: 0;' +
            '  border-radius: 1em; padding: .25em .6em; font: inherit; font-size: .75em; cursor: pointer;' +
            '  background: rgba(0,0,0,.65); color: #fff; }' +
            '#' + FULL_ID + ' .phantomPinBtn[aria-pressed="true"] { background: #00a4dc; }' +
            '#' + FULL_ID + ' .phantomPinBtn:focus { outline: 2px solid #fff; }';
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
    /* On Xbox (small graphics memory) w185: ~1/3 the decoded size of w342, sharp enough at TV distance. */
    function cardImageUrl(url) {
        var size = isLeanClient() ? 'w185' : 'w342';
        return String(url).replace(/(\/\/image\.tmdb\.org\/t\/p\/)w(500|342)\//, '$1' + size + '/');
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

        // Genres / Channels pages: every shelf, each opening its full page, with "pin to Home".
        var nav = document.createElement('div');
        nav.className = 'phantomShelfNav';
        [['genres', 'Genres'], ['channels', 'Channels']].forEach(function (pair) {
            var a = document.createElement('a');
            a.className = 'phantomShelfFilterBtn';
            a.href = '#/home?' + BROWSE_PARAM + '=' + pair[0];
            a.textContent = pair[1];
            nav.appendChild(a);
        });
        bar.appendChild(nav);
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
            var filterBtns = wrap.querySelectorAll('.phantomShelfFilter > .phantomShelfFilterBtn');
            for (var fb = 0; fb < filterBtns.length; fb++) { filterBtns[fb].style.display = 'none'; }
        }

        // Insert above the native home sections (Continue Watching / Next Up /
        // Latest) so the curated shelves lead the Home screen.
        container.insertBefore(wrap, container.firstChild);
        applyFilter(wrap, getFilter());
        log('rendered', built, 'shelves');
    }

    /* ---------------- Full-page shelf ----------------
     *
     * Virtualised: the grid canvas has the height of the WHOLE shelf (rows x row height),
     * but only a rolling window of cards around the viewport exists in the DOM, absolutely
     * positioned. Data is fetched in chunks for whatever range the viewport needs — so being
     * parked at the bottom, jumping with the scrollbar or D-pad paging all load correctly —
     * and chunks / cards / posters outside the window are released. The window size comes
     * from the server (FullShelfWindowTitles, or FullShelfLeanWindowTitles on Xbox) and can
     * be dialled per device: localStorage['phantom-shelf-window'] = '<titles>'. */

    var FULL_CHUNK = 60;                          // titles per fetch
    var WINDOW_KEY = 'phantom-shelf-window';
    var DEFAULT_WINDOW = 240;
    var DEFAULT_LEAN_WINDOW = 60;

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

    /* Xbox app (WebView2 + native shell) or Xbox browser: small graphics-memory budget. */
    function isLeanClient() {
        return /xbox/i.test(navigator.userAgent || '')
            || typeof window.UwpNativeVideoPlayer === 'function'
            || typeof window.UwpXboxHdmiSetupPlugin === 'function';
    }

    function windowTitles(page) {
        try {
            var local = parseInt(window.localStorage.getItem(WINDOW_KEY), 10);
            if (local >= 12) { return local; }
        } catch (e) {}
        var lean = isLeanClient();
        var server = page && (lean ? page.LeanWindowTitles : page.WindowTitles);
        return server >= 12 ? server : (lean ? DEFAULT_LEAN_WINDOW : DEFAULT_WINDOW);
    }

    var fullPosterObserver = hasIO ? new IntersectionObserver(function (entries) {
        for (var i = 0; i < entries.length; i++) {
            var poster = entries[i].target.firstChild;
            if (poster) { setPoster(poster, entries[i].isIntersecting); }
        }
    }, { rootMargin: '100% 0px' }) : null;

    function fetchFullPage(key, includeUnavailable, startIndex, limit) {
        var api = getApiClient();
        if (!api) { return Promise.reject(new Error('no ApiClient')); }
        var url = api.getUrl('Plugins/PhantomLibrary/Shelves/Full', {
            key: key,
            includeUnavailable: includeUnavailable ? 'true' : 'false',
            startIndex: startIndex,
            limit: limit
        });
        return api.ajax({ type: 'GET', url: url, dataType: 'json' });
    }

    function buildFullCard(item, key) {
        var a = buildCard(item);
        if (item.State) {
            var badge = document.createElement('span');
            badge.className = 'phantomCardState';
            badge.textContent = item.State === 'unknown' ? 'Unknown' : 'Unavailable';
            a.appendChild(badge);
        }
        a.addEventListener('click', function () {
            try { window.sessionStorage.setItem('phantom-shelf-scroll:' + key, String(scrollingElement().scrollTop)); } catch (e) {}
        });
        return a;
    }

    function removeFull() {
        var full = document.getElementById(FULL_ID);
        if (full) {
            if (full.__phantomTeardown) { full.__phantomTeardown(); }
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

    /* 'genres' | 'channels' when the Genres / Channels page is requested, else null. */
    function currentBrowseKind() {
        var hash = window.location.hash || '';
        if (!/^#!?\/home(\.html)?([?&]|$)/.test(hash)) { return null; }
        var m = hash.match(new RegExp('[?&]' + BROWSE_PARAM + '=(genres|channels)(&|$)'));
        return m ? m[1] : null;
    }

    function apiJson(type, path, query) {
        var api = getApiClient();
        if (!api) { return Promise.reject(new Error('no ApiClient')); }
        return api.ajax({ type: type, url: api.getUrl(path, query), dataType: 'json' });
    }

    var pinsCache = null;
    function getPins() {
        if (pinsCache) { return Promise.resolve(pinsCache); }
        return apiJson('GET', 'Plugins/PhantomLibrary/Shelves/Pins').then(function (r) {
            pinsCache = (r && r.Keys) || [];
            return pinsCache;
        }, function () { return []; });
    }

    function setPin(key, pinned) {
        return apiJson('POST', 'Plugins/PhantomLibrary/Shelves/Pins', { key: key, pinned: pinned ? 'true' : 'false' }).then(function (r) {
            pinsCache = (r && r.Keys) || [];
            // Home re-fetches with the new pins: drop the cached payload and any shelves
            // already rendered into (possibly hidden, reused) Home page instances.
            payloadCache = null;
            clearStored();
            var stale = document.querySelectorAll('#' + SENTINEL_ID);
            for (var i = 0; i < stale.length; i++) { stale[i].parentNode.removeChild(stale[i]); }
            return pinsCache;
        });
    }

    function pinButton(key) {
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'phantomPinBtn phantomFullBtn';
        function show(on) {
            btn.setAttribute('aria-pressed', on ? 'true' : 'false');
            btn.textContent = on ? '\uD83D\uDCCC Pinned' : '\uD83D\uDCCC Pin to Home';
        }
        show(false);
        getPins().then(function (pins) { show(pins.indexOf(key) >= 0); });
        btn.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            var next = btn.getAttribute('aria-pressed') !== 'true';
            btn.disabled = true;
            setPin(key, next).then(function (pins) { show(pins.indexOf(key) >= 0); }, function (err) { warn('pin failed', err); })
                .then(function () { btn.disabled = false; });
        });
        return btn;
    }

    function renderBrowse(container, kind) {
        var marker = 'browse:' + kind;
        var existing = document.getElementById(FULL_ID);
        if (existing && existing.getAttribute('data-key') === marker && existing.parentNode === container.parentNode) {
            return;
        }
        removeFull();
        ensureStyles();

        var full = document.createElement('div');
        full.id = FULL_ID;
        full.setAttribute('data-key', marker);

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
        title.textContent = kind === 'genres' ? 'Genres' : 'Channels';
        header.appendChild(title);
        var other = document.createElement('a');
        other.className = 'phantomFullBtn';
        other.style.textDecoration = 'none';
        other.href = '#/home?' + BROWSE_PARAM + '=' + (kind === 'genres' ? 'channels' : 'genres');
        other.textContent = kind === 'genres' ? 'Channels' : 'Genres';
        header.appendChild(other);
        var filter = getFilter();
        var filterBtns = [];
        [['all', 'All'], ['movie', 'Movies'], ['tv', 'TV']].forEach(function (pair) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'phantomFullBtn';
            b.textContent = pair[1];
            b.setAttribute('aria-pressed', pair[0] === filter ? 'true' : 'false');
            b.addEventListener('click', function () {
                filter = pair[0];
                setFilter(filter);
                filterBtns.forEach(function (x) { x.setAttribute('aria-pressed', x === b ? 'true' : 'false'); });
                applyBrowseFilter();
            });
            filterBtns.push(b);
            header.appendChild(b);
        });
        full.appendChild(header);

        var grid = document.createElement('div');
        grid.className = 'phantomBrowseGrid';
        full.appendChild(grid);
        var status = document.createElement('div');
        status.className = 'phantomFullStatus';
        status.textContent = 'Loading\u2026';
        full.appendChild(status);

        function applyBrowseFilter() {
            var tiles = grid.querySelectorAll('.phantomBrowseTile');
            for (var i = 0; i < tiles.length; i++) {
                var t = tiles[i].getAttribute('data-media-type');
                tiles[i].style.display = filter === 'all' || t === filter ? '' : 'none';
            }
        }

        container.__phantomHiddenForFull = true;
        container.style.display = 'none';
        container.parentNode.insertBefore(full, container);
        scrollingElement().scrollTop = 0;
        try { back.focus({ preventScroll: true }); } catch (e) {}

        apiJson('GET', 'Plugins/PhantomLibrary/Shelves/Catalog').then(function (catalog) {
            if (!document.body.contains(full)) { return; }
            var entries = (catalog && (kind === 'genres' ? catalog.Genres : catalog.Channels)) || [];
            pinsCache = [];
            entries.forEach(function (e) { if (e.Pinned) { pinsCache.push(e.Key); } });
            status.textContent = entries.length ? '' : 'Nothing here yet.';
            entries.forEach(function (e) {
                var tile = document.createElement('div');
                tile.className = 'phantomBrowseTile';
                tile.setAttribute('data-media-type', mediaToken(e.MediaType));
                var a = document.createElement('a');
                a.href = fullHref(e.Key);
                a.setAttribute('aria-label', e.Title + ' ' + mediaLabel(e.MediaType) + ', ' + e.Count + ' titles');
                var poster = document.createElement('div');
                poster.className = 'phantomCardPoster';
                if (e.ImageUrl) { poster.setAttribute('data-src', cardImageUrl(e.ImageUrl)); }
                a.appendChild(poster);
                var name = document.createElement('div');
                name.className = 'phantomBrowseName';
                name.textContent = e.Title;
                a.appendChild(name);
                var meta = document.createElement('div');
                meta.className = 'phantomBrowseMeta';
                var chip = document.createElement('span');
                chip.className = 'phantomShelfType phantomShelfType--' + mediaToken(e.MediaType);
                chip.textContent = mediaLabel(e.MediaType);
                meta.appendChild(chip);
                var cnt = document.createElement('span');
                cnt.textContent = e.Count + (e.Count === 1 ? ' title' : ' titles');
                meta.appendChild(cnt);
                a.appendChild(meta);
                tile.appendChild(a);
                tile.appendChild(pinButton(e.Key));
                grid.appendChild(tile);
                if (fullPosterObserver) { fullPosterObserver.observe(a); } else { setPoster(poster, true); }
            });
            applyBrowseFilter();
        }, function (err) {
            status.textContent = 'Could not load this page.';
            warn('catalog fetch failed', err);
        });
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
        var pin = pinButton(key);
        pin.classList.remove('phantomPinBtn');
        header.appendChild(pin);
        full.appendChild(header);

        var canvas = document.createElement('div');
        canvas.className = 'phantomFullCanvas';
        full.appendChild(canvas);
        var status = document.createElement('div');
        status.className = 'phantomFullStatus';
        full.appendChild(status);

        var view = {
            total: null, title: null, mediaType: null, win: windowTitles(null),
            chunks: {}, pending: {}, cards: {}, cols: 1, cardW: 0, rowH: 1, gapX: 0,
            start: 0, end: 0, dead: false, restore: null, raf: 0
        };
        full.__phantomView = view;

        try {
            var saved = window.sessionStorage.getItem('phantom-shelf-scroll:' + key);
            if (saved !== null) {
                window.sessionStorage.removeItem('phantom-shelf-scroll:' + key);
                view.restore = parseInt(saved, 10) || 0;
            }
        } catch (e) {}

        function updateHeader() {
            title.textContent = view.title || 'Shelf';
            chip.className = 'phantomShelfType phantomShelfType--' + mediaToken(view.mediaType);
            chip.textContent = view.mediaType ? mediaLabel(view.mediaType) : '';
            count.textContent = view.total === null ? '' : view.total + (view.total === 1 ? ' title' : ' titles');
        }

        function measure() {
            var em = parseFloat(window.getComputedStyle(canvas).fontSize) || 16;
            var width = canvas.clientWidth || 800;
            var gapX = 0.7 * em;
            var gapY = 1.0 * em;
            var minW = 8.6 * em;
            view.cols = Math.max(1, Math.floor((width + gapX) / (minW + gapX)));
            view.gapX = gapX;
            view.cardW = (width - gapX * (view.cols - 1)) / view.cols;
            view.cardH = view.cardW * 1.5 + 1.5 * em;
            view.rowH = view.cardH + gapY;
            var rows = view.total ? Math.ceil(view.total / view.cols) : 0;
            canvas.style.height = rows ? (rows * view.rowH - gapY) + 'px' : '0px';
        }

        function loadChunk(index) {
            if (view.chunks[index] || view.pending[index] || view.dead) { return; }
            view.pending[index] = true;
            fetchFullPage(key, unavailable, index * FULL_CHUNK, FULL_CHUNK).then(function (page) {
                delete view.pending[index];
                if (view.dead) { return; }
                var first = view.total === null;
                view.total = page.TotalRecordCount;
                view.title = page.Title;
                view.mediaType = page.MediaType;
                view.win = windowTitles(page);
                view.chunks[index] = page.Items || [];
                if (first) {
                    updateHeader();
                    measure();
                    status.textContent = view.total === 0
                        ? (unavailable ? 'Nothing here yet.' : 'Nothing playable here yet \u2014 try Include unavailable.')
                        : '';
                    if (view.restore !== null) {
                        scrollingElement().scrollTop = view.restore;
                        view.restore = null;
                    }
                }
                schedule();
            }, function (err) {
                delete view.pending[index];
                status.textContent = 'Could not load this shelf.';
                warn('full shelf fetch failed', err);
            });
        }

        /* Recompute the window for the current scroll position, fetch what it needs, drop
         * everything outside it, and (re)place the cards. Idempotent; cheap when unchanged. */
        function update() {
            view.raf = 0;
            if (view.dead || !document.body.contains(full)) { return; }
            if (view.total === null) { loadChunk(0); return; }
            if (!view.total) { return; }

            var scroller = scrollingElement();
            var canvasTop = canvas.getBoundingClientRect().top + scroller.scrollTop;
            var viewH = window.innerHeight || 800;
            var totalRows = Math.ceil(view.total / view.cols);
            var firstVisRow = Math.max(0, Math.floor((scroller.scrollTop - canvasTop) / view.rowH));
            var visRows = Math.ceil(viewH / view.rowH) + 1;
            var winRows = Math.max(visRows + 2, Math.floor(view.win / view.cols));
            var startRow = Math.max(0, firstVisRow - Math.floor((winRows - visRows) / 2));
            if (startRow + winRows > totalRows) { startRow = Math.max(0, totalRows - winRows); }
            var start = startRow * view.cols;
            var end = Math.min(view.total, (startRow + winRows) * view.cols);

            var firstChunk = Math.floor(start / FULL_CHUNK);
            var lastChunk = Math.floor(Math.max(start, end - 1) / FULL_CHUNK);
            for (var c = firstChunk; c <= lastChunk; c++) { loadChunk(c); }
            for (var held in view.chunks) {
                var ci = +held;
                if (ci < firstChunk - 1 || ci > lastChunk + 1) { delete view.chunks[held]; }
            }

            // Drop cards outside the window.
            for (var k in view.cards) {
                var idx = +k;
                if (idx < start || idx >= end) {
                    var gone = view.cards[k];
                    if (fullPosterObserver) { fullPosterObserver.unobserve(gone); }
                    if (gone.parentNode) { gone.parentNode.removeChild(gone); }
                    delete view.cards[k];
                }
            }

            // Add / place cards inside it whose data has arrived.
            for (var i = start; i < end; i++) {
                var chunk = view.chunks[Math.floor(i / FULL_CHUNK)];
                var item = chunk && chunk[i % FULL_CHUNK];
                if (!item) { continue; }
                var card = view.cards[i];
                if (!card) {
                    card = buildFullCard(item, key);
                    view.cards[i] = card;
                    canvas.appendChild(card);
                    if (fullPosterObserver) { fullPosterObserver.observe(card); } else { setPoster(card.firstChild, true); }
                }
                var row = Math.floor(i / view.cols);
                var col = i % view.cols;
                card.style.left = (col * (view.cardW + view.gapX)) + 'px';
                card.style.top = (row * view.rowH) + 'px';
                card.style.width = view.cardW + 'px';
            }
            view.start = start;
            view.end = end;
        }

        /* Coalesce bursts (scroll events, chunk arrivals) into one update. A timer, not
         * requestAnimationFrame: rAF is not delivered while a WebView/tab is throttled, which
         * would leave the pending flag set and stall the shelf. */
        function schedule() {
            if (view.raf || view.dead) { return; }
            view.raf = setTimeout(update, 40);
        }

        function onResize() {
            if (view.total === null) { return; }
            measure();
            schedule();
        }

        window.addEventListener('scroll', schedule, { passive: true });
        window.addEventListener('resize', onResize);
        full.__phantomTeardown = function () {
            view.dead = true;
            window.removeEventListener('scroll', schedule);
            window.removeEventListener('resize', onResize);
            if (view.raf) { clearTimeout(view.raf); view.raf = 0; }
            for (var k in view.cards) {
                if (fullPosterObserver) { fullPosterObserver.unobserve(view.cards[k]); }
            }
            view.cards = {};
            view.chunks = {};
        };

        container.__phantomHiddenForFull = true;
        container.style.display = 'none';
        container.parentNode.insertBefore(full, container);
        if (view.restore === null) { scrollingElement().scrollTop = 0; }
        loadChunk(0);
        try { back.focus({ preventScroll: true }); } catch (e) {}
    }

    /* Jellyfin's own Continue Watching / Next Up (the recently played sections) stay at the very
     * top of Home: move any of them that render below our shelves above them. Both mark their
     * item list with data-monitor="videoplayback,markplayed". Sections fill in asynchronously,
     * so this runs on every Home mutation (cheap: one querySelectorAll on the container). */
    var RECENT_SELECTOR = '[data-monitor="videoplayback,markplayed"]';
    function hoistRecentlyPlayed(container) {
        var wrap = container.querySelector('#' + SENTINEL_ID);
        if (!wrap || wrap.parentNode !== container) { return; }
        var lists = container.querySelectorAll(RECENT_SELECTOR);
        for (var i = 0; i < lists.length; i++) {
            var section = lists[i];
            while (section && section.parentNode !== container) { section = section.parentNode; }
            if (!section || section === wrap) { continue; }
            // DOCUMENT_POSITION_FOLLOWING (4): the section is after our shelves.
            if (wrap.compareDocumentPosition(section) & 4) { container.insertBefore(section, wrap); }
        }
    }

    var reinjectTimer = null;
    function maybeInject() {
        var container = homeContainer();
        var fullKey = currentFullKey();
        var browseKind = fullKey ? null : currentBrowseKind();
        if (!container || (!fullKey && !browseKind)) { removeFull(); }
        if (!container) { return; }                       // not on Home
        if (fullKey) { renderFull(container, fullKey); return; }
        if (browseKind) { renderBrowse(container, browseKind); return; }
        if (container.querySelector('#' + SENTINEL_ID)) { hoistRecentlyPlayed(container); return; } // already done
        fetchShelves().then(function (payload) {
            // Re-resolve the container: the SPA may have re-rendered Home while
            // the request was in flight.
            var live = homeContainer();
            if (live) { render(live, payload); hoistRecentlyPlayed(live); }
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
