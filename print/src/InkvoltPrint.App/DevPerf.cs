using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace InkvoltPrint.App;

/// <summary>
/// Dev aid, demo only: <c>--demo --tray --perf report.txt [--perf-pages n]</c> times a run from the outside and writes what it saw,
/// then exits. Time to the first window drawn (from the process start), processor time, private bytes and working set at 5, 30
/// and 60 s, and how long the UI thread kept a heartbeat waiting (a thread asks it for a turn at the top priority every 4 ms;
/// a wait over 16 ms is a block) while the demo printers connect and update. With <c>--perf-pages n</c>, the shown printer's
/// Scan tab then scans until its review holds n pages (the blocks while it does), and the window goes to the notification
/// area for two minutes (processor time and memory there). <c>--perf-quiet</c>: no heartbeat (its turns cost processor time), so
/// the processor times are the app's alone. The same switch on master and on a branch gives an A/B.
/// </summary>
internal static class DevPerf
{
    public const string Argument = "--perf";

    private static StallMonitor? _stalls;
    private static double _firstWindowMs = -1;

    /// <summary>Starts the heartbeat at once (before the window is made), so the start-up's own blocks count.</summary>
    public static void Start(Dispatcher dispatcher) => _stalls = new StallMonitor(dispatcher);

    /// <summary>The first window's first frame: the time to it is from the process start.</summary>
    public static void Watch(Window window)
    {
        window.ContentRendered += Rendered;
        void Rendered(object? sender, EventArgs e)
        {
            window.ContentRendered -= Rendered;
            _firstWindowMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        }
    }

    public static async Task RunAsync(App app, ViewModels.MainViewModel main, string path, string[] args)
    {
        var stalls = _stalls;
        var report = new StringBuilder();
        var cpu0 = TimeSpan.Zero; // from the process start, until the notification area's own two minutes
        void Sample(string label)
        {
            using var p = Process.GetCurrentProcess();
            report.AppendLine($"{label}\tcpu_ms={(p.TotalProcessorTime - cpu0).TotalMilliseconds:F0}\tprivate_mb={p.PrivateMemorySize64 / 1048576.0:F1}\tws_mb={p.WorkingSet64 / 1048576.0:F1}\tmanaged_mb={GC.GetTotalMemory(false) / 1048576.0:F1}\tgc_committed_mb={GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0:F1}");
        }
        void Blocks(string label, double from, double to)
        {
            if (stalls is null) return;
            var b = stalls.Blocks(from, to);
            report.AppendLine($"{label}\tblocks>16={b.Count}\tblocks>50={b.Count(ms => ms > 50)}\tblocks>100={b.Count(ms => ms > 100)}\tmax_ms={(b.Count > 0 ? b.Max() : 0):F0}\tsum_ms={b.Sum():F0}");
        }
        var since = Process.GetCurrentProcess().StartTime;
        double Elapsed() => (DateTime.Now - since).TotalMilliseconds;
        async Task Until(double ms) { var wait = ms - Elapsed(); if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait)); }

        await Until(5_000);
        report.AppendLine($"first_window_ms\t{_firstWindowMs:F0}");
        Sample("t5s");
        await Until(30_000);
        Sample("t30s");
        await Until(60_000);
        Sample("t60s");
        Blocks("ui_0_60s", 0, stalls?.Now ?? 0);

        var pages = int.TryParse(Value(args, "--perf-pages"), out var n) ? Math.Clamp(n, 1, 200) : 0;
        if (pages > 0 && (main.Selected?.Scan ?? main.Printers.FirstOrDefault(p => p.Scan is not null)?.Scan) is { } scan)
        {
            if (main.Selected?.Scan != scan) main.Selected = main.Printers.First(p => p.Scan == scan);
            await Task.Delay(1000);
            var from = stalls?.Now ?? 0;
            var watch = Stopwatch.StartNew();
            for (var tries = 0; scan.Pages.Count < pages && tries < pages; tries++) await scan.ScanCommand.ExecuteAsync(null);
            report.AppendLine($"scan_pages\t{scan.Pages.Count}\tms={watch.ElapsedMilliseconds}");
            Blocks("ui_scan", from, stalls?.Now ?? 0);
            from = stalls?.Now ?? 0;
            await Task.Delay(3000); // the pages' checks finish, and the memory they took goes back (ScanPageViewModel.GiveBack)
            Blocks("ui_after_scan", from, stalls?.Now ?? 0);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Sample("after_scan");
        }

        stalls?.Dispose(); // the heartbeat's own turns would count as the notification area's
        if (app.Tray is { } tray)
        {
            tray.HideWindow();
            await Task.Delay(5000);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using (var p = Process.GetCurrentProcess()) cpu0 = p.TotalProcessorTime;
            await Task.Delay(TimeSpan.FromMinutes(2));
            Sample("tray_2min");
        }
        await File.WriteAllTextAsync(path, report.ToString());
        Log.Write($"Perf report written to {path}");
        app.Shutdown();
    }

    private static string? Value(string[] args, string name) =>
        Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;

    /// <summary>
    /// How long the UI thread keeps a thread waiting for its turn (Inkvolt PDF's latency harness's heartbeat): every wait over
    /// 16 ms (a frame) is kept as a block, with when it started.
    /// </summary>
    private sealed class StallMonitor : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<(double Start, double Ms)> _blocks = [];
        private volatile bool _stop;

        public StallMonitor(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            new Thread(Beat) { IsBackground = true, Name = "perf heartbeat", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public double Now => _clock.Elapsed.TotalMilliseconds;

        private void Beat()
        {
            while (!_stop && !_dispatcher.HasShutdownStarted)
            {
                var start = Now;
                try { _dispatcher.Invoke(static () => { }, DispatcherPriority.Send); }
                catch (TaskCanceledException) { return; }
                var ms = Now - start;
                if (ms > 16) lock (_blocks) _blocks.Add((start, ms));
                Thread.Sleep(4);
            }
        }

        public List<double> Blocks(double from, double to)
        {
            lock (_blocks) return [.. _blocks.Where(b => b.Start >= from && b.Start < to).Select(b => b.Ms)];
        }

        public void Dispose() => _stop = true;
    }
}
