# Easy Download Manager

## Building EDM

ALWAYS USE `tools/build.ps1` for building EDM after making any changes that need EDM rebuild. It publishes the GUI and the CLI into the folder `app/`, launches `app/EasyDownloadManager.exe --background` (tray only, no main window), and prints one line (`OK pid N`) or only the compiler errors.

Every change under `extension/` also bumps `version` in `extension/manifest.json`.

## Versioning

The app, CLI and Core share one version, `<Version>` in `Directory.Build.props`. The installer and the release workflow read it, and the release tag must be `v<that version>`. The extension version lives in `extension/manifest.json` and is bumped on its own for extension-only changes.

## Testing

After any change, run `pwsh -NoProfile -File tools/test.ps1`. It runs the C# engine tests, the extension unit tests and the extension browser test, and ends with `ALL SUITES PASS` or the list of failed suites. `-Full` adds the slow C# tier, `-Only <text>` limits the C# run to matching groups, and `-SkipBrowser` leaves out the browser test (use it only when nothing under `extension/` changed).

Report post-build like this:
- App rebuit and running (pid N)
- Extension changed, new version: <version> / unchanged

## No backward compatibility

The app is unreleased and still in development. Do not add backward compatibility, fallbacks or migration code for data saved by earlier builds (`jobs.json`, `history.jsonl`, `batches.json`, settings). When a new field is added, items that lack it simply show or do nothing for that field. This holds even when the lack of compatibility breaks the app with existing saved data; in that case, tell the user instead of adding compatibility code.
