/// <summary>Video pages: yt-dlp formats and errors, file names and titles, video sites, intake and the page reader.</summary>
static class ExtractionTests
{
    [Group("extraction: formats and friendly errors")]
    static async Task Formats(TestContext test)
    {
        // yt-dlp formats without vcodec/acodec (Facebook progressive "sd"/"hd") still reach the menu
        {
            var d = System.Text.Json.Nodes.JsonNode.Parse("""
                {"title":"reel","duration":10,"formats":[
                  {"format_id":"sd","url":"http://x/sd.mp4","ext":"mp4","vcodec":null,"acodec":null,"height":null,"tbr":400},
                  {"format_id":"hd","url":"http://x/hd.mp4","ext":"mp4","vcodec":null,"acodec":null,"height":null,"tbr":800},
                  {"format_id":"v720","url":"http://x/v.mp4","ext":"mp4","vcodec":"av01.0.05M.08","acodec":"none","height":720,"tbr":500},
                  {"format_id":"a","url":"http://x/a.m4a","ext":"m4a","vcodec":"none","acodec":"mp4a.40.5","tbr":64}]}
                """)!.AsObject();
            var (_, items) = FormatChooser.ListChoices(d, "compat");
            test.Check("formats with unknown codecs are listed (sd + hd rows, with size estimate)", items.Any(i => i.Id == "sd") && items.Any(i => i.Id == "hd" && i.Label.Contains(" · ~")) && items.Any(i => i.Id == "v720"),
                string.Join(" | ", items.Select(i => i.Label)));
        }

        // A quality cap: the largest quality up to it, else the smallest above it; a portrait picture's quality is its short side
        {
            static System.Text.Json.Nodes.JsonObject Page(string formats) => System.Text.Json.Nodes.JsonNode.Parse(
                "{\"title\":\"v\",\"duration\":10,\"formats\":[" + formats + ",{\"format_id\":\"a\",\"url\":\"http://x/a.m4a\",\"ext\":\"m4a\",\"vcodec\":\"none\",\"acodec\":\"mp4a.40.2\",\"tbr\":128}]}")!.AsObject();
            static string V(int w, int h) => $"{{\"format_id\":\"{h}\",\"url\":\"http://x/{h}.mp4\",\"ext\":\"mp4\",\"vcodec\":\"avc1.4d401f\",\"acodec\":\"none\",\"width\":{w},\"height\":{h},\"tbr\":{h}}}";
            static string VideoOf(FormatChooser.Result r) => r.Request.Url;
            var land = Page(string.Join(",", V(1920, 1080), V(1280, 720), V(854, 480)));
            test.Check("cap: the quality asked for when the page has it", VideoOf(FormatChooser.Choose(land, "p", 0, "compat", null, maxQuality: 720)) == "http://x/720.mp4");
            test.Check("cap: the largest quality below the one asked for", VideoOf(FormatChooser.Choose(land, "p", 0, "compat", null, maxQuality: 900)) == "http://x/720.mp4");
            test.Check("cap: the smallest quality above when none is at or below", VideoOf(FormatChooser.Choose(land, "p", 0, "compat", null, maxQuality: 360)) == "http://x/480.mp4");
            test.Check("cap: none means the best", VideoOf(FormatChooser.Choose(land, "p", 0, "compat", null)) == "http://x/1080.mp4");
            var portrait = Page(string.Join(",", V(1440, 2560), V(1080, 1920), V(720, 1280)));
            test.Check("cap: a portrait 1080x1920 video counts as 1080p", VideoOf(FormatChooser.Choose(portrait, "p", 0, "compat", null, maxQuality: 1080)) == "http://x/1920.mp4");
            var labels = FormatChooser.ListChoices(portrait, "compat").Items.Where(i => !i.AudioOnly).Select(i => i.Label.Split(' ')[0]).ToList();
            test.Check("menu: a portrait video's rows are named by the short side, as YouTube does", labels.SequenceEqual(new[] { "1440p", "1080p", "720p" }), string.Join(" | ", labels));
            var wistia = Page(V(1280, 720) + ",{\"format_id\":\"original\",\"url\":\"http://x/original.mp4\",\"ext\":\"mp4\",\"vcodec\":\"avc1.640028\",\"acodec\":\"mp4a.40.2\",\"width\":1280,\"height\":720,\"tbr\":9000}");
            test.Check("cap: the uploader's original file does not replace the rendition of its size", VideoOf(FormatChooser.Choose(wistia, "p", 0, "compat", null, maxQuality: 720)) == "http://x/720.mp4",
                VideoOf(FormatChooser.Choose(wistia, "p", 0, "compat", null, maxQuality: 720)));
            var unsized = Page("{\"format_id\":\"hd\",\"url\":\"http://x/hd.mp4\",\"ext\":\"mp4\",\"vcodec\":null,\"acodec\":null,\"tbr\":800}," + V(1280, 720));
            test.Check("cap: videos of unknown size are left out while others have one", VideoOf(FormatChooser.Choose(unsized, "p", 0, "compat", null, maxQuality: 1080)) == "http://x/720.mp4");
            var none = Page("{\"format_id\":\"hd\",\"url\":\"http://x/hd.mp4\",\"ext\":\"mp4\",\"vcodec\":null,\"acodec\":null,\"tbr\":800}");
            var threw = false;
            try { FormatChooser.Choose(none, "p", 0, "compat", null, maxQuality: 720); } catch (QualityUnknownException) { threw = true; }
            test.Check("cap: a page with no video size says the quality cannot be judged", threw);
        }

        // ExtractorErrors: friendly messages instead of raw yt-dlp errors
        {
            const string Raw = "ERROR: [facebook] 1: Cannot parse data; please report this issue on https://github.com/yt-dlp/yt-dlp/issues";
            var anon = ExtractorErrors.Describe(Raw, "", true);
            test.Check("errors: anonymous parse failure asks the extension to retry with cookies", anon.NeedsLogin, anon.Message);
            var withCookies = ExtractorErrors.Describe(Raw, "", false);
            test.Check("errors: parse failure with cookies is friendly, short and not a login request", !withCookies.NeedsLogin && withCookies.Message.Length < 120 && !withCookies.Message.Contains("ERROR"), withCookies.Message);
            test.Check("errors: sign-in wall asks for login", ExtractorErrors.Describe("ERROR: Sign in to confirm you're not a bot", "", false).NeedsLogin);
            test.Check("errors: yt-dlp login-required wording asks for login", ExtractorErrors.Describe("ERROR: [x] 1: This video is only available for registered users", "", false).NeedsLogin);
            test.Check("errors: geo restriction is not reported as unavailable", ExtractorErrors.Describe("ERROR: This video is not available from your location due to geo restriction", "", false).Message.Contains("region"));
            test.Check("errors: unknown error gets generic message", ExtractorErrors.Describe("ERROR: weird", "", true).Message.StartsWith("Something went wrong"));
            test.Check("errors: outdated note is appended", ExtractorErrors.Describe("ERROR: weird", " OLD", true).Message.EndsWith(" OLD"));
        }

        // FormatChooser: one audio ranking for every path
        {
            const long MB = 1L << 20;
            string F(string id, string ext, string v, string a, int h, long mb, string proto = "https", string note = "", string xtags = "", int fps = 30, int lp = 0) =>
                $$"""{"format_id":"{{id}}","url":"https://v/{{id}}.{{ext}}{{(xtags == "" ? "" : "?xtags=" + xtags)}}","ext":"{{ext}}","vcodec":"{{v}}","acodec":"{{a}}","height":{{(h == 0 ? "null" : h.ToString())}},"fps":{{fps}},"tbr":{{100 + h / 10}},"filesize":{{mb * MB}},"protocol":"{{proto}}","format_note":"{{note}}","language_preference":{{lp}}}""";
            System.Text.Json.Nodes.JsonObject Info(params string[] fmts) =>
                System.Text.Json.Nodes.JsonNode.Parse("{\"title\":\"clip\",\"duration\":60,\"formats\":[" + string.Join(",", fmts) + "]}")!.AsObject();
            string AudioOf(FormatChooser.Result r) => r.Request.AudioUrl ?? "(none)";

            // YouTube: separate video and audio, HLS audio listed first and with the best bitrate, dubbed tracks next to the original
            var yt = Info(
                F("233", "mp4", "none", "mp4a.40.2", 0, 30, "m3u8_native", "default", lp: 10).Replace("\"tbr\":100", "\"tbr\":900"),
                F("251", "webm", "none", "opus", 0, 25, lp: 10),
                F("140", "m4a", "none", "mp4a.40.2", 0, 20, "https", "medium", "acont=original:lang=en", lp: 10),
                F("140-1", "m4a", "none", "mp4a.40.2", 0, 40, "https", "dubbed-auto", "acont=dubbed-auto:lang=fr"),
                F("140-drc", "m4a", "none", "mp4a.40.2", 0, 99, "https", "drc"),
                F("299", "mp4", "avc1.64002a", "none", 1080, 100, fps: 60),
                F("248", "webm", "vp09.00.40.08", "none", 1080, 70, fps: 60),
                F("399", "mp4", "av01.0.08M.08", "none", 1080, 50, fps: 60),
                F("136", "mp4", "avc1.4d401f", "none", 720, 60),
                F("247", "webm", "vp09.00.31.08", "none", 720, 40));
            var tagsFr = "lang=fr:acont=dubbed-auto";

            test.Check("audio: HTTPS m4a beats HLS audio when picking the best quality", AudioOf(FormatChooser.Choose(yt, "p", 0, "compat", null)).Contains("/140.m4a"), AudioOf(FormatChooser.Choose(yt, "p", 0, "compat", null)));
            test.Check("audio: HTTPS m4a beats HLS audio for a clicked quality", AudioOf(FormatChooser.Choose(yt, "p", 0, "compat", "136")).Contains("/140.m4a"));
            var aud = FormatChooser.Choose(yt, "p", 0, "compat", "audio");
            test.Check("audio: HTTPS m4a beats HLS audio in the audio-only row", aud.Request.Url.Contains("/140.m4a") && aud.Request.AudioUrl == null, aud.Request.Url);
            var ytAudioOnly = Info(F("233", "mp4", "none", "mp4a.40.2", 0, 30, "m3u8_native").Replace("\"tbr\":100", "\"tbr\":900"), F("140", "m4a", "none", "mp4a.40.2", 0, 20));
            test.Check("audio: HTTPS m4a beats HLS audio on a page with audio only", FormatChooser.Choose(ytAudioOnly, "p", 0, "compat", null).Request.Url.Contains("/140.m4a"), FormatChooser.Choose(ytAudioOnly, "p", 0, "compat", null).Request.Url);
            test.Check("audio: codec 'small' picks Opus", AudioOf(FormatChooser.Choose(yt, "p", 0, "small", null)).Contains("/251.webm"), AudioOf(FormatChooser.Choose(yt, "p", 0, "small", null)));
            test.Check("audio: codec 'small' picks Opus in the audio-only row", FormatChooser.Choose(yt, "p", 0, "small", "audio").Request.Url.Contains("/251.webm"));
            test.Check("audio: codec 'small' still prefers HTTPS over HLS", !AudioOf(FormatChooser.Choose(Info(F("233", "mp4", "none", "opus", 0, 30, "m3u8_native"), F("140", "m4a", "none", "mp4a.40.2", 0, 20), F("299", "mp4", "avc1.64002a", "none", 1080, 100)), "p", 0, "small", null)).Contains("/233."));
            test.Check("audio: dubbed and -drc tracks are not the default", !AudioOf(FormatChooser.Choose(yt, "p", 0, "compat", "299")).Contains("-"));

            foreach (var id in new string?[] { null, "299", "136", "audio" })
            {
                var r = FormatChooser.Choose(yt, "p", 0, "compat", id, tagsFr);
                var url = id == "audio" ? r.Request.Url : AudioOf(r);
                test.Check($"audio: the player's dubbed track wins ({id ?? "best"})", url.Contains("/140-1.m4a") && r.Warning == null, url);
            }
            var missing = FormatChooser.Choose(yt, "p", 0, "compat", "299", "lang=de:acont=dubbed-auto");
            test.Check("audio: an unknown player track falls back to the original with a warning", missing.Request.AudioUrl!.Contains("/140.m4a") && missing.Warning != null);

            // each menu row's size estimate describes the audio that choosing the row downloads
            long SizeOfAudio(string url) => url.Contains("/140-1.") ? 40 : url.Contains("/140.") ? 20 : url.Contains("/251.") ? 25 : url.Contains("/233.") ? 30 : 0;
            foreach (var tags in new string?[] { null, tagsFr })
            {
                var (_, rows) = FormatChooser.ListChoices(yt, "compat", tags);
                bool all = rows.Count == 3; // 1080p60, 720p, audio
                string why = "";
                foreach (var row in rows)
                {
                    var pick = FormatChooser.Choose(yt, "p", 0, "compat", row.Id, tags);
                    long video = row.AudioOnly ? 0 : pick.Request.Url.Contains("/299.") ? 100 : 60;
                    long expect = video + (row.AudioOnly ? SizeOfAudio(pick.Request.Url) : SizeOfAudio(AudioOf(pick)));
                    bool ok = row.Label.Contains("~" + JobText.Size(expect * MB));
                    if (!ok) why += $" [{row.Label} vs {expect}]";
                    all &= ok;
                }
                test.Check($"menu: row sizes match the audio actually picked (tags: {tags ?? "none"})", all, why);
            }

            // codec preference
            var (_, rowsCompat) = FormatChooser.ListChoices(yt, "compat");
            var (_, rowsSmall) = FormatChooser.ListChoices(yt, "small");
            test.Check("codec: the 1080p row is H.264 for compat and AV1 for small", rowsCompat[0].Id == "299" && rowsSmall[0].Id == "399" && rowsSmall[0].Label.Contains("AV1"), rowsCompat[0].Label + " | " + rowsSmall[0].Label);
            test.Check("codec: default pick follows the preference", FormatChooser.Choose(yt, "p", 0, "compat", null).Request.Url.Contains("/299.") && FormatChooser.Choose(yt, "p", 0, "small", null).Request.Url.Contains("/399."));

            // Facebook / X: muxed files and HLS variants
            var fb = Info(
                F("hls-720", "mp4", "avc1.4d401f", "mp4a.40.2", 720, 30, "m3u8_native"),
                F("sd", "mp4", "", "", 0, 5).Replace("\"vcodec\":\"\"", "\"vcodec\":null").Replace("\"acodec\":\"\"", "\"acodec\":null"),
                F("http-720", "mp4", "avc1.4d401f", "mp4a.40.2", 720, 12));
            var fbPick = FormatChooser.Choose(fb, "p", 0, "compat", null);
            test.Check("muxed: plain HTTPS beats the HLS variant of the same height, no separate audio", fbPick.Request.Url.Contains("/http-720.") && fbPick.Request.AudioUrl == null, fbPick.Request.Url);
            var (_, fbRows) = FormatChooser.ListChoices(fb, "compat");
            test.Check("muxed: menu has the 720p row on the HTTPS format and the unknown-height row", fbRows.Count == 2 && fbRows[0].Id == "http-720" && fbRows[1].Id == "sd" && !fbRows.Any(r => r.AudioOnly), string.Join(" | ", fbRows.Select(r => r.Id)));
        }
    }

    [Group("extraction: file names and page titles")]
    static async Task Names(TestContext test)
    {
        // file names: long "extension", emoji at the cut, reserved device names
        {
            string longExt = "", emoji = "", res = "", ytEmoji = "";
            bool ok;
            try
            {
                longExt = Naming.Sanitize("a." + new string('x', 200));
                emoji = Naming.Sanitize(new string('a', 175) + string.Concat(Enumerable.Repeat("\U0001F600", 10)) + ".mp4");
                res = Naming.Sanitize("con.txt") + "|" + Naming.Sanitize("COM1") + "|" + Naming.Sanitize("console.txt");
                ytEmoji = FormatChooser.Sanitize(new string('a', 119) + "\U0001F600");
                ok = longExt.Length <= 180 && emoji.EndsWith(".mp4") && !char.IsHighSurrogate(emoji[^5]) && res == "_con.txt|_COM1|console.txt" && ytEmoji == new string('a', 119);
            }
            catch (Exception e) { ok = false; res = e.Message; }
            test.Check("file names: long extension, emoji cut, reserved names", ok, $"{longExt.Length} {res}");
        }
        {
            using var r = new HttpResponseMessage { Content = new ByteArrayContent(Array.Empty<byte>()) };
            r.Content.Headers.ContentType = new("video/mp4");
            var byUrl = Naming.FromResponse(r, new Uri("http://h/files/a.pdf"), null, "my.report");
            var byType = Naming.FromResponse(r, new Uri("http://h/get"), null, "clip");
            var named = Naming.FromResponse(r, new Uri("http://h/files/a.pdf"), "given.bin", "clip");
            var tar = Naming.FromResponse(r, new Uri("http://h/files/src-1.2.tar.gz"), null, "source");
            test.Check("file names: a stem gets the extension the download finds after the whole stem, a compressed tar's both parts; a full name wins",
                byUrl == "my.report.pdf" && byType == "clip.mp4" && tar == "source.tar.gz" && named == "given.bin", $"{byUrl}|{byType}|{tar}|{named}");
            test.Check("file names: a typed stem loses the spaces and dots Windows drops from a name's end",
                Naming.Stem(" clip. ") == "clip" && Naming.Stem("a.b") == "a.b" && Naming.Stem(" . ") == null && Naming.Stem(null) == null);
            var stemJob = new DownloadJob(new DownloadRequest { Url = "http://h/x", FileStem = "notes" }, new AppConfig());
            test.Check("file names: a job named by a stem matches a new link's name with any extension, not another name",
                DownloadManager.HasName(stemJob, "notes.pdf") && DownloadManager.HasName(stemJob, "NOTES.tar.gz") && !DownloadManager.HasName(stemJob, "notes2.pdf"));
        }

        // page titles: leading engagement counts (Facebook reels) are dropped
        {
            var a = FormatChooser.CleanTitle("24K views · 4.6K reactions | Johnny English Reborn | Universal");
            var b = FormatChooser.CleanTitle("3.1M views · 24K reactions | Title");
            var c = FormatChooser.CleanTitle("Plain title | with a pipe");
            var d = FormatChooser.CleanTitle("24K views · 4.6K reactions");
            test.Check("page titles: engagement counts dropped", a == "Johnny English Reborn | Universal" && b == "Title" && c == "Plain title | with a pipe" && d == "24K views · 4.6K reactions", $"{a} / {b} / {c} / {d}");
        }
    }

    [Group("extraction: video site list")]
    static async Task VideoSites(TestContext test)
    {
        // the video-site list exists in PageInfo (hosts) and in extension/sites.js (VIDEO_PAGE); tests/video-sites.json is the shared table
        {
            var dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "tests", "video-sites.json"))) dir = Path.GetDirectoryName(dir);
            var table = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(dir!, "tests", "video-sites.json")))!;
            var sites = table["sites"]!.AsArray();
            var fixtureHosts = sites.Select(s => (string)s!["host"]!).OrderBy(h => h).ToList();
            test.Check("video sites: PageInfo.VideoHosts equals the shared table", fixtureHosts.SequenceEqual(PageInfo.VideoHosts.OrderBy(h => h)), string.Join(",", fixtureHosts));
            var missed = sites.SelectMany(s => s!["urls"]!.AsArray().Select(u => (string)u!)).Where(u => !PageInfo.LooksLikeVideoPage(u)).ToList();
            test.Check("video sites: every sample page URL is recognised", missed.Count == 0, string.Join(" ", missed));
            var wrong = table["notVideo"]!.AsArray().Select(u => (string)u!).Where(PageInfo.LooksLikeVideoPage).ToList();
            test.Check("video sites: look-alike and junk URLs are not recognised", wrong.Count == 0, string.Join(" ", wrong));
            var hostOnly = table["hostOnly"]!.AsArray().Select(u => (string)u!).Where(u => !PageInfo.LooksLikeVideoPage(u)).ToList();
            test.Check("video sites: other pages of a video site are recognised by host", hostOnly.Count == 0, string.Join(" ", hostOnly));
        }
    }

    [Group("extraction: intake")]
    static async Task IntakeLinks(TestContext test)
    {
        // intake: links and pages become downloads (fake yt-dlp, nothing is downloaded: jobs are added paused)
        {
            var dir = test.Dir("intake"); var other = test.Dir("intake-other");
            var fake = new FakeYtDlp();
            var log = Path.Combine(dir, "extract.log");
            using var mgr = new DownloadManager(test.Cfg(dir), persist: false);
            BatchEntry? recorded = null; var recordedCount = 0;
            var intake = new Intake(mgr, new PageInfo(mgr.Config, fake, logFile: log), b => { recorded = b; recordedCount++; });
            var grouped = new List<bool>();
            mgr.JobAdded += (_, g, _) => grouped.Add(g);
            var file1 = "http://h.invalid/a.bin"; var file2 = "http://h.invalid/b.bin"; var page = "https://www.youtube.com/watch?v=abc";

            var r1 = await intake.AddAsync(new[] { file1, "ftp://h.invalid/x.bin" }, new IntakeOptions { Start = false });
            test.Check("intake: valid link added, invalid one reported with a reason", r1.Added.Count == 1 && r1.Failures.Count == 1
                && r1.Failures[0].Link == "ftp://h.invalid/x.bin" && r1.Failures[0].Reason.Contains("http(s)") && mgr.Jobs.Count == 1, string.Join("|", r1.Failures.Select(f => f.Reason)));
            test.Check("intake: several links are announced as a group, one link is not", grouped.SequenceEqual(new[] { true }) && (await intake.AddAsync(new[] { file2 }, new IntakeOptions { Start = false })) is { Added.Count: 1 } && grouped.SequenceEqual(new[] { true, false }));
            test.Check("intake: file links never reach yt-dlp", fake.Calls.Count == 0);

            {
                using var cm = new DownloadManager(test.Cfg(test.Dir("confirm")), persist: false) { ConfirmStarts = true };
                var held = new List<bool>();
                cm.JobAdded += (_, _, h) => held.Add(h);
                var held1 = cm.Add(new DownloadRequest { Url = "http://h.invalid/c1.bin" });
                cm.Add(new DownloadRequest { Url = "http://h.invalid/c2.bin" }, start: false);
                cm.Add(new DownloadRequest { Url = "http://h.invalid/c3.bin" }, inGroup: true, start: false);
                test.Check("confirm starts: a single download to be started is added paused and held; paused adds are not held",
                    held1.State == JobState.Paused && held.SequenceEqual(new[] { true, false, false }), string.Join(",", held));
            }

            var r2 = await intake.AddAsync(new[] { page }, new IntakeOptions { Start = false, Connections = 3, Codec = AppConfig.CodecSmall, AudioTags = "lang=en", Cookies = "c" });
            test.Check("intake: a video page goes through yt-dlp with the options", r2.Added.Count == 1 && fake.Calls.Count == 1 && fake.Calls[0].Url == page
                && r2.Added[0].Page?.Title == "fake title" && r2.Added[0].Job.Url == "http://media.invalid/v.mp4" && r2.Added[0].Job.Request.Connections == 3 && r2.Added[0].Job.Request.Referrer == page);
            var r3 = await intake.AddAsync(new[] { "http://h.invalid/page.html" }, new IntakeOptions { Start = false, AsPage = true });
            test.Check("intake: AsPage sends any link to yt-dlp", r3.Added.Count == 1 && fake.Calls.Count == 2);
            var r4 = await intake.AddAsync(new[] { "https://www.youtube.com/watch?v=file" }, new IntakeOptions { Start = false, AsPage = false });
            test.Check("intake: AsPage=false keeps a video-site link a plain file", r4.Added.Count == 1 && fake.Calls.Count == 2 && r4.Added[0].Page == null);

            {
                // the codec and quality settings: what a page added without them gets, and what the browser's requests get
                const string Pick = """
                  {"title":"q","duration":10,"formats":[
                  {"format_id":"299","url":"http://media.invalid/299.mp4","ext":"mp4","vcodec":"avc1.64002a","acodec":"none","height":1080,"tbr":300},
                  {"format_id":"399","url":"http://media.invalid/399.mp4","ext":"mp4","vcodec":"av01.0.08M.08","acodec":"none","height":1080,"tbr":200},
                  {"format_id":"136","url":"http://media.invalid/136.mp4","ext":"mp4","vcodec":"avc1.4d401f","acodec":"none","height":720,"tbr":100},
                  {"format_id":"140","url":"http://media.invalid/140.m4a","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","tbr":128}]}
                  """;
                using var qm = new DownloadManager(test.Cfg(test.Dir("intake-quality")), persist: false);
                var qi = new Intake(qm, new PageInfo(qm.Config, new FakeYtDlp { Answer = (_, _) => FakeYtDlp.Ok(Pick) }, logFile: log));
                async Task<string> Url(IntakeOptions o) => (await qi.AddAsync(new[] { "https://www.youtube.com/watch?v=q" }, o)).Added[0].Job.Url;
                test.Check("settings: the codec is 'small' and the quality the highest by default", qm.Config.VideoCodec == AppConfig.CodecSmall && qm.Config.VideoQuality == 0);
                test.Check("settings: a page takes the configured codec", (await Url(new() { Start = false })).Contains("/399."));
                qm.Config.VideoCodec = AppConfig.CodecCompat;
                test.Check("settings: a changed codec setting is followed", (await Url(new() { Start = false })).Contains("/299."));
                test.Check("settings: a codec given with the page wins over the setting", (await Url(new() { Start = false, Codec = AppConfig.CodecSmall })).Contains("/399."));
                qm.Config.VideoQuality = 720;
                test.Check("settings: a page takes the configured quality", (await Url(new() { Start = false })).Contains("/136."));
                test.Check("settings: a quality given with the page wins over the setting", (await Url(new() { Start = false, MaxQuality = 0 })).Contains("/299."));
                test.Check("settings: a row of the quality menu wins over the setting", (await Url(new() { Start = false, FormatId = "399" })).Contains("/399."));
                var stemmed = (await qi.AddAsync(new[] { "https://www.youtube.com/watch?v=q" }, new IntakeOptions { Start = false, FileStem = "clip.v2", FormatId = FormatChooser.AudioId })).Added[0].Job.Request.FileName; // a format no check above added
                test.Check("intake: a page's typed stem gets the extension of the format it downloads", stemmed == "clip.v2.m4a", stemmed ?? "");
                // the browser's requests, each for a page no check above added (an added page is not added again)
                var srv = new IpcServer(qm, intake: qi);
                async Task<string?> Sent(string video, string extra = "") =>
                    qm.Find((string?)(await srv.RespondAsync("{\"cmd\":\"addPage\",\"url\":\"https://www.youtube.com/watch?v=" + video + "\",\"start\":false" + extra + "}")).AsObject()["id"] ?? "")?.Url;
                test.Check("settings: the browser's page gets the configured quality", (await Sent("b"))?.Contains("/136.") == true);
                test.Check("settings: a quality sent with the browser's page wins over the setting", (await Sent("c", ",\"quality\":0"))?.Contains("/299.") == true);
                qm.Config.VideoQuality = 0;
                test.Check("settings: the browser's page gets the configured codec", (await Sent("d"))?.Contains("/299.") == true);
                qm.Config.VideoCodec = AppConfig.CodecSmall;
                test.Check("settings: the browser's page follows a changed codec setting", (await Sent("e"))?.Contains("/399.") == true);
                async Task<string?> FirstRow() => (string?)(await srv.RespondAsync("{\"cmd\":\"formats\",\"url\":\"https://www.youtube.com/watch?v=q\"}"))["items"]?[0]?["id"];
                var small = await FirstRow();
                qm.Config.VideoCodec = AppConfig.CodecCompat;
                var compat = await FirstRow();
                test.Check("settings: the browser's quality menu follows the codec setting", small == "399" && compat == "299", $"{small} {compat}");
                async Task<int?> StreamQuality(string extra) =>
                    qm.Find((string?)(await srv.RespondAsync("{\"cmd\":\"add\",\"url\":\"http://h.invalid/s" + extra.Length + ".m3u8\",\"start\":false" + extra + "}")).AsObject()["id"] ?? "")?.Request.Quality;
                test.Check("settings: a stream added without a quality leaves it to the setting; a sent one is kept", await StreamQuality("") == null && await StreamQuality(",\"quality\":0") == 0);
            }

            fake.Answer = (url, _) => url.Contains("bad") ? FakeYtDlp.Fail("ERROR: [generic] Unsupported URL: " + url) : FakeYtDlp.Ok();
            var r5 = await intake.AddAsync(new[] { "https://www.youtube.com/watch?v=bad", "http://h.invalid/ok.bin" }, new IntakeOptions { Start = false });
            test.Check("intake: a failing extraction is reported and the other link still goes in", r5.Added.Count == 1 && r5.Failures.Count == 1
                && r5.Failures[0].Reason.StartsWith("This video is unavailable") && r5.Failures[0].Error is InvalidOperationException, string.Join("|", r5.Failures.Select(f => f.Reason)));

            var slow = new Intake(mgr, new PageInfo(mgr.Config, new FakeYtDlp { Hang = true }, TimeSpan.FromMilliseconds(150), log));
            var r6 = await slow.AddAsync(new[] { "https://www.youtube.com/watch?v=slow" }, new IntakeOptions { Start = false });
            test.Check("intake: extraction that takes too long fails with a timeout", r6.Added.Count == 0 && r6.Failures.Count == 1 && r6.Failures[0].Error is TimeoutException, string.Join("|", r6.Failures.Select(f => f.Reason)));
            using var cancel = new CancellationTokenSource(150);
            var canceled = false;
            try { await new Intake(mgr, new PageInfo(mgr.Config, new FakeYtDlp { Hang = true }, logFile: log)).AddAsync(new[] { "https://www.youtube.com/watch?v=slow2" }, new IntakeOptions { Start = false }, cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            test.Check("intake: canceling by the caller throws and adds nothing", canceled && !mgr.Jobs.Any(j => j.Url.Contains("slow2")));

            var r7 = await intake.AddAsync(new[] { "http://h.invalid/d1.bin" }, new IntakeOptions { Start = false, OutputDir = " " + dir.ToUpperInvariant() + " " });
            var r8 = await intake.AddAsync(new[] { "http://h.invalid/d2.bin" }, new IntakeOptions { Start = false, OutputDir = other });
            var r9 = await intake.AddAsync(new[] { "http://h.invalid/d3.bin" }, new IntakeOptions { Start = false, OutputDir = "" });
            test.Check("intake: the default folder is not stored in the job, another folder is",
                r7.Added[0].Job.Request.OutputDir == null && r8.Added[0].Job.Request.OutputDir == other && r9.Added[0].Job.Request.OutputDir == null);
            var rn = await intake.AddAsync(new[] { "http://h.invalid/n1.bin" }, new IntakeOptions { Start = false, FileName = " my.bin " });
            var rm = await intake.AddAsync(new[] { "http://h.invalid/n2.bin", "http://h.invalid/n3.bin" }, new IntakeOptions { Start = false, FileName = "same.bin" });
            test.Check("intake: a file name applies to a single link only", rn.Added[0].Job.Request.FileName == "my.bin" && rm.Added.All(a => a.Job.Request.FileName == null));
            var rs = await intake.AddAsync(new[] { "http://h.invalid/s1.bin" }, new IntakeOptions { Start = false, FileStem = " notes.v2 " });
            var rss = await intake.AddAsync(new[] { "http://h.invalid/s2.bin", "http://h.invalid/s3.bin" }, new IntakeOptions { Start = false, FileStem = "same" });
            test.Check("intake: a file's typed stem waits for the download's extension, for a single link only",
                rs.Added[0].Job.Request is { FileStem: "notes.v2", FileName: null } && rss.Added.All(a => a.Job.Request.FileStem == null));

            var rb = await intake.AddAsync(new[] { "http://cdn.example.co.uk/p1.png", "http://cdn.example.co.uk/p2.png", "ftp://bad/p3.png" }, new IntakeOptions { Start = false, Batch = true });
            var ids = rb.Added.Select(a => a.Job.Request.BatchId).Distinct().ToList();
            test.Check("intake: batch gives all jobs one id and the site name, and records it once",
                rb.Added.Count == 2 && ids.Count == 1 && ids[0] == rb.BatchId && rb.Added.All(a => a.Job.Request.BatchName == "example.co.uk")
                && recordedCount == 1 && recorded!.Id == rb.BatchId && recorded.Count == 2 && recorded.Name == "example.co.uk"
                && rb.Added[0].Job.CreatedUtc == rb.Added[1].Job.CreatedUtc);
            var rmix = await intake.AddAsync(new[] { "http://a.example.com/1.bin", "http://b.other.org/2.bin" }, new IntakeOptions { Start = false, Batch = true });
            test.Check("intake: links from several sites make a numbered batch", rmix.Added.All(a => a.Job.Request.BatchName == "Batch 1"), rmix.Added[0].Job.Request.BatchName);
            test.Check("intake: the batch number follows the highest one on record",
                Intake.DefaultBatchName(new[] { "http://a.com/x", "http://b.com/y" }, new[] { "Batch 2", "Batch 7", "batch x", "music" }) == "Batch 8"
                && Intake.DefaultBatchName(new[] { "http://a.com/x", "http://cdn.a.com/y" }, new[] { "Batch 2" }) == "a.com");
            var rnb = await intake.AddAsync(new[] { "http://h.invalid/nb.bin" }, new IntakeOptions { Start = false });
            test.Check("intake: without Batch no batch id and nothing recorded", rnb.BatchId == null && rnb.Added[0].Job.Request.BatchId == null && recordedCount == 2);
        }
    }

    [Group("extraction: page reader")]
    static async Task PageReader(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // page reader: cookie/anonymous order, friendly errors, time limits, the cache and the formats reply (fake yt-dlp, the real FormatChooser)
        {
            var dir = test.Dir("pageinfo"); var log = Path.Combine(dir, "extract.log");
            var cfg = test.Cfg(dir);
            (PageInfo Pages, FakeYtDlp Fake) Make(Func<string, string?, YtDlpRun>? answer = null, TimeSpan? attempt = null)
            {
                var f = new FakeYtDlp(); if (answer != null) f.Answer = answer;
                return (new PageInfo(cfg, f, attempt, log), f);
            }
            async Task<Exception?> Fails(Task t) { try { await t; return null; } catch (Exception e) { return e; } }
            string Order(FakeYtDlp f) => string.Join(",", f.Calls.Select(c => c.Cookies == null ? "anon" : "cookies"));
            var yt = "https://www.youtube.com/watch?v=p1"; var xp = "https://x.com/u/status/1";
            var botCheck = "WARNING: [youtube] p1: some warning\nERROR: [youtube] p1: Sign in to confirm you're not a bot";
            var limited = "ERROR: HTTP Error 429: Too Many Requests";

            // every site, YouTube included: anonymous first, cookies only when that fails; with no login at hand the failure asks for one
            var (p, f) = Make((_, _) => FakeYtDlp.Fail(botCheck));
            var e2 = await Fails(p.GetAsync(yt, null, default));
            test.Check("page order: no login at hand runs anonymous only and asks for a login", Order(f) == "anon" && e2 is LoginRequiredException, $"{Order(f)} {e2?.GetType().Name}");
            (p, f) = Make();
            await p.GetAsync(yt, "ck", default);
            test.Check("page order: YouTube with cookies at hand tries anonymous first and stops there", Order(f) == "anon", Order(f));

            (p, f) = Make();
            await p.GetAsync(xp, "ck", default);
            test.Check("page order: another site with cookies at hand tries anonymous first and stops there", Order(f) == "anon", Order(f));
            (p, f) = Make((_, ck) => ck == null ? FakeYtDlp.Fail("ERROR: [twitter] 1: This post is only available for registered users") : FakeYtDlp.Ok());
            await p.GetAsync(xp, "ck", default);
            test.Check("page order: another site retries with the cookies after an anonymous failure", Order(f) == "anon,cookies" && f.Calls[1].Cookies == "ck", Order(f));
            (p, f) = Make((_, ck) => ck == null ? FakeYtDlp.Fail(botCheck) : FakeYtDlp.Fail(limited));
            var e3 = await Fails(p.GetAsync(xp, "ck", default));
            test.Check("page order: another site rethrows the cookie run's error when both fail", Order(f) == "anon,cookies" && e3 is not LoginRequiredException && e3!.Message.Contains("limiting requests"), $"{Order(f)} {e3?.Message}");
            var cookiesTxt = Path.Combine(dir, "cookies.txt"); File.WriteAllText(cookiesTxt, "from-config");
            var cfgCk = test.Cfg(dir); cfgCk.CookiesFile = cookiesTxt;
            var fCk = new FakeYtDlp { Answer = (_, ck) => ck == null ? FakeYtDlp.Fail(botCheck) : FakeYtDlp.Ok() };
            await new PageInfo(cfgCk, fCk, logFile: log).GetAsync(xp, null, default);
            test.Check("page order: the configured cookies.txt is the login when the browser sent none", Order(fCk) == "anon,cookies" && fCk.Calls[1].Cookies == "from-config");
            test.Check("page order: yt-dlp gets a copy of cookies.txt (it writes its cookie jar back into the file), deleted after the run",
                fCk.Calls[1].CookiesFile != cookiesTxt && !File.Exists(fCk.Calls[1].CookiesFile) && File.ReadAllText(cookiesTxt) == "from-config", fCk.Calls[1].CookiesFile);
            await new PageInfo(cfgCk, fCk, logFile: log).GetAsync(xp + "1", "browser", default);
            test.Check("page order: the browser's cookies win over cookies.txt", fCk.Calls[^1].Cookies == "browser");
            test.Check("page order: the temporary cookies file is deleted after the run", fCk.Calls.Where(c => c.Cookies == "browser").All(c => !File.Exists(c.CookiesFile)));

            // friendly errors
            (p, f) = Make((_, _) => FakeYtDlp.Fail("ERROR: [facebook] 1: Cannot parse data; please report this issue"));
            var e4 = await Fails(p.GetAsync("https://www.facebook.com/reel/1", null, default));
            test.Check("page errors: an unparseable page without cookies means a login wall, and its message needs no yt-dlp version", e4 is LoginRequiredException && f.VersionCalls == 0, $"{f.VersionCalls} {e4?.Message}");
            (p, f) = Make((_, _) => FakeYtDlp.Fail("ERROR: [facebook] 1: Cannot parse data; please report this issue"));
            var e5 = await Fails(p.GetAsync("https://www.facebook.com/reel/1", "ck", default));
            // one version read: the anonymous run's failure only leads to the cookie run, so only the cookie run's message (which carries the note) needs it
            test.Check("page errors: an unparseable page with cookies is not a login wall, and an old yt-dlp is named", e5 is not LoginRequiredException && e5!.Message.Contains("site may have changed") && e5.Message.Contains("2020.01.01") && f.VersionCalls == 1, $"{f.VersionCalls} {e5?.Message}");
            (p, f) = Make((_, _) => FakeYtDlp.Fail("WARNING: [youtube] No supported JavaScript runtime could be found\nERROR: [youtube] p1: Sign in to confirm you're not a bot", js: false));
            var e6 = await Fails(p.GetAsync(yt, null, default));
            test.Check("page errors: no JavaScript runtime names deno instead of asking for a login", e6 is not LoginRequiredException && e6!.Message.Contains("Deno"), e6?.Message);
            (p, f) = Make((_, _) => new YtDlpRun(0, "not json", "", true));
            var e7 = await Fails(p.GetAsync(xp, null, default));
            test.Check("page errors: output that is not JSON is a friendly failure", e7 is InvalidOperationException && e7.Message.StartsWith("Something went wrong"), e7?.Message);

            // one time limit per yt-dlp run: a cookie retry gets its own, the caller's token still ends everything
            (p, f) = Make((_, ck) => ck == null ? FakeYtDlp.Fail(botCheck) : FakeYtDlp.Ok(), TimeSpan.FromMilliseconds(400));
            f.Delay = TimeSpan.FromMilliseconds(250);
            var e8 = await Fails(p.GetAsync(xp, "ck", default));
            test.Check("page timeout: the limit is per run, so a retry after a slow first run still gets its time", e8 == null && Order(f) == "anon,cookies", e8?.Message);
            (p, f) = Make(attempt: TimeSpan.FromMilliseconds(150)); f.Hang = true;
            var e9 = await Fails(p.GetAsync(xp, "ck", default));
            test.Check("page timeout: a run past the limit fails with a timeout and is not retried", e9 is TimeoutException && f.Calls.Count == 1, $"{e9?.GetType().Name} {f.Calls.Count}");
            (p, f) = Make(attempt: Timeout.InfiniteTimeSpan); f.Hang = true;
            using (var c1 = new CancellationTokenSource(150))
            {
                var e10 = await Fails(p.GetAsync(xp, null, c1.Token));
                test.Check("page timeout: with no limit the caller's token ends the wait and stops yt-dlp", e10 is OperationCanceledException && await Until(() => f.Canceled == 1), e10?.GetType().Name);
            }

            // the cache: one run per page whatever the login, never a stale failure, every caller its own copy
            (p, f) = Make();
            await p.GetAsync(xp, null, default); await p.GetAsync(xp, null, default);
            test.Check("page cache: the same page runs yt-dlp once", f.Calls.Count == 1);
            (p, f) = Make();
            await p.GetAsync(yt, null, default); await p.GetAsync(yt, "a", default); await p.GetAsync(yt, "a", default); await p.GetAsync(yt, "b", default);
            test.Check("page cache: the cookies sent are not part of the key", f.Calls.Count == 1 && Order(f) == "anon", Order(f));
            var runs = 0;
            (p, f) = Make((_, _) => ++runs == 1 ? FakeYtDlp.Fail(limited) : FakeYtDlp.Ok());
            var e11 = await Fails(p.GetAsync(xp, null, default));
            var d2 = await p.GetAsync(xp, null, default);
            test.Check("page cache: a failure is not handed to the next caller", e11 != null && (string?)d2["title"] == "fake title" && f.Calls.Count == 2);
            (p, f) = Make(); f.Gate = new TaskCompletionSource();
            var q1 = p.GetAsync(xp, null, default); var q2 = p.GetAsync(xp, null, default);
            await Until(() => f.Calls.Count == 1); f.Gate.SetResult();
            var (a1, a2) = (await q1, await q2);
            a1["title"] = "changed"; a1["formats"]![0]!["filesize"] = 1;
            var a3 = await p.GetAsync(xp, null, default);
            test.Check("page cache: concurrent callers share one run but get independent copies", f.Calls.Count == 1 && !ReferenceEquals(a1, a2) && (string?)a2["title"] == "fake title" && (string?)a3["title"] == "fake title"
                && a2["formats"]![0]!["filesize"] == null && a3["formats"]![0]!["filesize"] == null);
            (p, f) = Make(); f.Gate = new TaskCompletionSource();
            using (var c2 = new CancellationTokenSource())
            {
                var w1 = p.GetAsync(xp, null, c2.Token); var w2 = p.GetAsync(xp, null, default);
                await Until(() => f.Calls.Count == 1); c2.Cancel();
                var gone = await Fails(w1);
                f.Gate.SetResult();
                test.Check("page cache: one caller giving up does not stop the run another caller waits for", gone is OperationCanceledException && (string?)(await w2)["title"] == "fake title" && f.Canceled == 0);
            }
            (p, f) = Make(); f.Gate = new TaskCompletionSource();
            using (var c3 = new CancellationTokenSource())
            {
                var w3 = p.GetAsync(xp, null, c3.Token);
                await Until(() => f.Calls.Count == 1); c3.Cancel();
                await Fails(w3);
                await Until(() => f.Canceled == 1);
                f.Gate = null;
                var d3 = await p.GetAsync(xp, null, default);
                test.Check("page cache: when the last caller gives up the run stops and the next caller starts afresh", f.Canceled == 1 && f.Calls.Count == 2 && (string?)d3["title"] == "fake title", $"{f.Canceled} {f.Calls.Count}");
            }

            var logText = File.ReadAllText(log);
            test.Check("page log: every run is logged with its attempt and outcome, a failure with the raw error",
                logText.Contains($"anonymous  {xp}  failed") && logText.Contains($"browser cookies  {xp}  ok") && logText.Contains("cookies.txt  ") && logText.Contains("timed out") && logText.Contains("HTTP Error 429"));

            // the formats reply, and a click that follows reuses the extraction
            var json = $$"""
                {"title":"menu","duration":10,"formats":[
                  {"format_id":"18","url":"http://media.invalid/v.mp4","ext":"mp4","vcodec":"avc1.42001E","acodec":"mp4a.40.2","height":360,"tbr":500},
                  {"format_id":"x","url":"{{baseUrl}}/head-size","ext":"mp4","vcodec":"avc1.64001F","acodec":"mp4a.40.2","height":720,"tbr":800,"protocol":"https","filesize_approx":36000000},
                  {"format_id":"140","url":"http://media.invalid/a.m4a","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","tbr":128}]}
                """;
            using var mgr = new DownloadManager(test.Cfg(dir), persist: false);
            var fIpc = new FakeYtDlp { Answer = (_, _) => FakeYtDlp.Ok(json) };
            var pIpc = new PageInfo(mgr.Config, fIpc, logFile: log);
            var srv = new IpcServer(mgr, intake: new Intake(mgr, pIpc));
            var rf = (await srv.RespondAsync($"{{\"cmd\":\"formats\",\"url\":\"{xp}\"}}")).AsObject();
            var items = rf["items"]?.AsArray().Select(i => i!.AsObject()).ToList() ?? new();
            test.Check("ipc formats: reply has the title and the menu rows", (bool?)rf["ok"] == true && (string?)rf["title"] == "menu" && items.Count == 3
                && items.All(i => i.ContainsKey("id") && i.ContainsKey("label") && i.ContainsKey("audio")) && (string?)items[0]["id"] == "x" && (bool?)items[2]["audio"] == true, rf.ToJsonString());
            var label = (string?)items.FirstOrDefault()?["label"] ?? "";
            test.Check("ipc formats: an estimated size is replaced by the server's", label.Contains("6.4 MB") || label.Contains("6.7 MB"), label);
            test.Check("ipc formats: the resolved sizes stay in the reply, not in the cache", (await pIpc.GetAsync(xp, null, default))["formats"]![1]!["filesize"] == null);
            var ra = (await srv.RespondAsync($"{{\"cmd\":\"addFormat\",\"url\":\"{xp}\",\"formatId\":\"18\"}}")).AsObject();
            var added = mgr.Find((string?)ra["id"] ?? "");
            test.Check("ipc addFormat: reuses the menu's extraction and adds the chosen row", (bool?)ra["ok"] == true && fIpc.Calls.Count == 1 && added?.Url == "http://media.invalid/v.mp4", ra.ToJsonString());
            if (added != null) await mgr.RemoveAsync(added.Id, false);
            var fLogin = new FakeYtDlp { Answer = (_, _) => FakeYtDlp.Fail("ERROR: [instagram] 1: Requested content is not available, rate-limit reached or login required") };
            var srvLogin = new IpcServer(mgr, intake: new Intake(mgr, new PageInfo(mgr.Config, fLogin, logFile: log)));
            var rl = (await srvLogin.RespondAsync("{\"cmd\":\"formats\",\"url\":\"https://www.instagram.com/p/1/\"}")).AsObject();
            test.Check("ipc formats: a login wall replies needLogin", (bool?)rl["ok"] == false && (bool?)rl["needLogin"] == true && ((string?)rl["error"] ?? "").Contains("signed-in"), rl.ToJsonString());
            var srvSlow = new IpcServer(mgr, intake: new Intake(mgr, new PageInfo(mgr.Config, new FakeYtDlp { Hang = true }, TimeSpan.FromMilliseconds(150), log)));
            var rs = (await srvSlow.RespondAsync($"{{\"cmd\":\"formats\",\"url\":\"{xp}\"}}")).AsObject();
            test.Check("ipc formats: a run past the time limit replies with a timeout", (bool?)rs["ok"] == false && (string?)rs["error"] == PageInfo.TimeoutMessage, rs.ToJsonString());
            // a sniffed stream address: yt-dlp's list when it has an extractor of its own for it, else the playlist is read by EDM
            var wistia = """{"title":"w","extractor_key":"Wistia","duration":10,"formats":[{"format_id":"hd_mp4-4k","url":"http://media.invalid/4k.mp4","ext":"mp4","vcodec":"h264","height":2160,"tbr":4232,"filesize":286875000,"protocol":"https"},{"format_id":"original","url":"http://media.invalid/o.mp4","ext":"mp4","height":2160,"tbr":56235,"filesize":3811000000,"protocol":"https"}]}""";
            var srvSite = new IpcServer(mgr, intake: new Intake(mgr, new PageInfo(mgr.Config, new FakeYtDlp { Answer = (_, _) => FakeYtDlp.Ok(wistia) }, logFile: log)));
            var rw = (await srvSite.RespondAsync("{\"cmd\":\"streams\",\"url\":\"http://media.invalid/embed/medias/abc.m3u8\"}")).AsObject();
            test.Check("ipc streams: a stream with an extractor of its own is listed by yt-dlp", (bool?)rw["ok"] == true && (string?)rw["engine"] == "ytdlp"
                && rw["items"]!.AsArray().Select(i => (string?)i!["id"]).SequenceEqual(new[] { "hd_mp4-4k", "original" }), rw.ToJsonString()); // the untouched upload is a row of its own, after the renditions
            var generic = FakeYtDlp.Ok(wistia.Replace("\"Wistia\"", "\"Generic\""));
            var srvGen = new IpcServer(mgr, intake: new Intake(mgr, new PageInfo(mgr.Config, new FakeYtDlp { Answer = (_, _) => generic }, logFile: log)));
            var rg = (await srvGen.RespondAsync($"{{\"cmd\":\"streams\",\"url\":\"{baseUrl}/no-such/x.m3u8\"}}")).AsObject(); // a local 404: the playlist reader fails at once, with no retries
            test.Check("ipc streams: a stream only the generic extractor reads is left to EDM's own playlist reader", (bool?)rg["ok"] == false && rg["engine"] == null, rg.ToJsonString());
            var noYtDlp = new PageInfo(mgr.Config, new MissingYtDlp(), logFile: log);
            var sm = await Fails(noYtDlp.StreamChoicesAsync(new DownloadRequest { Url = $"{baseUrl}/rhls/master.m3u8" }, null, "compat", default));
            var sm404 = await Fails(noYtDlp.StreamChoicesAsync(new DownloadRequest { Url = $"{baseUrl}/no-such/x.m3u8" }, null, "compat", default));
            test.Check("streams: with yt-dlp not installed the playlist is still read by EDM", sm == null && sm404 is InvalidOperationException && sm404.Message.Contains("playlist"), $"{sm?.GetType().Name} {sm404?.GetType().Name} {sm404?.Message}");
        }
    }
}

/// <summary>yt-dlp that is not installed: every run throws as <see cref="YtDlpProcess"/> does then.</summary>
sealed class MissingYtDlp : IYtDlp
{
    public Task<YtDlpRun> RunAsync(string pageUrl, string? cookiesFile, CancellationToken ct) => throw new FileNotFoundException("yt-dlp not found.");
    public Task<string?> VersionAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
