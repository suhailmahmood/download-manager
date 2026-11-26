/// <summary>The download workspace: every file a job creates, and its checkpoints.</summary>
static class WorkspaceTests
{
    [Group("workspace: files of a job")]
    static async Task Files(TestContext test)
    {
        // download workspace: one owner for every file a job creates
        {
            var wd = Path.Combine(test.Root, "ws"); Directory.CreateDirectory(wd);
            bool Empty() => Directory.GetFileSystemEntries(wd).Length == 0;
            void Touch(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "x"); }

            var a1 = DownloadWorkspace.Create(wd, "clip.mp4");
            Touch(a1.TrackFile(Track.Video));
            var a2 = DownloadWorkspace.Create(wd, "clip.mp4");
            test.Check("workspace: same name while the first only has a track file gets another path", a1.FinalPath != a2.FinalPath && a2.FinalPath == Path.Combine(wd, "clip (1).mp4"), a2.FinalPath);
            Directory.CreateDirectory(a2.TrackWork(Track.Audio));
            DownloadWorkspace.Release(a2.FinalPath); // only the folder on disk holds the name now
            test.Check("workspace: a work folder alone also reserves the name", DownloadWorkspace.Create(wd, "clip.mp4").FinalPath == Path.Combine(wd, "clip (2).mp4"));
            test.Check("workspace: Open finds the job's own path again", DownloadWorkspace.Open(a1.FinalPath).TrackFile(Track.Video) == a1.TrackFile(Track.Video));
            a1.DeleteAll(); a2.DeleteAll();
            test.Check("workspace: delete-all of track files and work folder leaves the folder empty", Empty());

            var plain = DownloadWorkspace.Create(wd, "f.bin");
            Touch(plain.Part); Touch(plain.Checkpoint); Touch(plain.CheckpointTemp); Touch(plain.FinalPath);
            plain.DeleteTemp();
            test.Check("workspace: delete-temp keeps the final file", File.Exists(plain.FinalPath) && Directory.GetFileSystemEntries(wd).Length == 1);
            plain.DeleteAll();
            test.Check("workspace: plain delete-all leaves the folder empty", Empty());

            var hls = DownloadWorkspace.Create(wd, "s.mp4");
            Touch(hls.Part); Touch(hls.TrackFile(Track.Audio)); Touch(hls.MuxOutput);
            hls.DeleteAll();
            test.Check("workspace: HLS with audio delete-all leaves the folder empty", Empty());

            var dash = DownloadWorkspace.Create(wd, "d.mp4");
            Touch(dash.TrackFile(Track.Video)); Touch(dash.TrackFile(Track.Audio)); Touch(Path.Combine(dash.TrackWork(Track.Video), "track.bin"));
            dash.DeleteAll();
            test.Check("workspace: DASH delete-all leaves the folder empty", Empty());

            var pair = DownloadWorkspace.Create(wd, "p.mp4");
            Touch(pair.TrackFile(Track.Video)); Touch(Path.Combine(pair.TrackWork(Track.Audio), "track.bin.part")); Touch(pair.FinalPath);
            pair.DeleteAll();
            test.Check("workspace: pair delete-all leaves the folder empty", Empty());

            var nm = DownloadWorkspace.StreamName(new DownloadRequest { Url = "http://h/x/master.m3u8", FileName = "Show.m3u8" }, ".ts", ".m3u8");
            test.Check("workspace: stream name swaps a playlist extension", nm == "Show.ts", nm);
            var st = DownloadWorkspace.StreamName(new DownloadRequest { Url = "http://h/x/master.m3u8", FileStem = "My.Show" }, ".ts", ".m3u8");
            test.Check("workspace: a stream named by a stem gets the stream's extension after the whole stem", st == "My.Show.ts", st);
        }
    }

    [Group("workspace: names reserved before any file exists")]
    static async Task Reservations(TestContext test)
    {
        var wd = test.Dir("ws-reserve");
        var plain = Path.Combine(wd, "same.bin");
        var made = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => DownloadWorkspace.Create(wd, "same.bin"))));
        var paths = made.Select(w => w.FinalPath).ToList();
        test.Check("workspace: jobs creating the same name at once each get their own path, before any file exists",
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 8 && paths.Contains(plain) && Directory.GetFileSystemEntries(wd).Length == 0, string.Join(", ", paths.Select(Path.GetFileName)));
        made.First(w => w.FinalPath == plain).DeleteTemp();
        test.Check("workspace: a path given up is free again", DownloadWorkspace.Create(wd, "same.bin").FinalPath == plain);
        foreach (var w in made) w.DeleteTemp();
    }

    [Group("workspace: checkpoints")]
    static async Task Checkpoints(TestContext test)
    {
        // checkpoints: the workspace answers what callers ask of the .part.fdl and .seg files
        {
            var ws = DownloadWorkspace.Create(test.Dir("cp"), "c.bin");
            ProbeResult Probe(string url, long total, string? validator, bool ranges = true) =>
                new() { Response = new HttpResponseMessage(), FinalUri = new Uri(url), Total = total, Validator = validator, Ranges = ranges };
            test.Check("checkpoint: without part and checkpoint nothing is done, complete or sampled", ws.PartBytesDone() == 0 && ws.CompletePart() == null && ws.PartSamples(3, 1024).Count == 0);

            File.WriteAllBytes(ws.Part, new byte[4000]);
            var cp = new PartCheckpoint { Url = "http://h/c.bin", Total = 4000, Validator = "\"v1\"", Segments = { new PartRange { Start = 0, Pos = 1000, End = 2000 }, new PartRange { Start = 2000, Pos = 2500, End = 4000 } } };
            ws.SavePart(cp, null);
            test.Check("checkpoint: save replaces the file and leaves no temp", File.Exists(ws.Checkpoint) && !File.Exists(ws.CheckpointTemp));
            test.Check("checkpoint: bytes done are the sum of the done ranges", ws.PartBytesDone() == 1500, ws.PartBytesDone().ToString());
            test.Check("checkpoint: a partial is not complete", ws.CompletePart() == null);
            var same = ws.ResumablePart(Probe("http://h/c.bin", 4000, "\"v1\""), sameJob: false, trustValidator: false, out var ch1);
            test.Check("checkpoint: resumable for the same URL, size and validator", same != null && !ch1 && same.Segments.Count == 2);
            var byName = ws.ResumablePart(Probe("http://other/c.bin", 4000, "\"v1\""), sameJob: false, trustValidator: false, out var ch2);
            test.Check("checkpoint: a partial found by name from another URL is neither resumed nor reported as changed", byName == null && !ch2);
            test.Check("checkpoint: the job's own partial resumes from another URL", ws.ResumablePart(Probe("http://other/c.bin", 4000, "\"v1\""), true, false, out _) != null);
            var v2 = ws.ResumablePart(Probe("http://h/c.bin", 4000, "\"v2\""), true, false, out var ch3);
            test.Check("checkpoint: another validator means the source changed", v2 == null && ch3);
            test.Check("checkpoint: a trusted source resumes despite another validator", ws.ResumablePart(Probe("http://h/c.bin", 4000, "\"v2\""), true, true, out var ch4) != null && !ch4);
            var sized = ws.ResumablePart(Probe("http://h/c.bin", 5000, "\"v1\""), true, true, out var ch5);
            test.Check("checkpoint: another size means the source changed, trusted or not", sized == null && ch5);
            test.Check("checkpoint: a server without ranges never resumes", ws.ResumablePart(Probe("http://h/c.bin", 4000, "\"v1\"", ranges: false), true, false, out _) == null);
            var samples = ws.PartSamples(3, 300);
            test.Check("checkpoint: samples lie inside done bytes, one per distinct done range", samples.Count == 2
                && samples.All(x => x.Len == 300 && (x.At + x.Len <= 1000 || (x.At >= 2000 && x.At + x.Len <= 2500))), string.Join(",", samples));

            ws.SavePart(new PartCheckpoint { Url = cp.Url, Total = 4000, Segments = { new PartRange { Start = 0, Pos = 2000, End = 2000 }, new PartRange { Start = 2000, Pos = 4000, End = 4000 } } }, null);
            test.Check("checkpoint: every range done and the part at full size is complete", ws.CompletePart()?.Total == 4000 && ws.PartBytesDone() == 4000);
            File.WriteAllBytes(ws.Part, new byte[3000]);
            test.Check("checkpoint: a part file short of the size is not complete", ws.CompletePart() == null);
            File.WriteAllText(ws.Checkpoint, "{ not json");
            test.Check("checkpoint: an unreadable checkpoint answers as none", ws.PartBytesDone() == 0 && ws.CompletePart() == null
                && ws.ResumablePart(Probe(cp.Url, 4000, null), true, false, out var ch6) == null && !ch6 && ws.PartSamples(3, 300).Count == 0);

            var track = new SegmentTrack(Track.Video, ws.Part, "http://h/index.m3u8", null,
                Enumerable.Range(0, 5).Select(i => new MediaSegment { Url = new Uri($"http://h/s{i}.ts") }).ToList());
            using (var h = File.OpenHandle(ws.Part, FileMode.Open, FileAccess.Write))
                ws.SaveSegments(ws.Part, SegmentCheckpoint.For(track) with { Done = 3, Bytes = 2500 }, h, dataToDisk: true);
            var back = ws.ResumableSegments(track);
            test.Check("segment checkpoint: saved without a temp left and read back for the same track", back is { Done: 3, Bytes: 2500 } && !File.Exists(ws.SegmentCheckpoint(ws.Part) + ".tmp"));
            test.Check("segment checkpoint: another track does not resume", ws.ResumableSegments(track with { Source = "http://h/other.m3u8" }) == null);
            File.WriteAllBytes(ws.Part, new byte[2000]);
            test.Check("segment checkpoint: a file shorter than the bytes it claims does not resume", ws.ResumableSegments(track) == null);
            ws.DropSegments(ws.Part);
            test.Check("segment checkpoint: drop removes it", !File.Exists(ws.SegmentCheckpoint(ws.Part)));
            ws.DeleteAll();
        }
    }
}
