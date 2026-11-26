/// <summary>Settings: config rules, settings.json, the settings draft and the auto-update box.</summary>
static class SettingsTests
{
    [Group("settings: config rules")]
    static async Task Config(TestContext test)
    {
        // settings rules live in AppConfig: setters clamp, Apply maps keys, deserializing clamps too
        {
            var J = (string x) => System.Text.Json.Nodes.JsonNode.Parse(x)!.AsObject();
            var c = new AppConfig();
            c.Connections = 999; c.MaxConcurrentJobs = 0; c.SpeedLimitKBps = -5;
            test.Check("config setters clamp", c.Connections == 64 && c.MaxConcurrentJobs == 1 && c.SpeedLimitKBps == 0, $"{c.Connections} {c.MaxConcurrentJobs} {c.SpeedLimitKBps}");
            var cDir = Path.GetFullPath("C:/d");
            c.Apply(J("{\"cmd\":\"setConfig\",\"connections\":0,\"maxConcurrentJobs\":99,\"speedLimitKBps\":300,\"downloadDir\":\"C:/d\",\"hostConnections\":{\"A.com\":200,\"b.com\":4}}"));
            test.Check("config Apply sets and clamps", c.Connections == 1 && c.MaxConcurrentJobs == 32 && c.SpeedLimitKBps == 300 && c.DownloadDir == cDir
                && c.ConnectionsFor("a.com") == 64 && c.ConnectionsFor("B.COM") == 4 && c.ConnectionsFor("other") == 1);
            c.Apply(J("{\"cmd\":\"setConfig\",\"hostConnections\":{\"a.com\":0}}"));
            test.Check("config Apply: host 0 removes the override, absent keys unchanged", !c.HostConnections.ContainsKey("a.com") && c.HostConnections.Count == 1 && c.MaxConcurrentJobs == 32);
            var fdir = test.Dir("cfg-files");
            var (fExe, yExe, cTxt) = (Path.Combine(fdir, "f.exe"), Path.Combine(fdir, "y.exe"), Path.Combine(fdir, "c.txt"));
            foreach (var f in new[] { fExe, yExe, cTxt }) File.WriteAllText(f, "x");
            var fileChange = new System.Text.Json.Nodes.JsonObject { ["cmd"] = "setConfig", ["ffmpegPath"] = fExe, ["ytdlpPath"] = yExe, ["cookiesFile"] = cTxt, ["downloadDir"] = "" };
            c.Apply(fileChange);
            test.Check("config Apply: tool paths set, empty download dir ignored", c.FfmpegPath == fExe && c.YtDlpPath == yExe && c.CookiesFile == cTxt && c.DownloadDir == cDir);
            string? err = null;
            try { c.Apply(J("{\"connections\":5,\"ytdlpPath\":\"" + Path.Combine(fdir, "nope.exe").Replace("\\", "/") + "\"}")); } catch (ArgumentException e) { err = e.Message; }
            test.Check("config Apply: a missing tool file is refused with its name, and nothing is applied", err != null && err.StartsWith("yt-dlp not found:") && c.Connections == 1 && c.YtDlpPath == yExe, err ?? "no error");
            err = null;
            try { c.Apply(J("{\"cookiesFile\":\"" + Path.Combine(fdir, "nope.txt").Replace("\\", "/") + "\"}")); } catch (ArgumentException e) { err = e.Message; }
            test.Check("config Apply: a missing cookies file is refused", err != null && err.StartsWith("cookies file not found:"), err ?? "no error");
            bool threw = false;
            try { c.Apply(J("{\"connections\":5,\"speedLimitKBps\":\"fast\"}")); } catch (Exception) { threw = true; }
            test.Check("config Apply: a value of the wrong type is refused and nothing is applied", threw && c.Connections == 1 && c.SpeedLimitKBps == 300, $"{c.Connections} {c.SpeedLimitKBps}");
            c.Apply(J("{\"videoCodec\":\"compat\",\"videoQuality\":720}"));
            test.Check("config Apply: video codec and quality", c.VideoCodec == AppConfig.CodecCompat && c.VideoQuality == 720);
            err = null;
            try { c.Apply(J("{\"videoQuality\":360,\"videoCodec\":\"av1\"}")); } catch (ArgumentException e) { err = e.Message; }
            test.Check("config Apply: an unknown codec is refused and nothing is applied", err != null && c.VideoCodec == AppConfig.CodecCompat && c.VideoQuality == 720, err ?? "no error");
            err = null;
            try { c.Apply(J("{\"videoCodec\":\"small\",\"videoQuality\":900}")); } catch (ArgumentException e) { err = e.Message; }
            test.Check("config Apply: a quality not in the list is refused and nothing is applied", err != null && c.VideoCodec == AppConfig.CodecCompat && c.VideoQuality == 720, err ?? "no error");
            var loaded = new AppConfig { VideoCodec = "av1", VideoQuality = 900 }; // what Load does with a hand-edited settings.json
            test.Check("config: an unknown codec or quality becomes the default", loaded.VideoCodec == AppConfig.CodecSmall && loaded.VideoQuality == 0);
            c.Apply(J("{\"ffmpegPath\":\"\",\"cookiesFile\":\"\"}"));
            test.Check("config Apply: empty path clears to automatic", c.FfmpegPath == "" && c.CookiesFile == "" && c.YtDlpPath == yExe);
            c.FfmpegPath = fExe;
            var round = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{\"Connections\":500,\"MaxConcurrentJobs\":-3,\"SpeedLimitKBps\":-1,\"HostConnections\":{\"x\":0,\"Y\":100}}")!;
            test.Check("config deserialize clamps", round.Connections == 64 && round.MaxConcurrentJobs == 1 && round.SpeedLimitKBps == 0 && round.HostConnections.Count == 1 && round.ConnectionsFor("y") == 64);
            var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(System.Text.Json.JsonSerializer.Serialize(c))!;
            test.Check("config survives a JSON round trip", back.Connections == c.Connections && back.MaxConcurrentJobs == 32 && back.SpeedLimitKBps == 300 && back.DownloadDir == cDir && back.FfmpegPath == fExe);
        }

        // host overrides are swapped, never changed in place: readers on job threads never see a dictionary mid-change
        {
            var c = new AppConfig();
            var stop = false; Exception? seen = null;
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                try { while (!Volatile.Read(ref stop)) for (int i = 0; i < 50; i++) c.ConnectionsFor("h" + i); }
                catch (Exception e) { seen = e; }
            })).ToArray();
            for (int n = 0; n < 3000; n++)
            {
                c.Apply(new System.Text.Json.Nodes.JsonObject { ["hostConnections"] = new System.Text.Json.Nodes.JsonObject { ["x" + n % 7] = n % 2 } });
            }
            Volatile.Write(ref stop, true); Task.WaitAll(readers);
            test.Check("config: host overrides change while job threads read them, without errors", seen == null, seen?.Message ?? "");
        }
    }

    [Group("settings: settings file and draft")]
    static async Task FileAndDraft(TestContext test)
    {
        // settings.json: sections kept apart, a damaged file is set aside instead of overwritten
        {
            var dir = test.Dir("settings-file");
            var file = Path.Combine(dir, SettingsFile.Name); var bad = Path.Combine(dir, SettingsFile.BadName);
            new AppConfig { Connections = 7 }.Save(dir);
            SettingsFile.Write("ui", new Dictionary<string, int> { ["x"] = 1 }, dir);
            test.Check("settings file: writing one section keeps the other", AppConfig.Load(dir).Connections == 7 && SettingsFile.Read<Dictionary<string, int>>("ui", dir)["x"] == 1);
            File.WriteAllText(file, "{ \"engine\": { broken");
            var loaded = AppConfig.Load(dir);
            test.Check("settings file: a damaged file reads as defaults and is kept as settings.json.bad, with a problem to show",
                loaded.Connections == new AppConfig().Connections && File.Exists(bad) && File.ReadAllText(bad) == "{ \"engine\": { broken" && !File.Exists(file)
                && SettingsFile.Problem?.Contains(SettingsFile.BadName) == true, SettingsFile.Problem ?? "no problem");
            File.Delete(bad);
            File.WriteAllText(file, "not json at all");
            new AppConfig { Connections = 9 }.Save(dir);
            test.Check("settings file: a save over a damaged file sets it aside first, never overwrites it",
                File.Exists(bad) && File.ReadAllText(bad) == "not json at all" && AppConfig.Load(dir).Connections == 9);
        }

        // settings draft: folder check, which tool choices are saved, commit through ChangeConfig into the manager's own data folder
        {
            var dir = test.Dir("draft");
            var dataDir = Path.Combine(dir, "data");
            var own = Path.Combine(dir, "own", "t.exe"); Directory.CreateDirectory(Path.GetDirectoryName(own)!);
            var found = Path.Combine(dir, "found.exe"); File.WriteAllText(found, "x");
            ManagedTool Mk(string name, string? onPath = null) => new(name, name + ".exe", own,
                _ => Task.FromResult<string?>(null), _ => Task.FromResult("1"), (_, _, t) => Task.FromResult(t!), _ => onPath);

            string? Err(string text) => SettingsDraft.CheckDir(text, out _);
            var noDrive = Enumerable.Range('D', 23).Select(ch => $"{(char)ch}:\\").FirstOrDefault(r => !Directory.Exists(r));
            test.Check("draft: folder check", Err("  ") == "Enter a folder." && Err("rel\\x") != null && Err("C:\\a|b") != null && Err("C:\\a:b") != null
                && (noDrive == null || Err(noDrive + "x")!.StartsWith("Drive")) && Err(dir) == null);
            Environment.SetEnvironmentVariable("EDM_TEST_DRAFT", dir);
            test.Check("draft: folder check expands variables", SettingsDraft.CheckDir("%EDM_TEST_DRAFT%\\new", out var full) == null && full == Path.Combine(dir, "new"));
            test.Check("target folder: empty means the default folder, anything else is checked like the download folder",
                SettingsDraft.CheckTargetDir("  ", out var none) == null && none == "" && SettingsDraft.CheckTargetDir("rel\\x", out _) != null
                && SettingsDraft.CheckTargetDir(" " + dir + " ", out var same) == null && same == dir);

            var gone = Path.Combine(dir, "gone.exe");
            var start = new AppConfig { FfmpegPath = found, YtDlpPath = "", DenoPath = gone, Connections = 4 };
            using var mgr = new DownloadManager(start, dataDir);
            var draft = new SettingsDraft(mgr.Config, Mk("ff", onPath: found), Mk("yt", onPath: found), Mk("dn"));
            test.Check("draft: starts from the config", draft.Connections == "4" && draft.Ffmpeg.Source == ToolSource.Local && draft.YtDlp.Source == ToolSource.Path && draft.Deno.Source == ToolSource.Local);
            draft.DownloadDir = Path.Combine(dir, "new");
            test.Check("draft: a folder still to be created gets a hint, not an error", draft.DirNote() is { Error: false, Text.Length: > 0 });
            draft.Ffmpeg.LocalPath = Path.Combine(dir, "missing.exe"); // a local choice with no file: Save keeps the setting from before

            draft.DownloadDir = "relative";
            string? refused = null;
            try { draft.Commit(mgr); } catch (ArgumentException ex) { refused = ex.Message; }
            test.Check("draft: an invalid folder is refused and nothing is saved", refused != null && !File.Exists(Path.Combine(dataDir, SettingsFile.Name)) && mgr.Config.DownloadDir == start.DownloadDir);

            draft.DownloadDir = "%EDM_TEST_DRAFT%\\new";
            draft.Connections = "12"; draft.MaxConcurrentJobs = "x"; draft.SpeedLimitKBps = "250"; draft.UseServerFileTime = true; draft.KeepAwake = false;
            draft.VideoCodec = AppConfig.CodecCompat; draft.VideoQuality = 1080;
            draft.Commit(mgr);
            var saved = AppConfig.Load(dataDir);
            test.Check("draft: commit applies to the running manager", mgr.Config is { Connections: 12, MaxConcurrentJobs: 4, SpeedLimitKBps: 250, UseServerFileTime: true, KeepAwake: false }
                && mgr.Config.DownloadDir == Path.Combine(dir, "new") && mgr.Limiter.BytesPerSecond == 250 * 1024);
            test.Check("draft: commit saves settings.json in the manager's data folder", saved.Connections == 12 && saved.SpeedLimitKBps == 250 && saved.UseServerFileTime && !saved.KeepAwake
                && saved.DownloadDir == Path.Combine(dir, "new") && saved.VideoCodec == AppConfig.CodecCompat && saved.VideoQuality == 1080);
            test.Check("draft: local choices with no file keep the saved setting, a working choice is saved", saved.FfmpegPath == found && saved.YtDlpPath == "" && saved.DenoPath == gone, $"{saved.FfmpegPath}|{saved.YtDlpPath}|{saved.DenoPath}");

            // the config accepts only EDM's real tools folder as a path whose file may be missing
            var realDn = new ManagedTool("dn", "dn.exe", ToolInstaller.DenoExe,
                _ => Task.FromResult<string?>(null), _ => Task.FromResult("1"), (_, _, t) => Task.FromResult(t!), _ => null);
            draft = new SettingsDraft(mgr.Config, Mk("ff", onPath: found), Mk("yt", onPath: found), realDn);
            draft.Deno.Source = ToolSource.Own; // not downloaded yet, or already there on a machine that uses EDM: saved either way
            draft.Commit(mgr);
            test.Check("draft: EDM's copy not downloaded yet is saved, to be downloaded", AppConfig.Load(dataDir).DenoPath == ToolInstaller.DenoExe);
            string? refusedOther = null;
            try { new AppConfig().Apply(new System.Text.Json.Nodes.JsonObject { ["denoPath"] = own }); } catch (ArgumentException ex) { refusedOther = ex.Message; }
            test.Check("config: any other missing tool path is still refused", refusedOther != null);
        }
    }

    [Group("settings: auto-update box")]
    static async Task AutoBox(TestContext test)
    {
        // the "update tools automatically" box: usable only with a tool on EDM's own copy, which keeps the saved setting as it was
        {
            var dir = test.Dir("auto-toggle");
            var ownFf = Path.Combine(dir, "ff.exe"); var ownYt = Path.Combine(dir, "yt.exe"); var ownDn = Path.Combine(dir, "dn.exe");
            File.WriteAllText(ownYt, "x");
            ManagedTool Mk(string name, string own) => new(name, name + ".exe", own,
                _ => Task.FromResult<string?>(null), _ => Task.FromResult("1"), (_, _, t) => Task.FromResult(t!), _ => null);
            // every tool on a local copy unless given
            const string Elsewhere = @"C:\elsewhere\tool.exe";
            SettingsDraft Draft(string ff = Elsewhere, string yt = Elsewhere) =>
                new(new AppConfig { FfmpegPath = ff, YtDlpPath = yt, DenoPath = Elsewhere }, Mk("ff", ownFf), Mk("yt", ownYt), Mk("dn", ownDn));

            var d = Draft();
            var box = new AutoUpdateToggle(d, true);
            test.Check("auto box: no tool on EDM's own copy, the box is off and unusable", !box.Enabled && !box.Checked);
            test.Check("auto box: saving with no tool on EDM's own copy keeps the setting as it was, without a check", box.Save() == (true, false));

            d = Draft();
            box = new AutoUpdateToggle(d, true);
            d.YtDlp.Source = ToolSource.Own;
            test.Check("auto box: switching a tool to EDM's own copy makes it usable, showing the saved value", box.Enabled && box.Checked);
            test.Check("auto box: Save with a tool switched to EDM's copy checks now", box.Save() == (true, true));

            d = Draft();
            box = new AutoUpdateToggle(d, true);
            d.YtDlp.Source = ToolSource.Own;
            box.Click(false);
            test.Check("auto box: turned off in this window, a switched tool whose copy exists is not checked", box.Save() == (false, false));

            d = Draft(yt: ownYt);
            box = new AutoUpdateToggle(d, true);
            test.Check("auto box: on, with nothing switched, saves on without a check", box.Checked && box.Save() == (true, false));
            d = Draft(yt: ownYt);
            box = new AutoUpdateToggle(d, false);
            test.Check("auto box: a setting saved off shows off", box.Enabled && !box.Checked);
            box.Click(true);
            test.Check("auto box: turned on in this window checks now", box.Save() == (true, true));

            d = Draft();
            box = new AutoUpdateToggle(d, false);
            d.Ffmpeg.Source = ToolSource.Own; // its own copy is not downloaded: Save has it downloaded
            test.Check("auto box: with the box off, a tool switched to an EDM copy still to be downloaded checks now", box.Save() == (false, true));
            d = Draft(ff: ownFf);
            box = new AutoUpdateToggle(d, false);
            test.Check("auto box: an EDM copy still missing at Save is downloaded now, even with nothing changed", box.Save() == (false, true));
        }
    }
}
