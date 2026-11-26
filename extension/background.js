// EDM background: detect media requests per tab and hand URLs to the native host, which talks to the downloader engine.
// The other background scripts (sites.js, common.js, host.js, capture.js) are loaded first: by importScripts here in Chrome's
// service worker, from background.scripts on Firefox.
if (typeof importScripts === "function") importScripts("sites.js", "common.js", "host.js", "capture.js");

const SEGMENT_EXT = /\.(ts|m4s|cmfv|cmfa|aac)(?:$|[?#])/i;
const SUBTITLE_PLAYLIST = /\/(captions?|subtitles?|text)\/|[/_.-](captions?|subtitles?)[/_.-]|\.vtt/i;
const MIN_SIZE = 100 * 1024;
// Detections kept per tab, the oldest dropped first: a long-lived page that keeps loading new addresses (live streams with
// rotating tokens) must not fill storage.session, which every detection rewrites.
const MAX_ITEMS = 200;

// MV3 service workers are killed after ~30 s idle and lose in-memory state, so detections are kept in storage.session.
// Every change to them runs in turn on one chain. A failed step is logged and does not stop the next, and the chain never
// rejects, so list() can always wait for it.
let chain = Promise.resolve();
const locked = (fn) => (chain = chain.then(fn).catch((e) => console.log("[EDM] detections:", e?.message || e)));
// A tab can close before its badge is set; that is not an error worth reporting.
function badge(tabId, text) {
  if (text) chrome.action.setBadgeBackgroundColor({ tabId, color: "#2b7de9" }).catch(() => {});
  chrome.action.setBadgeText({ tabId, text }).catch(() => {});
}
const KEY = (id) => "t" + id;
async function load(tabId) { return (await chrome.storage.session.get(KEY(tabId)))[KEY(tabId)] || {}; }
const save = (tabId, o) => chrome.storage.session.set({ [KEY(tabId)]: o });

function mediaKind(url, type) {
  type = (type || "").toLowerCase().split(";")[0].trim();
  if (type === "application/dash+xml" || /\.mpd(?:$|[?#])/i.test(url)) return "dash";
  if (type.includes("mpegurl") || /\.m3u8(?:$|[?#])/i.test(url)) return SUBTITLE_PLAYLIST.test(url) ? null : "hls"; // a captions playlist is 17 KB of text, not the video
  if (type === "video/mp2t" || SEGMENT_EXT.test(url)) return null; // HLS/DASH pieces, not whole files
  if (type.startsWith("video/") || type.startsWith("audio/")) return "file";
  if ((type === "application/octet-stream" || type === "binary/octet-stream" || type === "") && mediaFileKind(url)) return "file";
  return null;
}

function itemKey(url) {
  try {
    const u = new URL(url);
    for (const p of ["range", "bytestart", "byteend", "start", "end", "rn", "rbuf", "cmsid"]) u.searchParams.delete(p);
    u.hash = "";
    return u.toString();
  } catch { return url; }
}

chrome.webRequest.onHeadersReceived.addListener(
  (d) => {
    if (d.tabId < 0 || (d.statusCode !== 200 && d.statusCode !== 206)) return;
    if (d.method && d.method !== "GET") return;
    const type = header(d.responseHeaders, "content-type");
    const kind = mediaKind(d.url, type);
    if (!kind) return; // most responses end here, before any URL parsing
    // YouTube-style range-chunked streams: each response is a fragment of one track, useless on its own
    if (onDomain(hostOf(d.url), "googlevideo.com")) return;
    let size = -1;
    const cr = header(d.responseHeaders, "content-range");
    const m = /\/(\d+)\s*$/.exec(cr);
    if (m) size = +m[1];
    else {
      const cl = header(d.responseHeaders, "content-length");
      if (cl) size = +cl;
    }
    if (kind === "file" && size >= 0 && size < MIN_SIZE) return;
    add(d.tabId, { url: d.url, kind, size, t: Date.now() });
  },
  { urls: ["<all_urls>"], types: ["media", "xmlhttprequest", "other", "object"] },
  ["responseHeaders"] // Content-Type/Length/Range need no extraHeaders, which would route every response through the extension
);

function add(tabId, item) {
  return locked(async () => {
    const m = await load(tabId);
    const k = itemKey(item.url);
    const prev = m[k];
    if (prev) { if (item.size > prev.size) { prev.size = item.size; await save(tabId, m); } return; }
    m[k] = item;
    const keys = Object.keys(m);
    if (keys.length > MAX_ITEMS) keys.sort((a, b) => m[a].t - m[b].t).slice(0, keys.length - MAX_ITEMS).forEach((x) => delete m[x]);
    await save(tabId, m);
    badge(tabId, String(Object.keys(m).length));
  });
}

// A page that goes away takes its detections and its stream menus (a stream menu names one of the tab's playlists) with it.
chrome.tabs.onUpdated.addListener((id, info) => {
  if (info.status !== "loading" || !info.url) return;
  dropStreamMenus(id);
  locked(async () => { await chrome.storage.session.remove(KEY(id)); badge(id, ""); });
});
chrome.tabs.onRemoved.addListener((id) => { dropStreamMenus(id); locked(() => chrome.storage.session.remove(KEY(id))); });

// The tab's detections, newest first: sniffed from the tab's requests, or reported by its content script as a media element's
// source (pageSource). pageSource stores any http(s) address the content script reports, so a hostile page can place an address of
// its choosing here, for its own tab only (callerTab).
async function list(tabId) {
  await chain;
  return Object.values(await load(tabId)).sort((a, b) => b.t - a.t);
}

// The best media source detected in the tab: the one the page's player plays (hint, when detected), else the largest file, then HLS, then DASH.
async function pickBest(tabId, hint) {
  const items = await list(tabId);
  if (hint) {
    const k = itemKey(hint);
    const hit = items.find((i) => itemKey(i.url) === k);
    if (hit) return hit.url;
  }
  const files = items.filter((i) => i.kind === "file").sort((a, b) => b.size - a.size);
  if (files.length) return files[0].url;
  return (items.find((i) => i.kind === "hls") || items.find((i) => i.kind === "dash"))?.url || null;
}

// ---- downloads

// A page EDM can download as a whole: a video page, or a file page with a download link of its own.
const isPageDownload = (u) => isVideoPage(u) || !!filePageLink(u);
// Downloads a page: through the site's own link when it has one, else through the extractor.
function downloadFromPage(url, tabId) {
  const link = filePageLink(url);
  return link ? edm("add", link, tabId) : edm("addPage", pageKey(url), tabId);
}

// The popup and the page button on a page with no quality list, and with "Download directly" on: the site's own download link, else
// the best source the page shows, else the tab's own address when it is a media file or an HLS playlist, else the extractor.
// EDM takes the page or the stream at its default video quality, and a page that lists no video size then answers qualityUnknown;
// best sends quality 0, the best one.
async function downloadBest(tabId, pageUrlHint, hint, best = false) {
  elog("menu", `download without the quality menu: page ${furl(pageUrlHint)}, tab ${tabId}, ${best ? "best quality" : "EDM's default quality"}`);
  const q = best ? { quality: 0 } : {};
  const tabUrl = (await tabOf(tabId)).url || "";
  const fileLink = filePageLink(pageUrlHint, tabUrl);
  if (fileLink) return edm("add", fileLink, tabId);
  const pageUrl = pageUrlHint && isVideoPage(pageUrlHint) ? pageUrlHint : tabUrl;
  // known video sites: let the extractor resolve the real streams
  if (isVideoPage(pageUrl)) {
    const r = await edm("addPage", pageKey(pageUrl), tabId, q);
    if (r.ok || r.qualityUnknown) return r;
    const sniffed = await pickBest(tabId, hint);
    return sniffed ? edm("add", sniffed, tabId, q) : r;
  }
  const url = (await pickBest(tabId, hint)) || (mediaFileKind(tabUrl) || mediaKind(tabUrl, "") === "hls" ? tabUrl : null);
  if (url) return edm("add", url, tabId, q);
  // nothing sniffed: many other sites are supported by the extractor too
  const r = await edm("addPage", pageKey(pageUrl), tabId, q);
  return r.ok || r.qualityUnknown ? r : { ok: false, error: "no downloadable video found (" + (r.error || "extractor failed") + "). DRM-protected streams are not supported." };
}

// ---- a page no extractor knows: its HLS playlist, sniffed from the player's requests, has the quality list.
// The host reads the playlist (with the page's referrer and cookies, as the player did) and lists one row per quality (the picture's short side);
// the chosen row goes back as an add of the same playlist with that quality.
async function streamFormats(tabId) {
  const hls = (await list(tabId)).filter((i) => i.kind === "hls").slice(0, 5);
  for (const item of hls) {
    const r = await edm("streams", item.url, tabId);
    if (r.ok && r.items?.length) return { ...r, source: item.url };
  }
  return { ok: false, notVideo: true };
}

// engine "ytdlp": the host listed the choices through yt-dlp, so the chosen row is a yt-dlp format id of the playlist's address;
// otherwise it is a quality (the picture's short side) of the playlist the host read itself.
async function downloadStream(tabId, source, choice, engine) {
  // only a playlist this tab loaded: the page's script must not make EDM fetch addresses of its choosing
  if (!(await list(tabId)).some((i) => i.kind === "hls" && i.url === source)) return { ok: false, error: "The stream is no longer on the page." };
  if (engine === "ytdlp") return edm("addFormat", source, tabId, { formatId: String(choice) });
  return edm("add", source, tabId, { quality: Number(choice) || 0 });
}

// ---- the quality menu. Each row's id is the whole way back to its download: the page a row was extracted from, or the
// playlist it was read from and who listed it. The popup and the page button send that id back as it is (`choice`), and only
// this script reads it, so neither caller knows how a row is routed.
// A menu depends on the page (for a stream, the tab whose playlist it is) and the player's YouTube audio track. EDM's codec setting
// is not part of the key: after it changes, a kept menu lists the old codec until it expires.
// The callers ask on every open; one menu is built per key and kept for 8 minutes, a failed one for 15 s (the player may not have
// requested its playlist yet). fresh builds it again. Kept in memory only: after the worker restarts, the engine's own cache keeps
// a rebuild cheap.
const MENU_MS = 8 * 60 * 1000, FAILED_MENU_MS = 15000;
const menus = new Map();
async function qualityMenu(pageUrl, tabId, fresh = false) {
  const url = pageKey(pageUrl);
  const page = isVideoPage(url);
  const audio = page ? await ytAudioExtra(url, tabId, true) : {};
  const audioTags = audio.audioTags ?? null;
  const key = JSON.stringify(page ? [url, audioTags] : [tabId, url]);
  const now = Date.now();
  for (const [k, e] of menus) if (now > e.until) menus.delete(k);
  let e = menus.get(key);
  if (fresh || !e) {
    elog("menu", `${fresh ? "rebuilding" : "building"} the quality list for ${furl(url)} (${page ? "video page" : "stream"}, tab ${tabId}, audio ${audioTags ?? "original"})`);
    e = { until: now + MENU_MS, tabId: page ? null : tabId };
    const t0 = Date.now();
    e.menu = buildMenu(url, page, tabId, audioTags)
      .catch((err) => ({ ok: false, error: err?.message || String(err) }))
      .then((r) => {
        if (!r.ok) e.until = Date.now() + FAILED_MENU_MS;
        elog("menu", `quality list ${r.ok ? `ready, ${r.items?.length ?? 0} row(s)` : "failed: " + firstLine(r.error, 200) + " (kept 15 s)"} in ${Date.now() - t0} ms`);
        return r;
      });
    menus.set(key, e);
  } else elog("menu", `quality list for ${furl(url)} from the cache (${Math.round((e.until - now) / 1000)} s left)`);
  return e.menu;
}
function dropStreamMenus(tabId) {
  for (const [k, e] of menus) if (e.tabId === tabId) menus.delete(k);
}
async function buildMenu(url, page, tabId, audioTags) {
  if (page) return withChoices(await edm("formats", url, tabId, { audioTags }), { page: url });
  const { source, engine, ...r } = await streamFormats(tabId);
  return withChoices(r, { source, engine });
}
function withChoices(r, route) {
  return r.ok ? { ...r, items: r.items.map((i) => ({ ...i, id: JSON.stringify({ ...route, id: String(i.id) }) })) } : r;
}
async function downloadChoice(choice, tabId) {
  let c = null;
  try { c = JSON.parse(choice); } catch {}
  elog("menu", `quality chosen: ${c?.page ? "page " + furl(c.page) : c?.source ? "stream " + furl(c.source) : "unreadable choice"}, format ${c?.id}`);
  if (c?.source) return downloadStream(tabId, c.source, c.id, c.engine);
  // only a video page: the menu lists rows of video pages alone, and the page's script must not make EDM fetch addresses of its choosing
  if (c?.page) return isVideoPage(c.page) ? edm("addFormat", c.page, tabId, { formatId: c.id }) : { ok: false, error: "That page has no video EDM can download." };
  return { ok: false, error: "That quality choice is no longer valid. Open the menu again." };
}

// ---- messages from the popup and the content scripts

// The tab a message is about. The popup (an extension page, with no tab) names the tab it shows. A content script runs in a web
// page's renderer, which a hostile page may control, so it always speaks for its own tab and never reaches another tab's detections.
function callerTab(sender, msg) {
  const extensionPage = !sender.tab && !!sender.url?.startsWith(chrome.runtime.getURL(""));
  if (extensionPage) return Number.isInteger(msg.tabId) ? msg.tabId : -1;
  return sender.tab?.id ?? -1;
}

const OK = { ok: true };
const HANDLERS = {
  // a media element's http(s) source, in case the network sniffer missed it
  pageSource: async (m, tabId) => {
    if (tabId >= 0 && isHttp(m.url)) await add(tabId, { url: m.url, kind: "file", size: -1, t: Date.now() });
    return OK;
  },
  formats: (m, tabId) => qualityMenu(m.pageUrl, tabId, !!m.fresh),
  downloadFormat: (m, tabId) => downloadChoice(m.choice, tabId),
  // the page has no quality menu to show instead, so one that lists no video size is taken at its best
  downloadBest: async (m, tabId) => {
    const r = await downloadBest(tabId, m.pageUrl, m.hint);
    return r.qualityUnknown ? downloadBest(tabId, m.pageUrl, m.hint, true) : r;
  },
  downloadDirect: (m, tabId) => downloadBest(tabId, m.pageUrl, m.hint),
  // a press on a file link: the download that may follow does not wait for edm.exe to launch
  warm: () => { warmRelay(); return OK; },
  skipKey: async (m) => { await setSkipKey(!!m.down); return OK; },
};

// Every message gets an answer, a failed handler's too, so a caller never waits on a reply that does not come.
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  const handler = Object.hasOwn(HANDLERS, msg?.type) ? HANDLERS[msg.type] : null;
  Promise.resolve()
    .then(() => (handler ? handler(msg, callerTab(sender, msg)) : { ok: false, error: "unknown message" }))
    .catch((e) => { elog("ext", `${msg?.type} failed: ${e?.message || e}`); return { ok: false, error: e?.message || String(e) }; })
    .then(reply);
  return true;
});

// Menus outlive the worker; an update or reload re-runs onInstalled, so the old item goes first.
chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "edm", title: "Download with EDM", contexts: ["link", "video", "audio", "page"] });
  });
});
// A link is downloaded as it is, or as the page it names. A media element's http(s) source is downloaded as it is; a click on
// the page, or on a player whose source is a blob, downloads the page (its frame's first) when it is a video or file page,
// else the best source detected in the tab, else the page's own address. The outcome is shown as a toast on the page.
chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const tabId = tab?.id ?? -1;
  elog("menu", `context menu: ${info.linkUrl ? "link " + furl(info.linkUrl) : info.srcUrl ? "media " + furl(info.srcUrl) : "page " + furl(info.pageUrl)}`);
  let r = null;
  try {
    if (info.linkUrl) r = isPageDownload(info.linkUrl) ? await downloadFromPage(info.linkUrl, tabId) : isHttp(info.linkUrl) ? await edm("add", info.linkUrl, tabId) : null;
    else if (isHttp(info.srcUrl)) r = await edm("add", info.srcUrl, tabId);
    else {
      const page = [info.frameUrl, info.pageUrl || tab?.url].find((u) => u && isPageDownload(u));
      const url = page ? null : (await pickBest(tabId, null)) || info.pageUrl;
      r = page ? await downloadFromPage(page, tabId) : isHttp(url) ? await edm("add", url, tabId) : null;
    }
  } catch (e) { r = { ok: false, error: e?.message || String(e) }; }
  elog("menu", `context menu result: ${r ? (r.ok ? "sent" : "failed: " + String(r.error || "").slice(0, 200)) : "nothing to download"}`);
  if (r) toast(tabId, r.ok ? sentText(r) : failText(r));
});
