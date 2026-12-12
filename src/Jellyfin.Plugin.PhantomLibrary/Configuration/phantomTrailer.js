/*
 * phantomTrailer.js — adds a "Trailer" button to movie / series / season
 * detail pages (phantom channel items and materialised library items) when
 * TMDB has a YouTube trailer for the title.
 *
 * Loaded by badges.js (or directly via
 *   <script src="/Plugins/PhantomLibrary/trailer.js" defer></script>).
 *
 * Contract:
 *   - Nothing ever autoplays: the trailer only opens when the user presses
 *     the button.
 *   - No trailer -> no button. Jellyfin's own Trailer button wins when it is
 *     visible (item already has native trailers), so there is never a duplicate.
 *   - One GET /Plugins/PhantomLibrary/Trailer/{itemId} per details page view
 *     (memoised per item); nothing runs while browsing lists.
 */
(function () {
    'use strict';
    if (window.__phantomTrailerLoaded) { return; }
    window.__phantomTrailerLoaded = true;

    var TAG = '[PhantomTrailer]';
    var BUTTON_CLASS = 'phantomTrailerButton';
    var MODAL_ID = 'phantomTrailerModal';
    var STYLE_ID = 'phantomTrailerStyles';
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

    function currentItemId() {
        var hash = window.location.hash || '';
        if (!/^#!?\/details\b/.test(hash) && hash.indexOf('/details?') < 0) { return null; }
        var m = hash.match(/[?&]id=([0-9a-fA-F-]{32,36})/);
        return m ? m[1].replace(/-/g, '').toLowerCase() : null;
    }

    function visibleDetailPage() {
        var pages = document.querySelectorAll('.itemDetailPage');
        for (var i = 0; i < pages.length; i++) {
            if (!pages[i].classList.contains('hide')) { return pages[i]; }
        }
        return null;
    }

    function lookup(itemId) {
        if (lookups[itemId]) { return lookups[itemId]; }
        var api = getApiClient();
        if (!api || typeof api.ajax !== 'function' || typeof api.getUrl !== 'function') {
            return Promise.resolve(null);
        }
        var p = Promise.resolve(api.ajax({
            type: 'GET',
            url: api.getUrl('Plugins/PhantomLibrary/Trailer/' + itemId),
            dataType: 'json'
        })).then(function (r) {
            var available = r && (r.Available || r.available);
            var key = r && (r.YouTubeKey || r.youTubeKey);
            if (!available || !key || !/^[A-Za-z0-9_-]{1,32}$/.test(key)) { return null; }
            return { key: key, name: (r.Name || r.name || 'Trailer') };
        }).catch(function (e) {
            log('lookup failed', itemId, e);
            delete lookups[itemId];
            return null;
        });
        lookups[itemId] = p;
        return p;
    }

    function ensureStyles() {
        if (document.getElementById(STYLE_ID)) { return; }
        var s = document.createElement('style');
        s.id = STYLE_ID;
        s.textContent = [
            '#' + MODAL_ID + '{position:fixed;inset:0;z-index:100000;background:rgba(0,0,0,.85);',
            'display:flex;align-items:center;justify-content:center;flex-direction:column}',
            '#' + MODAL_ID + ' .phantomTrailerFrame{width:min(92vw,calc(85vh*16/9));aspect-ratio:16/9;',
            'border:0;background:#000;box-shadow:0 0 2em rgba(0,0,0,.6)}',
            '#' + MODAL_ID + ' .phantomTrailerClose{position:absolute;top:max(1em,env(safe-area-inset-top));',
            'right:1em;background:rgba(0,0,0,.6);color:#fff;border:0;border-radius:50%;width:2.6em;height:2.6em;',
            'font-size:1.1em;cursor:pointer;display:flex;align-items:center;justify-content:center}',
            '#' + MODAL_ID + ' .phantomTrailerLink{margin-top:.8em;color:#ccc;font-size:.85em}'
        ].join('');
        (document.head || document.documentElement).appendChild(s);
    }

    function closeModal() {
        var m = document.getElementById(MODAL_ID);
        if (m && m.parentNode) { m.parentNode.removeChild(m); }
        document.removeEventListener('keydown', onKeyDown, true);
    }

    function onKeyDown(e) {
        if (e.key === 'Escape' || e.key === 'Backspace' || e.keyCode === 27 || e.keyCode === 10009) {
            e.preventDefault();
            e.stopPropagation();
            closeModal();
        }
    }

    function openModal(trailer) {
        closeModal();
        ensureStyles();
        var modal = document.createElement('div');
        modal.id = MODAL_ID;
        modal.setAttribute('role', 'dialog');
        modal.setAttribute('aria-label', trailer.name);

        var frame = document.createElement('iframe');
        frame.className = 'phantomTrailerFrame';
        frame.title = trailer.name;
        frame.allow = 'autoplay; encrypted-media; fullscreen; picture-in-picture';
        frame.setAttribute('allowfullscreen', '');
        frame.referrerPolicy = 'strict-origin-when-cross-origin';
        frame.src = 'https://www.youtube-nocookie.com/embed/' + encodeURIComponent(trailer.key)
            + '?autoplay=1&rel=0&playsinline=1';

        var close = document.createElement('button');
        close.type = 'button';
        close.className = 'phantomTrailerClose';
        close.setAttribute('aria-label', 'Close trailer');
        close.innerHTML = '<span class="material-icons close" aria-hidden="true"></span>';
        close.addEventListener('click', closeModal);

        var link = document.createElement('a');
        link.className = 'phantomTrailerLink';
        link.href = 'https://www.youtube.com/watch?v=' + encodeURIComponent(trailer.key);
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.textContent = 'Open on YouTube';

        modal.addEventListener('click', function (e) {
            if (e.target === modal) { closeModal(); }
        });
        modal.appendChild(close);
        modal.appendChild(frame);
        modal.appendChild(link);
        document.body.appendChild(modal);
        document.addEventListener('keydown', onKeyDown, true);
        close.focus();
    }

    function removeButtons(except) {
        var existing = document.querySelectorAll('.' + BUTTON_CLASS);
        for (var i = 0; i < existing.length; i++) {
            if (existing[i] !== except && existing[i].parentNode) {
                existing[i].parentNode.removeChild(existing[i]);
            }
        }
    }

    /* Clone Jellyfin's own (hidden) Trailer button so ours gets the exact same
     * size, colour and focus behaviour as the neighbouring Play button. */
    function makeButton(itemId, trailer, template) {
        var btn;
        if (template) {
            btn = template.cloneNode(true);
            btn.classList.remove('hide');
            btn.classList.remove('btnPlayTrailer');
        } else {
            try {
                btn = document.createElement('button', { is: 'emby-button' });
            } catch (e) {
                btn = document.createElement('button');
            }
            btn.setAttribute('is', 'emby-button');
            btn.className = 'button-flat detailButton emby-button';
            btn.innerHTML = '<div class="detailButton-content">'
                + '<span class="material-icons detailButton-icon theaters" aria-hidden="true"></span></div>';
        }
        btn.type = 'button';
        btn.classList.add(BUTTON_CLASS);
        btn.title = 'Trailer';
        btn.setAttribute('aria-label', 'Play trailer');
        btn.setAttribute('data-phantom-item', itemId);
        btn.addEventListener('click', function (e) {
            e.preventDefault();
            e.stopPropagation();
            openModal(trailer);
        });
        return btn;
    }

    /* Watch only the details button row for Jellyfin toggling its own Trailer
     * button, instead of every class change on the page. */
    var rowObserver = null;
    var observedRow = null;
    function watchRow(row) {
        if (observedRow === row) { return; }
        if (rowObserver) { rowObserver.disconnect(); }
        observedRow = row;
        if (!row) { rowObserver = null; return; }
        rowObserver = new MutationObserver(function () { scheduleRefresh(); });
        rowObserver.observe(row, { attributes: true, attributeFilter: ['class'], subtree: true });
    }

    var scheduled = false;
    function scheduleRefresh() {
        if (scheduled) { return; }
        scheduled = true;
        window.setTimeout(function () { scheduled = false; refresh(); }, 250);
    }

    var refreshing = false;
    function refresh() {
        var itemId = currentItemId();
        var page = itemId ? visibleDetailPage() : null;
        if (!itemId || !page) {
            removeButtons(null);
            watchRow(null);
            return;
        }
        if (refreshing) { return; }
        refreshing = true;
        lookup(itemId).then(function (trailer) {
            refreshing = false;
            if (currentItemId() !== itemId) { return; }
            var livePage = visibleDetailPage();
            var row = livePage && livePage.querySelector('.mainDetailButtons');
            var ours = row && row.querySelector('.' + BUTTON_CLASS + '[data-phantom-item="' + itemId + '"]');
            var native = row && row.querySelector('.btnPlayTrailer');
            var nativeVisible = native && !native.classList.contains('hide');
            watchRow(row || null);
            if (!trailer || !row || nativeVisible) {
                removeButtons(null);
                return;
            }
            if (ours) {
                removeButtons(ours);
                return;
            }
            removeButtons(null);
            var btn = makeButton(itemId, trailer, native);
            if (native && native.parentNode === row) {
                row.insertBefore(btn, native.nextSibling);
            } else {
                row.appendChild(btn);
            }
            log('trailer button added', itemId, trailer.key);
        });
    }

    function start() {
        refresh();
        window.addEventListener('hashchange', function () {
            closeModal();
            window.setTimeout(refresh, 50);
        });
        var observer = new MutationObserver(function (mutations) {
            if (!currentItemId()) { return; }
            for (var i = 0; i < mutations.length; i++) {
                var t = mutations[i].target;
                if (t && t.closest && (t.closest('#' + MODAL_ID) || t.closest('.' + BUTTON_CLASS))) { continue; }
                scheduleRefresh();
                return;
            }
        });
        observer.observe(document.body, { childList: true, subtree: true });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();
