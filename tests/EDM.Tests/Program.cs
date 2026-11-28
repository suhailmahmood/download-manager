// Engine tests against local servers that throttle each TCP connection, like many CDNs do. Covers the engine (downloads,
// resume, HLS/DASH, limits, persistence), the control protocol and IPC, page extraction, settings, tool management and the
// UI-free view rules. Each file under Groups/ holds the groups of one area; see docs/dev-only.md for the tiers and flags.
//   dotnet run -c Release --project tests/EDM.Tests [-- [--full] [--only <text>] [--list]]

bool full = args.Any(a => a is "--full" or "full");
bool list = args.Contains("--list");
int onlyAt = Array.IndexOf(args, "--only");
if (onlyAt >= 0 && onlyAt + 1 >= args.Length)
{
    Console.WriteLine("usage: dotnet run -c Release --project tests/EDM.Tests [-- [--full] [--only <text>] [--list]]");
    return 2;
}
string? only = onlyAt >= 0 ? args[onlyAt + 1] : null;

var all = TestGroup.All();
var groups = all.Where(g => only != null ? g.Name.Contains(only, StringComparison.OrdinalIgnoreCase) : full || g.Tier == Tier.Fast).ToList();
if (list)
{
    foreach (var g in all) Console.WriteLine($"{(g.Tier == Tier.Slow ? "slow" : "fast")}{(g.Exclusive ? " exclusive" : "")}  {g.Name}");
    return 0;
}
if (groups.Count == 0) { Console.WriteLine($"no group matches \"{only}\" (--list shows them)"); return 2; }

// blocking waits in a few groups must not starve the thread pool of the groups beside them
ThreadPool.SetMinThreads(64, 64);
// process-wide waits of production code, shortened for every group alike (production keeps its defaults)
SegmentedHttp.RetryDelayBase = TimeSpan.FromMilliseconds(30);
SegmentedHttp.RetryDelayCap = TimeSpan.FromMilliseconds(500);
SegmentedHttp.ProbeForbiddenDelay = TimeSpan.FromMilliseconds(30);
SourceCheck.CheckTimeout = TimeSpan.FromSeconds(3);

Directory.CreateDirectory(TestContext.RunRoot);
Log.File = Path.Combine(TestContext.RunRoot, "edm.log"); // the real log stays free of test runs
Console.WriteLine($"ffmpeg: {Media.Ffmpeg ?? "none (merge checks are skipped; set EDM_TEST_FFMPEG)"}");
var sw = Stopwatch.StartNew();
var runner = new Runner(parallel: Math.Max(8, Environment.ProcessorCount * 2), groupTimeout: TimeSpan.FromMinutes(3));
await runner.RunAsync(groups);
sw.Stop();

Media.Delete();
try { Directory.Delete(TestContext.RunRoot, true); } catch { }

string scope = only != null ? $"groups matching \"{only}\"" : full ? "full run" : "fast tier (--full for all)";
Console.WriteLine();
Console.WriteLine($"{scope}: {groups.Count} groups, {runner.Passed + runner.Failed.Count} checks: {runner.Passed} passed, {runner.Failed.Count} failed, {runner.Skipped} skipped, {sw.Elapsed.TotalSeconds:F1} s");
foreach (var f in runner.Failed) Console.WriteLine($"FAILED  {f}");
Console.WriteLine(runner.Failed.Count == 0 ? "ALL PASS" : $"{runner.Failed.Count} FAILED");
return runner.Failed.Count == 0 ? 0 : 1;
