using System.Globalization;

namespace InkvoltPdf.Latency;

/// <summary>Percentiles and growth: the arithmetic behind RESULTS.md (unit-tested in LatencyStatsTests).</summary>
public static class LatencyStats
{
    /// <summary>
    /// The <paramref name="p"/>-th percentile (0–100) by linear interpolation between the closest ranks (as Excel's
    /// PERCENTILE.INC): with 20 samples, p95 lies between the 19th and 20th smallest. NaN for no samples.
    /// </summary>
    public static double Percentile(IReadOnlyCollection<double> samples, double p)
    {
        if (samples.Count == 0) return double.NaN;
        if (p is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(p));
        var sorted = samples.Order().ToArray();
        var rank = p / 100 * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    /// <summary>
    /// The least-squares slope of <paramref name="values"/> against their index: how much a value grows per iteration
    /// (memory after each one). 0 for fewer than two values.
    /// </summary>
    public static double SlopePerStep(IReadOnlyList<double> values)
    {
        var n = values.Count;
        if (n < 2) return 0;
        var meanX = (n - 1) / 2.0;
        var meanY = values.Average();
        double num = 0, den = 0;
        for (var i = 0; i < n; i++)
        {
            num += (i - meanX) * (values[i] - meanY);
            den += (i - meanX) * (i - meanX);
        }
        return num / den;
    }
}

/// <summary>One phase's UI-thread blocks (<c>lat stall</c>): the longest, and how many went over 16, 50 and 100 ms.</summary>
public sealed record Stall(string Phase, double Max, int Over16, int Over50, int Over100);

/// <summary>A memory sample (<c>lat mem</c>), in MB.</summary>
public sealed record MemorySample(string Label, double WorkingSet, double Private, double Managed);

/// <summary>
/// What one run of a scenario logged (the app's dev script writes <c>lat …</c> lines, see DevScript.Latency.cs):
/// samples by name (null = the target never came: a timeout), each phase's blocks, the memory samples, in order.
/// </summary>
public sealed class ScenarioLog
{
    public Dictionary<string, List<double?>> Times { get; } = [];
    public List<Stall> Stalls { get; } = [];
    public List<MemorySample> Memory { get; } = [];
    /// <summary>The script's own failure (a line starting "FAILED:"), if it stopped early.</summary>
    public string? Failure { get; set; }
    /// <summary>Actions that couldn't run (<c>lat skip</c>: no mouse input reached the window).</summary>
    public int Skipped { get; private set; }

    public static ScenarioLog Parse(IEnumerable<string> lines)
    {
        var log = new ScenarioLog();
        log.Add(lines);
        return log;
    }

    /// <summary>Adds another run's lines (a scenario run in several processes).</summary>
    public void Add(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.StartsWith("FAILED:", StringComparison.Ordinal)) Failure ??= line;
            if (line.StartsWith("lat skip ", StringComparison.Ordinal)) Skipped++;
            if (!line.StartsWith("lat ", StringComparison.Ordinal)) continue;
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (f[1])
            {
                case "time" when f.Length >= 4:
                    if (!Times.TryGetValue(f[2], out var list)) Times[f[2]] = list = [];
                    list.Add(f[3] == "timeout" ? null : Num(f[3]));
                    break;
                case "stall" when f.Length >= 7:
                    var kv = Pairs(f.Skip(3));
                    Stalls.Add(new Stall(f[2], Num(kv["max"]), (int)Num(kv["n16"]), (int)Num(kv["n50"]), (int)Num(kv["n100"])));
                    break;
                case "mem" when f.Length >= 6:
                    var m = Pairs(f.Skip(3));
                    Memory.Add(new MemorySample(f[2], Num(m["ws"]), Num(m["priv"]), Num(m["managed"])));
                    break;
            }
        }
    }

    /// <summary>The samples of <paramref name="name"/> that arrived (timeouts left out).</summary>
    public List<double> Values(string name) => Times.TryGetValue(name, out var list) ? [.. list.OfType<double>()] : [];

    public int Timeouts(string name) => Times.TryGetValue(name, out var list) ? list.Count(v => v is null) : 0;

    private static Dictionary<string, string> Pairs(IEnumerable<string> fields) =>
        fields.Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);

    private static double Num(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}

/// <summary>What a target looks at in a scenario's log.</summary>
public enum TargetKind
{
    /// <summary>The 95th percentile of a sample (timeouts count as failing).</summary>
    P95,
    /// <summary>The longest UI-thread block in the measured phases (the warm-up left out).</summary>
    LongestBlock,
    /// <summary>Private bytes' growth per iteration (least squares over the memory samples taken after each iteration).</summary>
    MemoryGrowth,
    /// <summary>The largest working set among the samples with this label.</summary>
    WorkingSet,
}

/// <summary>A target of roadmap 3.8, checked against one scenario's log.</summary>
public sealed record Target(string Text, string Scenario, TargetKind Kind, string Sample, double Limit)
{
    /// <summary>The value measured and whether it meets the limit (strictly under it); null when nothing was measured.</summary>
    public (double? Value, bool Pass) Check(ScenarioLog log)
    {
        double? value = Kind switch
        {
            TargetKind.P95 => log.Timeouts(Sample) > 0 ? double.PositiveInfinity
                : log.Values(Sample) is { Count: > 0 } v ? LatencyStats.Percentile(v, 95) : null,
            TargetKind.LongestBlock => log.Stalls.Where(s => s.Phase != Targets.WarmUp) is var measured && measured.Any() ? measured.Max(s => s.Max) : null,
            TargetKind.MemoryGrowth => log.Memory.Where(m => m.Label == Sample).Select(m => m.Private).ToList() is { Count: >= 2 } mem ? LatencyStats.SlopePerStep(mem) : null,
            TargetKind.WorkingSet => log.Memory.Where(m => m.Label == Sample).Select(m => m.WorkingSet).DefaultIfEmpty(double.NaN).Max() is var ws && !double.IsNaN(ws) ? ws : null,
            _ => null,
        };
        return (value, value is { } x && x < Limit);
    }
}

/// <summary>Roadmap 3.8's targets, by scenario (pdf/ROADMAP.md says the same in words).</summary>
public static class Targets
{
    /// <summary>The phase of a scenario's first iteration (JIT, first reads): reported, not held to the targets.</summary>
    public const string WarmUp = "warmup";

    /// <summary>The memory sample each scenario takes after every iteration (after a full garbage collection).</summary>
    public const string IterationMemory = "iter";

    public static IReadOnlyList<Target> For(IEnumerable<string> scenarios, IReadOnlyDictionary<string, bool> tracksMemory)
    {
        var list = new List<Target>();
        foreach (var s in scenarios)
        {
            list.Add(new Target("no UI-thread block over 100 ms", s, TargetKind.LongestBlock, "", s == "zoom" ? 50 : 100));
            if (s == "zoom") list[^1] = list[^1] with { Text = "zoom burst: no UI-thread block over 50 ms" };
            switch (s)
            {
                case "short-field":
                    list.Add(new Target("field enter p95 < 50 ms", s, TargetKind.P95, "enter.editor", 50));
                    list.Add(new Target("editor keystroke p95 < 16 ms UI time", s, TargetKind.P95, "type", 16));
                    list.Add(new Target("field leave to new value shown p95 < 100 ms", s, TargetKind.P95, "leave.shown", 100));
                    list.Add(new Target("field leave to final picture p95 < 300 ms", s, TargetKind.P95, "leave.final", 300));
                    break;
                case "long-field":
                    list.Add(new Target("field enter p95 < 50 ms", s, TargetKind.P95, "enter.editor", 50));
                    break;
                case "paragraph":
                    list.Add(new Target("editor keystroke p95 < 16 ms UI time", s, TargetKind.P95, "type", 16));
                    break;
                case "open":
                    list.Add(new Target("idle working set with a 1-page file < 300 MB", s, TargetKind.WorkingSet, "idle", 300));
                    break;
            }
            if (tracksMemory.GetValueOrDefault(s))
                list.Add(new Target("memory growth < 2 MB per iteration", s, TargetKind.MemoryGrowth, IterationMemory, 2));
        }
        return list;
    }
}
