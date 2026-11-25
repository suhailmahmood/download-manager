/// <summary>Engine hot path: speed limiter, segment table, progress composition and speed meter.</summary>
static class EngineTests
{
    [Group("engine: limiter rates", Tier.Slow)]
    static async Task LimiterTiming(TestContext test)
    {
        var none = new SpeedLimiter { Parent = new SpeedLimiter() };
        test.Check("limiter: no limit anywhere completes at once", none.WaitAsync(1 << 20, default).IsCompletedSuccessfully);
        async Task<double> Push(SpeedLimiter l)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 64; i++) await l.WaitAsync(64 * 1024, default); // 4 MB
            return sw.Elapsed.TotalSeconds;
        }
        var tParent = await Push(new SpeedLimiter { Parent = new SpeedLimiter { BytesPerSecond = 2 * 1024 * 1024 } });
        var tOwn = await Push(new SpeedLimiter { BytesPerSecond = 2 * 1024 * 1024, Parent = new SpeedLimiter() });
        test.Check("limiter: a parent's limit still applies to a child without one", tParent is > 1.7 and < 3, $"{tParent:F2}s for 4 MB at 2 MB/s");
        test.Check("limiter: a child's own limit applies under a parent without one", tOwn is > 1.7 and < 3, $"{tOwn:F2}s for 4 MB at 2 MB/s");
    }

    [Group("engine: limiter wakes waiters")]
    static async Task LimiterWake(TestContext test)
    {
        // a rate change wakes sleeping waiters at once, and the caller of the setter does not run their code
        {
            var l = new SpeedLimiter { BytesPerSecond = 1024 };
            await l.WaitAsync(10 * 1024, default); // books the next ten seconds
            var waiter = l.WaitAsync(1024, default).AsTask();
            await Task.Delay(200);
            var sw = Stopwatch.StartNew();
            l.BytesPerSecond = 500L * 1024 * 1024;
            var setMs = sw.Elapsed.TotalMilliseconds;
            bool woke = await Task.WhenAny(waiter, Task.Delay(3000)) == waiter;
            test.Check("limiter: raising the rate wakes a waiter that had booked ten seconds", woke, $"{sw.Elapsed.TotalMilliseconds:F0} ms");
            test.Check("limiter: the setter returns without waiting for the waiters", setMs < 100, $"{setMs:F1} ms");
        }
    }

    [Group("engine: segment table splits")]
    static async Task TableSplits(TestContext test)
    {
        // 16 workers on a 64 MB table, splitting all the time and racing the split between reading End and moving Pos.
        // No worker moves until all 16 hold a segment (the 4 starting ones split into 16), and the odd workers stand still until every
        // even one has finished its first segment and taken more, so at least 8 more splits happen however few cores the machine has.
        // Odd workers take steps a tenth the size of even ones, so the even ones keep splitting the long remainders of the odd ones.
        const long Total = 64L * 1024 * 1024;
        var table = SegmentTable.Even(Total, 4, 256 * 1024);
        bool sane = true;
        using var held = new Barrier(16);
        using var evensBack = new CountdownEvent(8);
        var workers = Enumerable.Range(0, 16).Select(w => Task.Factory.StartNew(() =>
        {
            var rnd = new Random(w);
            bool even = w % 2 == 0;
            int maxStep = even ? 300_000 : 30_000;
            var seg = table.Acquire();
            held.SignalAndWait();
            if (even && seg == null) evensBack.Signal();
            if (!even) evensBack.Wait();
            for (bool first = true; seg != null; first = false)
            {
                while (!seg.Done)
                {
                    long pos = seg.Pos, end = seg.End;
                    long step = Math.Min(rnd.Next(1, maxStep), end - pos);
                    if (rnd.Next(4) == 0) Thread.Yield();
                    table.SetPos(seg, pos + step);
                    long d = table.Downloaded;
                    if (d < 0 || d > Total) sane = false;
                }
                table.Release(seg);
                seg = table.Acquire();
                if (even && first) evensBack.Signal();
            }
        },CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(workers);
        var segs = table.Segments;
        long recount = segs.Sum(s => s.Counted);
        test.Check("segment table: byte count stays exact through many splits and ends at the file size",
            sane && table.AllDone && table.Downloaded == Total && recount == Total && segs.Count > 16, $"{table.Downloaded}/{Total} recount={recount} segments={segs.Count}");
        var map = table.Snapshot();
        test.Check("segment table: snapshot covers the file with no active segment left", map.Sum(s => s.Pos - s.Start) == Total && map.All(s => !s.Active), $"{map.Length} segments");
    }

    [Group("engine: job progress and speed meter")]
    static async Task ProgressAndMeter(TestContext test)
    {
        // job progress: fraction composition across tracks
        {
            bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;
            var p = new JobProgress();
            test.Check("fraction: unknown size is -1", Near(p.Fraction, -1));
            p.Report(Track.Video, 500);
            test.Check("fraction: bytes without a size stay -1", Near(p.Fraction, -1));
            p.SetTotal(Track.Video, 1000, false);
            test.Check("fraction: one exact track is bytes over size", Near(p.Fraction, 0.5));
            p.Report(Track.Video, 1000);
            test.Check("fraction: one exact track reaches 1", Near(p.Fraction, 1));

            var two = new JobProgress(); two.Declare(new[] { Track.Video, Track.Audio });
            two.SetTotal(Track.Video, 900, false); two.SetTotal(Track.Audio, 100, false);
            two.Report(Track.Video, 900);
            test.Check("fraction: two tracks are byte-weighted (big track done = 0.9, not 0.5)", Near(two.Fraction, 0.9), two.Fraction.ToString());
            two.Report(Track.Audio, 100);
            test.Check("fraction: two exact tracks reach 1", Near(two.Fraction, 1));

            var unk = new JobProgress(); unk.Declare(new[] { Track.Video, Track.Audio });
            unk.SetTotal(Track.Video, 1000, false); unk.Report(Track.Video, 1000);
            test.Check("fraction: an unsized track is assumed as big as the sized ones and keeps the total below 1", Near(unk.Fraction, 0.5), unk.Fraction.ToString());
            unk.Report(Track.Audio, 5000);
            test.Check("fraction: an unsized track cannot push past the assumed size, total stays below 1", unk.Fraction < 1 && Near(unk.Fraction, 0.99));

            var est = new JobProgress(); est.SetTotal(Track.Video, 1000, true); est.Report(Track.Video, 1000);
            test.Check("fraction: an estimated size never claims completion", Near(est.Fraction, 0.99));

            var mono = new JobProgress(); mono.SetTotal(Track.Video, 1000, true); mono.Report(Track.Video, 600);
            var before = mono.Fraction; mono.SetTotal(Track.Video, 6000, true);
            test.Check("fraction: a growing estimate does not move it backwards", mono.Fraction >= before, $"{before} -> {mono.Fraction}");

            var sp = new JobProgress(); sp.Report(Track.Video, 4000); sp.Report(Track.Video, 5000);
            test.Check("speed basis: the first reported value is what a resume already had", sp.Transferred == 1000 && sp.Received() == 5000);

            var meter = new SpeedMeter();
            var s1 = meter.Sample(1000, 1.0); var s2 = meter.Sample(2000, 1.0);
            test.Check("speed meter: steady rate reads as that rate", Near(s1, 1000) && Near(s2, 1000));
            var s3 = meter.Sample(2000, 1.0);
            test.Check("speed meter: a stall decays smoothly instead of dropping to 0", s3 > 0 && s3 < 1000, s3.ToString());
            var bursty = new SpeedMeter(); long got = 0; var readings = new List<double>();
            for (int k = 0; k < 40; k++) { if (k % 2 == 1) got += 2000; readings.Add(bursty.Sample(got, 0.5)); }
            var late = readings.Skip(10).ToList();
            test.Check("speed meter: bursts every other sample read as a steady rate", late.All(r => r > 1700 && r < 2300), string.Join(",", late.Select(r => r.ToString("0"))));
        }
    }
}
