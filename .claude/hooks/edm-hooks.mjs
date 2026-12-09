// Project hooks for EDM. Usage: node edm-hooks.mjs <guard|track|stop>; Claude Code passes the event as JSON on stdin.
//   guard (PreToolUse)   denies UI-test hazards and `-SkipBrowser` while extension/ is changed.
//   track (PostToolUse)  records a successful tools/build.ps1 or tools/test.ps1 run.
//   stop  (Stop)         blocks finishing when extension/ changed without a manifest version bump, or when changed
//                        code was not rebuilt (src/) or not tested (src/, extension/, tests/) after its last edit.
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import crypto from "node:crypto";

const input = JSON.parse(fs.readFileSync(0, "utf8") || "{}");
const git = (...a) => execFileSync("git", a, { cwd: input.cwd, encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] });
const root = git("rev-parse", "--show-toplevel").trim();
const changed = () => git("status", "--porcelain=v1", "-uall").split("\n").filter(Boolean).map((l) => l.slice(3).split(" -> ").pop().replace(/^"|"$/g, ""));
const under = (files, ...prefixes) => files.filter((f) => prefixes.some((p) => f.startsWith(p)));
const marker = (name) => path.join(os.tmpdir(), "edm-hooks-" + crypto.createHash("md5").update(root).digest("hex").slice(0, 8) + "-" + name);
const mtime = (f) => { try { return fs.statSync(f).mtimeMs; } catch { return 0; } };
const newest = (files) => Math.max(0, ...files.map((f) => mtime(path.join(root, f))));
const deny = (reason) => out({ hookSpecificOutput: { hookEventName: "PreToolUse", permissionDecision: "deny", permissionDecisionReason: reason } });
const out = (o) => { console.log(JSON.stringify(o)); process.exit(0); };

const mode = process.argv[2];

if (mode === "guard") {
  const t = input.tool_input ?? {};
  const text = t.command ?? t.content ?? t.new_string ?? "";
  const file = (t.file_path ?? "").replaceAll("\\", "/");
  const apiImport = /Add-Type|DllImport|ctypes|pyautogui|pynput|AutoHotkey/i;
  const inputApi = /SendInput|PostMessage|SendMessage|mouse_event|keybd_event|SetCursorPos|SendKeys|pyautogui|pynput|AutoHotkey/i;
  if (apiImport.test(text) && inputApi.test(text))
    deny("docs/ui-testing.md: never synthesize mouse/keyboard input (SendInput, PostMessage, SendKeys...). Drive the UI with --ui-commands.");
  if (/\.ps1$/i.test(file) && !/tools\/maximize-on-monitor2\.ps1$/.test(file) && /DllImport|user32/i.test(text))
    deny("docs/ui-testing.md: Defender blocks .ps1 files that import window or input APIs. Use inline PowerShell, or --ui-commands.");
  if (/tools[\/]test\.ps1/.test(text) && /-SkipBrowser/i.test(text) && under(changed(), "extension/").length)
    deny("-SkipBrowser is only for runs where nothing under extension/ changed, and extension/ has changes. Run the browser test.");
  process.exit(0);
}

if (mode === "track") {
  const cmd = input.tool_input?.command ?? "";
  const r = input.tool_response ?? {};
  const text = [typeof r === "string" ? r : "", r.stdout, r.output].filter(Boolean).join("\n");
  if (/tools[\/]build\.ps1/.test(cmd) && /^OK pid \d+\s*$/m.test(text)) fs.writeFileSync(marker("build"), "");
  if (/tools[\/]test\.ps1/.test(cmd) && /^ALL SUITES PASS\s*$/m.test(text)) fs.writeFileSync(marker("test"), "");
  process.exit(0);
}

if (mode === "stop") {
  if (input.stop_hook_active) process.exit(0);
  const files = changed();
  const problems = [];

  if (under(files, "extension/").length) {
    const now = JSON.parse(fs.readFileSync(path.join(root, "extension/manifest.json"), "utf8")).version;
    let head = null;
    try { head = JSON.parse(git("show", "HEAD:extension/manifest.json")).version; } catch {}
    if (head && head === now) problems.push(`extension/ changed but its manifest version is still ${now}: bump it in extension/manifest.json.`);
  }
  const code = under(files, "src/", "Directory.Build.props");
  if (code.length && newest(code) > mtime(marker("build")))
    problems.push("Code under src/ changed after the last successful tools/build.ps1: rebuild with it.");
  const tested = under(files, "src/", "extension/", "tests/", "Directory.Build.props");
  if (tested.length && newest(tested) > mtime(marker("test")))
    problems.push("Code changed after the last passing tools/test.ps1 (ALL SUITES PASS): run `pwsh -NoProfile -File tools/test.ps1`.");

  if (problems.length) out({ decision: "block", reason: problems.join("\n") + "\nIf you cannot do this, say so in the final report." });
  process.exit(0);
}
