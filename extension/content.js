// Floating "Download" button over the video under the pointer.
(() => {
  if (window.__edm) return;
  window.__edm = true;

  // After the extension is updated or reloaded, the copy already in an open page is cut off from it (chrome.runtime.id is gone):
  // that copy stops showing its button instead of offering clicks that cannot reach the background.
  const connected = () => !!chrome.runtime?.id;
  // A message to the background; a failure (worker gone, extension reloaded) comes back as a failed answer.
  const send = (m) => {
    try { return chrome.runtime.sendMessage(m).catch((e) => ({ ok: false, error: e.message })); }
    catch (e) { return Promise.resolve({ ok: false, error: e.message }); }
  };

  // Holding Alt means "let the browser download this one" (background.js checks it). Only changes are reported.
  let skipDown = false;
  // initial spot of the button on a video: "<t|m|b><l|c|r>" (3x3 grid in the popup)
  let pos = DEFAULTS.overlayPos;
  setting("overlayPos").then((v) => { pos = v; }).catch(() => {});
  chrome.storage.onChanged.addListener((c, area) => {
    if (area !== "local") return;
    if (c.overlayPos) { pos = c.overlayPos.newValue ?? DEFAULTS.overlayPos; offsets = new Map(); }
  });
  const reportSkipKey = (down) => {
    if (skipDown === down) return;
    skipDown = down;
    send({ type: "skipKey", down });
  };
  for (const t of ["keydown", "keyup", "mousedown", "mouseup", "click"]) addEventListener(t, (e) => reportSkipKey(e.altKey), true);

  // Pressing a link that looks like a file (or carries a download attribute) wakes the connection to EDM before the click
  // completes, so a captured download is handed over without waiting for the relay to start.
  const PAGE_EXT = /\.(html?|php\d?|aspx?|jsp|cgi|shtml|xhtml)$/i;
  addEventListener("pointerdown", (e) => {
    const a = e.target?.closest?.("a[href]");
    if (!a || !isHttp(a.href)) return;
    let path = ""; try { path = new URL(a.href).pathname; } catch { return; }
    const last = path.slice(path.lastIndexOf("/") + 1);
    if (a.hasAttribute("download") || (/\.\w{1,5}$/.test(last) && !PAGE_EXT.test(last))) send({ type: "warm" });
  }, { capture: true, passive: true });
  addEventListener("blur", () => reportSkipKey(false));

  const host = document.createElement("div");
  host.style.cssText = "all:initial;position:fixed;z-index:2147483647;display:none;";
  const root = host.attachShadow({ mode: "closed" });
  root.innerHTML = `<style>
    .w{position:relative;font:12px system-ui,sans-serif}
    .bar{display:inline-flex;align-items:center;height:24px;background:#2b7de9;border-radius:12px;box-shadow:0 1px 4px #0006;
      user-select:none;-webkit-user-select:none}
    .bar:hover{background:#1f63c0}
    button{all:initial;box-sizing:border-box;display:inline-flex;align-items:center;justify-content:center;gap:4px;height:24px;
      font:600 11px/1 system-ui,sans-serif;color:#fff;cursor:pointer;touch-action:none}
    button.main{padding:0 6px 0 7px;border-radius:12px 0 0 12px;cursor:grab}
    button.main.drag{cursor:grabbing}
    button.x{width:20px;padding:0 4px 0 0;border-radius:0 12px 12px 0;opacity:.75}
    button.x:hover{opacity:1}
    svg{width:13px;height:13px;flex:none;display:block}
    .t{display:none;line-height:1;padding-bottom:1px}
    .lbl .t{display:inline}
    .menu{position:absolute;right:0;margin:4px 0;min-width:230px;max-height:60vh;overflow:auto;background:#1e2128;color:#eee;
      border:1px solid #3a3f4b;border-radius:8px;box-shadow:0 6px 24px #000a;padding:4px}
    .menu[hidden]{display:none}
    .menu.ltr{right:auto;left:0}
    .menu.up{bottom:100%}
    .menu:not(.up){top:100%}
    .grp{padding:8px 10px 3px;font-size:11px;letter-spacing:.04em;text-transform:uppercase;color:#9aa0aa;border-top:1px solid #3a3f4b;margin-top:3px}
    .row{padding:7px 10px;border-radius:5px;cursor:pointer;white-space:nowrap;font-size:13px}
    .row:hover{background:#2f6fd0;color:#fff}
    .note{padding:8px 10px;color:#bbb;max-width:300px;white-space:normal}
    .err{color:#ff8a8a}
  </style><div class="w"><div class="bar"><button class="main" title="Download with EDM"><svg viewBox="0 0 16 16" fill="none" stroke="#fff" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M8 2v8M4.5 6.5 8 10l3.5-3.5M3 13.5h10"/></svg><span class="t"></span></button><button class="x" title="Hide on this video"><svg viewBox="0 0 16 16" fill="none" stroke="#fff" stroke-width="2" stroke-linecap="round"><path d="M4 4l8 8M12 4l-8 8"/></svg></button></div><div class="menu" hidden></div></div>`;
  const btn = root.querySelector("button.main");
  const xbtn = root.querySelector("button.x");
  const label = root.querySelector(".t");
  // A status message ("…", "✓ Sent to EDM", an error) appears beside the icon until cleared.
  function setStatus(text = "") { label.textContent = text; btn.classList.toggle("lbl", !!text); }
  const menu = root.querySelector(".menu");
  let current = null, hideTimer = 0;
  const dismissed = new WeakSet(); // videos whose button was closed, for this page session
  let offsets = new Map();       // per video (page URL): where the user dragged the button, as fractions of the video's free space
  let dragging = false, moved = false;
  let anchorUrl = "", lastRect = null; // page URL and rectangle of the video the button was last shown on

  // Players in a frame the embedding page covers (COVERED_PLAYER_FRAMES, sites.js): the page that holds the frame draws the button.
  const FRAME_SELECTOR = COVERED_PLAYER_FRAMES.map((s) => `iframe[src*='${s}']`).join(", ");
  const inCoveredFrame = window !== top && COVERED_PLAYER_FRAMES.some((s) => (location.host + location.pathname).startsWith(s));

  function pageSrc(v) {
    if (v.tagName === "IFRAME") return "";
    const s = v.currentSrc || v.src || v.querySelector("source[src]")?.src || "";
    return isHttp(s) ? s : ""; // blob: URLs are resolved from network sniffing instead
  }

  // Whether v is the largest video on the page.
  function isMainVideo(v) {
    const area = (e) => { const r = e.getBoundingClientRect(); return r.width * r.height; };
    const a = area(v);
    return [...document.querySelectorAll("video")].every((o) => o === v || area(o) <= a);
  }
  // Facebook feeds give a post's timestamp link a placeholder href ("?__cft__=...") and swap in the real permalink
  // (/reel/ID/, /videos/ID/) only when the link is hovered or focused. Focusing it does the swap without a real hover.
  // Only on Facebook, and never while the user types: moving the focus would take it from the field.
  const onFacebook = onDomain(location.hostname, "facebook.com");
  const editable = (e) => !!e && (e.isContentEditable || !!e.matches?.("input, textarea, select"));
  function revealLinks(root) {
    if (!onFacebook) return;
    const prev = document.activeElement;
    if (editable(prev)) return;
    const links = root.querySelectorAll?.("a[href^='?']");
    if (!links?.length) return;
    for (const a of links) { a.focus({ preventScroll: true }); a.blur(); }
    if (prev && prev !== document.body && prev.isConnected) prev.focus({ preventScroll: true });
  }
  // In feeds (Facebook, X, Instagram) the tab URL is the feed; the video's own permalink is on a nearby link (PERMALINK, sites.js).
  function pageUrlFor(v) {
    if (isYouTubeVideoPage(location.href)) return location.href;
    // On a video page whose main (largest) video is hovered, the tab URL is the answer; nearby links are unrelated.
    // Not on X: a reply's video can be larger than the tweet's own, and every tweet carries its own permalink.
    if (PERMALINK.test(location.href) && !isTwitter(location.href) && isMainVideo(v)) return location.href;
    return nearLink(v);
  }

  // Walking up from the video (and focusing links on the way) is heavy on long feeds, and the overlay asks several times a second,
  // so the answer is kept per video. It is read again when the video changes source or starts playing, when the page URL changes,
  // and a few times over the first 2 s, because a feed preview can still carry the previous video's link when it first appears.
  // A video with no link of its own (the answer is the page URL) is re-read with a growing pause, in case its link turns up later.
  const SETTLE = [250, 600, 1200, 2000]; // ms after the first read
  const links = new WeakMap();
  function nearLink(v) {
    const now = performance.now(), src = v.currentSrc || v.src || "", page = location.href;
    let e = links.get(v);
    if (e && e.src === src && e.page === page && now < e.next) return e.url;
    if (!e || e.src !== src || e.page !== page) links.set(v, (e = { born: now, reads: 0, src, page }));
    e.url = walkForLink(v);
    e.reads++;
    const late = e.reads - SETTLE.length;
    e.next = late <= 0 ? e.born + SETTLE[e.reads - 1] : e.url === page ? now + Math.min(8000, 1000 * 2 ** late) : Infinity;
    return e.url;
  }
  function walkForLink(v) {
    for (let el = v, i = 0; el && i < 30; el = el.parentElement, i++) {
      if (el.querySelectorAll?.("video").length > 1) break; // above the post: the feed holds other videos too
      revealLinks(el);
      const a = el.matches?.("a[href]") ? el : el.querySelector?.("a[href]");
      const cands = el.querySelectorAll ? [...el.querySelectorAll("a[href]")] : [];
      if (a) cands.unshift(a);
      const hit = cands.find((c) => PERMALINK.test(c.href) && isHttp(c.href));
      if (hit && hit.href.split("#")[0] !== location.href.split("#")[0]) return hit.href;
      if (el.matches?.("article, [role=article]")) break; // do not leave the post
    }
    return location.href;
  }

  // A video counts only while its on-screen part is big enough for the button: YouTube moves a finished video up out of the page,
  // and its rectangle then still reaches the screen by a few pixels.
  const bigOnScreen = (r) => Math.min(r.right, innerWidth) - Math.max(r.left, 0) >= 200 && Math.min(r.bottom, innerHeight) - Math.max(r.top, 0) >= 120;

  function videoAt(x, y) {
    if (inCoveredFrame) return null; // the page around the frame draws the button
    let best = null;
    for (const v of document.querySelectorAll("video, " + FRAME_SELECTOR)) {
      const r = v.getBoundingClientRect();
      if (!bigOnScreen(r)) continue;
      if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) {
        if (!best || r.width * r.height > best.r.width * best.r.height) best = { v, r };
      }
    }
    return best;
  }

  // The button's video changed (YouTube's feed reuses one preview <video> for every thumbnail, so only the page URL tells them apart):
  // the open menu belonged to the previous video and goes away, and the new video's qualities are fetched.
  function setAnchor(u) {
    if (u !== anchorUrl) { anchorUrl = u; menu.hidden = true; }
    prefetch(u);
  }

  let lastMove = 0;
  document.addEventListener("mousemove", (e) => {
    const now = performance.now();
    if (now - lastMove < 100) return;
    lastMove = now;
    if (!connected()) { host.remove(); return; }
    const hit = videoAt(e.clientX, e.clientY);
    if (dragging) return;
    if (!hit || dismissed.has(hit.v)) { if (e.target !== host) schedule(); return; }
    current = hit.v;
    if (!host.isConnected) (document.fullscreenElement || document.documentElement).appendChild(host);
    host.style.display = "block";
    // Remembered now, because feed previews (YouTube home) vanish as soon as the pointer moves onto the button.
    setAnchor(pageUrlFor(current));
    lastRect = hit.r;
    place(hit.r);
    schedule(2500);
    track();
  }, { passive: true, capture: true });

  // Keep the button on its video while the page moves under it: scrolling, the comments panel opening, a resize, the next Short.
  // A video that collapses while the button is in use (feed previews stop when the pointer leaves the thumbnail) leaves the button where it was.
  let raf = 0, hostHover = false, urlAt = 0;
  const engaged = () => hostHover || dragging || !menu.hidden;
  function track() {
    cancelAnimationFrame(raf);
    const step = () => {
      if (host.style.display === "none" || !current) return;
      if (!dragging) {
        const r = current.getBoundingClientRect();
        const alive = current.isConnected && bigOnScreen(r);
        if (alive) {
          lastRect = r; place(r);
          // A feed preview can still carry the previous video's link when it first appears, so keep asking while the video is alive (nearLink decides when to re-read).
          if (performance.now() - urlAt > 200) { urlAt = performance.now(); setAnchor(pageUrlFor(current)); }
        }
        else if (!engaged()) { host.style.display = "none"; return; }
      }
      raf = requestAnimationFrame(step);
    };
    raf = requestAnimationFrame(step);
  }

  function place(r) {
    const w = host.offsetWidth || 46, h = host.offsetHeight || 24;
    const gx = { l: 8, c: (r.width - w) / 2, r: r.width - w - 8 }[pos[1]], gy = { t: 8, m: (r.height - h) / 2, b: r.height - h - 8 }[pos[0]];
    const fw = Math.max(0, r.width - w), fh = Math.max(0, r.height - h);
    const f = offsets.get(anchorUrl); // a dragged spot, as fractions of the free space, so it fits videos of any shape
    const x = f ? f.x * fw : Math.min(Math.max(0, gx), fw), y = f ? f.y * fh : Math.min(Math.max(0, gy), fh);
    host.style.left = Math.max(0, r.left + x) + "px";
    host.style.top = Math.max(0, r.top + y) + "px";
  }

  // Drag the button by its icon; a drag must never count as a click.
  let grab = null;
  btn.addEventListener("pointerdown", (e) => {
    if (e.button !== 0 || !current) return;
    const r = lastRect, h = host.getBoundingClientRect();
    grab = { px: e.clientX, py: e.clientY, dx: e.clientX - h.left, dy: e.clientY - h.top, r };
    moved = false;
    btn.setPointerCapture(e.pointerId);
  });
  btn.addEventListener("pointermove", (e) => {
    if (!grab) return;
    if (!moved && Math.hypot(e.clientX - grab.px, e.clientY - grab.py) < 4) return;
    moved = dragging = true;
    btn.classList.add("drag");
    clearTimeout(hideTimer);
    const fw = grab.r.width - host.offsetWidth, fh = grab.r.height - host.offsetHeight, clamp = (v) => Math.min(Math.max(0, v), 1);
    offsets.set(anchorUrl, { x: fw > 0 ? clamp((e.clientX - grab.dx - grab.r.left) / fw) : 0, y: fh > 0 ? clamp((e.clientY - grab.dy - grab.r.top) / fh) : 0 });
    place(grab.r);
  });
  const endDrag = () => { if (!grab) return; grab = null; btn.classList.remove("drag"); if (dragging) { dragging = false; schedule(2500); } };
  btn.addEventListener("pointerup", endDrag);
  btn.addEventListener("pointercancel", endDrag);

  xbtn.addEventListener("click", (e) => {
    e.preventDefault(); e.stopPropagation();
    if (current) dismissed.add(current);
    menu.hidden = true;
    host.style.display = "none";
  });

  function schedule(ms = 400) {
    clearTimeout(hideTimer);
    hideTimer = setTimeout(() => { if (menu.hidden && !hostHover) host.style.display = "none"; }, ms);
  }
  host.addEventListener("mouseenter", () => { hostHover = true; clearTimeout(hideTimer); });
  host.addEventListener("mouseleave", () => { hostHover = false; schedule(); });

  // Tell the background about plain http(s) video sources, in case the network sniffer missed them
  // (service worker asleep, cached response, request made before the extension loaded).
  const reported = new Set();
  function report() {
    for (const v of document.querySelectorAll("video, audio")) {
      const s = pageSrc(v);
      if (s && !reported.has(s)) { reported.add(s); send({ type: "pageSource", url: s }); }
    }
  }
  // Feeds mutate the DOM constantly, in every frame: one scan per 400 ms at most, however many mutation batches arrive.
  let reportTimer = 0;
  const reportSoon = () => { if (!reportTimer) reportTimer = setTimeout(() => { reportTimer = 0; report(); }, 400); };
  report();
  new MutationObserver(reportSoon).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ["src"] });
  const mediaEvent = (e) => { links.delete(e.target); report(); };
  document.addEventListener("loadedmetadata", mediaEvent, true);
  document.addEventListener("play", mediaEvent, true);

  // Quality menu: asked for on hover, so the background has it ready (or nearly) when the button is clicked. The background keeps
  // menus and decides when one is stale; the hover asks at most once per 15 s per video, because it fires several times a second.
  const asked = new Map(); // page URL -> time of the last hover ask
  const getMenu = (url, fresh = false) => send({ type: "formats", pageUrl: url, fresh });
  function prefetch(url) {
    const now = performance.now();
    if (now - (asked.get(url) ?? -Infinity) < 15000) return;
    asked.set(url, now);
    getMenu(url);
  }
  const closeMenu = () => { menu.hidden = true; schedule(); };
  document.addEventListener("mousedown", (e) => { if (!menu.hidden && e.target !== host) closeMenu(); }, true);
  addEventListener("keydown", (e) => { if (e.key === "Escape") closeMenu(); }, true);

  // Sends the page without the menu: downloadBest for a page with no quality list (not a known video site), downloadDirect when
  // "Download directly" is on. A qualityUnknown answer shows nothing: the caller opens the menu. While one is on its way, clicks
  // on the button are ignored, so a second click does not add the download twice.
  let sending = false;
  async function downloadPage(type) {
    setStatus("…");
    sending = true;
    const r = await send({ type, hint: current ? pageSrc(current) : "", pageUrl: anchorUrl });
    sending = false;
    if (r?.qualityUnknown) { setStatus(); return r; }
    setStatus(r?.ok ? sentText(r) : failText(r));
    setTimeout(setStatus, 4000);
    return r;
  }

  // A short message at the bottom of the page (sent by the background, e.g. when the YouTube audio track could not be detected).
  let toastHost = null, toastText = null, toastTimer = 0;
  chrome.runtime.onMessage.addListener((m) => {
    if (m?.type === "edmToast" && window === top) showToast(m.text);
  });
  function showToast(text) {
    if (!toastHost) {
      toastHost = document.createElement("div");
      toastHost.style.cssText = "all:initial;position:fixed;left:50%;bottom:72px;transform:translateX(-50%);z-index:2147483647;pointer-events:none;";
      const shadow = toastHost.attachShadow({ mode: "closed" });
      shadow.innerHTML = `<style>div{font:13px/1.35 system-ui,sans-serif;color:#fff;background:#1e2128e6;border:1px solid #3a3f4b;border-radius:8px;padding:8px 12px;max-width:380px;box-shadow:0 4px 16px #0008}</style><div></div>`;
      toastText = shadow.querySelector("div");
    }
    toastText.textContent = text;
    document.documentElement.append(toastHost);
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastHost.remove(), 5000);
  }

  // Open rightwards / downwards when the menu fits inside the video area, else leftwards / upwards. Call after every content change (size varies).
  function placeMenu() {
    const hr = host.getBoundingClientRect(), v = lastRect || { left: 0, top: 0, right: innerWidth, bottom: innerHeight };
    menu.classList.add("ltr"); menu.classList.remove("up"); // measure in the preferred right/down placement
    const mw = menu.offsetWidth, mh = menu.offsetHeight + 8; // + vertical margins
    const right = hr.left + mw <= v.right, left = hr.right - mw >= v.left;
    const down = hr.bottom + mh <= v.bottom, up = hr.top - mh >= v.top;
    menu.classList.toggle("ltr", right || !left); // right preferred; left only if right doesn't fit but left does
    menu.classList.toggle("up", !down && up);
  }

  // "On click" chooses the menu or a direct download, Shift+click the other one; a page that lists no video size opens the menu.
  btn.addEventListener("click", async (e) => {
    e.preventDefault(); e.stopPropagation();
    if (moved) { moved = false; return; } // end of a drag, not a click
    if (sending) return;
    if (!menu.hidden) return closeMenu();
    if (((await setting("buttonAction")) === "direct") !== e.shiftKey && !(await downloadPage("downloadDirect"))?.qualityUnknown) return;
    openMenu(false);
  });

  async function openMenu(retry) {
    const url = anchorUrl || location.href;
    clearTimeout(hideTimer);
    menu.hidden = false;
    menu.innerHTML = `<div class="note">Loading qualities…</div>`;
    placeMenu();
    const r = await getMenu(url, retry);
    if (url !== (anchorUrl || location.href)) return; // the button moved to another video while the list loaded
    if (r?.notVideo) { menu.hidden = true; return downloadPage("downloadBest"); }
    if (!r?.ok) {
      // Retry builds the menu again
      menu.innerHTML = `<div class="note err">${esc(errText(r?.error || "failed"))}</div><div class="row" data-retry>Retry</div>`;
      menu.querySelector("[data-retry]").onclick = () => openMenu(true);
      placeMenu();
      return;
    }
    menu.innerHTML = qualityRows(r.items);
    placeMenu();
    menu.querySelectorAll(".row").forEach((row) => row.onclick = async () => {
      menu.innerHTML = `<div class="note">Starting…</div>`;
      const d = await send({ type: "downloadFormat", choice: r.items[+row.dataset.n].id });
      // the button and menu now sit on another video: the answer goes to a toast, not into that video's menu
      const text = d?.ok ? sentText(d) : failText(d);
      if (url !== (anchorUrl || location.href)) return showToast(text);
      menu.innerHTML = `<div class="note${d?.ok ? "" : " err"}">${esc(text)}</div>`;
      setTimeout(closeMenu, d?.ok ? 2200 : 6000);
    });
  }
})();
