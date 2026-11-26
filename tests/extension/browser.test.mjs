// Real-browser test of the extension (content script, background worker, popup), driven over the DevTools protocol.
//   node tests/extension/browser.test.mjs
// Runs in Chromium: the newest Playwright build under %LOCALAPPDATA%\ms-playwright (install it with "npx playwright install chromium").
// Branded Chrome 137+ ignores --load-extension, so it cannot run this test.
// The EDM host is replaced by a stub inside the worker, so nothing reaches the real EDM. The window opens maximized on the
// secondary monitor; the browser is closed and its profile deleted when the run ends.
import http from "node:http";
import https from "node:https";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawn, spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const EXT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../extension");
const PLAYWRIGHT = path.join(process.env.LOCALAPPDATA ?? "", "ms-playwright");
const EXE = (fs.existsSync(PLAYWRIGHT) ? fs.readdirSync(PLAYWRIGHT) : [])
  .filter((d) => /^chromium-\d+$/.test(d)).sort((a, b) => +b.slice(9) - +a.slice(9))
  .map((d) => path.join(PLAYWRIGHT, d, "chrome-win64", "chrome.exe")).find((p) => fs.existsSync(p));
if (!EXE) { console.log("FAIL  no Playwright Chromium under " + PLAYWRIGHT + " (npx playwright install chromium)"); process.exit(1); }
const PORT = +process.env.EDM_CDP_PORT || 9333, WEB = +process.env.EDM_WEB_PORT || 8765;
// a browser already on the port would be driven instead of the one started here, with its own extension build and settings
try { await fetch(`http://127.0.0.1:${PORT}/json/version`); console.log(`FAIL  something already answers on DevTools port ${PORT}: close it, or set EDM_CDP_PORT`); process.exit(1); } catch {}

let failures = 0;
const check = (name, ok, extra = "") => { if (!ok) failures++; console.log(`${ok ? "PASS" : "FAIL"}  ${name}${ok ? "" : "  " + extra}`); };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitFor(pred, ms = 15000) { const end = Date.now() + ms; while (Date.now() < end) { const v = await pred(); if (v) return v; await sleep(200); } return null; }

// The test page: a plain <video> and, below it, a frame covered by a transparent layer (as Google Drive does). The frame's own
// address serves a bare page.
const serve = (req, res) => {
  res.setHeader("content-type", "text/html");
  if (req.url.startsWith("/youtube.googleapis.com/embed")) return res.end("<body style='margin:0;background:#345'>frame");
  res.end(`<body style="margin:0;height:1600px"><video id=v style="position:absolute;left:100px;top:100px;width:640px;height:360px;background:#222"></video>
    <iframe src="/youtube.googleapis.com/embed/x" style="position:absolute;left:100px;top:600px;width:640px;height:360px;border:0"></iframe>
    <div style="position:absolute;left:100px;top:600px;width:640px;height:360px;z-index:5"></div>`);
};
// Known video sites are mapped to this server. Their names are HSTS-preloaded, so they are served over https with a throwaway certificate.
const fixture = (f) => fs.readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), "fixtures", f));
const portBusy = (e) => { console.log(`FAIL  test web server: ${e.message} (set EDM_WEB_PORT)`); process.exit(1); };
const server = http.createServer(serve).on("error", portBusy).listen(WEB);
const secureServer = https.createServer({ key: fixture("test-key.pem"), cert: fixture("test-cert.pem") }, serve).on("error", portBusy).listen(WEB + 1);

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "edm-test-profile-"));
const browser = spawn(EXE, [
  `--user-data-dir=${profile}`, `--load-extension=${EXT}`, "--disable-features=DisableLoadExtensionCommandLineSwitch",
  `--remote-debugging-port=${PORT}`, `--host-resolver-rules=MAP fb.watch 127.0.0.1:${WEB + 1}`, "--ignore-certificate-errors",
  "--no-first-run", "--no-default-browser-check",
  "--force-device-scale-factor=1", // the page layout and the pointer positions below are in pixels at scale 1
  "about:blank",
], { detached: true, stdio: "ignore" });
browser.unref();
const placed = spawnSync("pwsh", ["-NoProfile", "-File", path.resolve(EXT, "../tools/maximize-on-monitor2.ps1"), "-ProcessId", String(browser.pid)], { encoding: "utf8" });
if (placed.stdout?.trim() !== "OK") console.log("NOTE  window not moved to the secondary monitor: " + (placed.stdout || placed.stderr || placed.error?.message || "").trim());

const targets = async () => { try { return await (await fetch(`http://127.0.0.1:${PORT}/json`)).json(); } catch { return []; } };
// a DevTools connection; a command that gets no answer in 15 s fails instead of hanging the run
function connect(url) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url); let id = 0; const pend = new Map(); const events = [];
    ws.onmessage = (m) => { const d = JSON.parse(m.data); if (d.id && pend.has(d.id)) { pend.get(d.id)(d); pend.delete(d.id); } else events.push(d); };
    const send = (method, params = {}) => new Promise((res, rej) => {
      const i = ++id;
      const timer = setTimeout(() => { pend.delete(i); rej(new Error(`${method}: no answer in 15 s`)); }, 15000);
      pend.set(i, (d) => { clearTimeout(timer); res(d); });
      ws.send(JSON.stringify({ id: i, method, params }));
    });
    const evalJs = async (expr) => (await send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true })).result?.result?.value;
    ws.onopen = () => resolve({ send, evalJs, events, ws });
    ws.onerror = () => reject(new Error("DevTools connection failed: " + url));
  });
}
// one part of the run: an exception fails that part and the run goes on with the next
async function part(name, fn) {
  try { await fn(); } catch (e) { failures++; console.log(`FAIL  ${name} stopped: ${e.message}`); }
}

try {
  // ---- background worker
  // other extensions (the browser's own) have workers too: ours is the one whose manifest has our name
  let sw = null, swc = null;
  await waitFor(async () => {
    for (const t of (await targets()).filter((t) => t.type === "service_worker")) {
      const c = await connect(t.webSocketDebuggerUrl);
      if ((await c.evalJs("chrome.runtime.getManifest().name")) === "Easy Download Manager") { sw = t; swc = c; return true; }
      c.ws.close();
    }
  });
  check("the service worker started (all imported scripts loaded)", !!sw);
  if (!sw) throw new Error("no service worker");
  const extId = new URL(sw.url).host;
  await swc.send("Runtime.enable");
  const fns = Object.entries(JSON.parse(await swc.evalJs(`JSON.stringify({ filePageLink: typeof filePageLink, relayCall: typeof relayCall, tryCapture: typeof tryCapture, setting: typeof setting, qualityRows: typeof qualityRows, downloadBest: typeof downloadBest, isVideoPage: typeof isVideoPage })`))).filter(([, t]) => t !== "function").map(([n]) => n);
  check("the worker has every script's functions", fns.length === 0, JSON.stringify(fns));
  check("no exceptions in the worker at start", !swc.events.some((e) => e.method === "Runtime.exceptionThrown"));
  // The host stub: records what the worker sends it and answers like EDM would. __failFormats makes quality lists fail.
  await swc.evalJs(`globalThis.__calls = []; globalThis.__failFormats = false; relayCall = async (m) => { __calls.push(m); if (m.cmd === "formats") return __failFormats ? { ok: false, error: "no formats" } : { ok: true, items: [{ id: "v22", label: "720p MP4" }, { id: "a140", label: "m4a 128k", audio: true }] }; return { ok: true, title: "Test video" }; }; relayCall.isStub = true; 1`);
  const calls = async () => JSON.parse(await swc.evalJs("JSON.stringify(__calls)"));
  const clearCalls = () => swc.evalJs("__calls.length = 0; 1");
  // the host calls once pred holds for them, or as they are after 5 s
  const callsWhen = async (pred) => (await waitFor(async () => { const c = await calls(); return pred(c) ? c : null; }, 5000)) ?? calls();

  // ---- page
  const page = (await targets()).find((t) => t.type === "page");
  const pc = await connect(page.webSocketDebuggerUrl);
  await pc.send("Page.enable"); await pc.send("Runtime.enable"); await pc.send("Page.bringToFront");
  await pc.send("Emulation.setFocusEmulationEnabled", { enabled: true }); // a window without focus drops mouse presses
  const open = async (url) => {
    const n = await pc.send("Page.navigate", { url });
    if (n.result?.errorText) console.log("navigate:", url, n.result.errorText);
    await waitFor(async () => (await pc.evalJs(`location.href === ${JSON.stringify(url)} && document.readyState === "complete"`)), 10000);
    await sleep(300); // the content script starts once the page is idle
  };
  // the button's host element: its shadow root is closed, so it is found by its inline style
  const buttonState = () => pc.evalJs(`(() => { const h = [...document.documentElement.children].find((e) => e.style && e.style.zIndex === "2147483647" && e.style.position === "fixed" && e.style.pointerEvents !== "none"); if (!h) return null; const r = h.getBoundingClientRect(); return { shown: h.style.display === "block", x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) }; })()`);
  const shownButton = async () => { const b = await buttonState(); if (!b?.shown) throw new Error("the button is not shown: " + JSON.stringify(b)); return b; };
  // the centre of the first element with the attribute, inside the button's closed shadow root (DevTools can look in)
  async function shadowCenter(attr) {
    const { result } = await pc.send("DOM.getDocument", { depth: -1, pierce: true });
    const find = (n) => {
      if ((n.attributes || []).some((a, i) => i % 2 === 0 && a === attr)) return n;
      for (const c of [...(n.children || []), ...(n.shadowRoots || [])]) { const f = find(c); if (f) return f; }
      return null;
    };
    const node = find(result.root);
    if (!node) return null;
    const q = (await pc.send("DOM.getBoxModel", { nodeId: node.nodeId })).result?.model?.content;
    return q && { x: (q[0] + q[4]) / 2, y: (q[1] + q[5]) / 2 };
  }
  const mouse = (type, x, y, extra = {}) => pc.send("Input.dispatchMouseEvent", { type, x, y, ...extra });
  const move = async (x, y) => { for (let i = 0; i < 3; i++) { await mouse("mouseMoved", x + i, y); await sleep(150); } };
  const click = async (x, y) => { await mouse("mousePressed", x, y, { button: "left", buttons: 1, clickCount: 1 }); await mouse("mouseReleased", x, y, { button: "left", clickCount: 1 }); };
  const leave = async () => { await mouse("mouseMoved", 1100, 800); await sleep(3500); }; // longer than the button's hide delay

  // ---- a page that is not a known video site
  await open(`http://127.0.0.1:${WEB}/`);
  await part("the button on a plain page", async () => {
    await move(300, 250);
    const b = await buttonState();
    check("the button appears over a video", b?.shown && b.y >= 100 && b.y <= 460 && b.x >= 100 && b.x <= 740, JSON.stringify(b));
    if (!b?.shown) return;
    await mouse("mouseMoved", b.x + 12, b.y + 12); // onto the button
    for (let i = 0; i < 12; i++) { await mouse("mouseMoved", b.x + 12 + (i % 2), b.y + 12); await sleep(300); } // 3.6 s of movement: longer than the hide delay
    check("the button stays while the pointer is on it", (await buttonState())?.shown);
    await clearCalls();
    await click(b.x + 12, b.y + 12);
    const c1 = await callsWhen((c) => c.some((m) => m.cmd === "addPage"));
    check("a click on a non-video site sends the page to the host", c1.some((m) => m.cmd === "addPage" && m.url === `http://127.0.0.1:${WEB}/`), JSON.stringify(c1));
    check("a non-video site gets no quality menu request", !c1.some((m) => m.cmd === "formats"));
  });

  // a video moved up out of the page (YouTube does this when playback ends) loses the button, which must not jump to the top
  await part("the video moving away", async () => {
    await move(300, 250);
    check("the button is shown before the video moves away", (await buttonState())?.shown);
    await pc.evalJs(`document.getElementById("v").style.top = "-340px"; 1`); // 20 px of the 360 px video stay on-screen
    // the button follows its video once per animation frame, and a window on a busy machine can go a while without one
    await pc.evalJs(`new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(1))))`);
    check("the button hides when only a sliver of the video is on-screen", (await buttonState())?.shown === false, JSON.stringify(await buttonState()));
    await pc.evalJs(`document.getElementById("v").style.top = "100px"; 1`);
  });

  await part("the pointer leaving", async () => {
    await leave();
    check("the button hides after the pointer leaves", (await buttonState())?.shown === false);
  });

  await part("dragging the button", async () => {
    await move(300, 250);
    const b = await shownButton();
    await clearCalls();
    await mouse("mouseMoved", b.x + 12, b.y + 12);
    await mouse("mousePressed", b.x + 12, b.y + 12, { button: "left", buttons: 1, clickCount: 1 });
    for (let i = 1; i <= 8; i++) { await mouse("mouseMoved", b.x + 12 - i * 20, b.y + 12 + i * 15, { button: "left", buttons: 1 }); await sleep(40); }
    await mouse("mouseReleased", b.x - 148, b.y + 132, { button: "left", clickCount: 1 });
    await sleep(500);
    const d = await buttonState();
    check("dragging moves the button", d && (d.x < b.x - 100) && (d.y > b.y + 80), JSON.stringify({ b, d }));
    check("a drag does not click", (await calls()).length === 0);
  });

  // the hover over a frame that the page covers (Google Drive's layout)
  await part("a covered player frame", async () => {
    await leave();
    await move(300, 700);
    const b = await buttonState();
    check("the button appears over a covered cross-origin player frame", b?.shown && b.y >= 600 && b.y <= 960, JSON.stringify(b));
  });

  await part("the Alt key", async () => {
    const skipState = async () => JSON.parse(await swc.evalJs(`chrome.storage.session.get("skipState").then((s) => JSON.stringify(s.skipState ?? null))`));
    await pc.send("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Alt", code: "AltLeft", windowsVirtualKeyCode: 18, modifiers: 1 });
    const skip = await waitFor(async () => { const s = await skipState(); return s?.down === true && s; }, 3000);
    check("holding Alt is reported as the skip key", skip?.down === true, JSON.stringify(skip));
    await pc.send("Input.dispatchKeyEvent", { type: "keyUp", key: "Alt", code: "AltLeft", windowsVirtualKeyCode: 18, modifiers: 0 });
    const skip2 = await waitFor(async () => { const s = await skipState(); return s?.down === false && s; }, 3000);
    check("releasing Alt is reported", skip2?.down === false, JSON.stringify(skip2));
  });

  await part("a toast", async () => {
    const tabId = JSON.parse(await swc.evalJs(`chrome.tabs.query({ url: "http://127.0.0.1/*" }).then((t) => JSON.stringify(t.map((x) => x.id)))`))[0];
    await swc.evalJs(`chrome.tabs.sendMessage(${tabId}, { type: "edmToast", text: "hello toast" }); 1`);
    const toast = await waitFor(() => pc.evalJs(`!![...document.documentElement.children].find((e) => e.style && e.style.pointerEvents === "none" && e.style.zIndex === "2147483647")`), 3000);
    check("a background message shows a toast on the page", toast);
  });

  // ---- a known video site: quality menu (the name is mapped to the local https server; youtube.com, twitch.tv and others are HSTS-preloaded and cannot be served over http)
  await part("the quality menu", async () => {
    await clearCalls();
    await open(`https://fb.watch/abc123`);
    await move(300, 250);
    const c2 = await callsWhen((c) => c.some((m) => m.cmd === "formats"));
    check("hovering a video on a known site asks the host for the qualities", c2.some((m) => m.cmd === "formats" && m.url.includes("fb.watch/abc123")), JSON.stringify(c2));
    const b = await shownButton();
    await clearCalls();
    await click(b.x + 12, b.y + 12);
    const row = await waitFor(() => shadowCenter("data-n"), 5000);
    check("a click on the button opens the quality list", !!row);
    if (!row) return;
    await click(row.x, row.y);
    const c3 = await callsWhen((c) => c.some((m) => m.cmd === "addFormat" || m.cmd === "addPage"));
    check("choosing a quality sends addFormat with its id", c3.some((m) => m.cmd === "addFormat" && m.formatId === "v22"), JSON.stringify(c3));
    check("a page with a quality list is not sent whole", !c3.some((m) => m.cmd === "addPage"));
  });

  // a failed list is kept for a moment, so a click shows the failure without asking again; Retry asks EDM again
  await part("Retry on a failed quality list", async () => {
    await leave();
    await swc.evalJs("__failFormats = true; 1");
    await clearCalls();
    await open(`https://fb.watch/fail1`);
    await move(300, 250);
    await callsWhen((c) => c.some((m) => m.cmd === "formats"));
    const b = await shownButton();
    await clearCalls();
    await click(b.x + 12, b.y + 12);
    const retry = await waitFor(() => shadowCenter("data-retry"), 5000);
    check("a failed list offers Retry", !!retry);
    check("the click shows the failed list it already has, without asking EDM again", (await calls()).length === 0, JSON.stringify(await calls()));
    if (!retry) return;
    await swc.evalJs("__failFormats = false; 1");
    await click(retry.x, retry.y);
    const c4 = await callsWhen((c) => c.some((m) => m.cmd === "formats"));
    check("Retry asks EDM for the list again", c4.some((m) => m.cmd === "formats" && m.url.includes("fb.watch/fail1")), JSON.stringify(c4));
    check("and shows it", !!(await waitFor(() => shadowCenter("data-n"), 5000)));
  });

  // ---- popup
  await part("the popup", async () => {
    const popupT = await (await fetch(`http://127.0.0.1:${PORT}/json/new?chrome-extension://${extId}/popup.html`, { method: "PUT" })).json();
    const pp = await connect(popupT.webSocketDebuggerUrl);
    await pp.send("Runtime.enable"); await pp.send("Log.enable");
    await waitFor(() => pp.evalJs(`document.querySelectorAll('#pos button').length === 9`), 5000);
    const ui = JSON.parse(await pp.evalJs(`JSON.stringify({ pos: document.querySelectorAll('#pos button').length, on: document.querySelector('#pos .on')?.dataset.pos, audio: ytaudio.value, auto: auto.checked, rows: document.querySelectorAll('.setting').length })`));
    check("the popup fills from the defaults", ui.pos === 9 && ui.on === "tr" && ui.audio === "original" && ui.auto === true && ui.rows === 4, JSON.stringify(ui));
    const lines = JSON.parse(await pp.evalJs(`JSON.stringify([...document.body.querySelectorAll("*")].filter((e) => ["Top", "Bottom"].some((s) => getComputedStyle(e)["border" + s + "Style"] !== "none" && e.closest(".grid, select, button, input, #menu") === null)).map((e) => e.textContent.trim()))`));
    check("the popup has a divider only between its groups", JSON.stringify(lines) === JSON.stringify(["Video Settings", "Download button"]), JSON.stringify(lines));
    await pp.evalJs(`(() => { ytaudio.value = "player"; ytaudio.dispatchEvent(new Event("change")); document.querySelector('#pos [data-pos=bl]').click(); 1 })()`);
    const saved = await waitFor(async () => { const s = JSON.parse(await swc.evalJs(`chrome.storage.local.get(["ytAudio", "overlayPos"]).then((s) => JSON.stringify(s))`)); return s.ytAudio === "player" && s.overlayPos === "bl" ? s : null; }, 3000);
    check("changing popup settings saves them", !!saved);
    const popErrors = pp.events.filter((e) => e.method === "Runtime.exceptionThrown" || (e.method === "Log.entryAdded" && e.params.entry.level === "error"));
    check("no errors in the popup", popErrors.length === 0, JSON.stringify(popErrors.map((e) => e.params.exceptionDetails?.exception?.description || e.params.entry?.text)));
  });

  check("no exceptions in the page's console", !pc.events.some((e) => e.method === "Runtime.exceptionThrown"));
  check("no exceptions in the worker at the end", !swc.events.some((e) => e.method === "Runtime.exceptionThrown"));
  // a restarted worker would have lost the stub and sent the later messages to a real EDM
  check("the host stub stayed in place for the whole run", await swc.evalJs("relayCall.isStub === true").catch(() => false));
} catch (e) { failures++; console.log("FAIL  test crashed:", e.stack || e); }
console.log(failures === 0 ? "ALL PASS" : `${failures} FAILED`);
server.close(); secureServer.close();
try { const v = await (await fetch(`http://127.0.0.1:${PORT}/json/version`)).json(); await (await connect(v.webSocketDebuggerUrl)).send("Browser.close"); } catch {}
await waitFor(async () => { try { process.kill(browser.pid, 0); return false; } catch { return true; } }, 10000);
try { fs.rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 }); } catch (e) { console.log("NOTE  profile not deleted:", profile, e.message); }
process.exit(failures ? 1 : 0);
