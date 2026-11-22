/// <summary>Managed helper tools (ffmpeg, yt-dlp, deno): source choice, warnings, versions and installs.</summary>
static class ToolsTests
{
    [Group("tools: managed tools", Exclusive = true)] // puts a folder on PATH
    static async Task Managed(TestContext test)
    {
        // managed tools: source choice, effective file, warnings, versions, install target (fakes for PATH, versions, releases and installs)
        {
            var dir = test.Dir("tools");
            var own = Path.Combine(dir, "own", "tool.exe"); Directory.CreateDirectory(Path.GetDirectoryName(own)!);
            var onPathFile = Path.Combine(dir, "path", "tool.exe"); Directory.CreateDirectory(Path.GetDirectoryName(onPathFile)!);
            var local = Path.Combine(dir, "local", "tool.exe"); Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            string? pathHit = null, fallback = null; var installs = new List<string?>(); string newest = "2025.01.01"; var looks = 0; var reads = 0;
            var versions = new Dictionary<string, string>();
            int id = 0;
            ManagedTool Mk(string? name = null) => new(name ?? "tool-" + ++id, "tool.exe", own,
                p => { reads++; return Task.FromResult(versions.TryGetValue(p, out var v) ? v : null); },
                _ => { looks++; return Task.FromResult(newest); },
                (pr, ct, target) => { installs.Add(target); File.WriteAllText(target!, "x"); versions[target!] = newest; return Task.FromResult(target!); },
                _ => pathHit, _ => fallback);

            var t = Mk();
            t.Choose("");
            test.Check("tool: empty setting with nothing on PATH and no EDM copy chooses nothing, shows no path", t.Source == ToolSource.None && t.Configured == "" && t.DisplayPath == "" && t.Effective == null && t.MissingReason == "No copy is selected");
            t.Source = ToolSource.Own;
            test.Check("tool: EDM's copy shows no path while the file does not exist", t.DisplayPath == "" && t.Configured == own);
            File.WriteAllText(own, "x"); t.Choose("");
            test.Check("tool: empty setting with an EDM copy and nothing on PATH means EDM's copy", t.Source == ToolSource.Own && t.DisplayPath == own); File.Delete(own);
            {
                var fbDir = Path.Combine(dir, "fb"); Directory.CreateDirectory(fbDir); File.WriteAllText(Path.Combine(fbDir, "fbtool.exe"), "x");
                var oldPath = Environment.GetEnvironmentVariable("PATH");
                Environment.SetEnvironmentVariable("PATH", fbDir + Path.PathSeparator + oldPath);
                try { test.Check("tool: a configured path that does not exist falls back to the copy on PATH at run time", Tools.Find(own, "fbtool.exe") == Path.Combine(fbDir, "fbtool.exe")); }
                finally { Environment.SetEnvironmentVariable("PATH", oldPath); }
            }
            pathHit = onPathFile; t.Choose("");
            test.Check("tool: empty setting with the tool on PATH means PATH, saved as empty", t.Source == ToolSource.Path && t.Configured == "" && t.DisplayPath == onPathFile);
            t.Choose(own.ToUpperInvariant());
            test.Check("tool: EDM's tools-folder path (any case) means EDM's copy", t.Source == ToolSource.Own);
            t.Choose(local);
            test.Check("tool: any other path means a local copy", t.Source == ToolSource.Local && t.LocalPath == local && t.Configured == local);
            t.Choose("  " + local + "  ");
            test.Check("tool: saved path is trimmed", t.Configured == local);

            var dw = Mk(); pathHit = null; dw.Choose(local);
            test.Check("tool: a missing choice with no other file anywhere has nothing to discard", dw.DiscardWarning() == null);
            pathHit = onPathFile; File.WriteAllText(onPathFile, "x");
            test.Check("tool: a missing choice while the tool is on PATH is discarded, saying so", dw.DiscardWarning()!.Contains("will be discarded"));
            pathHit = null; File.WriteAllText(own, "x"); dw.Source = ToolSource.Local; dw.LocalPath = "";
            test.Check("tool: a missing choice while EDM's copy exists is discarded", dw.DiscardWarning() != null); File.Delete(own);

            var w = Mk(); w.Choose(local);
            test.Check("tool: local choice with no file warns 'does not exist', falls back", w.Effective == null && w.MissingReason == "That file does not exist");
            fallback = null; pathHit = null;
            test.Check("tool: warning without a fallback names what stops working", w.Warning("Merging")!.Contains("not on PATH") && w.Warning("Merging")!.Contains("Merging will not work"));
            fallback = onPathFile; pathHit = onPathFile;
            test.Check("tool: warning with the fallback on PATH says from PATH", w.Warning("x")!.Contains("from PATH"));
            pathHit = null;
            test.Check("tool: warning with a fallback beside the app says so", w.Warning("x")!.Contains("from next to the app"));
            w.LocalPath = "";
            test.Check("tool: local choice with no path reads 'No file chosen'", w.MissingReason == "No file chosen" && w.MissingStatus == "No file selected");
            w.Source = ToolSource.Own;
            test.Check("tool: own copy missing reads 'not downloaded yet'", w.MissingReason == "EDM's copy is not downloaded yet" && w.MissingStatus == "Not downloaded yet");
            File.WriteAllText(local, "x"); w.Source = ToolSource.Local; w.LocalPath = local;
            test.Check("tool: existing local file is effective and warns nothing", w.Effective == local && w.Warning("x") == null && w.MissingReason == null);
            pathHit = null; w.Source = ToolSource.Path; w.FixSource();
            test.Check("tool: PATH choice becomes no choice when the tool leaves PATH", w.Source == ToolSource.None);

            // versions
            pathHit = onPathFile; File.WriteAllText(onPathFile, "x"); versions[onPathFile] = "2024.01.01"; ManagedTool.ForgetLatest();
            var v1 = Mk("shared"); v1.Choose("");
            var cv = await v1.CheckAsync(CancellationToken.None);
            test.Check("tool: behind the newest release", cv.Have == "2024.01.01" && cv.Newest == newest && cv.Behind && !cv.UpToDate);
            var looksBefore = looks;
            var v1b = Mk("shared"); v1b.Choose(""); await v1b.CheckAsync(CancellationToken.None);
            test.Check("tool: the newest-release lookup is shared between instances for a while", looks == looksBefore, $"{looks} vs {looksBefore}");
            versions[onPathFile] = newest;
            test.Check("tool: an unchanged file keeps its remembered version", (await v1.CheckAsync(CancellationToken.None)).Have == "2024.01.01");
            File.WriteAllText(onPathFile, "xx"); versions[onPathFile] = newest;
            var cv2 = await v1.CheckAsync(CancellationToken.None);
            test.Check("tool: a changed file is re-read; current build is up to date", cv2.UpToDate && !cv2.Behind);
            var none = Mk(); none.Source = ToolSource.Own; if (File.Exists(own)) File.Delete(own);
            var cv3 = await none.CheckAsync(CancellationToken.None);
            test.Check("tool: no file means no current version", cv3.Have == null);

            // download / update
            installs.Clear();
            var g = Mk(); g.Source = ToolSource.Own; if (File.Exists(own)) File.Delete(own);
            var r1 = await g.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: first download goes to EDM's tools folder", !r1.AlreadyNewest && installs.SequenceEqual(new string?[] { own }) && r1.Path == own && !r1.SwitchedToOwn && r1.Have == newest);
            var fresh = Mk(); if (File.Exists(own)) File.Delete(own); installs.Clear();
            var rf = await fresh.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: download with nothing chosen installs to EDM's folder and selects EDM's copy", installs.SequenceEqual(new string?[] { own }) && rf.SwitchedToOwn && fresh.Source == ToolSource.Own);
            g.Source = ToolSource.Own; installs.Clear();
            var r2 = await g.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: already newest installs nothing", r2.AlreadyNewest && installs.Count == 0 && r2.Have == newest);
            var (looksAt, readsAt) = (looks, reads);
            var r2b = await g.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: the check before an update reuses the remembered newest release and the version of the unchanged file", r2b.AlreadyNewest && looks == looksAt && reads == readsAt,
                $"lookups {looks - looksAt}, version reads {reads - readsAt}");
            // a release published since: g remembers its lookup (30 minutes), so a new instance stands for a later visit to Settings
            installs.Clear(); newest = "2026.02.02";
            g = Mk(); g.Source = ToolSource.Own;
            var r3 = await g.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: a newer release updates EDM's copy", !r3.AlreadyNewest && installs.SequenceEqual(new string?[] { own }));
            var st = new List<string>(); installs.Clear(); newest = "2027.03.03";
            var p = Mk(); pathHit = onPathFile; p.Choose(""); versions[onPathFile] = "2024.01.01";
            var r4 = await p.GetAsync(new Progress<double>(), st.Add, CancellationToken.None);
            test.Check("tool: a PATH copy is updated in place and the source stays", installs.SequenceEqual(new string?[] { onPathFile }) && p.Source == ToolSource.Path && !r4.SwitchedToOwn);
            test.Check("tool: status messages are reported in order", st.Count == 2 && st[0].StartsWith("Checking") && st[1].StartsWith("Downloading"), string.Join("|", st));
            installs.Clear();
            var l = Mk(); l.Choose(Path.Combine(dir, "local", "missing.exe"));
            var r5 = await l.GetAsync(new Progress<double>(), _ => { }, CancellationToken.None);
            test.Check("tool: a local choice with no file installs to EDM's folder and switches to EDM's copy", installs.SequenceEqual(new string?[] { own }) && r5.SwitchedToOwn && l.Source == ToolSource.Own);
            versions.Remove(onPathFile);

            // a lookup that was canceled or timed out leaves the newest version unknown, and the next check looks again
            int lookups = 0;
            var flaky = new ManagedTool("tool-flaky", "tool.exe", own, _ => Task.FromResult<string?>(null),
                _ => ++lookups == 1 ? Task.FromCanceled<string>(new CancellationToken(true)) : Task.FromResult("1.0"),
                (pr, ct, target) => Task.FromResult(target!), _ => null, _ => null);
            var c1 = await flaky.CheckAsync(CancellationToken.None);
            var c2 = await flaky.CheckAsync(CancellationToken.None);
            test.Check("tool: a canceled newest-release lookup reads as unknown and is not reused", c1.Newest == null && c2.Newest == "1.0" && lookups == 2, $"{c1.Newest} {c2.Newest} {lookups}");
        }
    }
}
