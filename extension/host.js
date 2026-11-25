// Plumbing for the background scripts: which browser this is, tab and cookie lookups, the connection to the EDM host, and what
// each command sends through it.
// Loaded after sites.js and common.js, before capture.js and background.js.
const HOST = "edm_host";
// Firefox runs the same code with a few differences: no onDeterminingFilename / download UI control, cookie containers, and no extraHeaders option.
const IS_FIREFOX = typeof browser !== "undefined" && !!browser.runtime?.getBrowserInfo;
const EXTRA_HEADERS = IS_FIREFOX ? [] : ["extraHeaders"];

function header(h, name) {
  const x = h.find((e) => e.name.toLowerCase() === name);
  return x ? x.value : "";
}

// The tab's details ({ url, title, ... }), or {} for no tab or one that is gone.
async function tabOf(tabId) {
  if (tabId == null || tabId < 0) return {};
  try { return await chrome.tabs.get(tabId); } catch { return {}; }
}

// Firefox containers keep separate cookie jars: a tab in a container needs that container's cookies. A download names its
// container itself (DownloadItem.cookieStoreId); otherwise it is read from the tab.
async function storeOf(tabId, storeId) {
  if (!IS_FIREFOX) return {};
  if (storeId) return { storeId };
  const t = await tabOf(tabId);
  return t.cookieStoreId ? { storeId: t.cookieStoreId } : {};
}

async function cookieHeader(url, tabId = -1, storeId) {
  try {
    const cs = await chrome.cookies.getAll({ url, ...(await storeOf(tabId, storeId)) });
    return cs.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch { return ""; }
}

// Sites whose login lives on another domain: that domain's cookies go to yt-dlp too.
const LOGIN_COOKIE_DOMAINS = [{ site: "youtube.com", login: "google.com" }];

// The page's login session as a Netscape cookies.txt, for yt-dlp (private / age-gated / members videos). Never leaves the PC:
// it goes to the local EDM host, is written to a temp file for one extraction, then deleted.
async function netscapeCookies(url, tabId = -1) {
  try {
    const store = await storeOf(tabId);
    const seen = new Map();
    const collect = (cs) => cs.forEach((c) => seen.set(`${c.domain}|${c.path}|${c.name}`, c));
    collect(await chrome.cookies.getAll({ url, ...store }));
    const host = hostOf(url);
    for (const s of LOGIN_COOKIE_DOMAINS) if (onDomain(host, s.site)) collect(await chrome.cookies.getAll({ domain: s.login, ...store }));
    const lines = ["# Netscape HTTP Cookie File"];
    for (const c of seen.values()) {
      lines.push([(c.httpOnly ? "#HttpOnly_" : "") + c.domain, c.domain.startsWith(".") ? "TRUE" : "FALSE", c.path,
        c.secure ? "TRUE" : "FALSE", c.expirationDate ? Math.floor(c.expirationDate) : 0, c.name, c.value].join("\t"));
    }
    return seen.size ? lines.join("\n") + "\n" : "";
  } catch { return ""; }
}

// One relay process (edm.exe) serves every message through a port that stays open while it is used. Several messages can be
// in flight at once (a quality list takes seconds to extract while a download click needs an answer now), and the relay
// answers each as soon as the engine does, so replies can come back out of order: every message carries a reqId that the
// relay echoes in its reply. An open port keeps Chrome's service worker alive, so the port is closed after a quiet spell,
// letting the worker and the relay exit; the next message opens a new one.
// Every message has a deadline (COMMANDS) so a reply that never comes fails the call instead of leaving it waiting forever. A late
// reply is dropped. Two deadlines missed in a row mean the relay is stuck, so it is closed and the next message opens a new one.
const RELAY_IDLE_MS = 30000;
let relay = null, lastReqId = 0;

// ---- the extension's event log. Lines are kept here and go to EDM's edm.log through the relay (the "log" command), which writes
// them without waking the engine. They are sent after a command's answer, and only while the relay is already open, so logging
// never starts anything. The buffer holds the last 200 lines; older ones are dropped.
const LOG_MAX = 200;
let logLines = [];
// An address as the log may show it: host and path, no query (signatures, tokens) and no fragment.
function furl(u) {
  try { const x = new URL(u); return x.origin + (x.pathname.length > 80 ? x.pathname.slice(0, 80) + "..." : x.pathname) + (x.search ? "?..." : ""); }
  catch { return String(u || "").slice(0, 80); }
}
// The first line of an error text, cut to n characters: yt-dlp errors run over many lines.
function firstLine(s, n) { return String(s || "").split("\n")[0].slice(0, n); }
function elog(area, msg) {
  console.log(`[EDM] ${area}: ${msg}`);
  logLines.push({ t: Date.now(), area, msg: String(msg).slice(0, 600) });
  if (logLines.length > LOG_MAX) logLines.splice(0, logLines.length - LOG_MAX);
}
function flushLog() {
  if (!relay || !logLines.length) return;
  const lines = logLines;
  logLines = [];
  relayCall({ cmd: "log", lines }).catch(() => {});
}

function openRelay() {
  const r = { port: chrome.runtime.connectNative(HOST), waiting: new Map(), idle: 0, missed: 0 };
  elog("relay", "opening the connection to the EDM host");
  r.port.onMessage.addListener((m) => {
    const id = m?.reqId;
    const w = r.waiting.get(id);
    if (!w) return;
    r.missed = 0;
    settle(r, id);
    delete m.reqId;
    w.resolve(m);
  });
  // Chrome reports why in runtime.lastError, Firefox in port.error
  r.port.onDisconnect.addListener((p) => closeRelay(r, new Error(chrome.runtime.lastError?.message || p.error?.message || "native host disconnected")));
  return r;
}

// Forgets the relay and fails what it still owed (nothing when closed for being idle). False if it was already closed.
function closeRelay(r, err) {
  clearTimeout(r.idle);
  if (relay !== r) return false;
  relay = null;
  elog("relay", `closed${err ? ": " + err.message : " (quiet)"}${r.waiting.size ? `, ${r.waiting.size} call(s) failed` : ""}`);
  for (const w of r.waiting.values()) { clearTimeout(w.timer); w.reject(err); }
  r.waiting.clear();
  return true;
}

// Forgets one waiting call; once none are left, starts the quiet-spell countdown.
function settle(r, id) {
  clearTimeout(r.waiting.get(id)?.timer);
  r.waiting.delete(id);
  if (!r.waiting.size) r.idle = setTimeout(() => { if (closeRelay(r)) r.port.disconnect(); }, RELAY_IDLE_MS);
}

function relayCall(msg) {
  return new Promise((resolve, reject) => {
    const r = (relay ??= openRelay());
    clearTimeout(r.idle);
    const reqId = ++lastReqId;
    const ms = COMMANDS[msg.cmd]?.ms ?? FAST_MS;
    const timer = setTimeout(() => {
      if (!r.waiting.has(reqId)) return;
      settle(r, reqId);
      elog("relay", `#${reqId} ${msg.cmd} got no answer within ${ms / 1000} s (missed ${r.missed + 1} in a row)`);
      reject(new Error(`EDM did not answer within ${ms / 1000} s`));
      if (++r.missed >= 2 && closeRelay(r, new Error("EDM stopped answering"))) r.port.disconnect();
    }, ms);
    r.waiting.set(reqId, { resolve, reject, timer });
    if (msg.cmd !== "log") elog("relay", `#${reqId} ${msg.cmd}${msg.url ? " " + furl(msg.url) : ""} sent (deadline ${ms / 1000} s)`);
    try { r.port.postMessage({ ...msg, reqId }); }
    // the port is unusable: fail what it owes and close it, or it would keep the relay process (and the worker) alive
    catch (e) { if (closeRelay(r, e)) try { r.port.disconnect(); } catch {} reject(e); }
  });
}

// Chrome words a failed host launch as "not found" even when the registration is fine (the engine was still starting, or the exe was busy), so retry once before blaming the registration.
async function native(msg) {
  // Chrome: "Specified native messaging host not found" / "Access to the specified native messaging host is forbidden". Firefox: "No such native application" / "does not have permission".
  const notRegistered = /native messaging host not found|forbidden|no such native application|does not have permission/i;
  for (let attempt = 0; ; attempt++) {
    const t0 = Date.now();
    try {
      const r = await relayCall(msg);
      elog("relay", `${msg.cmd} answered in ${Date.now() - t0} ms: ${r.ok ? "ok" : "failed: " + firstLine(r.error, 200)}${r.needLogin ? " (login needed)" : ""}`);
      flushLog();
      return r;
    }
    catch (e) {
      elog("relay", `${msg.cmd} failed after ${Date.now() - t0} ms: ${e.message}`);
      if (attempt === 0 && notRegistered.test(e.message)) { elog("relay", "host not found; retrying once in 1.5 s"); await new Promise((r) => setTimeout(r, 1500)); continue; }
      return {
        ok: false,
        error: notRegistered.test(e.message) ? "EDM is not registered with this browser. Open EDM, then Settings > Advanced > Register." : e.message,
      };
    }
  }
}

// Starts the relay ahead of a download that may follow, so it does not wait for edm.exe to launch.
function warmRelay() {
  elog("relay", relay ? "warm-up: relay already open" : "warm-up: opening the relay ahead of a download");
  if (!relay) native({ cmd: "ping" });
}

// ---- what each command tells EDM besides the address, and how long its answer may take
// ms: the deadline. Commands that run yt-dlp get more time than the engine's own limits (140 s per page request, two 20 s steps for
//   a stream's menu); the rest also cover starting the engine.
// browser: the tab's page as referrer, the browser's user agent and its cookies for the address, as the browser would fetch it.
// page: the codec setting and the player's YouTube audio track, plus the page's login session when EDM answers needLogin.
// menu: asked for before anything is clicked, so a player track that cannot be read is not worth a toast.
// Capture (capture.js) sends its own "add", with the headers of the browser's request.
const SLOW_MS = 150000, FAST_MS = 30000;
const COMMANDS = {
  ping: { ms: FAST_MS },
  add: { ms: FAST_MS, browser: true },
  streams: { ms: SLOW_MS, browser: true, page: true, menu: true },
  formats: { ms: SLOW_MS, page: true, menu: true },
  addPage: { ms: SLOW_MS, page: true },
  addFormat: { ms: SLOW_MS, page: true },
};

// Sends one command about url to EDM, with what COMMANDS says it needs. tabId is the tab the request comes from (-1 for none).
// extra.audioTags, when given (null for none), is the player's track already read by the caller.
async function edm(cmd, url, tabId = -1, extra = {}) {
  const c = COMMANDS[cmd];
  let msg = { cmd, url };
  if (c.browser) {
    const t = await tabOf(tabId);
    msg = { ...msg, referrer: t.url || "", userAgent: navigator.userAgent, cookie: await cookieHeader(url, tabId) };
  }
  elog("edm", `${cmd} ${furl(url)} tab ${tabId}${extra.formatId ? " format " + extra.formatId : ""}${c.browser ? " (browser context attached)" : ""}`);
  if (!c.page) return native({ ...msg, ...extra });
  const [codec, audio] = await Promise.all([setting("codec"), "audioTags" in extra ? {} : ytAudioExtra(url, tabId, !!c.menu)]);
  msg = { ...msg, codec, ...audio, ...extra };
  // anonymous first, on every site; the login session goes along only when EDM asks for it
  let r = await native(msg);
  if (!r.ok && r.needLogin) {
    msg.cookies = await netscapeCookies(url, tabId);
    elog("edm", `${cmd} needs the login session; retrying with the page's cookies (${msg.cookies ? "found" : "none found"})`);
    r = await native(msg);
  }
  if (r.ok && r.warning) { elog("edm", `${cmd} warning: ${r.warning}`); toast(tabId, r.warning); }
  elog("edm", `${cmd} result: ${r.ok ? "ok" + (r.items ? `, ${r.items.length} item(s)` : "") : "failed: " + firstLine(r.error, 200)}`);
  return r;
}

// YouTube audio track: the popup's "Audio track (YouTube only)" setting. "original" (default) = the original track; "player" = the one selected in the player.
// YouTube streams audio over SABR POSTs whose URLs carry no xtags, so the selection is read from the page's player instead:
// getAudioTrack().id is "<itag>;<base64 protobuf>" holding acont=original|dubbed-auto and lang=..; same tags as yt-dlp's format URLs.

// runs in the page (MAIN world): must be self-contained
function readPlayerTrack(wantId) {
  const p = document.getElementById("movie_player");
  if (!p || !p.getAudioTrack || !p.getVideoData) return { err: "no player" };
  if (wantId && p.getVideoData().video_id !== wantId) return { err: "player is on another video" };
  if (p.getPlayerState() === -1) return { err: "player not started" };
  const id = p.getAudioTrack()?.id;
  if (typeof id !== "string" || !id.includes(";")) return { tags: "", single: true }; // video with one audio track
  let s;
  try { const b = id.split(";")[1].replace(/-/g, "+").replace(/_/g, "/"); s = atob(b + "=".repeat((4 - b.length % 4) % 4)); } catch { return { err: "unreadable track id" }; }
  const get = (k) => { const i = s.indexOf(k); return i < 0 ? null : s.substr(i + k.length + 2, s.charCodeAt(i + k.length + 1)); };
  const acont = get("acont"), lang = get("lang");
  if (!acont && !lang) return { err: "unreadable track id" };
  return { tags: [acont && "acont=" + acont, lang && "lang=" + lang].filter(Boolean).join(":") };
}

// { audioTags } for the player's track, or {} for the original track (the setting, another site, or a track that cannot be read).
async function ytAudioExtra(url, tabId, quiet = false) {
  if (!isYouTube(url) || (await setting("ytAudio")) !== "player") return {};
  let r = null;
  if (tabId >= 0) {
    try { r = (await chrome.scripting.executeScript({ target: { tabId }, world: "MAIN", func: readPlayerTrack, args: [ytVideoId(url)] }))[0]?.result; } catch {}
  }
  elog("edm", "ytAudio player track: " + JSON.stringify(r));
  if (!r || r.err) {
    // no player for this video (YouTube home, a thumbnail, a hover preview) means the user chose no track: the original is what they get, so say nothing
    const noChoice = r?.err === "no player" || r?.err === "player is on another video" || r?.err === "player not started";
    if (!quiet && !noChoice) toast(tabId, "Could not detect the audio track selected in the player; using the original track.");
    return {};
  }
  return { audioTags: r.tags };
}

// a small message on the page (shown by content.js)
function toast(tabId, text) {
  if (tabId >= 0) chrome.tabs.sendMessage(tabId, { type: "edmToast", text }).catch(() => {});
}
