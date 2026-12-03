using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using InkvoltPdf.Latency;

// Interaction latency harness (roadmap 3.8): runs the scenarios in scenarios\ through the app's dev script and writes
// RESULTS.md. See README.md.
var command = args.Length > 0 ? args[0] : "help";
string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
var outDir = Option("--out") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Inkvolt", "latency");
var fixtures = Path.Combine(outDir, "fixtures");
var logs = Path.Combine(outDir, "logs");

switch (command)
{
    case "make":
        Fixtures.MakeAll(fixtures);
        Console.WriteLine($"fixtures in {fixtures}");
        return 0;
    case "run":
    {
        var app = Option("--app") ?? Runner.FindApp();
        if (app is null || !File.Exists(app))
        {
            Console.Error.WriteLine("No app: build it (dotnet build pdf/src/InkvoltPdf.App -c Release) or name it with --app path\\InkvoltPdf.exe.");
            return 2;
        }
        int? reps = Option("--reps") is { } r ? int.Parse(r, CultureInfo.InvariantCulture) : null;
        var only = Option("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
        Fixtures.MakeAll(fixtures);
        var scenarios = Scenario.LoadAll().Where(s => only is null || only.Contains(s.Name)).ToList();
        if (only is null && Directory.Exists(logs)) Directory.Delete(logs, true);
        Directory.CreateDirectory(logs);
        foreach (var s in scenarios) Runner.Run(app, s, reps, fixtures, logs, Console.WriteLine);
        var info = new RunInfo(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Runner.Machine(), Runner.Build(app), Path.GetFullPath(app),
            Option("--note"));
        File.WriteAllText(Path.Combine(outDir, "run.json"), JsonSerializer.Serialize(info));
        return Report.Write(outDir, Console.WriteLine);
    }
    case "report":
        return Report.Write(outDir, Console.WriteLine);
    default:
        Console.WriteLine("""
            Interaction latency harness (roadmap 3.8). Builds nothing: build the app first.
              make                      write the fixtures into %LOCALAPPDATA%\Inkvolt\latency\fixtures
              run [--app exe] [--reps n] [--only a,b] [--note text]
                                        run the scenarios (each in a fresh app), write RESULTS.md; exit 1 if a target is missed
              report                    RESULTS.md again from the last run's logs
            --out dir puts the fixtures and logs elsewhere.
            """);
        return command == "help" ? 0 : 2;
}

/// <summary>What RESULTS.md says about the run itself.</summary>
internal sealed record RunInfo(string Date, string Machine, string Build, string App, string? Note);

/// <summary>
/// One scenario file: a description (its first comment lines), directives (<c>fixture</c>, <c>iterations</c>,
/// <c>processes</c>, <c>memory on|off</c>), then <c>setup:</c> steps run once and <c>each:</c> steps run per iteration.
/// In steps, <c>{i}</c> is the iteration, <c>{phase}</c> its phase name and <c>{fixtures}</c> the fixtures' folder.
/// </summary>
internal sealed record Scenario(string Name, string Description, string Fixture, int Iterations, int Processes, bool Memory, List<string> Setup, List<string> Each)
{
    public static List<Scenario> LoadAll() =>
        [.. Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "scenarios"), "*.txt").Order(StringComparer.Ordinal).Select(Load)];

    public static Scenario Load(string path)
    {
        string description = "", fixture = "none";
        int iterations = 30, processes = 1;
        var memory = false;
        List<string> setup = [], each = [];
        List<string>? into = null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith('#'))
            {
                if (into is null) description = (description + " " + line.TrimStart('#').Trim()).Trim();
                continue;
            }
            if (line.Length == 0) continue;
            if (line == "setup:") { into = setup; continue; }
            if (line == "each:") { into = each; continue; }
            if (into is not null) { into.Add(line); continue; }
            var sp = line.IndexOf(' ');
            var (key, value) = sp < 0 ? (line, "") : (line[..sp], line[(sp + 1)..].Trim());
            switch (key)
            {
                case "fixture": fixture = value; break;
                case "iterations": iterations = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "processes": processes = int.Parse(value, CultureInfo.InvariantCulture); break;
                case "memory": memory = value == "on"; break;
                default: throw new FormatException($"{path}: unknown directive '{key}'.");
            }
        }
        return new Scenario(Path.GetFileNameWithoutExtension(path), description, fixture, iterations, processes, memory, setup, each);
    }

    /// <summary>The dev script's steps: the stall monitor on, setup, a warm-up iteration, then the measured ones.</summary>
    public List<string> Steps(int? reps, string fixtures)
    {
        var steps = new List<string> { "stallmon on" };
        steps.AddRange(Setup.Select(l => l.Replace("{fixtures}", fixtures)));
        var n = Iterations > 0 ? reps ?? Iterations : 0;
        for (var i = 0; i <= n && Iterations > 0; i++)
        {
            var phase = i == 0 ? Targets.WarmUp : Targets.IterationMemory;
            steps.Add($"mark {phase}");
            steps.AddRange(Each.Select(l => l.Replace("{i}", i.ToString(CultureInfo.InvariantCulture)).Replace("{phase}", phase).Replace("{fixtures}", fixtures)));
            steps.Add("mark -");
            steps.Add($"latmem {phase} gc");
        }
        steps.Add("stallmon off");
        steps.Add("exit");
        return steps;
    }

    public string? FixturePath(string fixtures) => Fixture switch
    {
        "none" => null,
        // the speed benchmark's 10,000 comments when its corpus was made, else 500
        "comments" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Inkvolt", "bench", "comments.pdf") is var bench && File.Exists(bench)
            ? bench : Path.Combine(fixtures, "comments500.pdf"),
        _ => Path.Combine(fixtures, Fixture),
    };
}

internal static class Runner
{
    /// <summary>Runs a scenario's processes one after another; each one's script log goes to logs\name-k.log.</summary>
    public static void Run(string app, Scenario s, int? reps, string fixtures, string logs, Action<string> say)
    {
        foreach (var old in Directory.EnumerateFiles(logs, $"{s.Name}-*.log")) File.Delete(old);
        for (var k = 1; k <= s.Processes; k++)
        {
            var dir = Directory.CreateTempSubdirectory("inkvolt-latency-");
            try
            {
                var steps = Path.Combine(dir.FullName, "steps.txt");
                File.WriteAllLines(steps, s.Steps(reps, fixtures));
                var info = new ProcessStartInfo(app) { UseShellExecute = false };
                if (s.FixturePath(fixtures) is { } file) info.ArgumentList.Add(file);
                info.ArgumentList.Add("--script");
                info.ArgumentList.Add(steps);
                info.Environment["INKVOLTPDF_DEVSCRIPT"] = "1";
                info.Environment["INKVOLTPDF_DATA"] = Directory.CreateDirectory(Path.Combine(dir.FullName, "data")).FullName; // a fresh profile
                var clock = Stopwatch.StartNew();
                using var p = Process.Start(info) ?? throw new InvalidOperationException("The app didn't start.");
                if (!p.WaitForExit(TimeSpan.FromMinutes(30)))
                {
                    p.Kill(true);
                    say($"{s.Name} #{k}: killed after 30 minutes");
                }
                var log = steps + ".log";
                var target = Path.Combine(logs, $"{s.Name}-{k}.log");
                if (File.Exists(log)) File.Copy(log, target, true);
                else File.WriteAllText(target, "FAILED: the app wrote no log\n");
                say($"{s.Name} #{k}: {clock.Elapsed.TotalSeconds:0} s");
            }
            finally
            {
                try { dir.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>The app's newest Release build in this checkout, for this processor.</summary>
    public static string? FindApp()
    {
        var src = SourceDir();
        if (src is null) return null;
        var bin = Path.Combine(src, "..", "..", "src", "InkvoltPdf.App", "bin", "Release");
        if (!Directory.Exists(bin)) return null;
        return Directory.EnumerateFiles(bin, "InkvoltPdf.exe", SearchOption.AllDirectories)
            .Where(p => p.Contains(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    /// <summary>pdf/tools/latency in the checkout this build came from (walks up from the binary), or null.</summary>
    public static string? SourceDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Latency.csproj"))) return d.FullName;
        return null;
    }

    public static string Machine()
    {
        string cpu = "", model = "";
        if (OperatingSystem.IsWindows())
        {
            cpu = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", "") as string ?? "";
            model = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemProductName", "") as string ?? "";
        }
        var ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024);
        return $"{model.Trim()}, {cpu.Trim()} ({Environment.ProcessorCount} logical processors), {Math.Round(ram)} GB RAM, {RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}";
    }

    /// <summary>The checkout's commit and whether the app is a Release build.</summary>
    public static string Build(string app)
    {
        var commit = "";
        try
        {
            var info = new ProcessStartInfo("git", "rev-parse --short HEAD") { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = SourceDir() ?? Environment.CurrentDirectory };
            using var p = Process.Start(info);
            if (p is not null)
            {
                commit = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // no git: the commit stays unknown
        }
        var release = app.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        return $"{(commit.Length > 0 ? "commit " + commit + ", " : "")}{(release ? "Release" : "not a Release build (the numbers don't count)")}";
    }
}

internal static class Report
{
    /// <summary>Writes RESULTS.md (next to the tool's source, else in the output folder); 1 when a target is missed.</summary>
    public static int Write(string outDir, Action<string> say)
    {
        var logs = Path.Combine(outDir, "logs");
        var runFile = Path.Combine(outDir, "run.json");
        if (!Directory.Exists(logs) || !File.Exists(runFile))
        {
            say("No run to report: run first.");
            return 2;
        }
        var info = JsonSerializer.Deserialize<RunInfo>(File.ReadAllText(runFile))!;
        var scenarios = Scenario.LoadAll();
        var results = new List<(Scenario S, ScenarioLog Log, int Processes)>();
        foreach (var s in scenarios)
        {
            var files = Directory.EnumerateFiles(logs, $"{s.Name}-*.log").Order(StringComparer.Ordinal).ToList();
            if (files.Count == 0) continue;
            var log = new ScenarioLog();
            foreach (var f in files) log.Add(File.ReadLines(f));
            results.Add((s, log, files.Count));
        }
        var targets = Targets.For(results.Select(r => r.S.Name), results.ToDictionary(r => r.S.Name, r => r.S.Memory));
        var sb = new StringBuilder();
        sb.AppendLine("# Interaction latency (roadmap 3.8)");
        sb.AppendLine();
        sb.AppendLine($"Written by `dotnet run --project pdf/tools/latency -c Release -- run` on {info.Date}. The scenarios, what is timed and how are in");
        sb.AppendLine("[README.md](README.md); run it again on a Release build before a release and commit this file.");
        sb.AppendLine();
        sb.AppendLine($"- **PC:** {info.Machine}.");
        sb.AppendLine($"- **Build:** {info.Build}. Each scenario runs in a fresh app with a fresh profile: one warm-up iteration (reported, not held to the targets), then the measured ones.");
        if (info.Note is { Length: > 0 } note) sb.AppendLine($"- {note}");
        sb.AppendLine();
        var missed = 0;
        sb.AppendLine("## Targets");
        sb.AppendLine();
        sb.AppendLine("| Target | Scenario | Measured | |");
        sb.AppendLine("|---|---|---:|---|");
        foreach (var t in targets)
        {
            var log = results.First(r => r.S.Name == t.Scenario).Log;
            var (value, pass) = t.Check(log);
            if (!pass) missed++;
            var unit = t.Kind is TargetKind.MemoryGrowth or TargetKind.WorkingSet ? " MB" : " ms";
            var shown = value switch { null => "not measured", { } v when double.IsPositiveInfinity(v) => "timed out", { } v => Fmt(v) + unit };
            sb.AppendLine($"| {t.Text} | {t.Scenario} | {shown} | {(pass ? "met" : "**missed**")} |");
        }
        sb.AppendLine();
        sb.AppendLine(missed == 0 ? "Every target met." : $"**{missed} of {targets.Count} missed.**");
        sb.AppendLine();
        sb.AppendLine("## Scenarios");
        foreach (var (s, log, processes) in results)
        {
            sb.AppendLine();
            sb.AppendLine($"### {s.Name}");
            sb.AppendLine();
            sb.AppendLine($"{s.Description} Fixture: `{s.Fixture}`; {(s.Iterations > 0 ? $"{log.Memory.Count(m => m.Label == Targets.IterationMemory)} measured iterations" : $"{processes} app starts")}.");
            if (log.Failure is { } failure) sb.AppendLine($"\n**The script stopped:** `{Trim(failure)}`");
            if (log.Skipped > 0) sb.AppendLine($"\n**{log.Skipped} actions skipped:** no mouse input reached the off-screen window (README, \"How it measures\"); the samples are from the rest.");
            sb.AppendLine();
            sb.AppendLine("| Sample (ms) | n | p50 | p95 | max | timeouts |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            foreach (var (name, _) in log.Times)
            {
                var v = log.Values(name);
                sb.AppendLine($"| {name} | {v.Count} | {Fmt(LatencyStats.Percentile(v, 50))} | {Fmt(LatencyStats.Percentile(v, 95))} | {(v.Count > 0 ? Fmt(v.Max()) : "-")} | {log.Timeouts(name)} |");
            }
            var measured = log.Stalls.Where(x => x.Phase != Targets.WarmUp).ToList();
            var warm = log.Stalls.FirstOrDefault(x => x.Phase == Targets.WarmUp);
            if (measured.Count > 0)
            {
                var longest = measured.Select(x => x.Max).ToList();
                sb.AppendLine();
                sb.AppendLine($"UI-thread blocks: the longest per iteration p50 {Fmt(LatencyStats.Percentile(longest, 50))} ms, max {Fmt(longest.Max())} ms; " +
                              $"{measured.Sum(x => x.Over16)} over 16 ms, {measured.Sum(x => x.Over50)} over 50 ms, {measured.Sum(x => x.Over100)} over 100 ms" +
                              (warm is null ? "." : $"; warm-up's longest {Fmt(warm.Max)} ms."));
            }
            var mem = log.Memory.Where(m => m.Label == Targets.IterationMemory).ToList();
            if (mem.Count >= 2)
                sb.AppendLine($"\nMemory after each iteration (after a full collection): private {Fmt(mem[0].Private)} → {Fmt(mem[^1].Private)} MB " +
                              $"({Fmt(LatencyStats.SlopePerStep([.. mem.Select(m => m.Private)]))} MB per iteration), working set {Fmt(mem[0].WorkingSet)} → {Fmt(mem[^1].WorkingSet)} MB, managed {Fmt(mem[^1].Managed)} MB.");
            foreach (var g in log.Memory.Where(m => m.Label is not (Targets.IterationMemory or Targets.WarmUp)).GroupBy(m => m.Label))
                sb.AppendLine(g.Count() == 1
                    ? $"\nMemory `{g.Key}`: working set {Fmt(g.First().WorkingSet)} MB, private {Fmt(g.First().Private)} MB, managed {Fmt(g.First().Managed)} MB."
                    : $"\nMemory `{g.Key}` ({g.Count()} samples, median and range): working set {Range(g.Select(m => m.WorkingSet))}, " +
                      $"private {Range(g.Select(m => m.Private))}, managed {Range(g.Select(m => m.Managed))}.");
        }
        var path = Path.Combine(Runner.SourceDir() ?? outDir, "RESULTS.md");
        File.WriteAllText(path, sb.ToString().Replace("\r\n", "\n"));
        say($"{path}: {(missed == 0 ? "every target met" : $"{missed} of {targets.Count} targets missed")}");
        return missed == 0 ? 0 : 1;
    }

    private static string Fmt(double v) => double.IsNaN(v) ? "-" : v.ToString(v >= 100 ? "N0" : "0.0", CultureInfo.InvariantCulture);

    private static string Range(IEnumerable<double> values)
    {
        var v = values.ToList();
        return $"{Fmt(LatencyStats.Percentile(v, 50))} MB ({Fmt(v.Min())}–{Fmt(v.Max())})";
    }

    private static string Trim(string s) => (s.Length > 300 ? s[..300] + "…" : s).Replace('`', '\'').Replace("\r", "").Replace("\n", " ");
}
