---
name: extension-browser-test
description: Test or debug the EDM browser extension in a real Chromium (automated browser test, or an interactive browser). Use after any change under extension/ or when the user wants to try the extension in a browser.
---

Rules:
- Always use Playwright Chromium (newest `chromium-*` under `%LOCALAPPDATA%\ms-playwright`; install with `npx playwright install chromium`).
- Secondary monitor only.
- Every change under `extension/` bumps `version` in `extension/manifest.json`.

Automated: `pwsh -NoProfile -File tools/test.ps1` (extension unit test, then `tests/extension/browser.test.mjs`; the browser test places itself on monitor 2, stubs the EDM host so nothing reaches the real EDM, closes the browser and deletes its profile). `-Only <text>` only narrows the C# run. Ports 9333 (`EDM_CDP_PORT`) and 8765/8766 (`EDM_WEB_PORT`) must be free; the test fails if a browser already answers on 9333.

Interactive (to look at the extension, or an end-to-end run with the real EDM):
1. Launch the Chromium exe with a fresh `--user-data-dir` (temp), `--load-extension=<repo>\extension`, `--disable-features=DisableLoadExtensionCommandLineSwitch`, `--no-first-run`, `--no-default-browser-check`.
2. `pwsh -NoProfile -File tools/maximize-on-monitor2.ps1 -ProcessId <pid>` (pwsh, not Windows PowerShell 5.1, which fails to compile it here); it moves the main window to the secondary monitor, maximizes it and prints `OK`. Pass no window positions or sizes.
3. The real EDM must be running for end-to-end sends (`tools/build.ps1`). `edm.log` shows the extension side (`ext`, areas `menu`, `page`, `edm`, `relay`, `capture`).

Report: extension changed with new version `<version>`, or unchanged.
