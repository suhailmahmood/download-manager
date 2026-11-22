/// <summary>Batches: the batch list file, and many small files added back to back (the cost each download adds on its own, apart from its bytes).</summary>
static class BatchTests
{
    const int Files = 20;

    [Group("batch: batch list file")]
    static async Task HistoryFile(TestContext test)
    {
        var dir = test.Dir("history");
        var path = Path.Combine(dir, BatchHistory.Name);
        BatchHistory.Dir = dir;
        BatchHistory.Add(new BatchEntry { Id = "a1", Name = "first", Count = 2 });
        BatchHistory.Dir = dir; // drops the list, so it is read from disk again
        test.Check("history: saved and read back, no temp file left", BatchHistory.All.Count == 1 && BatchHistory.All[0].Name == "first" && !File.Exists(path + ".tmp"));

        File.WriteAllText(path, "[{ broken");
        BatchHistory.Dir = dir;
        test.Check("history: a damaged file starts an empty list and is reported", BatchHistory.All.Count == 0 && BatchHistory.Problem != null, BatchHistory.Problem);
        var bad = Path.Combine(dir, BatchHistory.BadName);
        test.Check("history: the damaged file is set aside", File.Exists(bad) && File.ReadAllText(bad) == "[{ broken" && !File.Exists(path));
        BatchHistory.Add(new BatchEntry { Id = "b2", Name = "second" });
        BatchHistory.Dir = dir;
        test.Check("history: the next batch starts a new file and leaves the damaged one alone",
            BatchHistory.All.Count == 1 && BatchHistory.All[0].Name == "second" && File.ReadAllText(bad) == "[{ broken");
    }

    [Group("batch: 20 small files back to back", Tier.Slow)]
    static async Task SmallFiles(TestContext test)
    {
        var server = await test.ServerAsync();
        var dir = test.Dir("batch"); var data = test.Dir("batch-data");
        var cfg = test.Cfg(dir); cfg.Connections = 16; cfg.MaxConcurrentJobs = 4;
        using var m = new DownloadManager(cfg, data);
        // one warm-up file: the first request of a process pays for JIT and the first connection
        var warm = m.Add(new DownloadRequest { Url = server.Url + "/file?mb=1&rate=0&w=1", OutputDir = dir, FileName = "warm.bin" });
        await warm.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        var per = new List<double>();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var all = Stopwatch.StartNew();
        var jobs = new List<DownloadJob>();
        for (int i = 0; i < Files; i++)
        {
            var sw = Stopwatch.StartNew();
            var j = m.Add(new DownloadRequest { Url = server.Url + $"/file?mb=1&rate=0&i={i}", OutputDir = dir, FileName = $"b{i}.bin" });
            jobs.Add(j);
            await j.Completion.WaitAsync(TimeSpan.FromSeconds(30));
            per.Add(sw.Elapsed.TotalMilliseconds);
        }
        all.Stop();
        proc.Refresh();
        var cpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        bool ok = jobs.All(j => j.State == JobState.Completed && new FileInfo(Path.Combine(dir, j.Request.FileName!)).Length == 1 << 20);
        var sorted = per.OrderBy(x => x).ToList();
        test.Check($"{Files} files of 1 MiB, added one after the other, all complete", ok,
            $"total {all.Elapsed.TotalMilliseconds:0} ms, median {sorted[Files / 2]:0.0} ms, max {sorted[^1]:0.0} ms per file, CPU {cpu / Files:0.0} ms per file (CPU covers the whole test process)");
    }
}
