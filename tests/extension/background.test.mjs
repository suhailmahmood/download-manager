// Tests for the extension's background scripts (background.js, host.js, capture.js), sites.js, common.js and popup.js. Run: node tests/extension/background.test.mjs
// The scripts are loaded unmodified into vm contexts with a stubbed `chrome`: the others arrive through background.js's own
// importScripts call, as in Chrome's service worker. The relay tests replace connectNative with a fake port and the timers with a
// fake clock.
import fs from "node:fs";
import vm from "node:vm";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const extDir = path.join(here, "..", "..", "extension");
const read = (f) => fs.readFileSync(path.join(extDir, f), "utf8");

// A chrome API stub: every unknown member is a callable that resolves to {}. `over` replaces members (nested objects too).
const inert = (over = {}) => new Proxy(function () {}, {
  get: (_, k) => (k in over ? over[k] : k === "then" ? undefined : inert()),
  apply: () => Promise.resolve({}),
});

// top-level const/function declarations are not properties of the context: expose the ones under test
const EXPOSE = "\n;globalThis.__t = { mediaKind, itemKey, isVideoPage, isYouTubeVideoPage, VIDEO_PAGE, PERMALINK, pageKey, isYouTube, ytVideoId, isTwitter, onDomain, hostOf, filePageLink, header, captureVerdict, cookieHeader, dropBrowserCopy, relayCall, get relay() { return relay; }, DEFAULTS, setting, esc, errText, sentText, failText, qualityRows, mediaFileKind };";
function loadBackground(chrome, extra = {}) {
  const ctx = vm.createContext({ chrome, console: { log() {} }, URL, setTimeout, clearTimeout, Promise, navigator: { userAgent: "UA" }, ...extra });
  const imported = [];
  ctx.importScripts = (...files) => { for (const f of files) { imported.push(f); vm.runInContext(read(f), ctx, { filename: f }); } };
  vm.runInContext(read("background.js") + EXPOSE, ctx, { filename: "background.js" });
  return { t: ctx.__t, imported, ctx };
}

let failures = 0;
const eq = (name, got, want) => {
  const ok = JSON.stringify(got) === JSON.stringify(want);
  if (!ok) failures++;
  console.log(`${ok ? "PASS" : "FAIL"}  ${name}${ok ? "" : `  got ${JSON.stringify(got)} want ${JSON.stringify(want)}`}`);
};

const { t, imported } = loadBackground(inert());
const { mediaKind, itemKey, isVideoPage, isYouTubeVideoPage, VIDEO_PAGE, PERMALINK, pageKey, isYouTube, isTwitter, onDomain, hostOf, ytVideoId, filePageLink, header, captureVerdict } = t;

// ---- the shared scripts are loaded where each script runs, in dependency order
eq("the service worker imports the shared and background scripts", imported, ["sites.js", "common.js", "host.js", "capture.js"]);
const manifest = JSON.parse(read("manifest.json"));
eq("Chrome runs background.js as the service worker", manifest.background.service_worker, "background.js");
eq("Firefox loads the same scripts, then background.js", manifest.background.scripts, ["sites.js", "common.js", "host.js", "capture.js", "background.js"]);
eq("every background script exists", manifest.background.scripts.filter((f) => !fs.existsSync(path.join(extDir, f))), []);
eq("the Firefox add-on id matches BrowserHost.FirefoxId", manifest.browser_specific_settings.gecko.id, /FirefoxId = "([^"]+)"/.exec(fs.readFileSync(path.join(extDir, "../src/EDM.Core/Ipc/BrowserHost.cs"), "utf8"))[1]);
eq("content scripts load sites.js and common.js before content.js", manifest.content_scripts[0].js, ["sites.js", "common.js", "content.js"]);
const content = read("content.js");
eq("content.js uses the shared PERMALINK and does not define its own", [/\bPERMALINK\.test\(/.test(content), /(const|let|var)\s+PERMALINK\b/.test(content)], [true, false]);
eq("content.js uses the shared YouTube page rule", [/isYouTubeVideoPage\(location\.href\)/.test(content), /youtube\\\.com/.test(content)], [true, false]);

// ---- content.js: Facebook's placeholder links are focused only on Facebook, and never while the user types
{
  const start = content.indexOf("const onFacebook"), end = content.indexOf("\n  // In feeds", start);
  const src = content.slice(start, end);
  const run = (hostname, active) => {
    const log = [];
    const link = { focus: () => log.push("focus"), blur: () => log.push("blur") };
    const document = { activeElement: active, body: {} };
    const ctx = vm.createContext({ location: { hostname }, document, onDomain: t.onDomain });
    vm.runInContext(`(function () { ${src}\n; return revealLinks; })()`, ctx)({ querySelectorAll: () => [link] });
    return log;
  };
  const field = (o) => ({ isConnected: true, focus() {}, matches: () => false, ...o });
  eq("reveal: Facebook's placeholder links are focused", run("www.facebook.com", field({})), ["focus", "blur"]);
  eq("reveal: other sites are left alone", run("example.com", field({})), []);
  eq("reveal: not while a text field has the focus", run("www.facebook.com", field({ matches: (s) => s.includes("textarea") })), []);
  eq("reveal: not while an editable element has the focus", run("www.facebook.com", field({ isContentEditable: true })), []);
}

// ---- mediaKind
eq("dash by type", mediaKind("https://x/a", "application/dash+xml"), "dash");
eq("dash by extension", mediaKind("https://x/a.mpd?x=1", ""), "dash");
eq("hls by type", mediaKind("https://x/a", "application/vnd.apple.mpegurl"), "hls");
eq("hls by extension", mediaKind("https://x/a.m3u8", "text/plain"), "hls");
eq("captions playlist is not the video", mediaKind("https://fast.wistia.net/embed/captions/nnp7k9r717.m3u8?language=eng", "application/vnd.apple.mpegurl"), null);
eq("subtitle playlist is not the video", mediaKind("https://x/subs/en.subtitles.m3u8", ""), null);
eq("ts segment by type is skipped", mediaKind("https://x/a", "video/mp2t"), null);
eq("segment extension is skipped", mediaKind("https://x/a.m4s", "video/mp4"), null);
eq("video/* is a file", mediaKind("https://x/a", "video/mp4"), "file");
eq("audio/* with charset parameter is a file", mediaKind("https://x/a", "Audio/MPEG; charset=x"), "file");
eq("octet-stream with media extension is a file", mediaKind("https://x/a.mp4?t=1", "application/octet-stream"), "file");
eq("octet-stream without media extension is not", mediaKind("https://x/a.zip", "application/octet-stream"), null);
eq("empty type with media extension is a file", mediaKind("https://x/a.webm", ""), "file");
eq("html is not media", mediaKind("https://x/a.mp4", "text/html"), null);
eq("octet-stream with a .flac address is a file", mediaKind("https://x/a.flac", "application/octet-stream"), "file");
eq("octet-stream named only by its host is not a file", mediaKind("https://cdn.mp4/", "application/octet-stream"), null);

// ---- mediaFileKind (common.js): one rule for the popup's label and for the tab address downloadBest sends as a file
{
  const { mediaFileKind } = t;
  for (const u of ["https://x/a.mp4", "https://x/a.AVI?x=1", "https://x/a.wmv#t", "https://x/a.mpg", "https://x/a.mpeg", "https://x/a.3gp", "https://x/a.mkv"])
    eq(`media file: ${u} is a video`, mediaFileKind(u), "video");
  for (const u of ["https://x/a.mp3", "https://x/a.flac", "https://x/a.wma", "https://x/a.oga", "https://x/a.m4a?sig=1"])
    eq(`media file: ${u} is audio`, mediaFileKind(u), "audio");
  for (const u of ["https://x/seg1.ts", "https://x/seg1.aac", "https://x/a.m4s", "https://x/master.m3u8", "https://x/page", "https://cdn.mp4/", "https://x/?f=a.mp4", "junk", "", undefined])
    eq(`media file: ${u} is not a plain file`, mediaFileKind(u), "");
  eq("a .ts address is a segment to the sniffer and no file to the popup", [mediaKind("https://x/seg1.ts", ""), mediaFileKind("https://x/seg1.ts")], [null, ""]);
}

// ---- itemKey: range-ish parameters and hash do not make a new item
eq("itemKey drops range params and hash", itemKey("https://x/v.mp4?id=1&range=0-99&rn=3&rbuf=9#frag"), "https://x/v.mp4?id=1");
eq("itemKey keeps other params", itemKey("https://x/v.mp4?id=1&q=2"), "https://x/v.mp4?id=1&q=2");
eq("itemKey on junk returns it unchanged", itemKey("not a url"), "not a url");

// ---- isVideoPage
for (const u of [
  "https://www.youtube.com/watch?v=abc", "https://youtu.be/abc", "https://www.youtube.com/shorts/abc",
  "https://www.facebook.com/watch/?v=1", "https://fb.watch/abc", "https://x.com/u/status/1", "https://twitter.com/u/status/1",
  "https://www.instagram.com/reel/abc/", "https://www.tiktok.com/@u/video/1", "https://vimeo.com/123",
  "https://www.reddit.com/r/a/comments/1", "https://www.dailymotion.com/video/x1", "https://www.twitch.tv/videos/1",
]) eq(`video page: ${u}`, isVideoPage(u), true);
for (const u of ["https://www.youtube.com/", "https://example.com/watch", "", null, undefined, "https://x.com/u"])
  eq(`not a video page: ${u}`, isVideoPage(u), false);

// ---- the shared table (also read by tests/EDM.Tests against PageInfo.VideoHosts)
const table = JSON.parse(fs.readFileSync(path.join(here, "..", "video-sites.json"), "utf8"));
const sampleUrls = table.sites.flatMap((s) => s.urls);
for (const u of sampleUrls) eq(`shared table: ${u} is a video page`, isVideoPage(u), true);
for (const u of table.notVideo) eq(`shared table: ${JSON.stringify(u)} is not a video page`, isVideoPage(u), false);
// the host accepts these by host name alone; the extension wants one video's page
for (const u of table.hostOnly) eq(`shared table: host-only ${u} is not a video page here`, isVideoPage(u), false);
eq("shared table: host-only URLs are on listed hosts", table.hostOnly.every((u) => table.sites.some((s) => { const h = new URL(u).hostname; return h === s.host || h.endsWith("." + s.host); })), true);
VIDEO_PAGE.forEach((r, i) => eq(`shared table covers VIDEO_PAGE[${i}] ${r}`, sampleUrls.some((u) => r.test(u)), true));

// ---- content.js: a YouTube video page's tab URL names the video under the pointer
for (const s of table.sites) for (const u of s.urls) eq(`YouTube video page: ${u}`, isYouTubeVideoPage(u), s.host === "youtube.com");
for (const u of ["https://www.youtube.com/", "https://www.youtube.com/@channel", "https://notyoutube.com/watch?v=1", "", null])
  eq(`not a YouTube video page: ${u}`, isYouTubeVideoPage(u), false);

// ---- content.js: a feed post's own video link
for (const u of table.permalinks) eq(`permalink: ${u}`, PERMALINK.test(u), true);
for (const u of table.notPermalink) eq(`not a permalink: ${u}`, PERMALINK.test(u), false);

// ---- pageKey: one URL per video
eq("youtube watch keeps only v", pageKey("https://www.youtube.com/watch?v=abc&t=30s&list=PL"), "https://www.youtube.com/watch?v=abc");
eq("youtube mobile host normalised", pageKey("https://m.youtube.com/watch?v=abc&feature=share"), "https://www.youtube.com/watch?v=abc");
eq("youtube shorts becomes the watch URL", pageKey("https://www.youtube.com/shorts/abc?feature=share"), "https://www.youtube.com/watch?v=abc");
eq("youtube live becomes the watch URL", pageKey("https://www.youtube.com/live/abc?si=x"), "https://www.youtube.com/watch?v=abc");
eq("youtube embed becomes the watch URL", pageKey("https://www.youtube.com/embed/abc"), "https://www.youtube.com/watch?v=abc");
eq("youtu.be becomes the watch URL", pageKey("https://youtu.be/abc?t=5"), "https://www.youtube.com/watch?v=abc");
eq("twitter drops s and t", pageKey("https://x.com/u/status/1?s=20&t=zz"), "https://x.com/u/status/1");
eq("facebook drops tracking params and hash", pageKey("https://www.facebook.com/u/videos/1?__tn__=x&ref=y&a=1#h"), "https://www.facebook.com/u/videos/1?a=1");
eq("pageKey on junk returns it unchanged", pageKey("nope"), "nope");

// ---- YouTube helpers
eq("isYouTube youtube.com", isYouTube("https://music.youtube.com/watch?v=1"), true);
eq("isYouTube youtu.be", isYouTube("https://youtu.be/1"), true);
eq("isYouTube other", isYouTube("https://notyoutube.com/"), false);
eq("isYouTube junk", isYouTube("junk"), false);
eq("ytVideoId watch", ytVideoId("https://www.youtube.com/watch?v=abc-_1"), "abc-_1");
eq("ytVideoId youtu.be", ytVideoId("https://youtu.be/abc"), "abc");
eq("ytVideoId shorts", ytVideoId("https://www.youtube.com/shorts/abc"), "abc");
eq("ytVideoId none", ytVideoId("https://www.youtube.com/"), "");

// ---- host helpers
eq("hostOf lowercases", hostOf("https://WWW.Example.com/x"), "www.example.com");
eq("hostOf junk is empty", hostOf("junk"), "");
eq("onDomain: the domain itself", onDomain("youtube.com", "youtube.com"), true);
eq("onDomain: a subdomain", onDomain("m.youtube.com", "youtube.com"), true);
eq("onDomain: a look-alike is not", onDomain("notyoutube.com", "youtube.com"), false);
eq("isTwitter x.com", isTwitter("https://x.com/u/status/1"), true);
eq("isTwitter mobile.twitter.com", isTwitter("https://mobile.twitter.com/u"), true);
eq("isTwitter look-alike", isTwitter("https://notx.com/"), false);

// ---- filePageLink: sites with a download link of their own
{
  const id = "1AbC_-xyz";
  const link = (extra = "") => `https://drive.usercontent.google.com/download?id=${id}&export=download&confirm=t${extra}`;
  eq("Drive file page", filePageLink(`https://drive.google.com/file/d/${id}/view`), link());
  eq("Drive file page names the account in the query", filePageLink(`https://drive.google.com/file/d/${id}/view?authuser=1`), link("&authuser=1"));
  eq("Drive file page names the account in the path", filePageLink(`https://drive.google.com/file/u/2/d/${id}/view`), link("&authuser=2"));
  eq("Drive open?id= form", filePageLink(`https://drive.google.com/open?usp=sharing&id=${id}`), link());
  eq("docs.google.com file page", filePageLink(`https://docs.google.com/file/d/${id}/edit`), link());
  eq("the first page URL that has a link wins", filePageLink("https://example.com/", `https://drive.google.com/file/d/${id}/view`), link());
  eq("other pages have no link", [filePageLink("https://example.com/file/d/1/view"), filePageLink(""), filePageLink(undefined), filePageLink("https://drive.google.com/drive/folders/1")], ["", "", "", ""]);
}

// ---- common.js: settings and texts
{
  const stored = inert({ storage: inert({ local: inert({ get: async (d) => ({ ...d, overlayPos: "bl" }) }) }) });
  const c = loadBackground(stored).t;
  eq("setting returns the stored value", await c.setting("overlayPos"), "bl");
  eq("setting returns the default when nothing is stored", await c.setting("ytAudio"), "original");
  eq("esc escapes markup and quotes", c.esc('<a href="x">&'), "&lt;a href=&quot;x&quot;&gt;&amp;");
  eq("errText: first line, no links, no yt-dlp prefix", c.errText("yt-dlp: ERROR: [x] Sorry https://a.b/c failed\nmore"), "[x] Sorry failed");
  eq("errText: unsupported URL gets a friendly text", c.errText("ERROR: Unsupported URL: https://x"), "This page has no video EDM can download.");
  eq("errText: long text is cut", c.errText("a".repeat(300)).length, 241);
  eq("errText: empty is Failed", [c.errText(""), c.errText(undefined)], ["Failed", "Failed"]);
  eq("sentText with and without a title", [c.sentText({ title: "T" }), c.sentText({}), c.sentText(undefined)], ["✓ Sent to EDM: T", "✓ Sent to EDM", "✓ Sent to EDM"]);
  eq("sentText cuts the title at 40", c.sentText({ title: "x".repeat(50) }).length, "✓ Sent to EDM: ".length + 40);
  eq("failText", [c.failText({ error: "boom" }), c.failText(undefined)], ["✗ boom", "✗ failed"]);
  eq("qualityRows: audio rows get one heading", c.qualityRows([{ label: "1080p" }, { label: "m4a", audio: true }, { label: "opus", audio: true }]),
    '<div class="row" data-n="0">1080p</div><div class="grp">Audio only</div><div class="row" data-n="1">m4a</div><div class="row" data-n="2">opus</div>');
}

// ---- header lookup is case-insensitive on the name
eq("header finds by lowercase name", header([{ name: "Content-Type", value: "video/mp4" }], "content-type"), "video/mp4");
eq("header missing is empty", header([], "content-type"), "");

// ---- captureVerdict: which browser downloads go to EDM
{
  const on = { auto: true, skip: false, rq: undefined };
  const item = { id: 1, url: "https://h/f.zip", filename: "f.zip", mime: "application/zip" };
  const v = (it, o = {}) => captureVerdict({ ...item, ...it }, { ...on, ...o });
  eq("capture off leaves it to the browser", v({}, { auto: false }).skip, "capture is off");
  eq("skip key leaves it to the browser", v({}, { skip: true }).skip, "skip key held");
  eq("non-http leaves it", v({ url: "blob:https://h/1" }).skip, "not an http(s) URL");
  eq("finalUrl decides over url", v({ url: "blob:x", finalUrl: "https://h/g.zip" }).msg?.url, "https://h/g.zip");
  eq("private window leaves it", v({ incognito: true }).skip, "private window");
  eq("extension-started download leaves it", v({ byExtensionId: "abc" }).skip, "started by an extension");
  eq("crx by MIME leaves it", v({ mime: "application/x-chrome-extension" }).skip, "browser extension package");
  eq("crx by extension leaves it", v({ url: "https://h/x.crx?v=1" }).skip, "browser extension package");
  eq("POST leaves it", v({}, { rq: { method: "POST" } }).skip, "not a GET request");
  eq("plain download is sent with no recorded request", v({}), {
    msg: { cmd: "add", url: "https://h/f.zip", referrer: "", fileName: "f.zip", cookie: "" },
  });
  const full = v({ filename: "C:\\Users\\u\\Downloads\\f.zip", referrer: "" }, { rq: { method: "GET", cookie: "a=1", referrer: "https://h/page", auth: "Basic x" } }).msg;
  eq("recorded request supplies cookie, referrer and Authorization; a Windows path becomes a file name",
    [full.cookie, full.referrer, full.headers?.Authorization, full.fileName], ["a=1", "https://h/page", "Basic x", "f.zip"]);
  eq("the item's own referrer wins", v({ referrer: "https://r/" }, { rq: { method: "GET", referrer: "https://h/page" } }).msg.referrer, "https://r/");
  eq("no file name is null", v({ filename: "" }).msg.fileName, null);
}

// ---- Firefox: a download from a container tab sends that container's cookies
{
  const asked = [];
  const cookies = inert({ getAll: async (q) => { asked.push(q); return [{ name: "s", value: "1" }]; } });
  const tabs = inert({ get: async () => ({ cookieStoreId: "tab-store" }) });
  const ff = loadBackground(inert({ cookies, tabs }), { browser: { runtime: { getBrowserInfo() {} } } }).t;
  eq("Firefox: cookie header from the download's container", await ff.cookieHeader("https://h/f", -1, "firefox-container-2"), "s=1");
  eq("Firefox: the container's store is asked", asked.pop(), { url: "https://h/f", storeId: "firefox-container-2" });
  await ff.cookieHeader("https://h/f", 5);
  eq("Firefox: without a store id the tab's store is used", asked.pop(), { url: "https://h/f", storeId: "tab-store" });
  const cr = loadBackground(inert({ cookies })).t;
  await cr.cookieHeader("https://h/f", -1, "0");
  eq("Chrome: no store id is passed", asked.pop(), { url: "https://h/f" });
}

// ---- dropping the browser's copy of a download EDM took
for (const state of ["in_progress", "complete"]) {
  const calls = [];
  const downloads = inert({
    cancel: async (id) => calls.push(["cancel", id]),
    search: async (q) => [{ id: q.id, state }],
    removeFile: async (id) => calls.push(["removeFile", id]),
    erase: async (q) => calls.push(["erase", q.id]),
  });
  await loadBackground(inert({ downloads })).t.dropBrowserCopy(7);
  eq(`browser copy ${state}: ${state === "complete" ? "file deleted, then erased" : "cancelled and erased"}`, calls,
    state === "complete" ? [["cancel", 7], ["removeFile", 7], ["erase", 7]] : [["cancel", 7], ["erase", 7]]);
}

// A fake clock for timers and Date.now: advance(ms) runs every timer that falls due, in order. Each block that needs one makes its own.
const flush = async () => { for (let i = 0; i < 20; i++) await Promise.resolve(); };
function fakeClock() {
  let now = 0, nextId = 1;
  const timers = new Map();
  const clock = {
    timers,
    setTimeout: (fn, ms = 0) => { const id = nextId++; timers.set(id, { at: now + ms, fn }); return id; },
    clearTimeout: (id) => { timers.delete(id); },
    Date: { now: () => now },
    async advance(ms) {
      const end = now + ms;
      for (;;) {
        const due = [...timers].filter(([, x]) => x.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
        if (!due) break;
        now = due[1].at;
        timers.delete(due[0]);
        due[1].fn();
        await flush();
      }
      now = end;
      await flush();
    },
  };
  return clock;
}

// ---- relay: one native port shared by every call, replies matched by reqId, deadlines, idle close
{
  const { timers, advance, setTimeout: fakeSetTimeout, clearTimeout: fakeClearTimeout } = fakeClock();

  const ports = [];
  function fakePort() {
    const p = {
      sent: [], onMsg: [], onDisc: [], disconnected: false, throwOnPost: null,
      onMessage: { addListener: (f) => p.onMsg.push(f) },
      onDisconnect: { addListener: (f) => p.onDisc.push(f) },
      postMessage(m) { if (p.throwOnPost) throw p.throwOnPost; p.sent.push(m); },
      disconnect() { p.disconnected = true; }, // like Chrome: the side that disconnects gets no onDisconnect
      reply(m) { p.onMsg.forEach((f) => f(m)); },
      drop(message) { p.error = { message }; p.onDisc.forEach((f) => f(p)); },
    };
    ports.push(p);
    return p;
  }
  const chrome = inert({ runtime: inert({ connectNative: () => fakePort(), lastError: undefined }) });
  const { t: r } = loadBackground(chrome, { setTimeout: fakeSetTimeout, clearTimeout: fakeClearTimeout });
  const track = (p) => { const s = { state: "pending" }; p.then((v) => { s.state = "resolved"; s.value = v; }, (e) => { s.state = "rejected"; s.error = e.message; }); return s; };

  // out of order replies
  const a = track(r.relayCall({ cmd: "formats", url: "u" }));
  const b = track(r.relayCall({ cmd: "add", url: "v" }));
  eq("relay: two calls share one port", ports.length, 1);
  const [ma, mb] = ports[0].sent;
  eq("relay: each message carries its own reqId", [typeof ma.reqId, ma.reqId !== mb.reqId], ["number", true]);
  ports[0].reply({ reqId: mb.reqId, ok: true, id: "B" });
  await flush();
  eq("relay: the later call's reply settles only that call", [a.state, b.state, b.value], ["pending", "resolved", { ok: true, id: "B" }]);
  ports[0].reply({ reqId: ma.reqId, ok: true, formats: [] });
  await flush();
  eq("relay: the earlier call gets its own reply, without reqId", [a.state, a.value], ["resolved", { ok: true, formats: [] }]);
  const timersBefore = timers.size;
  ports[0].reply({ reqId: 9999, ok: true });
  ports[0].reply({ ok: true });
  await flush();
  eq("relay: a reply for nobody is ignored", [ports[0].disconnected, timers.size, r.relay?.waiting.size], [false, timersBefore, 0]);

  // idle close only when nothing is in flight
  const c = track(r.relayCall({ cmd: "ping" }));
  await advance(29000);
  const d = track(r.relayCall({ cmd: "formats" }));
  ports[0].reply({ reqId: ports[0].sent[2].reqId, ok: true });
  await advance(31000);
  eq("relay: a call in flight keeps the port open past the idle time", [c.state, d.state, ports[0].disconnected], ["resolved", "pending", false]);
  ports[0].reply({ reqId: ports[0].sent[3].reqId, ok: true });
  await advance(29999);
  eq("relay: still open just before 30 s of quiet", ports[0].disconnected, false);
  await advance(1);
  eq("relay: closed after 30 s with nothing in flight", [ports[0].disconnected, r.relay], [true, null]);
  eq("relay: no timers left after the idle close", timers.size, 0);

  // deadlines: error, late reply dropped, two in a row close the port, next call opens a new one
  const e = track(r.relayCall({ cmd: "add" }));
  eq("relay: a call after the idle close opens a new port", ports.length, 2);
  await advance(30000);
  eq("relay: a fast command fails after 30 s", [e.state, e.error], ["rejected", "EDM did not answer within 30 s"]);
  ports[1].reply({ reqId: ports[1].sent[0].reqId, ok: true });
  await flush();
  eq("relay: a late reply is dropped", e.state, "rejected");
  const f = track(r.relayCall({ cmd: "formats" }));
  await advance(149999);
  eq("relay: a slow command is still waiting before 150 s", f.state, "pending");
  ports[1].reply({ reqId: ports[1].sent[1].reqId, ok: true });
  await flush();
  eq("relay: a reply in time resets the missed count", [f.state, ports[1].disconnected], ["resolved", false]);
  const g = track(r.relayCall({ cmd: "add" }));
  await advance(30000);
  eq("relay: one missed deadline keeps the port", [g.state, ports[1].disconnected], ["rejected", false]);
  const h = track(r.relayCall({ cmd: "add" }));
  const h2 = track(r.relayCall({ cmd: "formats" }));
  await advance(30000);
  eq("relay: a second missed deadline in a row closes the port and fails what it still owed",
    [h.state, ports[1].disconnected, r.relay, h2.state, h2.error], ["rejected", true, null, "rejected", "EDM stopped answering"]);
  eq("relay: no timers left after the stuck relay is closed", timers.size, 0);
  const i = track(r.relayCall({ cmd: "ping" }));
  eq("relay: the next call opens a new port", ports.length, 3);
  ports[2].reply({ reqId: ports[2].sent[0].reqId, ok: true });
  await flush();
  eq("relay: and is answered on it", i.state, "resolved");

  // disconnect fails every waiting call
  const j = track(r.relayCall({ cmd: "formats" }));
  const k = track(r.relayCall({ cmd: "add" }));
  ports[2].drop("Native host has exited.");
  await flush();
  eq("relay: a disconnect fails all waiting calls with its reason", [j.state, j.error, k.state, k.error], ["rejected", "Native host has exited.", "rejected", "Native host has exited."]);
  eq("relay: after a disconnect no timers are left and the relay is forgotten", [timers.size, r.relay], [0, null]);
  const l = track(r.relayCall({ cmd: "ping" }));
  eq("relay: the call after a disconnect opens a new port", ports.length, 4);

  // a postMessage that throws
  const p4 = ports[3];
  p4.throwOnPost = new Error("Attempting to use a disconnected port object");
  const m = track(r.relayCall({ cmd: "add" }));
  await flush();
  eq("relay: a throwing postMessage fails the call and everything waiting on the port",
    [m.state, m.error, l.state, l.error], ["rejected", "Attempting to use a disconnected port object", "rejected", "Attempting to use a disconnected port object"]);
  eq("relay: the broken port is closed, not left holding the relay open", [p4.disconnected, r.relay, timers.size], [true, null, 0]);
  const n = track(r.relayCall({ cmd: "ping" }));
  eq("relay: the next call opens a new port", ports.length, 5);
  ports[4].reply({ reqId: ports[4].sent[0].reqId, ok: true });
  await flush();
  eq("relay: and works", n.state, "resolved");

  // a stream's quality list runs yt-dlp and reads the playlist: it gets the slow deadline
  const s1 = track(r.relayCall({ cmd: "streams" }));
  await advance(149999);
  eq("relay: a stream's quality list is still waiting before 150 s", s1.state, "pending");
  ports[4].reply({ reqId: ports[4].sent[1].reqId, ok: true });
  await flush();
  eq("relay: and gets its answer", s1.state, "resolved");

  // a download from a page runs yt-dlp too
  for (const cmd of ["addPage", "addFormat"]) {
    const x = track(r.relayCall({ cmd }));
    await advance(30001);
    eq(`relay: ${cmd} is still waiting after the fast deadline`, x.state, "pending");
    ports[4].reply({ reqId: ports[4].sent.at(-1).reqId, ok: true });
    await flush();
  }

}

// ---- capture: holding a Chrome download while EDM decides
{
  const { advance, setTimeout: fakeSetTimeout, clearTimeout: fakeClearTimeout } = fakeClock();
  const c2 = loadBackground(inert(), { setTimeout: fakeSetTimeout, clearTimeout: fakeClearTimeout }).ctx;
  await flush(); // the start-up refreshUi
  async function decideWith(answer) {
    const log = [];
    let settle;
    c2.tryCapture = () => new Promise((res, rej) => { settle = { res, rej }; });
    c2.dropBrowserCopy = async (id) => log.push("drop " + id);
    c2.setUi = (on) => log.push(on ? "ui shown" : "ui hidden");
    c2.showUiBriefly = () => log.push("ui shown briefly");
    c2.decide({ id: 3, url: "https://h/f.zip" }, () => log.push("browser goes on"));
    await answer(settle, log);
    return log;
  }
  eq("capture: EDM takes it, so the browser's copy is dropped and its UI stays hidden",
    await decideWith(async (s) => { s.res(true); await flush(); }), ["ui hidden", "drop 3"]);
  eq("capture: EDM says no, so the browser goes on with its UI shown for a moment",
    await decideWith(async (s) => { s.res(false); await flush(); }), ["ui shown briefly", "browser goes on"]);
  eq("capture: EDM fails, so the browser goes on",
    await decideWith(async (s) => { s.rej(new Error("x")); await flush(); }), ["ui shown briefly", "browser goes on"]);
  let held;
  eq("capture: no answer within 8 s lets the browser go on",
    await decideWith(async (s, log) => { await advance(7999); held = [...log]; await advance(1); }), ["ui shown briefly", "browser goes on"]);
  eq("capture: the download is still held just before 8 s", held, []);
  eq("capture: EDM taking it after the browser was let go still drops the browser's copy, once",
    await decideWith(async (s) => { await advance(8000); s.res(true); await flush(); }), ["ui shown briefly", "browser goes on", "drop 3"]);
  eq("capture: a late no after the timeout changes nothing",
    await decideWith(async (s) => { await advance(8000); s.res(false); await flush(); }), ["ui shown briefly", "browser goes on"]);
}

// ---- capture: the auto-capture setting, saved by the popup, shows or hides the browser's download UI
{
  let onChanged, autoCapture = true;
  const ui = [];
  const chrome = inert({
    storage: inert({ onChanged: { addListener: (f) => { onChanged = f; } }, local: inert({ get: async (d) => ({ ...d, autoCapture, edmOk: true }) }) }),
    downloads: inert({ setUiOptions: async (o) => { ui.push(o.enabled); } }),
  });
  loadBackground(chrome);
  const change = async (c, area = "local") => { ui.length = 0; onChanged(c, area); await flush(); return [...ui]; };
  await flush(); // the start-up refreshUi
  autoCapture = false;
  eq("capture: switching auto-capture off shows the browser's download UI", await change({ autoCapture: { newValue: false } }), [true]);
  autoCapture = true;
  eq("capture: switching auto-capture on hides it while EDM is reachable", await change({ autoCapture: { newValue: true } }), [false]);
  autoCapture = false;
  eq("capture: other settings leave the download UI alone", await change({ overlayPos: { newValue: "bl" } }), []);
  eq("capture: a change outside local storage leaves the download UI alone", await change({ autoCapture: { newValue: false } }, "sync"), []);
}

// ---- edm(): what each command sends to EDM
{
  const sent = [];
  let answer = () => ({ ok: true });
  const port = () => {
    const p = {
      onMessage: { addListener: (f) => { p.f = f; } }, onDisconnect: { addListener() {} }, disconnect() {},
      postMessage(m) { if (m.cmd !== "log") sent.push(m); Promise.resolve().then(() => p.f({ reqId: m.reqId, ...answer(m) })); },
    };
    return p;
  };
  const chrome = inert({
    runtime: inert({ connectNative: port }),
    tabs: inert({ get: async (id) => ({ url: "https://site/page", id }) }),
    storage: inert({ local: inert({ get: async (d) => d }) }),
    cookies: inert({ getAll: async () => [{ name: "s", value: "1", domain: "cdn", path: "/" }] }),
  });
  const { ctx } = loadBackground(chrome);
  const strip = ({ reqId, ...m }) => m;
  await ctx.edm("add", "https://cdn/v.mp4", 4, { quality: 720 });
  eq("edm: add carries the tab's page as referrer and the browser's cookies",
    strip(sent.pop()), { cmd: "add", url: "https://cdn/v.mp4", referrer: "https://site/page", userAgent: "UA", cookie: "s=1", quality: 720 });
  await ctx.edm("streams", "https://cdn/master.m3u8", 4);
  eq("edm: streams carries the browser context",
    strip(sent.pop()), { cmd: "streams", url: "https://cdn/master.m3u8", referrer: "https://site/page", userAgent: "UA", cookie: "s=1" });
  await ctx.edm("formats", "https://vimeo.com/1", 4, { audioTags: null });
  eq("edm: formats carries the track it was given, without browser cookies",
    strip(sent.pop()), { cmd: "formats", url: "https://vimeo.com/1", audioTags: null });
  answer = (m) => (m.cookies ? { ok: true } : { ok: false, needLogin: true });
  sent.length = 0;
  const r = await ctx.edm("addPage", "https://vimeo.com/1", 4);
  eq("edm: a page that needs a login is asked again with the login session", [r.ok, sent.length, !!sent[0].cookies, sent[1].cookies?.startsWith("# Netscape")], [true, 2, false, true]);
}

// ---- the message router and the context menu, with a host that answers every message (unsized: a page sent without a quality
// lists no video size)
{
  const sent = [];
  let unsized = false;
  let onMessage, onMenu;
  const port = () => {
    const p = {
      onMessage: { addListener: (f) => { p.f = f; } }, onDisconnect: { addListener() {} }, disconnect() {},
      postMessage(m) {
        if (m.cmd !== "log") sent.push(m);
        const reply = unsized && m.cmd === "addPage" && m.quality === undefined ? { ok: false, qualityUnknown: true, error: "no sizes" } : { ok: true, title: "T" };
        Promise.resolve().then(() => p.f({ reqId: m.reqId, ...reply }));
      },
    };
    return p;
  };
  const tabUrls = { 4: "https://example.com/page", 5: "https://cdn.example.com/clip.mp4", 6: "https://www.youtube.com/watch?v=abc" };
  const session = {}, toasts = [], stored = {};
  let failSave = false, badgeFails = false;
  const chrome = inert({
    runtime: inert({ connectNative: port, getURL: () => "chrome-extension://me/", onMessage: { addListener: (f) => { onMessage = f; } } }),
    contextMenus: inert({ onClicked: { addListener: (f) => { onMenu = f; } } }),
    tabs: inert({ get: async (id) => ({ url: tabUrls[id], id }), sendMessage: async (id, m) => { toasts.push([id, m.text]); } }),
    action: inert({ setBadgeText: async () => { if (badgeFails) throw new Error("No tab with id"); }, setBadgeBackgroundColor: async () => { if (badgeFails) throw new Error("No tab with id"); } }),
    storage: inert({
      local: inert({ get: async (d) => ({ ...d, ...Object.fromEntries(Object.keys(d).filter((k) => k in stored).map((k) => [k, stored[k]])) }) }),
      session: inert({ get: async (k) => (typeof k === "string" ? { [k]: structuredClone(session[k]) } : k), set: async (o) => { if (failSave) throw new Error("QUOTA_BYTES quota exceeded"); Object.assign(session, o); }, remove: async (k) => { delete session[k]; } }),
    }),
    cookies: inert({ getAll: async () => [] }),
  });
  const { ctx } = loadBackground(chrome);
  const popup = { url: "chrome-extension://me/popup.html" };
  const ask = (msg, sender = popup) => new Promise((res) => onMessage(msg, sender, res));
  // what one action sent to the host, nothing else: the router's reply comes after its sends; the menu handler does not wait
  // for the host, so its sends are waited for, then a moment more for any extra one
  const shape = () => sent.map((m) => ({ cmd: m.cmd, url: m.url }));
  const sends = async (p) => { sent.length = 0; await p; return shape(); };
  const menu = async (...a) => {
    sent.length = 0;
    onMenu(...a);
    for (let i = 0; i < 100 && !sent.length; i++) await new Promise((r) => setTimeout(r, 5));
    await new Promise((r) => setTimeout(r, 20));
    return shape();
  };
  const drive = "https://drive.google.com/file/d/abc123/view";
  const driveLink = "https://drive.usercontent.google.com/download?id=abc123&export=download&confirm=t";

  eq("router: an unknown message is refused", (await ask({ type: "nope" })).ok, false);
  eq("router: a message named after an object property is refused", (await ask({ type: "toString" })).ok, false);
  eq("router: formats on a non-video page says notVideo", await ask({ type: "formats", pageUrl: "https://example.com/", tabId: 4 }), { ok: false, notVideo: true });

  eq("router: downloadBest on a Drive page sends the file link", await sends(ask({ type: "downloadBest", pageUrl: drive, hint: "", tabId: 4 })), [{ cmd: "add", url: driveLink }]);
  eq("router: downloadBest on a video page goes to the extractor", await sends(ask({ type: "downloadBest", pageUrl: "https://x.com/u/status/1", hint: "", tabId: 4 })), [{ cmd: "addPage", url: "https://x.com/u/status/1" }]);
  eq("router: a tab showing a media file downloads that file", await sends(ask({ type: "downloadBest", pageUrl: tabUrls[5], hint: "", tabId: 5 })), [{ cmd: "add", url: tabUrls[5] }]);

  const page4 = { tab: { id: 4 }, url: "https://example.com/page" };
  eq("router: a source the tab never loaded is not sent; the extractor is asked about the tab", await sends(ask({ type: "downloadBest", pageUrl: "https://example.com/page", hint: "https://evil.example/x.bin" }, page4)), [{ cmd: "addPage", url: "https://example.com/page" }]);
  await ask({ type: "pageSource", url: "https://cdn.example.com/v.mp4" }, page4);
  eq("router: the player's source, once reported by the page, is sent", await sends(ask({ type: "downloadBest", pageUrl: "https://example.com/page", hint: "https://cdn.example.com/v.mp4" }, page4)), [{ cmd: "add", url: "https://cdn.example.com/v.mp4" }]);
  const quality = async (p) => { sent.length = 0; await p; return sent.map((m) => [m.cmd, m.url, m.quality]); };
  eq("router: downloadDirect sends the page without a quality (EDM's default applies)", await quality(ask({ type: "downloadDirect", pageUrl: "https://x.com/u/status/1", hint: "", tabId: 4 })), [["addPage", "https://x.com/u/status/1", undefined]]);
  eq("router: downloadDirect sends a detected source without a quality", await quality(ask({ type: "downloadDirect", pageUrl: "https://example.com/page", hint: "https://cdn.example.com/v.mp4" }, page4)), [["add", "https://cdn.example.com/v.mp4", undefined]]);
  unsized = true;
  sent.length = 0;
  const direct = await ask({ type: "downloadDirect", pageUrl: "https://x.com/u/status/1", hint: "", tabId: 4 });
  eq("router: downloadDirect answers qualityUnknown for a page that lists no video size", [sent.length, direct.qualityUnknown], [1, true]);
  eq("router: downloadBest takes a page that lists no video size at its best", await quality(ask({ type: "downloadBest", pageUrl: "https://x.com/u/status/1", hint: "", tabId: 4 })),
    [["addPage", "https://x.com/u/status/1", undefined], ["addPage", "https://x.com/u/status/1", 0]]);
  unsized = false;
  await ask({ type: "pageSource", url: "https://cdn.example.com/other.mp4", tabId: 5 }, page4);
  eq("router: a content script reports sources only for its own tab", [!!session.t4?.["https://cdn.example.com/other.mp4"], session.t5], [true, undefined]);

  eq("context menu: a Drive link sends the file link", await menu({ linkUrl: drive }, { id: 4, url: "https://example.com/" }), [{ cmd: "add", url: driveLink }]);
  eq("context menu: on a Drive page sends the file link", await menu({ pageUrl: drive }, { id: 4, url: drive }), [{ cmd: "add", url: driveLink }]);
  eq("context menu: a video link goes to the extractor", await menu({ linkUrl: "https://www.youtube.com/watch?v=abc" }, { id: 4, url: "https://example.com/" }), [{ cmd: "addPage", url: "https://www.youtube.com/watch?v=abc" }]);
  eq("context menu: a plain link is a plain download", await menu({ linkUrl: "https://h/f.zip" }, { id: 4, url: "https://example.com/" }), [{ cmd: "add", url: "https://h/f.zip" }]);
  eq("context menu: a YouTube player with a blob source goes to the extractor, not the page as a file",
    await menu({ srcUrl: "blob:https://www.youtube.com/1", pageUrl: tabUrls[6] }, { id: 6, url: tabUrls[6] }), [{ cmd: "addPage", url: tabUrls[6] }]);
  eq("context menu: a video page in a frame goes to the extractor",
    await menu({ pageUrl: "https://example.com/", frameUrl: "https://www.youtube.com/embed/xyz" }, { id: 4, url: "https://example.com/" }), [{ cmd: "addPage", url: "https://www.youtube.com/watch?v=xyz" }]);
  eq("context menu: an http(s) media source is downloaded as it is", await menu({ srcUrl: "https://cdn/v.mp4", pageUrl: tabUrls[6] }, { id: 6, url: tabUrls[6] }), [{ cmd: "add", url: "https://cdn/v.mp4" }]);
  eq("context menu: a page with nothing detected is downloaded as it is", await menu({ pageUrl: "https://example.com/doc.pdf" }, { id: 9, url: "https://example.com/doc.pdf" }), [{ cmd: "add", url: "https://example.com/doc.pdf" }]);
  eq("context menu: the outcome is shown on the page", toasts.at(-1), [9, "✓ Sent to EDM: T"]);

  // a failure on the way never leaves a caller without an answer, and never stops the detections
  const unhandled = [];
  const onUnhandled = (e) => unhandled.push(String(e?.message || e));
  process.on("unhandledRejection", onUnhandled);
  const realList = ctx.list;
  ctx.list = async () => { throw new Error("storage gone"); };
  eq("router: a handler that fails still answers, with its error", await ask({ type: "downloadBest", pageUrl: "https://example.com/page", hint: "", tabId: 4 }), { ok: false, error: "storage gone" });
  ctx.list = realList;
  failSave = true;
  await ask({ type: "pageSource", url: "https://cdn.example.com/lost.mp4" }, page4);
  failSave = false;
  await ask({ type: "pageSource", url: "https://cdn.example.com/kept.mp4" }, page4);
  const kept = await ctx.list(4);
  eq("detections: a save that failed does not stop the next one", [kept.some((i) => i.url.endsWith("lost.mp4")), kept.some((i) => i.url.endsWith("kept.mp4"))], [false, true]);
  badgeFails = true;
  await ask({ type: "pageSource", url: "https://cdn.example.com/closed.mp4" }, page4);
  badgeFails = false;
  await new Promise((r) => setTimeout(r, 10));
  eq("detections: a tab gone before its badge is set is no unhandled rejection", unhandled, []);
  process.off("unhandledRejection", onUnhandled);

  delete session.t4;
  for (let i = 0; i < 205; i++) await ask({ type: "pageSource", url: `https://cdn.example.com/many/${i}.mp4` }, page4);
  const many = await ctx.list(4);
  eq("detections: a tab keeps the newest 200", [many.length, many.some((i) => i.url.endsWith("/4.mp4")), many.some((i) => i.url.endsWith("/5.mp4"))], [200, false, true]);
}

// ---- the quality menu through the router: a row's id is all a caller sends back, whether the popup or the page button asks
{
  let onMessage, onUpdated, onRemoved;
  const chrome = inert({
    runtime: inert({ getURL: () => "chrome-extension://me/", onMessage: { addListener: (f) => { onMessage = f; } } }),
    storage: inert({ local: inert({ get: async (d) => d }) }),
    tabs: inert({ onUpdated: { addListener: (f) => { onUpdated = f; } }, onRemoved: { addListener: (f) => { onRemoved = f; } } }),
  });
  const { ctx } = loadBackground(chrome);
  const popup = { url: "chrome-extension://me/popup.html" }, page = { tab: { id: 7 }, url: "https://site/" };
  const ask = (msg, sender) => new Promise((res) => onMessage(msg, sender, res));
  const calls = [], listed = [];
  let streamsEngine;
  ctx.edm = async (cmd, url, tabId, extra = {}) => {
    calls.push({ cmd, url, tabId, extra });
    if (cmd === "streams") return url === "https://cdn/master.m3u8" ? { ok: true, engine: streamsEngine, items: [{ id: "1080", label: "1080p", audio: false }] } : { ok: false, error: "no choices" };
    if (cmd === "formats") return { ok: true, title: "T", items: [{ id: "137+140", label: "1080p", audio: false }] };
    return { ok: true, id: "j1" };
  };
  ctx.list = async (tabId) => {
    listed.push(tabId);
    return [
      { kind: "hls", url: "https://cdn/variant.m3u8", t: 3 },
      { kind: "file", url: "https://cdn/a.mp4", t: 2, size: 5e6 },
      { kind: "hls", url: "https://cdn/master.m3u8", t: 1 },
    ];
  };
  const cmds = () => calls.map((c) => [c.cmd, c.url]);

  const m = await ask({ type: "formats", pageUrl: "https://site/watch", tabId: 7 }, popup);
  eq("menu: the newest playlist is asked first, and a playlist without choices is skipped", cmds(), [["streams", "https://cdn/variant.m3u8"], ["streams", "https://cdn/master.m3u8"]]);
  eq("menu: the routing stays out of the answer", [m.ok, m.items[0].label, "source" in m, "engine" in m], [true, "1080p", false, false]);
  for (const [who, sender] of [["popup", popup], ["page button", page]]) {
    calls.length = 0;
    const d = await ask({ type: "downloadFormat", tabId: 7, choice: m.items[0].id }, sender);
    eq(`menu: a stream row picked in the ${who} goes to EDM as its height of the playlist`, [d.ok, calls[0]?.cmd, calls[0]?.url, calls[0]?.extra], [true, "add", "https://cdn/master.m3u8", { quality: 1080 }]);
  }

  // kept menus
  calls.length = 0;
  await ask({ type: "formats", pageUrl: "https://site/watch" }, page);
  eq("menu: the page button gets the menu the popup already built for its tab", calls.length, 0);

  streamsEngine = "ytdlp";
  const y = await ask({ type: "formats", pageUrl: "https://site/watch", fresh: true }, page);
  calls.length = 0;
  await ask({ type: "downloadFormat", choice: y.items[0].id }, page);
  eq("menu: a row yt-dlp listed for the playlist goes back as a format of the playlist address", calls.map((c) => [c.cmd, c.url, c.extra.formatId]), [["addFormat", "https://cdn/master.m3u8", "1080"]]);

  calls.length = 0;
  const v = await ask({ type: "formats", pageUrl: "https://www.youtube.com/watch?v=abc&t=5", tabId: 7 }, popup);
  await ask({ type: "formats", pageUrl: "https://www.youtube.com/watch?v=abc" }, page);
  eq("menu: a video page's menu is built once for every address of that video", cmds(), [["formats", "https://www.youtube.com/watch?v=abc"]]);
  calls.length = 0;
  await ask({ type: "downloadFormat", tabId: 7, choice: v.items[0].id }, popup);
  eq("menu: a video page's row goes back as a format of that page", calls.map((c) => [c.cmd, c.url, c.extra.formatId]), [["addFormat", "https://www.youtube.com/watch?v=abc", "137+140"]]);

  // a content script speaks for its own tab
  listed.length = 0;
  await ask({ type: "formats", pageUrl: "https://other/watch", tabId: 9 }, page);
  calls.length = 0;
  await ask({ type: "downloadFormat", tabId: 9, choice: m.items[0].id }, page);
  eq("menu: a content script that names another tab is held to its own", [listed, calls[0]?.tabId], [[7, 7], 7]);

  calls.length = 0;
  const forged = JSON.stringify({ source: "https://evil/x.m3u8", id: "720" });
  eq("menu: a playlist the tab never loaded is refused", [(await ask({ type: "downloadFormat", choice: forged }, page)).ok, calls.length], [false, 0]);
  eq("menu: a choice that is not a menu row is refused", (await ask({ type: "downloadFormat", choice: "137" }, page)).ok, false);
  const forgedPage = JSON.stringify({ page: "https://evil/x", id: "18" });
  eq("menu: a page that is no video page is refused", [(await ask({ type: "downloadFormat", choice: forgedPage }, page)).ok, calls.length], [false, 0]);

  // a page that goes away takes its stream menus along; a video page's menu is not the tab's and stays
  for (const [what, leave] of [["navigates", () => onUpdated(7, { status: "loading", url: "https://site/watch" })], ["closes", () => onRemoved(7)]]) {
    await ask({ type: "formats", pageUrl: "https://site/watch", tabId: 7 }, popup);
    await ask({ type: "formats", pageUrl: "https://www.youtube.com/watch?v=abc", tabId: 7 }, popup);
    leave();
    calls.length = 0;
    await ask({ type: "formats", pageUrl: "https://site/watch", tabId: 7 }, popup);
    await ask({ type: "formats", pageUrl: "https://www.youtube.com/watch?v=abc", tabId: 7 }, popup);
    eq(`menu: when the tab ${what}, its stream menu is built again and the video page's is kept`, cmds(), [["streams", "https://cdn/variant.m3u8"], ["streams", "https://cdn/master.m3u8"]]);
  }
  calls.length = 0;
  onUpdated(7, { status: "complete" });
  await ask({ type: "formats", pageUrl: "https://site/watch", tabId: 7 }, popup);
  eq("menu: a tab update that is no navigation keeps its stream menu", calls.length, 0);

  ctx.list = async () => [{ kind: "file", url: "https://cdn/a.mp4", t: 2, size: 5e6 }];
  eq("menu: no playlist on the page means no menu", await ask({ type: "formats", pageUrl: "https://site/watch", tabId: 7, fresh: true }, popup), { ok: false, notVideo: true });
}

// ---- kept quality menus: how long they are kept, one build shared while it runs, and the player's audio track as part of the key
{
  const clock = fakeClock();
  let onMessage, ytAudio = "original", track = "acont=original:lang=en";
  const chrome = inert({
    runtime: inert({ getURL: () => "chrome-extension://me/", onMessage: { addListener: (f) => { onMessage = f; } } }),
    storage: inert({ local: inert({ get: async (d) => ({ ...d, ytAudio }) }) }),
    scripting: inert({ executeScript: async () => [{ result: { tags: track } }] }),
  });
  const { ctx } = loadBackground(chrome, { Date: clock.Date });
  const popup = { url: "chrome-extension://me/popup.html" };
  const ask = (pageUrl) => new Promise((res) => onMessage({ type: "formats", pageUrl, tabId: 7 }, popup, res));
  const built = [];
  let answer = { ok: true, items: [{ id: "18", label: "360p" }] }, gate = null, throws = false;
  ctx.edm = async (cmd, url, tabId, extra) => { built.push([url, extra.audioTags]); if (gate) await gate; if (throws) throw new Error("boom"); return answer; };
  const builds = async (pageUrl) => { built.length = 0; await ask(pageUrl); return built.length; };

  eq("kept menus: the first ask builds the menu", await builds("https://vimeo.com/1"), 1);
  await clock.advance(8 * 60 * 1000 - 1000);
  eq("kept menus: a menu is kept for 8 minutes", await builds("https://vimeo.com/1"), 0);
  await clock.advance(2000);
  eq("kept menus: and built again after that", await builds("https://vimeo.com/1"), 1);

  answer = { ok: false, error: "no player request yet" };
  await builds("https://vimeo.com/2");
  await clock.advance(14000);
  eq("kept menus: a failed menu is kept for 15 s", await builds("https://vimeo.com/2"), 0);
  await clock.advance(2000);
  eq("kept menus: and asked again after that", await builds("https://vimeo.com/2"), 1);
  throws = true;
  eq("kept menus: a build that throws answers with its error", await ask("https://vimeo.com/4"), { ok: false, error: "boom" });
  throws = false;
  await clock.advance(16000);
  eq("kept menus: and is kept like a failed menu, not for 8 minutes", await builds("https://vimeo.com/4"), 1);
  answer = { ok: true, items: [{ id: "18", label: "360p" }] };

  built.length = 0;
  let open;
  gate = new Promise((r) => { open = r; });
  const first = ask("https://vimeo.com/3"), second = ask("https://vimeo.com/3");
  await flush();
  open(); gate = null;
  const [r1, r2] = await Promise.all([first, second]);
  eq("kept menus: a second ask while the menu is being built waits for that build", [built.length, r1.ok, r2.ok, r1.items[0].id === r2.items[0].id], [1, true, true, true]);

  ytAudio = "player";
  const yt = "https://www.youtube.com/watch?v=abc";
  eq("kept menus: the player's track goes to EDM with the menu request", [await builds(yt), built[0]?.[1]], [1, track]);
  eq("kept menus: the same track reuses the menu", await builds(yt), 0);
  track = "acont=dubbed-auto:lang=fr";
  eq("kept menus: another track in the player builds a new menu", [await builds(yt), built[0]?.[1]], [1, track]);
}

// ---- edm(): toasts. A menu is asked for before anything is clicked, so it stays quiet; a download says what went wrong
{
  const toasts = [];
  let answer = () => ({ ok: true });
  let scriptResult = { err: "no player" };
  const port = () => {
    const p = {
      onMessage: { addListener: (f) => { p.f = f; } }, onDisconnect: { addListener() {} }, disconnect() {},
      postMessage(m) { Promise.resolve().then(() => p.f({ reqId: m.reqId, ...answer(m) })); },
    };
    return p;
  };
  const chrome = inert({
    runtime: inert({ connectNative: port }),
    tabs: inert({ get: async (id) => ({ url: "https://www.youtube.com/watch?v=abc", id }), sendMessage: async (tabId, m) => { toasts.push(m.text); } }),
    storage: inert({ local: inert({ get: async (d) => ({ ...d, ytAudio: "player" }) }) }),
    scripting: inert({ executeScript: async () => [{ result: scriptResult }] }),
  });
  const { ctx } = loadBackground(chrome);
  const yt = "https://www.youtube.com/watch?v=abc";
  const toastsOf = async (p) => { toasts.length = 0; await p; await flush(); return [...toasts]; };
  eq("edm: a menu request says nothing when the player's track cannot be read", await toastsOf(ctx.edm("formats", yt, 4)), []);
  eq("edm: a download says nothing when the page has no player for the video (YouTube home)", await toastsOf(ctx.edm("addPage", yt, 4)), []);
  scriptResult = { err: "unreadable track id" };
  eq("edm: a download says it uses the original track", await toastsOf(ctx.edm("addPage", yt, 4)),
    ["Could not detect the audio track selected in the player; using the original track."]);
  answer = (m) => (m.cmd === "addFormat" ? { ok: true, warning: "Subtitles were not available." } : { ok: true });
  eq("edm: EDM's warning about a download is shown on the page",
    await toastsOf(ctx.edm("addFormat", "https://vimeo.com/1", 4, { formatId: "18" })), ["Subtitles were not available."]);
}

// ---- native(): a host Chrome cannot start is tried once more before the registration is blamed; warmRelay starts the relay
{
  const clock = fakeClock();
  let lastError, failWith = [];
  const opened = [];
  const port = () => {
    const p = {
      onMessage: { addListener: (f) => { p.f = f; } }, onDisconnect: { addListener: (f) => { p.d = f; } }, disconnect() {},
      postMessage(m) {
        if (m.cmd === "log") { Promise.resolve().then(() => p.f({ reqId: m.reqId, ok: true })); return; }
        opened.push(m.cmd);
        const err = failWith.shift();
        Promise.resolve().then(() => { if (err) { lastError = { message: err }; p.d(p); lastError = undefined; } else p.f({ reqId: m.reqId, ok: true }); });
      },
    };
    return p;
  };
  const runtime = inert({ connectNative: port, get lastError() { return lastError; } });
  const { ctx } = loadBackground(inert({ runtime }), { setTimeout: clock.setTimeout, clearTimeout: clock.clearTimeout });
  const run = async (errors) => {
    opened.length = 0; failWith = [...errors];
    let done = false;
    const p = ctx.native({ cmd: "add", url: "https://h/f.zip" }).finally(() => { done = true; });
    for (let i = 0; i < 10 && !done; i++) await clock.advance(500); // well under the relay's 30 s deadline
    return p;
  };
  const notFound = "Specified native messaging host not found.";
  const r1 = await run([notFound]);
  eq("native: a host not found is tried again after a moment, and the second try counts", [r1.ok, opened.length], [true, 2]);
  const r2 = await run([notFound, notFound]);
  eq("native: not found twice means EDM is not registered", [r2.ok, r2.error, opened.length], [false, "EDM is not registered with this browser. Open EDM, then Settings > Advanced > Register.", 2]);
  const r3 = await run(["Native host has exited."]);
  eq("native: any other failure is reported as it is, without a retry", [r3.ok, r3.error, opened.length], [false, "Native host has exited.", 1]);

  opened.length = 0;
  ctx.warmRelay();
  await flush();
  eq("warm: with no relay running, a ping starts one", opened, ["ping"]);
  ctx.warmRelay();
  await flush();
  eq("warm: with the relay running, nothing more is sent", opened, ["ping"]);
}

// ---- callerTab: who a message speaks for
{
  const { ctx } = loadBackground(inert({ runtime: inert({ getURL: () => "chrome-extension://me/" }) }));
  const ext = { url: "chrome-extension://me/popup.html" };
  eq("callerTab: the popup speaks for the tab it names", ctx.callerTab(ext, { tabId: 3 }), 3);
  eq("callerTab: the popup naming no tab speaks for none", [ctx.callerTab(ext, {}), ctx.callerTab(ext, { tabId: "3" })], [-1, -1]);
  eq("callerTab: a content script speaks for its own tab", ctx.callerTab({ tab: { id: 8 }, url: "https://site/" }, { tabId: 3 }), 8);
  eq("callerTab: a sender with no tab that is not an extension page speaks for none", ctx.callerTab({ url: "https://site/" }, { tabId: 3 }), -1);
  eq("callerTab: another extension's page speaks for none", ctx.callerTab({ url: "chrome-extension://other/x.html" }, { tabId: 3 }), -1);
}

// ---- popup.js: the quality list is asked for on every open, and afresh after a failed one
{
  const el = () => ({ hidden: true, disabled: false, textContent: "", innerHTML: "", title: "", value: "", checked: false, dataset: {},
    classList: { toggle() {} }, append() {}, querySelectorAll: () => [] });
  const els = {};
  const document = { getElementById: (id) => (els[id] ??= el()), createElement: () => el(), querySelectorAll: () => [] };
  const asked = [];
  let answer = { ok: true, items: [{ id: "x", label: "720p" }] }, directAnswer = { ok: true, title: "T" };
  const tab = { id: 3, url: "https://vimeo.com/1" };
  const chrome = inert({
    tabs: inert({ query: async () => [tab], get: async () => tab }),
    storage: inert({ local: inert({ get: async (d) => d, set: async () => {} }) }),
    runtime: inert({ sendMessage: async (m) => { asked.push(m); return m.type === "formats" ? answer : m.type === "downloadDirect" ? directAnswer : { ok: true }; } }),
  });
  const ctx = vm.createContext({ chrome, document, console: { log() {} }, URL, setTimeout, Promise });
  vm.runInContext(read("common.js"), ctx, { filename: "common.js" });
  vm.runInContext(read("popup.js"), ctx, { filename: "popup.js" });
  await new Promise((r) => setTimeout(r, 10));
  const press = async (e = {}) => { asked.length = 0; await els.page.onclick(e); return asked.map((m) => [m.type, m.fresh]); };
  eq("popup: opening asks for the tab's quality list", asked.map((m) => [m.type, m.pageUrl, m.tabId, m.fresh]), [["formats", tab.url, 3, false]]);
  eq("popup: a press asks for the list", await press(), [["formats", false]]);
  eq("popup: the list is shown", els.menu.hidden, false);
  eq("popup: a press on an open list closes it without asking", [await press(), els.menu.hidden], [[], true]);
  eq("popup: the next press asks again", await press(), [["formats", false]]);
  await press(); // closes
  answer = { ok: false, error: "boom" };
  eq("popup: a failed list shows the error", [await press(), els.menu.hidden, els.err.textContent], [[["formats", false]], true, "boom"]);
  answer = { ok: true, items: [{ id: "x", label: "720p" }] };
  eq("popup: after a failed list the next press asks afresh", await press(), [["formats", true]]);
  await press(); // closes
  eq("popup: after a good list it no longer does", await press(), [["formats", false]]);
  await press(); // closes

  eq("popup: Shift+click with the menu chosen downloads directly", [await press({ shiftKey: true }), els.menu.hidden], [[["downloadDirect", undefined]], true]);
  els.action.value = "direct";
  eq("popup: Download directly sends the page without the menu", [await press(), els.menu.hidden], [[["downloadDirect", undefined]], true]);
  eq("popup: Shift+click with Download directly chosen opens the menu", [await press({ shiftKey: true }), els.menu.hidden], [[["formats", false]], false]);
  await press(); // closes
  directAnswer = { ok: false, qualityUnknown: true, error: "no sizes" };
  eq("popup: a page that lists no video size opens the menu", [await press(), els.menu.hidden], [[["downloadDirect", undefined], ["formats", false]], false]);
}

console.log(failures === 0 ? "ALL PASS" : `${failures} FAILED`);
process.exit(failures === 0 ? 0 : 1);
