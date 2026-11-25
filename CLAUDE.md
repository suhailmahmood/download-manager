# Easy Download Manager

## Building EDM

ALWAYS USE `tools/build.ps1` for building EDM after making any changes that need EDM rebuild. It publishes the GUI and the CLI into the folder `app/`, launches `app/EasyDownloadManager.exe --background` (tray only, no main window), and prints one line (`OK pid N`) or only the compiler errors.

Every change under `extension/` also bumps `version` in both `extension/manifest.json` and `extension/manifest.firefox.json`, to the same value (a test checks that they match).

## Versioning

The app, CLI and Core share one version, `<Version>` in `Directory.Build.props`. The installer and the release workflow read it, and the release tag must be `v<that version>`. The extension version lives in its two manifests and is bumped on its own for extension-only changes.

## Testing

After any change, run `pwsh -NoProfile -File tools/test.ps1`. It runs the C# engine tests, the extension unit tests and the extension browser test, and ends with `ALL SUITES PASS` or the list of failed suites. `-Full` adds the slow C# tier, `-Only <text>` limits the C# run to matching groups, and `-SkipBrowser` leaves out the browser test (use it only when nothing under `extension/` changed).

Report post-build like this:
- App rebuit and running (pid N)
- Extension changed, new version: <version> / unchanged

## When testing App ui or browse extension
- To test, debug or fix app UI on your own, drive the app with the `--ui-commands` harness described in `docs/ui-testing.md` (no mouse or keyboard simulation).
- Always do app UI testing or browser extension testing on the secondary monitor if it is available.
- To put a window there, launch the app or browser normally, then run `pwsh -NoProfile -File tools/maximize-on-monitor2.ps1 -ProcessId <pid>`. It moves the process's main window to the secondary monitor and maximizes it, and prints `OK`. Use `pwsh`: Windows PowerShell 5.1 fails to compile the script on this machine. Do not pass window positions or sizes on the command line. `tests/extension/browser.test.mjs` already runs the script.
- For any testing meant for Chromium-based browsers (Chrome, Edge, etc.), first try Chromium (the Playwright build under `%LOCALAPPDATA%\ms-playwright`), launched with `--load-extension`. Branded Chrome 137+ ignores that flag.

## No backward compatibility

The app is unreleased and still in development. Do not add backward compatibility, fallbacks or migration code for data saved by earlier builds (`jobs.json`, `history.jsonl`, `batches.json`, settings). When a new field is added, items that lack it simply show or do nothing for that field. This holds even when the lack of compatibility breaks the app with existing saved data; in that case, tell the user instead of adding compatibility code.

## Dev-only pieces

`docs/dev-only.md` lists the diagnostics that exist only for development, including the `extract.log` file holding every yt-dlp run (URL, attempt type, outcome, duration, and the raw error of a failed run). Read it when debugging a failed video extraction.
