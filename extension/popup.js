const $ = (id) => document.getElementById(id);
// a message to the background; a failure (the worker could not answer) comes back as a failed answer
const msg = (m) => chrome.runtime.sendMessage(m).catch((e) => ({ ok: false, error: e.message }));
let tabId = -1;
// the short text is shown, the full error stays in the tooltip
function showErr(e) {
  const full = String(e || "");
  $("err").textContent = full ? errText(full) : ""; $("err").title = full;
}
// what the page button says: a plain audio or video file (mediaFileKind, the rule the background downloads such a tab by) is
// downloaded as such, anything else is a page to extract from
function pageLabel(url) {
  const kind = mediaFileKind(url);
  return kind ? `⬇ Download this ${kind}` : "⬇ Download video from this page";
}

async function init() {
  // one read for every setting, alongside the tab lookup: the popup is filled in a single step
  const [[tab0], s] = await Promise.all([
    chrome.tabs.query({ active: true, currentWindow: true }),
    chrome.storage.local.get(DEFAULTS),
  ]);
  tabId = tab0.id;
  // The quality list is asked for as the popup opens, so it is usually ready (or nearly) when the button is pressed. The
  // background keeps it, and builds it again when a setting it depends on has changed. After a failed answer the next press asks afresh.
  let failed = false;
  const getFormats = (url) => msg({ type: "formats", pageUrl: url, tabId, fresh: failed });
  if (/^https?:/i.test(tab0.url || "")) getFormats(tab0.url);
  $("auto").checked = s.autoCapture;
  $("auto").onchange = () => chrome.storage.local.set({ autoCapture: $("auto").checked });
  $("codec").value = s.codec;
  $("codec").onchange = () => chrome.storage.local.set({ codec: $("codec").value });
  $("ytaudio").value = s.ytAudio;
  $("ytaudio").onchange = () => chrome.storage.local.set({ ytAudio: $("ytaudio").value });
  // the note says what Shift+click does: the other action
  const showShift = () => $("shiftNote").textContent = $("action").value === "direct" ? "Shift+click opens the quality menu." : "Shift+click downloads directly.";
  $("action").value = s.buttonAction;
  $("action").onchange = () => { chrome.storage.local.set({ buttonAction: $("action").value }); showShift(); };
  $("quality").value = String(s.directQuality);
  $("quality").onchange = () => chrome.storage.local.set({ directQuality: Number($("quality").value) });
  showShift();

  // 3x3 position picker for the page button's initial spot
  const cur = s.overlayPos;
  for (const v of ["t", "m", "b"]) for (const h of ["l", "c", "r"]) {
    const b = document.createElement("button");
    b.dataset.pos = v + h; b.title = { t: "Top", m: "Middle", b: "Bottom" }[v] + " " + { l: "left", c: "center", r: "right" }[h];
    if (v + h === cur) b.className = "on";
    b.onclick = () => {
      chrome.storage.local.set({ overlayPos: b.dataset.pos });
      $("pos").querySelectorAll("button").forEach((x) => x.classList.toggle("on", x === b));
    };
    $("pos").append(b);
  }

  $("page").textContent = pageLabel(tab0.url);
  const showMenu = (html) => { $("menu").hidden = false; $("menu").innerHTML = html; };
  // Sends the page without the menu: downloadBest (no quality list) or downloadDirect ("Download directly"). A qualityUnknown
  // answer shows nothing: the caller opens the menu.
  const sendPage = async (type, url) => {
    $("menu").hidden = true;
    $("page").disabled = true; $("page").textContent = "Extracting… (can take ~10 s)";
    const d = await msg({ type, pageUrl: url, hint: "", tabId });
    $("page").disabled = false;
    $("page").textContent = d?.ok ? "✓ " + (d.title || "Sent to EDM") : pageLabel(url);
    if (!d?.qualityUnknown) showErr(d?.ok ? "" : d?.error || "failed");
    return d;
  };
  // "On click" chooses the menu or a direct download, Shift+click the other one; a page that lists no video size opens the menu.
  $("page").onclick = async (e) => {
    const t = await chrome.tabs.get(tabId);
    if (!$("menu").hidden) { $("menu").hidden = true; return; }
    showErr("");
    if (($("action").value === "direct") !== !!e.shiftKey && !(await sendPage("downloadDirect", t.url))?.qualityUnknown) return;
    showMenu(`<div class="note">Loading qualities… (can take ~10 s)</div>`);
    const r = await getFormats(t.url);
    failed = !r?.ok;
    if (r?.notVideo) { await sendPage("downloadBest", t.url); return; } // no quality list: the best source the page shows, else the extractor
    if (!r?.ok) { $("menu").hidden = true; showErr(r?.error || "failed"); return; }
    showMenu(qualityRows(r.items));
    $("menu").querySelectorAll(".row").forEach((row) => row.onclick = async () => {
      showMenu(`<div class="note">Starting…</div>`);
      const d = await msg({ type: "downloadFormat", tabId, choice: r.items[+row.dataset.n].id });
      if (d?.ok) showMenu(`<div class="note">${esc(sentText(d))}</div>`);
      else { $("menu").hidden = true; showErr(d?.error || "failed"); }
    });
  };
}

init();
