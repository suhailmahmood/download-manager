---
name: diagnose-download
description: Diagnose a failed or slow EDM download or quality menu (403, "unavailable", "needs login", "something went wrong reading this video", extension send failures) from the logs, saved job state, and a reproduction if needed.
---

Files are in `%LOCALAPPDATA%\EDM`: `edm.log`, `extract.log` (each with a `.old` roll), `jobs.json`, `history.jsonl`, and `tools\` (yt-dlp, deno, ffmpeg). Formats: `docs/dev-only.md`. Never print cookies, header values or signatures; of a signed URL show only `expire`, `ip`, `c`, `itag`, `mime`.

1. Pin the download by time window, page URL or those URL fields. Grep the logs; do not read them whole.
2. `edm.log` (`time  writer  area  message`): follow the flow and find the first failing step: `menu`, `page`, `edm`, `relay`, `capture` (extension to app), `request`, `job`, `http`, `mux` (transfer). Refusals log status, headers and body start.
3. `extract.log`, for "unavailable", "needs login" or a slow menu: attempt type, outcome, duration, and the raw yt-dlp error (users only see the friendly message).
4. `jobs.json` / `history.jsonl`: `Failure`, `State`, `Request`. Compare `expire` with the failure time.
5. If that does not settle it, reproduce in a scratch folder with the tools in `tools\`:
   - `yt-dlp.exe -J --no-playlist --js-runtimes "deno:<tools>\deno.exe" -- <page url>`, then inspect `formats`.
   - Probe the chosen URL with ranged requests and yt-dlp's headers.
   - `app\edm.exe get <url> [-a <audio url>] -r <referrer>` (EDM's own downloader) or `edm page <url>` (whole page path). Fails here but not in the probe: EDM's request is at fault. Fails in both: the source or network (fresh video CDN links are refused for their first seconds).
6. Report the failing step, the quoted evidence, the likely cause, and what is not established. No code change until a log or reproduction shows the cause. If the needed step has no log line, say which.
