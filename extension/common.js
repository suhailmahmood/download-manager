// Settings and text helpers shared by the popup, the content script and the background. The background and the content script
// load it after sites.js; the popup loads it alone, so nothing here may use sites.js.

// Every saved setting with its default; read with setting() so a default is written in one place only.
// buttonAction: what a press on the popup's or the page's download button does, "menu" (the quality menu) or "direct" (downloads at
// directQuality without the menu: the most quality, for example 720 for 720p, 0 for the best). Shift+click does the other one.
var DEFAULTS = { autoCapture: true, codec: "small", ytAudio: "original", overlayPos: "tr", buttonAction: "menu", directQuality: 0 };
async function setting(key) { return (await chrome.storage.local.get({ [key]: DEFAULTS[key] }))[key]; }

// A plain audio or video file, by the extension of its address's path: "audio", "video", or "" for anything else. .ts and .aac are
// left out: on the web they are almost always pieces of an HLS stream (background.js skips them as segments), not whole files.
var VIDEO_FILE_EXT = /\.(mp4|m4v|webm|mkv|mov|flv|avi|wmv|mpg|mpeg|3gp)$/i;
var AUDIO_FILE_EXT = /\.(mp3|m4a|ogg|oga|opus|wav|flac|wma)$/i;
function mediaFileKind(u) {
  let p = "";
  try { p = new URL(u).pathname; } catch { return ""; }
  return VIDEO_FILE_EXT.test(p) ? "video" : AUDIO_FILE_EXT.test(p) ? "audio" : "";
}

function esc(s) { return String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c])); }

// host/yt-dlp errors are long and full of URLs: the first line, no links, a friendly text for the common case.
function errText(e) {
  let s = String(e || "").split("\n")[0].replace(/^yt-dlp:\s*(ERROR:\s*)?/i, "").replace(/https?:\/\/\S+/g, "").replace(/\s+/g, " ").trim();
  if (/unsupported url/i.test(s)) s = "This page has no video EDM can download.";
  else if (s.length > 240) s = s.slice(0, 240) + "…";
  return s || "Failed";
}
// what a menu or button says after the host answered an add
function sentText(d) { return "✓ Sent to EDM" + (d?.title ? ": " + d.title.slice(0, 40) : ""); }
function failText(d) { return "✗ " + errText(d?.error || "failed"); }

// The quality menu's rows, "Audio only" ones under their own heading. Used by the popup and the page button.
function qualityRows(items) {
  let audioHdr = false;
  return items.map((i, n) => {
    const g = i.audio && !audioHdr ? (audioHdr = true, `<div class="grp">Audio only</div>`) : "";
    return `${g}<div class="row" data-n="${n}">${esc(i.label)}</div>`;
  }).join("");
}
