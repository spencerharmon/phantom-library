// Jellyfin for Xbox (jellyfin-uwp) simulation: drives the real jellyfin-web of a live server in
// headless Chromium over CDP, with an Xbox WebView user agent, a 1920x1080 TV viewport, and stubs of
// the globals the UWP app injects into its WebView before jellyfin-web loads:
//
//   window.UwpNativeVideoPlayer()   -> Promise<class>  canPlayUrl(url) accepts EVERY url (as the app
//                                      does, at a higher priority than jellyfin-web's players); play()
//                                      records the url instead of handing it to the console player.
//   window.UwpXboxHdmiSetupPlugin() -> Promise<class>  intercept({item}) calls
//                                      ApiClient.getItem(item.Id) for items without MediaSources and
//                                      rejects on a null Id (the app's 'null itemId' failure).
//
// These are the two app behaviours that broke trailers on Xbox (see phantomTrailer.js). Every stub
// call is recorded in window.__xbox.calls and printed at the end, with page JS exceptions and the
// plugin's ClientErrors posts.
//
// Usage:
//   chromium --headless=new --no-sandbox --disable-gpu --remote-debugging-port=9337 \
//            --user-data-dir="$(mktemp -d)" about:blank &
//   WS=$(curl -s localhost:9337/json/list | python3 -c "import json,sys;print([t for t in json.load(sys.stdin) if t['type']=='page'][0]['webSocketDebuggerUrl'])")
//   node tools/client-repro/xbox-webview.mjs "$WS" https://<server> <user> <password> \
//        [route, default '#/home'] [scenario.js evaluated in the page after load] [outDir for screenshot]
// A scenario file is plain page JavaScript returning a value (or a Promise), e.g. clicking the
// Trailer button on '#/details?id=<item>' and returning window.__xbox.calls.
import { readFileSync, writeFileSync } from 'node:fs';

const [,, wsUrl, base, user, pw, route = '#/home', scenarioFile, outDir] = process.argv;
if (!wsUrl || !base || !user) {
    console.error('usage: xbox-webview.mjs <ws> <base> <user> <password> [route] [scenario.js] [outDir]');
    process.exit(2);
}

const XBOX_UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64; Xbox; Xbox Series S) AppleWebKit/537.36 '
    + '(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 Edg/120.0.0.0';

const STUBS = `(() => {
  const calls = [];
  window.__xbox = { calls };
  class NativePlayer {
    constructor() { this.name = 'UWP native player (stub)'; this.type = 'mediaplayer'; this.priority = -1; }
    canPlayMediaType() { return true; }
    canPlayItem() { return true; }
    canPlayUrl(url) { calls.push({ fn: 'canPlayUrl', url: String(url) }); return true; }
    play(options) { calls.push({ fn: 'play', url: options && options.url, item: options && options.item && options.item.Name }); return Promise.resolve(); }
  }
  class HdmiSetup {
    constructor() { this.name = 'Xbox HDMI setup (stub)'; this.type = 'preplayintercept'; }
    intercept(options) {
      const item = options && options.item;
      calls.push({ fn: 'intercept', id: item && item.Id, url: item && item.Url });
      if (item && !item.MediaSources) {
        if (!item.Id) { return Promise.reject(new Error('null itemId')); }
        return window.ApiClient.getItem(window.ApiClient.getCurrentUserId(), item.Id).then(() => undefined);
      }
      return Promise.resolve();
    }
  }
  window.UwpNativeVideoPlayer = () => Promise.resolve(NativePlayer);
  window.UwpXboxHdmiSetupPlugin = () => Promise.resolve(HdmiSetup);
})();`;

const ws = new WebSocket(wsUrl);
let id = 0;
const pending = new Map();
const exceptions = [];
const clientErrors = [];
ws.onmessage = (m) => {
    const d = JSON.parse(m.data);
    if (d.id && pending.has(d.id)) { pending.get(d.id)(d); pending.delete(d.id); return; }
    if (d.method === 'Runtime.exceptionThrown') {
        exceptions.push((d.params.exceptionDetails?.exception?.description || d.params.exceptionDetails?.text || '').split('\n')[0]);
    } else if (d.method === 'Network.requestWillBeSent' && /\/Plugins\/PhantomLibrary\/ClientErrors/.test(d.params.request.url)) {
        clientErrors.push(d.params.request.postData);
    }
};
const send = (method, params = {}) => new Promise((res) => { const i = ++id; pending.set(i, res); ws.send(JSON.stringify({ id: i, method, params })); });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const ev = async (expression) => (await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true })).result?.result?.value;

await new Promise((r) => (ws.onopen = r));
await send('Page.enable');
await send('Runtime.enable');
await send('Network.enable');
await send('Network.setUserAgentOverride', { userAgent: XBOX_UA });
await send('Emulation.setDeviceMetricsOverride', { width: 1920, height: 1080, deviceScaleFactor: 1, mobile: false });
await send('Page.addScriptToEvaluateOnNewDocument', { source: STUBS });

await send('Page.navigate', { url: `${base}/web/index.html#/home` });
await sleep(7000);
if (String(await ev('location.hash')).startsWith('#/login')) {
    await ev(`(function(){var b=document.querySelector('.btnManual');if(b&&!document.querySelector('#txtManualName')?.offsetParent){b.click();}return true;})()`);
    await sleep(1500);
    await ev(`(function(){var n=document.querySelector('#txtManualName'),p=document.querySelector('#txtManualPassword');n.value=${JSON.stringify(user)};p.value=${JSON.stringify(pw || '')};var f=n.closest('form');f.requestSubmit?f.requestSubmit():f.querySelector('[type=submit]').click();return true;})()`);
    await sleep(8000);
}
await send('Page.navigate', { url: `${base}/web/index.html${route}` });
await sleep(12000);

const patched = await ev(`Promise.all([window.UwpNativeVideoPlayer(), window.UwpXboxHdmiSetupPlugin()]).then(([p, h]) => ({ nativePlayerPatched: !!p.prototype.__phantomTrailer, interceptPatched: !!h.prototype.__phantomTrailer }))`);
console.log('stubs', JSON.stringify(patched));
if (scenarioFile) {
    const result = await ev(readFileSync(scenarioFile, 'utf8'));
    console.log('scenario', JSON.stringify(result));
    await sleep(3000);
}
console.log('xbox calls', JSON.stringify(await ev('window.__xbox && window.__xbox.calls')));
// 'reload' here means the page reloaded during the scenario (e.g. the resume-after-quit path).
console.log('navigation', JSON.stringify(await ev(`({ type: (performance.getEntriesByType('navigation')[0] || {}).type, hash: location.hash })`)));
console.log('page exceptions', JSON.stringify(exceptions.slice(0, 10)));
console.log('client error reports', JSON.stringify(clientErrors.slice(0, 10)));
if (outDir) {
    writeFileSync(`${outDir}/xbox.png`, Buffer.from((await send('Page.captureScreenshot', { format: 'png' })).result.data, 'base64'));
}
ws.close();
