// Per-site rules shared by background.js and content.js: which pages are videos, how a page URL is normalised, and which
// sites have their own download link. Loaded first everywhere: by importScripts in Chrome's service worker, from
// background.scripts on Firefox, and ahead of content.js in content_scripts. `var` and function declarations, so a second
// load into the same page is harmless.
// tests/video-sites.json holds the sample URLs these rules and the host's PageInfo.VideoHosts are tested against.

// an http(s) address: the only kind EDM downloads or the page button reports
function isHttp(u) { return /^https?:/i.test(u); }
function hostOf(u) { try { return new URL(u).hostname.toLowerCase(); } catch { return ""; } }
// the domain itself or any subdomain of it
function onDomain(host, domain) { return host === domain || host.endsWith("." + domain); }
function isYouTube(u) { const h = hostOf(u); return onDomain(h, "youtube.com") || h === "youtu.be"; }
function isTwitter(u) { const h = hostOf(u); return onDomain(h, "x.com") || onDomain(h, "twitter.com"); }
function ytVideoId(u) {
  try {
    const x = new URL(u);
    return x.hostname === "youtu.be" ? x.pathname.slice(1) : x.searchParams.get("v") || (x.pathname.match(/^\/(?:shorts|live|embed)\/([\w-]+)/) || [])[1] || "";
  } catch { return ""; }
}

// Pages where the page URL itself identifies a video that yt-dlp (through EDM) can fetch, including the
// separate audio+video streams that players like YouTube use and that cannot be sniffed as one file.
var YOUTUBE_PAGE = /^https?:\/\/([\w-]+\.)?youtube\.com\/(watch|shorts\/|live\/|embed\/)/i;
var VIDEO_PAGE = [
  YOUTUBE_PAGE,
  /^https?:\/\/youtu\.be\//i,
  /^https?:\/\/([\w-]+\.)?facebook\.com\/(watch|reel\/|[^/]+\/videos\/|share\/(v|r)\/|video\.php|[^/]+\/posts\/)/i,
  /^https?:\/\/fb\.watch\//i,
  /^https?:\/\/(www\.|mobile\.)?(x|twitter)\.com\/[^/]+\/status\//i,
  /^https?:\/\/([\w-]+\.)?instagram\.com\/(reel|reels|p|tv)\//i,
  /^https?:\/\/([\w-]+\.)?tiktok\.com\/(@[^/]+\/video\/|t\/|v\/)/i,
  /^https?:\/\/(www\.|player\.)?vimeo\.com\/(video\/)?\d+/i,
  /^https?:\/\/([\w-]+\.)?reddit\.com\/r\/[^/]+\/comments\//i,
  /^https?:\/\/([\w-]+\.)?dailymotion\.com\/video\//i,
  /^https?:\/\/([\w-]+\.)?twitch\.tv\/(videos\/|[^/]+\/clip\/)/i,
];
function isVideoPage(u) { return !!u && VIDEO_PAGE.some((r) => r.test(u)); }
// A YouTube page showing one video: there the tab URL names the video under the pointer.
function isYouTubeVideoPage(u) { return !!u && YOUTUBE_PAGE.test(u); }

// One page URL per video, so the host's extraction cache is hit by the menu's prefetch and by the click that follows.
function pageKey(u) {
  try {
    const x = new URL(u);
    // watch, shorts, live, embed and youtu.be links of one video all become the same watch URL
    if (isYouTube(u)) { const id = ytVideoId(u); if (id) return `https://www.youtube.com/watch?v=${id}`; }
    if (onDomain(x.hostname, "youtube.com")) x.search = "";
    for (const k of ["__tn__", "__cft__", "__xts__", "ref"]) x.searchParams.delete(k);
    if (isTwitter(u)) { x.searchParams.delete("s"); x.searchParams.delete("t"); }
    x.hash = "";
    return x.toString();
  } catch { return u; }
}

// In feeds (Facebook, X, Instagram) the tab URL is the feed; the video's own permalink is on a nearby link.
// The segment must be followed by an id: a page's "/videos/" tab or a caption's "/reel/hashtag/?q=..." link is not a video.
var PERMALINK = /\/(videos?|reel|reels|status|p|tv|posts)\/(?!hashtag\b)[^/?#]|[?&]v=|video\.php/i;

// Players in a frame that the embedding page covers with its own layer (e.g. Google Drive's viewer): the frame never receives the
// pointer over the video, so content.js draws the button from the page that holds the frame, over the frame. A site with the same
// problem is added here: the start of the frame's address, without the scheme.
var COVERED_PLAYER_FRAMES = [
  "youtube.googleapis.com/embed",
];

// Sites whose video page is a file page that yt-dlp cannot read, but whose own download link works with the browser's cookies.
// A site is added with a page pattern (the file id is the first capture group that matched) and a function that builds the
// download link from the id and the page URL.
var FILE_PAGE_LINKS = [
  {
    // Google Drive: with several Google accounts signed in, the link opens only for the account named by authuser (default 0),
    // which the page URL carries as ?authuser=N when it is not account 0.
    page: /^https?:\/\/(?:drive|docs)\.google\.com\/(?:file\/(?:u\/\d+\/)?d\/([\w-]+)|open\?(?:[^#]*&)?id=([\w-]+))/i,
    link: (id, pageUrl) => {
      let account = "";
      try { account = new URL(pageUrl).searchParams.get("authuser") ?? (new URL(pageUrl).pathname.match(/^\/(?:[^/]+\/)*u\/(\d+)\//) || [])[1] ?? ""; } catch {}
      return `https://drive.usercontent.google.com/download?id=${id}&export=download&confirm=t${account === "" ? "" : "&authuser=" + account}`;
    },
  },
];
// The first page URL that has a download link of its own gives that link, else "".
function filePageLink(...pageUrls) {
  for (const u of pageUrls) {
    for (const s of FILE_PAGE_LINKS) {
      const m = u && s.page.exec(u);
      if (m) return s.link(m[1] || m[2], u);
    }
  }
  return "";
}
