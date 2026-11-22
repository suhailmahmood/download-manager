# Automated UI testing

How an agent drives the real app UI to test, debug or fix a UI issue, without touching the user's mouse or keyboard. The harness is `--ui-commands` (`src/EDM.App/Diagnostics/UiCommands.cs`, dev-only, see `docs/dev-only.md`).

## Rules

- Work on the secondary monitor only (1080p). `move` puts the window there. Never use the primary monitor.
- Never synthesize input (`SendInput`, `PostMessage`, mouse or keyboard simulation). It captures the user's mouse and Defender blocks it. Do not write `.ps1` files for this either: Defender blocks scripts that import window or input APIs. Use inline PowerShell, as below.
- The app is single-instance, and testing restarts it. The user's own running copy is stopped too, and settings changed during a test (theme, material) are saved. Tell the user which settings the run ended on.

## Run

Start the app from `app\` (after `tools/build.ps1`) with the hook, then append command lines to the file. The app reads and deletes the file about every 40 ms and runs the lines in order.

```powershell
$f = "$env:TEMP\edm-cmd.txt"; $o = "$env:TEMP\run1.jpg"
Get-Process EasyDownloadManager,edm -ea 0 | Stop-Process -Force; Start-Sleep 1; Remove-Item $f,$o -ea 0
Start-Process "<repo>\app\EasyDownloadManager.exe" -ArgumentList '--ui-commands',$f; Start-Sleep 3
Set-Content $f "move`nclick Settings`nclick Blur`nclick Save`nmove`nshot blur`nsheet $o"
while (-not (Test-Path $o)) { Start-Sleep -Milliseconds 200 }   # sheet is the last command: its file means the run is done
```

Add a timeout to the wait loop. A command that matches nothing is skipped silently, so check `dump` output or a screenshot rather than assuming it worked. A normal Settings, pick, Save, shot cycle takes about 1 s.

## Commands

One per line. Labels match, case-insensitively, a control's visible text, tooltip, `AutomationId` or `Name`; `label#2` picks the second match. Commands act on the front window: the active one, else the last one shown, so an open dialog wins over the main window.

| Command | What it does |
|---|---|
| `click <label>` | Presses a button, toggle or tab exactly as a real click would (toggles flip, `IsCancel` buttons close their dialog). |
| `text <label>=<value>` | Sets a TextBox. |
| `select <combo>=<item text>` | Picks a ComboBox item. |
| `set <slider>=<number>` | Sets a Slider (in the slider's own range, e.g. 0-100). |
| `key <Key name>` | Sends a key (`Enter`, `Escape`, `Delete`, `Tab`...) to the focused element. Enter and Escape also press the dialog's default and cancel buttons. No modifiers (no `Ctrl+V`). |
| `tray <menu item text>` | Runs a tray menu item (e.g. `tray Settings...`). The popup itself is not shown. |
| `close` | Closes the front window, unless it is the main one. |
| `dump` | Writes the front window's control labels, one per line, to `<file>.out`. Use it to find labels. |
| `wait <ms>` | Pauses the following lines. Rarely needed: each command already waits for the previous one to render. |
| `move` | Puts the front window on the secondary monitor (1400x880, topmost). Run it after each window opens or the main window is recreated. |
| `shot <label>` | Captures the secondary monitor's top-left 1500x960 as shown on screen, DWM materials included. |
| `shotdelay <ms>` | Sets the wait before `shot` (default 150). |
| `sheet <path>` | Writes all captures since the last sheet as one tiled JPEG (760 px tiles, 2 per row) and clears them. |

## Results

- `sheet <path>` produces the JPEG to look at. Read this one: it is small, so it is cheap.
- The same call saves each capture full-size as `<path without extension>-shots\NN-label.png`. Open one only when a tile is too small to judge.
- Window position and size, and anything outside WPF (file pickers, message boxes, the tray popup), are not reachable.
- Compare screenshots by pixels, not by eye, when judging "did it settle" or "did it change": two captures of an unchanged screen differ by about 1% of pixels (compression and cursor), so use a threshold.

## Not covered

List rows (select, double-click, context menu), drag and drop, scrolling, hover states, modifier keys, and real mouse hit-testing.
