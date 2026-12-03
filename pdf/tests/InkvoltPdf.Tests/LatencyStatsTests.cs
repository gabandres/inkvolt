using InkvoltPdf.Latency;

namespace InkvoltPdf.Tests;

/// <summary>The latency harness's arithmetic (pdf/tools/latency): what RESULTS.md and its pass/fail stand on.</summary>
public class LatencyStatsTests
{
    [Fact]
    public void PercentileInterpolatesBetweenClosestRanks()
    {
        double[] samples = [5, 1, 4, 2, 3]; // unsorted on purpose
        Assert.Equal(1, LatencyStats.Percentile(samples, 0));
        Assert.Equal(3, LatencyStats.Percentile(samples, 50));
        Assert.Equal(5, LatencyStats.Percentile(samples, 100));
        Assert.Equal(4.8, LatencyStats.Percentile(samples, 95), 9); // rank 3.8: 4 + 0.8 × (5 − 4)
        Assert.Equal(7, LatencyStats.Percentile([7], 95));
        Assert.True(double.IsNaN(LatencyStats.Percentile([], 50)));
        Assert.Throws<ArgumentOutOfRangeException>(() => LatencyStats.Percentile(samples, 101));
    }

    [Fact]
    public void P95OfTwentySamplesIsNearTheTop()
    {
        var samples = Enumerable.Range(1, 20).Select(i => (double)i).ToList();
        Assert.Equal(19.05, LatencyStats.Percentile(samples, 95), 9); // rank 18.05
    }

    [Fact]
    public void SlopeIsGrowthPerIteration()
    {
        Assert.Equal(2, LatencyStats.SlopePerStep([10, 12, 14, 16]), 9);
        Assert.Equal(0, LatencyStats.SlopePerStep([50, 50, 50]), 9);
        Assert.Equal(0, LatencyStats.SlopePerStep([42]));
        // noise around a flat line stays near zero; one early jump spreads over the run
        Assert.Equal(-0.1, LatencyStats.SlopePerStep([100, 101, 99, 100.5, 99.5, 100]), 1);
        Assert.Equal(60, LatencyStats.SlopePerStep([.. Enumerable.Range(0, 30).Select(i => 500.0 + 60 * i)]), 9);
    }

    private static readonly string[] Log =
    [
        "ok: stallmon on",
        "lat time enter.editor 30.5",
        "lat time enter.editor 41.0",
        "lat time leave.final timeout",
        "lat time leave.final 250.0",
        "lat stall warmup max=900.0 n16=3 n50=2 n100=1",
        "lat stall iter max=40.2 n16=2 n50=0 n100=0",
        "lat stall iter max=120.0 n16=4 n50=1 n100=1",
        "lat mem warmup ws=500.0 priv=400.0 managed=20.0",
        "lat mem iter ws=510.0 priv=410.0 managed=21.0",
        "lat mem iter ws=520.0 priv=413.0 managed=21.5",
        "lat mem idle ws=480.5 priv=390.0 managed=18.0",
    ];

    [Fact]
    public void ParsesTheScriptLog()
    {
        var log = ScenarioLog.Parse(Log);
        Assert.Equal([30.5, 41.0], log.Values("enter.editor"));
        Assert.Equal([250.0], log.Values("leave.final"));
        Assert.Equal(1, log.Timeouts("leave.final"));
        Assert.Equal(3, log.Stalls.Count);
        Assert.Equal(new Stall("iter", 120, 4, 1, 1), log.Stalls[2]);
        Assert.Equal(4, log.Memory.Count);
        Assert.Null(log.Failure);
        Assert.NotNull(ScenarioLog.Parse(["FAILED: System.Exception: boom"]).Failure);
        Assert.Equal(0, log.Skipped);
        Assert.Equal(2, ScenarioLog.Parse(["lat skip stroke: no mouse input reached the window", "lat note x", "lat skip stroke: again"]).Skipped);
    }

    [Fact]
    public void TargetsPassStrictlyUnderTheLimitAndLeaveTheWarmUpOut()
    {
        var log = ScenarioLog.Parse(Log);
        Assert.Equal((41.0 - 30.5) * 0.95 + 30.5, new Target("", "s", TargetKind.P95, "enter.editor", 50).Check(log).Value!.Value, 9);
        Assert.True(new Target("", "s", TargetKind.P95, "enter.editor", 50).Check(log).Pass);
        Assert.False(new Target("", "s", TargetKind.P95, "enter.editor", 40).Check(log).Pass);
        // a timeout fails the sample's target whatever the rest
        var final = new Target("", "s", TargetKind.P95, "leave.final", 300).Check(log);
        Assert.False(final.Pass);
        Assert.True(double.IsPositiveInfinity(final.Value!.Value));
        // the longest block: 120 ms in a measured iteration (the warm-up's 900 ms is left out)
        Assert.Equal(((double?)120.0, false), new Target("", "s", TargetKind.LongestBlock, "", 100).Check(log));
        Assert.Equal(((double?)120.0, true), new Target("", "s", TargetKind.LongestBlock, "", 120.5).Check(log));
        // growth over the "iter" samples only: 410 → 413
        Assert.Equal(((double?)3.0, false), new Target("", "s", TargetKind.MemoryGrowth, Targets.IterationMemory, 2).Check(log));
        Assert.Equal(((double?)480.5, false), new Target("", "s", TargetKind.WorkingSet, "idle", 300).Check(log));
        // nothing measured is a miss, not a pass
        Assert.Equal(((double?)null, false), new Target("", "s", TargetKind.P95, "missing", 50).Check(log));
        Assert.Equal(((double?)null, false), new Target("", "s", TargetKind.WorkingSet, "missing", 50).Check(log));
    }

    [Fact]
    public void EveryScenarioIsHeldToTheBlockTargetAndTheRightOnesToTheirOwn()
    {
        var targets = Targets.For(["short-field", "zoom", "open", "page-down"], new Dictionary<string, bool> { ["short-field"] = true, ["zoom"] = true });
        Assert.Equal(4, targets.Count(t => t.Kind == TargetKind.LongestBlock));
        Assert.Equal(50, targets.Single(t => t.Scenario == "zoom" && t.Kind == TargetKind.LongestBlock).Limit);
        Assert.Equal(100, targets.Single(t => t.Scenario == "page-down" && t.Kind == TargetKind.LongestBlock).Limit);
        Assert.Equal(["enter.editor", "type", "leave.shown", "leave.final"],
            targets.Where(t => t.Scenario == "short-field" && t.Kind == TargetKind.P95).Select(t => t.Sample));
        Assert.Equal(2, targets.Count(t => t.Kind == TargetKind.MemoryGrowth));
        Assert.Equal(300, targets.Single(t => t.Kind == TargetKind.WorkingSet).Limit);
    }
}
