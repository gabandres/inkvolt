using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InkvoltPdf.App.Viewer;

namespace InkvoltPdf.App;

/// <summary>
/// Interaction latency steps for <c>pdf/tools/latency</c> (roadmap 3.8). They time the app from outside: input is posted
/// as Windows messages (or raised as WPF events), and what counts as done is read from the screen (the view's pixels),
/// the dispatcher (idle) and public state, so no probe sits in the code being timed. Each result is a line of the log:
/// <c>lat time name.target ms|timeout</c> · <c>lat stall phase max=ms n16= n50= n100=</c> · <c>lat mem label ws= priv= managed=</c> (MB).
/// <para>Steps: <c>stallmon on|off</c> (a heartbeat thread asks the UI thread for a turn every few ms; every wait over
/// 16 ms is a block) · <c>mark phase|-</c> (ends the phase running, logging its blocks, and starts the next) ·
/// <c>latmem label [gc]</c> (working set, private bytes, managed heap; gc collects first) · <c>capture slot p x y w h</c>
/// (the view's pixels over that page box, for <c>changed:slot</c>) · <c>latquiet ms</c> (how long the picture must stay
/// still to be final, 1,500) · <c>lattimeout ms</c> (how long a target is waited for, 60,000) · <c>focusname Name</c> (focus a named control of the tab).</para>
/// <para>Timed actions, each followed by targets <c>[label=]atom+atom,…</c> timed from the moment the input is posted:
/// <c>latfield name targets p x y</c> (what a click on a field or check box runs) <c>· latleave name targets</c> (the
/// view takes the focus, as a click beside an editor does first) <c>· latkey name targets Key [mods] · latdrag name
/// targets p x1 y1 x2 y2</c> (posted mouse messages, from the button's release; logs <c>lat skip</c> when Windows gives the
/// off-screen window no mouse input) <c>· latwheel name targets n delta [gap ms]</c> (Ctrl+wheel burst) <c>· latopen name targets path ·
/// latstep name targets step… · latwait name targets</c> (from now). <c>latkeys name text</c> types one key at a time and
/// logs each key's UI time (posted to handled, layout and render included, at the dispatcher's idle).</para>
/// <para>Atoms: <c>idle</c> (the input handled and the dispatcher idle) · <c>editor</c> / <c>noeditor</c> (an inline
/// editor open in the view) · <c>changed:slot</c> (the captured box looks different) · <c>picture</c> (the active view has
/// pages and none in view is blank) · <c>final</c> (the view's picture last changed, then stayed still for the quiet time
/// with no edit pending: the time of that last change).</para>
/// </summary>
internal static partial class DevScript
{
    private static StallMonitor? _stalls;
    private static (string Name, double Start)? _phase;
    private static double _quietMs = 1500;
    private static double _timeoutMs = 60_000;
    // A captured box is drawn at twice its size: at 1× a field's one-digit change was a handful of pixels.
    private const double CaptureScale = 2;
    private static readonly Dictionary<string, (int Page, Rect Box, uint[] Pixels)> Captures = [];

    /// <summary>The latency steps; false when <paramref name="cmd"/> isn't one.</summary>
    private static async Task<bool> LatencyStep(MainWindow window, string cmd, string arg, List<string> log)
    {
        var tab = window.ActiveTab;
        switch (cmd)
        {
            case "stallmon" when arg == "off":
                await EndPhase(log);
                _stalls?.Dispose();
                _stalls = null;
                return true;
            case "stallmon":
                _stalls ??= new StallMonitor(Application.Current.Dispatcher);
                return true;
            case "mark":
                await EndPhase(log);
                if (arg is not ("" or "-")) _phase = (arg, (_stalls ?? throw new InvalidOperationException("mark needs stallmon on")).Now);
                return true;
            case "latmem":
                log.Add(Memory(arg));
                return true;
            case "latquiet":
                _quietMs = Num(arg);
                return true;
            case "lattimeout":
                _timeoutMs = Num(arg);
                return true;
            case "focusname":
                if (tab?.FindName(arg) is IInputElement element) Keyboard.Focus(element);
                await Settled();
                return true;
            case "capture":
            {
                var a = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var v = tab!.ActiveView;
                var page = int.Parse(a[1]) - 1;
                var box = ViewBox(v, page, Num(a[2]), Num(a[3]), Num(a[4]), Num(a[5]));
                Captures[a[0]] = (page, box, Pixels(v, box, CaptureScale));
                return true;
            }
            case "latkeys":
            {
                var sp = arg.IndexOf(' ');
                var name = arg[..sp];
                foreach (var ch in arg[(sp + 1)..].Replace("{sp}", " ").Replace("{enter}", "\r").Replace("{tab}", "\t"))
                {
                    var clock = Stopwatch.StartNew();
                    var posted = PostKeys(KeyTarget(window), ch.ToString(), pace: false);
                    var idle = Application.Current.Dispatcher.InvokeAsync(() => clock.Elapsed.TotalMilliseconds, DispatcherPriority.ApplicationIdle).Task;
                    await posted;
                    log.Add(Line(name, await idle));
                    await Task.Delay(40); // a fast typist's pace
                }
                return true;
            }
        }
        if (!cmd.StartsWith("lat", StringComparison.Ordinal)) return false;

        // latclick | latkey | latdrag | latwheel | latopen | latstep | latwait: name targets rest
        var parts = arg.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) throw new ArgumentException($"{cmd} needs a name and targets.");
        var measure = new Measure(window, parts[1]);
        var rest = parts.Length > 2 ? parts[2] : "";
        switch (cmd)
        {
            case "latfield":
            {
                // What a click at that page point runs (the field's or check box's click), without the pointer: posted
                // mouse messages only reach an off-screen window the real pointer isn't over while it can hold the capture.
                var a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var v = tab!.ActiveView;
                measure.Start();
                var consumed = v.DevClick(int.Parse(a[0]) - 1, Num(a[1]), Num(a[2]));
                measure.Posted();
                if (!consumed) log.Add($"lat note {parts[0]}: no field there");
                break;
            }
            case "latleave":
                // What a click on the page beside the editor does first: the view takes the keyboard focus, and the
                // editor, losing it, commits.
                measure.Start();
                tab!.ActiveView.Focus();
                measure.Posted();
                break;
            case "latkey":
            {
                measure.Start();
                var posted = PostKey(KeyTarget(window), rest);
                measure.Posted();
                await posted;
                break;
            }
            case "latdrag":
            {
                var a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var v = tab!.ActiveView;
                var page = int.Parse(a[0]) - 1;
                double x1 = Num(a[1]), y1 = Num(a[2]), x2 = Num(a[3]), y2 = Num(a[4]);
                var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                var pressed = false;
                MouseButtonEventHandler seen = (_, _) => pressed = true;
                window.PreviewMouseDown += seen;
                SetCapture(hwnd);
                await ButtonDown(hwnd, ClientPoint(window, v, page, x1, y1), right: false);
                await Settled();
                window.PreviewMouseDown -= seen;
                if (!pressed)
                {
                    // Windows gives an off-screen window posted mouse input only while it holds the capture, and a window
                    // in the background can't always take it (another app in front, the pointer over it).
                    SetHeld(0x01, false);
                    ReleaseCapture();
                    log.Add($"lat skip {parts[0]}: no mouse input reached the window");
                    return true;
                }
                nint last = 0;
                for (var i = 1; i <= 12; i++)
                {
                    // a curve, so a pen stroke has points to smooth
                    var t = i / 12.0;
                    last = ClientPoint(window, v, page, x1 + (x2 - x1) * t, y1 + (y2 - y1) * t + Math.Sin(t * Math.PI) * 20);
                    PostMessageW(hwnd, 0x0200, MouseHeld(), last);
                    await Task.Delay(16);
                }
                await Settled();
                measure.Start();
                SetHeld(0x01, false);
                PostMessageW(hwnd, 0x0202, MouseHeld(), last);
                measure.Posted();
                await Settled();
                if (Mouse.Captured is null) ReleaseCapture();
                break;
            }
            case "latwheel":
            {
                var a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var count = int.Parse(a[0]);
                var delta = int.Parse(a[1]);
                var gap = a.Length > 2 ? int.Parse(a[2]) : 10;
                var v = tab!.ActiveView;
                var dispatcher = Application.Current.Dispatcher;
                measure.Start();
                // Posted on a schedule from another thread, as a wheel's notches arrive whatever the UI thread is doing.
                var posting = Task.Run(async () =>
                {
                    var sent = new List<Task>();
                    for (var i = 0; i < count; i++)
                    {
                        sent.Add(dispatcher.InvokeAsync(() => CtrlWheel(v, delta), DispatcherPriority.Input).Task);
                        await Task.Delay(gap);
                    }
                    await Task.WhenAll(sent);
                });
                await posting;
                measure.Posted();
                break;
            }
            case "latopen":
                measure.Start();
                var opening = window.OpenFileAsync(rest);
                measure.Posted();
                await opening;
                break;
            case "latstep":
                measure.Start();
                var step = Step(window, rest, log);
                measure.Posted();
                await step;
                break;
            case "latwait":
                measure.Start();
                measure.Posted();
                break;
            default: return false;
        }
        foreach (var (label, ms) in await measure.Results)
            log.Add(Line($"{parts[0]}.{label}", ms));
        if (measure.Diagnosis is { } why) log.Add($"lat note {parts[0]}: {why}");
        return true;
    }

    private static string Line(string name, double? ms) =>
        ms is { } m ? FormattableString.Invariant($"lat time {name} {m:0.0}") : $"lat time {name} timeout";

    /// <summary>Ends the phase running: its blocks, logged.</summary>
    private static async Task EndPhase(List<string> log)
    {
        if (_phase is not { } phase || _stalls is null) return;
        _phase = null;
        await Task.Delay(30); // the heartbeat records a block once it has had its turn
        var blocks = _stalls.Blocks(phase.Start, _stalls.Now);
        log.Add(FormattableString.Invariant(
            $"lat stall {phase.Name} max={(blocks.Count == 0 ? 0 : blocks.Max()):0.0} n16={blocks.Count} n50={blocks.Count(b => b > 50)} n100={blocks.Count(b => b > 100)}"));
    }

    private static string Memory(string arg)
    {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Contains("gc"))
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        using var p = Process.GetCurrentProcess();
        const double MB = 1024 * 1024;
        return FormattableString.Invariant(
            $"lat mem {(parts.Length > 0 ? parts[0] : "-")} ws={p.WorkingSet64 / MB:0.0} priv={p.PrivateMemorySize64 / MB:0.0} managed={GC.GetTotalMemory(false) / MB:0.0}");
    }

    private static void CtrlWheel(PageViewer v, int delta)
    {
        // Keyboard.Modifiers reads the thread's key state, which posted messages don't change (see PostKey).
        var saved = new byte[256];
        GetKeyboardState(saved);
        var state = (byte[])saved.Clone();
        state[0x11] |= 0x80;
        state[0xA2] |= 0x80;
        SetKeyboardState(state);
        try
        {
            v.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            v.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.MouseWheelEvent });
        }
        finally
        {
            SetKeyboardState(saved);
        }
    }

    /// <summary>A page box (points, top-left origin) in the view's own coordinates.</summary>
    private static Rect ViewBox(PageViewer v, int page, double x, double y, double w, double h)
    {
        var a = v.DevPointIn(v, page, x, y) ?? throw new ArgumentException($"No page {page + 1}.");
        var b = v.DevPointIn(v, page, x + w, y + h) ?? throw new ArgumentException($"No page {page + 1}.");
        return new Rect(a, b);
    }

    /// <summary>What the view shows over <paramref name="box"/> (its coordinates), drawn at <paramref name="scale"/>.</summary>
    private static uint[] Pixels(FrameworkElement view, Rect box, double scale)
    {
        var w = Math.Max(1, (int)Math.Ceiling(box.Width * scale));
        var h = Math.Max(1, (int)Math.Ceiling(box.Height * scale));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(view) { Viewbox = box, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill }, null, new Rect(0, 0, w, h));
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new uint[w * h];
        bitmap.CopyPixels(pixels, w * 4, 0);
        return pixels;
    }

    /// <summary>Whether two captures differ in more than a few pixels (any channel by more than 32): one digit of a field's value at the page's fit size is enough.</summary>
    private static bool Differs(uint[] a, uint[] b)
    {
        if (a.Length != b.Length) return true;
        var changed = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            for (var shift = 0; shift < 32; shift += 8)
            {
                if (Math.Abs((int)((a[i] >> shift) & 0xFF) - (int)((b[i] >> shift) & 0xFF)) <= 32) continue;
                changed++;
                break;
            }
        }
        return changed >= Math.Max(3, a.Length / 2000);
    }

    private static ulong Hash(uint[] pixels)
    {
        var h = 14695981039346656037UL;
        foreach (var p in pixels) h = (h ^ p) * 1099511628211UL;
        return h;
    }

    // The system timer's resolution while a measure polls (Task.Delay(1) is otherwise 15.6 ms).
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    /// <summary>Times the targets of one action, polling them while it goes on.</summary>
    private sealed class Measure
    {
        private readonly MainWindow _window;
        private readonly List<(string Label, string[] Atoms)> _targets = [];
        private readonly Stopwatch _clock = new();
        private double? _idleAt;
        // final: the view's picture (a quarter size) and when it last changed
        private ulong _picture;
        private double _lastChange;
        private bool _flushed;

        public Measure(MainWindow window, string targets)
        {
            _window = window;
            foreach (var t in targets.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = t.IndexOf('=');
                _targets.Add((eq < 0 ? t : t[..eq], (eq < 0 ? t : t[(eq + 1)..]).Split('+')));
            }
            if (_targets.Any(t => t.Atoms.Contains("final"))) _picture = ViewHash();
        }

        public void Start() => _clock.Restart();

        /// <summary>
        /// Call right after the input is posted: the targets are watched from here while the action
        /// goes on ("idle" is when the dispatcher next has nothing to do).
        /// </summary>
        public void Posted()
        {
            // Background, not ApplicationIdle: the polling below keeps the dispatcher from ever being idle.
            Application.Current.Dispatcher.InvokeAsync(() => _idleAt ??= _clock.Elapsed.TotalMilliseconds, DispatcherPriority.Background);
            _results = Wait(TimeSpan.FromMilliseconds(_timeoutMs));
        }

        private Task<List<(string Label, double? Ms)>>? _results;

        public Task<List<(string Label, double? Ms)>> Results => _results ?? throw new InvalidOperationException("Nothing was posted.");

        private PageViewer? View => _window.ActiveTab?.ActiveView;

        private ulong ViewHash() =>
            View is { ActualWidth: > 0, ActualHeight: > 0 } v ? Hash(Pixels(v, new Rect(0, 0, v.ActualWidth, v.ActualHeight), 0.25)) : 0;

        private async Task<List<(string Label, double? Ms)>> Wait(TimeSpan most)
        {
            var at = new double?[_targets.Count];
            var final = _targets.Any(t => t.Atoms.Contains("final"));
            // Polled on a 1 ms timer, not on every frame: a handler on CompositionTarget.Rendering makes WPF render
            // continuously, and with a picture taken each frame the dispatcher never reached its background work (the
            // edit being timed never landed). The pixels, the costly part, are looked at every 15 ms.
            timeBeginPeriod(1);
            try
            {
                var lastLook = double.NegativeInfinity;
                while (at.Any(a => a is null) && _clock.Elapsed < most)
                {
                    await Task.Delay(1);
                    var now = _clock.Elapsed.TotalMilliseconds;
                    var look = now - lastLook >= 15;
                    if (look) lastLook = now;
                    double? finalAt = null;
                    if (final && look) finalAt = await FinalAt(now);
                    for (var i = 0; i < _targets.Count; i++)
                    {
                        if (at[i] is not null) continue;
                        var atoms = _targets[i].Atoms;
                        if (!look && atoms.Any(a => a == "final" || a.StartsWith("changed:", StringComparison.Ordinal))) continue;
                        if (atoms.All(a => a == "final" ? finalAt is not null : Holds(a))) at[i] = atoms.Contains("final") ? finalAt : now;
                    }
                }
            }
            finally
            {
                timeEndPeriod(1);
            }
            if (at.Any(a => a is null))
            {
                var tab = _window.ActiveTab;
                Diagnosis = FormattableString.Invariant(
                    $"picture changed {_changes} times, last at {_lastChange:0} ms; idle={_idleAt is not null} busy={tab?.IsBusy} blank={tab?.ActiveView.DevBlankVisiblePages()} editor={(View is { } v ? EditorOpen(v) : null)}");
            }
            return [.. _targets.Select((t, i) => (t.Label, at[i]))];
        }

        /// <summary>Why a target never came, when one didn't (logged as a note).</summary>
        public string? Diagnosis { get; private set; }

        private int _changes;

        private async Task<double?> FinalAt(double now)
        {
            var picture = ViewHash();
            if (picture != _picture)
            {
                _picture = picture;
                _lastChange = now;
                _flushed = false;
                _changes++;
            }
            var tab = _window.ActiveTab;
            if (now - _lastChange < _quietMs || _idleAt is null || tab is null || tab.IsBusy || tab.ActiveView.DevBlankVisiblePages() > 0) return null;
            if (!_flushed)
            {
                await tab.SettleAsync(); // edits still queued land first
                _flushed = true;
                return null; // and the picture is looked at again on the next look
            }
            return _lastChange;
        }

        private bool Holds(string atom)
        {
            var v = View;
            switch (atom)
            {
                case "idle": return _idleAt is not null;
                case "editor": return v is not null && EditorOpen(v);
                case "noeditor": return v is null || !EditorOpen(v);
                case "picture": return v is { PageCount: > 0 } && v.DevBlankVisiblePages() == 0;
            }
            if (atom.StartsWith("changed:", StringComparison.Ordinal))
            {
                var slot = Captures[atom["changed:".Length..]];
                return v is not null && Differs(slot.Pixels, Pixels(v, slot.Box, CaptureScale));
            }
            throw new ArgumentException($"Unknown target '{atom}' (idle, editor, noeditor, picture, final, changed:slot).");
        }

        private static bool EditorOpen(PageViewer v) =>
            v.IsEditing || (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase box && box.IsDescendantOf(v));
    }

    /// <summary>
    /// How long the UI thread keeps a thread waiting for its turn: a heartbeat asks for one (at the top priority) every
    /// few ms, and every wait over 16 ms (a frame) is kept as a block, with when it started.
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
            new Thread(Beat) { IsBackground = true, Name = "latency heartbeat", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public double Now => _clock.Elapsed.TotalMilliseconds;

        private void Beat()
        {
            while (!_stop && !_dispatcher.HasShutdownStarted)
            {
                var start = Now;
                _dispatcher.Invoke(static () => { }, DispatcherPriority.Send);
                var ms = Now - start;
                if (ms > 16) lock (_blocks) _blocks.Add((start, ms));
                Thread.Sleep(4);
            }
        }

        /// <summary>The blocks that started in [from, to), in ms.</summary>
        public List<double> Blocks(double from, double to)
        {
            lock (_blocks) return [.. _blocks.Where(b => b.Start >= from && b.Start < to).Select(b => b.Ms)];
        }

        public void Dispose() => _stop = true;
    }
}
