using System.Reflection;

enum Tier
{
    /// <summary>Runs by default.</summary>
    Fast,
    /// <summary>Runs with --full: real-time measurements (speeds, limits, connection counts) and live streams that take seconds by nature.</summary>
    Slow,
}

/// <summary>
/// Marks a <c>static Task Name(TestContext t)</c> method as a test group. Groups run in parallel unless <see cref="Exclusive"/>:
/// those run one at a time, after the others, with nothing beside them (for groups that change process-wide state such as PATH).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
sealed class GroupAttribute(string name, Tier tier = Tier.Fast) : Attribute
{
    public string Name { get; } = name;
    public Tier Tier { get; } = tier;
    public bool Exclusive { get; init; }
}

sealed record TestGroup(string Name, Tier Tier, bool Exclusive, Func<TestContext, Task> Body)
{
    /// <summary>Every <see cref="GroupAttribute"/> method of this assembly, in source order per class.</summary>
    public static List<TestGroup> All() =>
        typeof(TestGroup).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Select(m => (m, a: m.GetCustomAttribute<GroupAttribute>()))
            .Where(x => x.a != null)
            .OrderBy(x => x.m.MetadataToken)
            .Select(x => new TestGroup(x.a!.Name, x.a.Tier, x.a.Exclusive, x.m.CreateDelegate<Func<TestContext, Task>>()))
            .ToList();
}

/// <summary>Runs groups, prints each group's lines as one block when it ends, and adds up the results.</summary>
sealed class Runner(int parallel, TimeSpan groupTimeout)
{
    readonly object _out = new();
    int _index;
    public int Passed, Skipped;
    public readonly List<string> Failed = new();

    public async Task RunAsync(IReadOnlyList<TestGroup> groups)
    {
        // slow groups start first: they are the long poles of a full run
        var shared = groups.Where(g => !g.Exclusive).OrderBy(g => g.Tier == Tier.Slow ? 0 : 1).ToList();
        using (var slots = new SemaphoreSlim(parallel))
        {
            await Task.WhenAll(shared.Select(async g =>
            {
                await slots.WaitAsync();
                try { await RunOneAsync(g); } finally { slots.Release(); }
            }));
        }
        foreach (var g in groups.Where(g => g.Exclusive)) await RunOneAsync(g);
    }

    async Task RunOneAsync(TestGroup g)
    {
        await using var t = new TestContext(Interlocked.Increment(ref _index));
        var sw = Stopwatch.StartNew();
        var body = Task.Run(() => g.Body(t));
        try
        {
            if (await Task.WhenAny(body, Task.Delay(groupTimeout)) != body) t.Check($"{g.Name}: finishes within {groupTimeout.TotalSeconds:F0} s", false, "group still running; its later checks did not run");
            else await body;
        }
        catch (Exception e) { t.Check($"{g.Name}: runs to the end", false, e.ToString()); }
        sw.Stop();
        var failed = t.Failed;
        lock (_out)
        {
            Passed += t.Passed; Skipped += t.Skipped;
            Failed.AddRange(failed.Select(f => $"{g.Name} / {f}"));
            Console.WriteLine($"== {g.Name}  [{(g.Tier == Tier.Slow ? "slow" : "fast")}{(g.Exclusive ? ", exclusive" : "")}]  {sw.Elapsed.TotalSeconds:F1} s{(failed.Count > 0 ? $"  {failed.Count} FAILED" : "")}");
            foreach (var line in t.Lines) Console.WriteLine(line);
        }
    }
}
