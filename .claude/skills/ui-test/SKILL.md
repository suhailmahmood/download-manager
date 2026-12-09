---
name: ui-test
description: Drive the real EDM WPF UI to test, debug or fix a UI issue with the --ui-commands harness and screenshots on the secondary monitor. Use for any app UI check; never for the browser extension.
---

Full command list and rules: `docs/ui-testing.md`. Read it first.

Hard rules:
- Secondary monitor only (`move` after every window opens or is recreated). Never the primary.
- No synthesized input: no `SendInput`, `PostMessage`, `SendKeys`, mouse or keyboard simulation. No `.ps1` files that import window or input APIs (Defender blocks them). Use inline PowerShell.

Steps:
1. Rebuild with `tools/build.ps1` if code changed. It launches the app in the background; the harness needs its own launch.
2. Stop `EasyDownloadManager` and `edm` (this also stops the user's running copy), start `app\EasyDownloadManager.exe --ui-commands <file>`, then append command lines to the file. Use the run snippet in the doc, with a timeout on the wait loop (`sheet` is the last command; its output file means the run finished).
3. Find labels with `dump` (output goes to `<file>.out`) before clicking. An unmatched command is skipped silently, so verify with `dump` or a screenshot.
4. Read the `sheet` JPEG. Open a full-size `-shots\NN-label.png` only when a tile is too small. Judge "changed or settled" by pixel difference with a threshold (an unchanged screen differs by about 1%).
5. Not reachable: list rows, drag and drop, scrolling, hover, modifier keys, file pickers, message boxes, the tray popup. Say so instead of claiming a pass.
6. Finish: restart the user's app with `Start-Process app\EasyDownloadManager.exe -ArgumentList --background`, and tell the user which settings (theme, material, ...) the run ended on, since tests save them.
