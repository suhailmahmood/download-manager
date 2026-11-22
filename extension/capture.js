// Takes over browser downloads (a click on any file link): hands the URL to EDM, then drops the browser's own copy.
// Loaded after host.js, before background.js.
//  - onDeterminingFilename holds the browser download before it has a target file, so cancelling it never
//    starts a transfer. It also supplies the browser's final file name and MIME type.
//  - webRequest records the real Cookie and Referer headers and the HTTP method of each request. POST
//    downloads are left to the browser, because EDM can only replay GET.
//  - downloads.setUiOptions hides the browser's download bubble while EDM is taking over.
//  - EDM is asked first. If it cannot be reached, or it says no, the browser download goes ahead untouched.
const SKIP_MIME = /^application\/x-chrome-extension$/i;
const DECIDE_TIMEOUT = 8000;

// per-URL request details, kept in memory only: the download event follows the request within seconds.
// extraHeaders (needed to see Cookie and Referer) makes Chrome route each matching request through the extension, so only the
// request types a browser download starts from are watched: link clicks and navigations (main_frame, sub_frame) and
// <a download> / plugin requests (other, object). Fetch/XHR and media element requests never become browser downloads.
// A download without an entry here still gets the browser's cookies from tryCapture's cookieHeader fallback.
const requests = new Map();
chrome.webRequest.onBeforeSendHeaders.addListener(
  (d) => {
    if (!isHttp(d.url)) return;
    if (requests.size > 300) for (const [k, v] of requests) if (Date.now() - v.t > 120000) requests.delete(k);
    requests.set(d.url, {
      t: Date.now(),
      method: d.method,
      cookie: header(d.requestHeaders || [], "cookie"),
      referrer: header(d.requestHeaders || [], "referer"),
      auth: header(d.requestHeaders || [], "authorization"),
    });
  },
  { urls: ["<all_urls>"], types: ["main_frame", "sub_frame", "other", "object"] },
  ["requestHeaders", ...EXTRA_HEADERS]
);

// The browser's download UI: hidden only while EDM has been reachable, so a broken setup never makes downloads invisible.
function setUi(enabled) {
  console.log("[EDM] browser download UI", enabled ? "shown" : "hidden");
  try {
    if (chrome.downloads.setUiOptions) chrome.downloads.setUiOptions({ enabled }).catch(() => {});
    else if (chrome.downloads.setShelfEnabled) chrome.downloads.setShelfEnabled(enabled);
  } catch {}
}
let rehide;
async function refreshUi() {
  const ok = (await setting("autoCapture")) && (await chrome.storage.local.get({ edmOk: false })).edmOk;
  setUi(!ok);
}
function showUiBriefly() {
  setUi(true);
  clearTimeout(rehide);
  rehide = setTimeout(refreshUi, 15000);
}
refreshUi();
chrome.storage.onChanged.addListener((c, area) => { if (area === "local" && c.autoCapture) refreshUi(); });

async function setSkipKey(down) { await chrome.storage.session.set({ skipState: { down, at: Date.now() } }); }
// The "download in the browser" key (Alt) is reported by content.js. A release counts for a moment, because
// the download can start a little after the click.
async function skipKeyHeld() {
  const { skipState } = await chrome.storage.session.get({ skipState: { down: false, at: 0 } });
  const age = Date.now() - skipState.at;
  return skipState.down ? age < 30000 : age < 2500;
}

// Whether a browser download goes to EDM: { skip: reason } leaves it to the browser, { msg } is the "add" to send.
// auto = the auto-capture setting, skip = the skip key is held, rq = what webRequest recorded for the download's URL.
// The message has an empty cookie when no request was recorded; tryCapture then reads the browser's cookies.
function captureVerdict(item, { auto, skip, rq }) {
  if (!auto) return { skip: "capture is off" };
  if (skip) return { skip: "skip key held" };
  const url = item.finalUrl || item.url;
  if (!isHttp(url)) return { skip: "not an http(s) URL" };
  if (item.incognito) return { skip: "private window" };
  if (item.byExtensionId) return { skip: "started by an extension" };
  if (SKIP_MIME.test(item.mime || "") || /\.crx(?:$|[?#])/i.test(url)) return { skip: "browser extension package" };
  if (rq && rq.method && rq.method !== "GET") return { skip: "not a GET request" };
  // Chrome suggests a bare name; Firefox reports the full target path with backslashes on Windows.
  const fileName = (item.filename || "").split(/[\\/]/).pop();
  return {
    msg: {
      cmd: "add",
      url,
      referrer: item.referrer || rq?.referrer || "",
      fileName: fileName || null,
      cookie: rq?.cookie || "",
      // sites behind HTTP auth (WebDAV, Nextcloud links) answer 401 without it
      headers: rq?.auth ? { Authorization: rq.auth } : undefined,
    },
  };
}

async function tryCapture(item) {
  const [auto, skip] = await Promise.all([setting("autoCapture"), skipKeyHeld()]);
  const url = item.finalUrl || item.url;
  const v = captureVerdict(item, { auto, skip, rq: requests.get(url) || requests.get(item.url) });
  if (v.skip) { elog("capture", `left to the browser: ${v.skip} (${furl(url)})`); return false; }
  elog("capture", `taking over a browser download ${furl(url)} as ${v.msg.fileName || "unnamed"}`);
  // Firefox: a download from a container tab carries that container's id, and needs its cookies
  const cookie = v.msg.cookie || (await cookieHeader(url, -1, item.cookieStoreId));
  const r = await native({ ...v.msg, userAgent: navigator.userAgent, cookie });
  chrome.storage.local.set({ edmOk: !!r.ok });
  elog("capture", `EDM answered: ${r.ok ? "taken" : "refused: " + String(r.error || "").slice(0, 200)}`);
  return !!r.ok;
}

// Removes the browser's copy of a download EDM took: cancels it, deletes the file if it already finished (a small file can
// finish before EDM answers), and erases it from the browser's list.
async function dropBrowserCopy(id) {
  try { await chrome.downloads.cancel(id); } catch {}
  try { if ((await chrome.downloads.search({ id }))[0]?.state === "complete") await chrome.downloads.removeFile(id); } catch {}
  try { await chrome.downloads.erase({ id }); } catch {}
}

// Chrome: decides a held browser download. EDM taking it drops the browser's copy and keeps the download UI hidden. EDM saying
// no, failing, or not answering within DECIDE_TIMEOUT lets the browser go on (suggest), with its download UI shown for a moment.
// EDM taking it after the browser was let go still drops the browser's copy, so the file is downloaded once.
function decide(item, suggest) {
  let done = false;
  const leave = () => { if (done) return; done = true; elog("capture", `browser keeps ${furl(item.finalUrl || item.url)}`); showUiBriefly(); suggest(); };
  const timer = setTimeout(leave, DECIDE_TIMEOUT);
  return tryCapture(item).then(
    async (taken) => {
      clearTimeout(timer);
      if (done) {
        if (taken) await dropBrowserCopy(item.id);
        return;
      }
      if (!taken) return leave();
      done = true;
      setUi(false);
      await dropBrowserCopy(item.id);
    },
    () => { clearTimeout(timer); leave(); }
  );
}

if (chrome.downloads.onDeterminingFilename) chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  decide(item, suggest);
  return true;
});

// Firefox has no onDeterminingFilename, so the browser download is already running when EDM hears about it.
// EDM is asked anyway, and if it takes the job the browser's copy is dropped.
if (IS_FIREFOX) chrome.downloads.onCreated.addListener(async (item) => {
  try {
    if (await tryCapture(item)) await dropBrowserCopy(item.id);
  } catch (e) { elog("capture", `capture failed: ${e?.message || e}`); }
});
