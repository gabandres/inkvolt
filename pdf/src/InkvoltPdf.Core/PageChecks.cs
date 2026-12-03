using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using MuPDFCore;

namespace InkvoltPdf.Core;

/// <summary>
/// A page this process won't run through MuPDF: drawing it in its page check took longer than the limit
/// (<see cref="PageChecks"/>), MuPDF ran out of the memory it may hold there, or the check process ended on it twice. The rest of the
/// document can still be used.
/// </summary>
public sealed class PageRefusedException : InvalidOperationException
{
    internal PageRefusedException(int page, PageVerdict verdict)
        : base(Loc.Format(verdict switch
        {
            PageVerdict.TooSlow => PdfStrings.Doc_PageTooSlow,
            PageVerdict.Failed => PdfStrings.Doc_PageUnreadable,
            _ => PdfStrings.Doc_PageCheckFailed,
        }, page + 1))
    {
        Page = page;
        TooSlow = verdict == PageVerdict.TooSlow;
    }

    public int Page { get; }

    /// <summary>True: it took too long; false: MuPDF ran out of memory on it in the check, or the check process ended on it (a crash, or more memory than it may take).</summary>
    public bool TooSlow { get; }

    /// <summary>Whether a verdict refuses the page.</summary>
    internal static bool Refuses(PageVerdict verdict) => verdict is PageVerdict.TooSlow or PageVerdict.Crashed or PageVerdict.Failed;
}

/// <summary>What a page check found.</summary>
internal enum PageVerdict : byte
{
    /// <summary>Not checked yet.</summary>
    Unknown,

    /// <summary>Drawn within the limit: this process may run it.</summary>
    Fine,

    /// <summary>Still drawing when the limit passed: the check process was ended and the page is refused.</summary>
    TooSlow,

    /// <summary>The check process ended on it, on a second try too: refused.</summary>
    Crashed,

    /// <summary>No check could be made (no check process starts, the document doesn't open in one, or it was closed): run here as before, this time; never kept as a page's verdict.</summary>
    Unchecked,

    /// <summary>MuPDF ran out of what the check process may hold on it (<see cref="PageChecks.OutOfResources"/>): refused. Other failures there are <see cref="Fine"/>.</summary>
    Failed,
}

/// <summary>
/// Page checks bound MuPDF's own work on a page by time. MuPDF stops a render when its cookie says so, but the content of
/// a page is read (and its streams inflated) while the display list is made, and MuPDFCore's native wrapper has no entry
/// point that takes a cookie there (its GetDisplayList passes none, and the wrapper exports nothing of MuPDF's own); nor
/// does MuPDF look at the cookie while it inflates one picture. A Flate bomb (7 KB inflating twice to 4 GB) took 116 s
/// of one core to draw a page, memory flat. So before this process first runs a page's content, a check process (the
/// app started again with <see cref="Switch"/>) draws it small, every picture decoded; one still drawing after
/// <see cref="Limit"/> is ended and the page refused (<see cref="PageRefusedException"/>), the rest of the document
/// unaffected. Each engine asks once a page; the processes are shared by every engine in this process.
/// </summary>
public static class PageChecks
{
    /// <summary>The command-line switch: <c>--page-check InkvoltPdf.find.&lt;32 hex digits&gt;</c>, nothing else.</summary>
    public const string Switch = "--page-check";

    /// <summary>
    /// How long a page may take to draw in its check. The heaviest real page measured, a sheet of the bench's drawing set
    /// (72,000 paths), takes about 0.3 s there (see pdf/ROADMAP.md 3.6); this is some 30 times that, for a far denser
    /// real drawing on a PC as loaded as the test runs make it, while a page that hostile content holds up is given up
    /// on in seconds instead of minutes.
    /// </summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static PageCheckPlan? _plan;

    /// <summary>Checks pages from now on, in processes started as <paramref name="exe"/> (with these arguments before the switch).</summary>
    public static void Use(string exe, params string[] args) => _plan = new PageCheckPlan(exe, args);

    /// <summary>
    /// Starts a check process now, as the app's window is made, so the first document's first page doesn't wait for one
    /// to start (0.15 to 0.35 s). It ends as any does after <see cref="PageCheckPlan.Idle"/> with nothing to check.
    /// </summary>
    public static void Prestart() => _plan?.Prestart();

    /// <summary>The app's plan; null while <see cref="Use"/> hasn't been called (a worker process, a test): pages run unchecked.</summary>
    internal static PageCheckPlan? Plan => _plan;

    /// <summary>Test hook: <paramref name="plan"/> is the app's until the result is disposed.</summary>
    internal static IDisposable UseForTests(PageCheckPlan plan)
    {
        var was = _plan;
        _plan = plan;
        return new Restore(() => _plan = was);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] == Switch;

    /// <summary>
    /// Whether the first page of <paramref name="pdf"/>, one this process made around a document's picture, draws within
    /// the limit in a check process: false when it was refused; true when no check can be had.
    /// </summary>
    internal static bool DrawsInTime(byte[] pdf, PageCheckPlan? plan = null)
    {
        if ((plan ?? _plan) is not { } p) return true;
        var doc = new CheckedDocument(pdf, null, InputFileTypes.PDF, 1);
        try
        {
            var request = p.Ask(doc, 0);
            request.Done.Wait();
            return !PageRefusedException.Refuses(request.Result);
        }
        finally
        {
            p.Forget(doc);
        }
    }

    /// <summary>Test hook: called in the check process before each check (the bench tool sets it, PageCheckTests).</summary>
    internal static Action? TestCheckFault { get; set; }

    /// <summary>Test hook: in the check process, what becomes of a picture before it is sent (the bench tool sets it, PageCheckTests).</summary>
    internal static Func<RenderedImage, RenderedImage>? TestPictureFault { get; set; }

    /// <summary>The check process's whole life, from the command line to its exit code.</summary>
    public static int Run(string[] args) => Run(args, 10_000);

    internal static int Run(string[] args, int connectMs)
    {
        if (args.Length != 2 || args[0] != Switch || !FindWorkers.IsPipeName(args[1])) return FindWorkers.BadArguments;
        try
        {
            using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(connectMs);
            FindWorkers.BecomeWorker(pipe);
            Serve(pipe);
            return 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FindWorkers.Failed; // the parent sees the pipe close
        }
    }

    internal const int AskOpen = 1, AskCheck = 2, AskClose = 3;
    internal const int Opened = 0x4B434850; // "PHCK": the document opened as the parent's did
    internal const int NotOpened = 0, Drawn = 1, Failed = 2;
    internal const int Closed = 0x4C4F4350; // "PCOL": the document let go of

    /// <summary>A check draws the page with its longer side this many pixels: every picture on it is still decoded (MuPDF decodes even one under a pixel).</summary>
    private const double CheckPixels = 64;

    /// <summary>
    /// A render waiting for its page's check gets, after the check, the check's drawing of the whole page at its scale when
    /// that is of this many pixels or fewer (a sheet fit to a 4K screen) and is drawn within <see cref="PictureLimit"/>:
    /// the display list is made once, in the check process, and the check processes draw a page and the next ones at
    /// once, where threads in one process wait on each other (pdf/ROADMAP.md 3.6). Otherwise the render draws the page
    /// here, as before. The picture is only a shortcut: the page's verdict is sent before it is drawn, so its time never
    /// counts against <see cref="Limit"/>.
    /// </summary>
    internal const long MaxPicturePixels = 8_400_000;

    /// <summary>
    /// How long a check process may take to draw the picture, after the verdict (a drawing-set sheet fit to the screen:
    /// 0.4 to 0.8 s on four strips); one not done by then isn't sent, and the render waiting for it draws the page here.
    /// </summary>
    internal static readonly TimeSpan PictureLimit = TimeSpan.FromSeconds(1.5);

    /// <summary>What a picture's arrival may take past <see cref="PictureLimit"/>: MuPDF stopping, then each of the header and some 25 MB over the pipe.</summary>
    internal static readonly TimeSpan PictureSlack = TimeSpan.FromSeconds(0.5);

    /// <summary>Scales past this (pixels a point) are never asked for a picture: the viewer's deepest zoom draws tiles.</summary>
    internal const double MaxPictureScale = 64;

    /// <summary>
    /// The size of the picture of a whole page at <paramref name="scale"/>, as <see cref="PdfEngine.Render"/> rounds it;
    /// null when no check draws one (a scale past <see cref="MaxPictureScale"/>, more than <see cref="MaxPicturePixels"/>).
    /// What the engine asks for, the check process draws and this process takes all go by it.
    /// </summary>
    internal static (int Width, int Height)? PictureSize(PageGeometry g, double scale)
    {
        if (!(scale > 0 && scale <= MaxPictureScale) || !(g.Width > 0 && g.Height > 0) || g.Width * g.Height * scale * scale > MaxPicturePixels) return null;
        var px = new Rectangle(g.OriginX, g.OriginY, g.OriginX + g.Width, g.OriginY + g.Height).Round(scale);
        return px.Width > 0 && px.Height > 0 ? (px.Width, px.Height) : null;
    }

    /// <summary>
    /// A picture of more pixels than this (4,096 x 4,096) is decoded at its full size too, after the drawing (which
    /// decodes a JPEG or JPEG 2000 at a fraction of it): a smaller one takes well under a second at any size, and a
    /// scan's page (2,550 x 3,300) isn't decoded twice. One too big for the check process's memory (some 300 million
    /// pixels) is refused (<see cref="PageVerdict.Failed"/>).
    /// </summary>
    internal const long FullSizePixels = 4096L * 4096;

    /// <summary>Opens what the parent says, draws each page asked for, and answers; ends when the pipe closes or says something else.</summary>
    private static void Serve(Stream pipe)
    {
        PdfEngine? engine = null;
        IDisposable? view = null;
        OpenRequest? opened = null;
        PageMasks? masks = null; // read when a page with pictures is first checked
        void Close()
        {
            engine?.Dispose();
            view?.Dispose();
            engine = null;
            view = null;
            opened = null;
            masks = null;
        }
        try
        {
            while (true)
            {
                var ask = FindWorkers.ReadInt(pipe);
                switch (ask)
                {
                    case AskOpen:
                        Close();
                        var open = OpenRequest.Read(pipe);
                        var answer = NotOpened;
                        try
                        {
                            engine = FindWorkers.OpenShared(open.Path, open.SectionName, open.SectionBytes, open.Type, out view);
                            if (engine.PageCount == open.Pages)
                            {
                                answer = Opened;
                                opened = open;
                            }
                            else Close();
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            Close();
                        }
                        FindWorkers.WriteInt(pipe, answer);
                        pipe.Flush();
                        break;
                    case AskCheck:
                        var page = FindWorkers.ReadInt(pipe);
                        var scale = BitConverter.Int64BitsToDouble(FindWorkers.ReadLong(pipe));
                        var pictureMs = FindWorkers.ReadInt(pipe);
                        if (engine is null || page < 0 || page >= engine.PageCount || !(scale >= 0 && scale <= MaxPictureScale) || pictureMs <= 0) return;
                        var drawn = Drawn;
                        long largest = 0;
                        var peakBefore = PeakBytes();
                        var g = engine.GetPage(page);
                        try
                        {
                            TestCheckFault?.Invoke();
                            // Drawn as any render here draws it, smoothed: the limit stands for what the page costs here.
                            var longer = Math.Max(g.Width, g.Height);
                            engine.Render(page, double.IsFinite(longer) && longer > CheckPixels ? CheckPixels / longer : 1);
                            if (engine.DecodeLargePictures(page, FullSizePixels, ref largest))
                            {
                                masks ??= PageMasks.Read(FindWorkers.CopyOf(opened!.Path, view, opened.SectionBytes, PageMasks.MaxBytes), engine.PageCount);
                                foreach (var (pdf, pixels) in masks.Large(page, FullSizePixels))
                                {
                                    largest = Math.Max(largest, pixels);
                                    PdfEngine.DecodeAlone(pdf);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            // MuPDF giving up while drawing, before the pictures were listed: what it was asked to draw.
                            if (ex is MuPDFException && largest == 0 && engine is not null)
                            {
                                largest = engine.LargestPicture(page);
                                if (masks is not null) largest = Math.Max(largest, masks.Largest(page));
                            }
                            drawn = OutOfResources(ex, largest, peakBefore, PeakBytes(), FindWorkers.Job.LimitedBytes) ? Failed : Drawn;
                        }
                        // The verdict first, as it always was: the picture's time never counts against the limit.
                        FindWorkers.WriteInt(pipe, page);
                        FindWorkers.WriteInt(pipe, drawn);
                        pipe.Flush();
                        if (scale > 0 && drawn == Drawn)
                        {
                            // Then the picture the parent's render waits for, from the display list just made, so the parent
                            // needn't make it and draw again; none if it can't be drawn within its own limit.
                            var picture = PictureSize(g, scale) is null ? null : Picture(engine!, page, scale, TimeSpan.FromMilliseconds(pictureMs));
                            if (picture is not null && TestPictureFault is { } fault) picture = fault(picture);
                            FindWorkers.WriteInt(pipe, picture is null ? 0 : 1);
                            if (picture is not null)
                            {
                                FindWorkers.WriteInt(pipe, picture.Width);
                                FindWorkers.WriteInt(pipe, picture.Height);
                                pipe.Write(picture.Pixels);
                            }
                            pipe.Flush();
                        }
                        break;
                    case AskClose:
                        Close();
                        FindWorkers.WriteInt(pipe, Closed);
                        pipe.Flush();
                        break;
                    default:
                        return;
                }
            }
        }
        catch (EndOfStreamException)
        {
            // The parent let go.
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// The whole page at <paramref name="scale"/>, as the parent's render would draw it, if drawing it takes no longer than
    /// <paramref name="budget"/> (MuPDF stops drawing when told); null if it took longer or failed. Its verdict doesn't
    /// depend on it: the check was done before.
    /// </summary>
    private static RenderedImage? Picture(PdfEngine engine, int page, double scale, TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero) return null;
        using var stop = new CancellationTokenSource(budget);
        try
        {
            return engine.Render(page, scale, cancel: stop.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a failure in a check is MuPDF running out of what the check process may hold, which refuses the page (here
    /// nothing limits it), rather than a page or picture MuPDF reads only in part, which is drawn here as before (MuPDF
    /// draws what it can; it warns of damaged content, a broken stream or a colour space it can't convert, and goes on).
    /// MuPDF's error doesn't say which (one code for every failure), so it is told by what was asked of it: a picture to
    /// decode at its full size of more than half the process's memory (4 bytes a pixel, as MuPDF may hold it), or the
    /// process's memory raised past half of it during this check. A managed OutOfMemoryException ends the process
    /// (refused as <see cref="PageVerdict.Crashed"/>).
    /// </summary>
    internal static bool OutOfResources(Exception ex, long largestPixels, long peakBefore, long peakAfter, long processBytes) =>
        (ex is MuPDFException && largestPixels > processBytes / 2 / 4) || (peakAfter > peakBefore && peakAfter > processBytes / 2);

    /// <summary>The most memory this process has held so far (its private bytes' peak).</summary>
    private static long PeakBytes()
    {
        using var self = Process.GetCurrentProcess();
        return self.PeakPagedMemorySize64;
    }

    /// <summary>The document a check process opens: its file, or a copy of its bytes in shared memory.</summary>
    internal sealed record OpenRequest(string? Path, string? SectionName, long SectionBytes, InputFileTypes Type, int Pages)
    {
        public void Write(Stream s)
        {
            FindWorkers.WriteString(s, Path ?? "");
            FindWorkers.WriteString(s, SectionName ?? "");
            FindWorkers.WriteLong(s, SectionBytes);
            FindWorkers.WriteInt(s, (int)Type);
            FindWorkers.WriteInt(s, Pages);
        }

        public static OpenRequest Read(Stream s)
        {
            var path = FindWorkers.ReadString(s, 32_768);
            var section = FindWorkers.ReadString(s, 256);
            var bytes = FindWorkers.ReadLong(s);
            var type = (InputFileTypes)FindWorkers.ReadInt(s);
            var pages = FindWorkers.ReadInt(s);
            if (path.Length == 0 == (section.Length == 0)) throw new InvalidDataException("One document, by path or in shared memory.");
            if (section.Length > 0 && (!FindWorkers.IsPipeName(section) || bytes <= 0)) throw new InvalidDataException("Not a section of ours.");
            if (type != InputFileTypes.PDF || pages <= 0) throw new InvalidDataException("Not a PDF.");
            return new OpenRequest(path.Length > 0 ? path : null, section.Length > 0 ? section : null, bytes, type, pages);
        }
    }
}

/// <summary>A document as page checks know it: where a check process finds it. Closed once its engine is disposed.</summary>
internal sealed class CheckedDocument(byte[]? data, string? path, InputFileTypes type, int pages, IReadOnlyList<PageGeometry>? sizes = null)
{
    public byte[]? Data { get; } = data;
    public string? Path { get; } = path;
    public InputFileTypes Type { get; } = type;
    public int Pages { get; } = pages;

    /// <summary>Each page's size as this process reads it, which a picture from a check process must match; null: no pictures are asked for.</summary>
    public IReadOnlyList<PageGeometry>? Sizes { get; } = sizes is not null && sizes.Count == pages ? sizes : null;

    /// <summary>
    /// A preview's document (the start page's recent files, Batch's thumbnails): its pages wait for a check process that is
    /// running rather than start another (some 50 MB and a second of processor time each).
    /// </summary>
    public bool Preview { get; init; }

    private volatile bool _pictureLate;

    /// <summary>
    /// The last picture a check process was asked for didn't come (not drawn in time, or not as asked): the viewer shows
    /// quick previews first again until one does.
    /// </summary>
    public bool PictureLate
    {
        get => _pictureLate;
        set => _pictureLate = value;
    }

    private int _slowInARow;

    /// <summary>
    /// The last three of its pages checked each took <see cref="PageCheckPlan.SlowCheck"/> or longer (one alone may be a
    /// check process's first, its code still compiling): more of its pages are checked ahead, on more processes
    /// (<see cref="PageCheckPlan.SlowWorkers"/>). Read anywhere.
    /// </summary>
    public bool Slow => Volatile.Read(ref _slowInARow) >= 3;

    /// <summary>A page of it was checked, in <see cref="PageCheckPlan.SlowCheck"/> or longer when <paramref name="slow"/>.</summary>
    public void Checked(bool slow)
    {
        if (slow) Interlocked.Increment(ref _slowInARow);
        else Volatile.Write(ref _slowInARow, 0);
    }

    private volatile bool _closed;

    /// <summary>Set under the plan's lock; read anywhere.</summary>
    public bool Closed
    {
        get => _closed;
        set => _closed = value;
    }

    /// <summary>Its bytes in shared memory while check processes open it (under the plan's lock).</summary>
    public PdfEngine.SharedBytes? Shared { get; set; }

    /// <summary>Held while <see cref="Shared"/> is made.</summary>
    public Lock SharedGate { get; } = new();

    /// <summary>A check process couldn't open it: its pages run unchecked (set under the plan's lock).</summary>
    public bool Unopenable { get; set; }
}

/// <summary>One page asked about. Its waiters are counted by the engine that asked, under the engine's lock.</summary>
internal sealed class CheckRequest(CheckedDocument doc, int page)
{
    private readonly TaskCompletionSource<PageVerdict> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CheckedDocument Doc { get; } = doc;
    public int Page { get; } = page;
    public Task<PageVerdict> Done => _done.Task;

    /// <summary>The verdict, once <see cref="Done"/> has completed.</summary>
    public PageVerdict Result => _done.Task.Result;
    public int Waiters { get; set; }

    /// <summary>Asked ahead, no one waiting for it yet: checked after the pages someone waits for.</summary>
    public bool Speculative { get; set; }

    /// <summary>The next page, asked ahead of this one by the engine (under the engine's lock): withdrawn with it.</summary>
    public CheckRequest? Ahead { get; set; }

    /// <summary>A check process has it (under the plan's lock).</summary>
    public bool Started { get; set; }

    /// <summary>Sent to a check process: what it draws can't change any more (under the plan's lock).</summary>
    public bool Sent { get; set; }

    /// <summary>
    /// The picture the check draws the page as, after its verdict, so the render waiting for it needn't draw it again: the
    /// whole page with its comments at this scale (its size <see cref="PageChecks.PictureSize"/>); 0 for none. Set under
    /// the plan's lock before it is <see cref="Sent"/>.
    /// </summary>
    public double PictureScale { get; set; }

    private readonly Lock _pictureGate = new();
    private ScreenImage? _picture; // under _pictureGate
    private bool _dropped;           // under _pictureGate
    private readonly TaskCompletionSource _pictureEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once no picture is coming any more: kept, not drawn in time, refused, or the process gone.</summary>
    public Task PictureEnded => _pictureEnded.Task;

    /// <summary>The check process's picture, kept until it is taken or dropped (then freed): the request owns it.</summary>
    public void Keep(ScreenImage picture)
    {
        ScreenImage? unwanted = picture;
        lock (_pictureGate)
            if (!_dropped) (_picture, unwanted) = (picture, _picture);
        unwanted?.Dispose(); // the one replaced, or this one when no one wants it
    }

    /// <summary>Nothing more will come from the check process for this request.</summary>
    public void EndPicture() => _pictureEnded.TrySetResult();

    /// <summary>Wanted again before it was sent, after it was let go of (under the plan's lock).</summary>
    public void Rearm()
    {
        lock (_pictureGate) _dropped = false;
    }

    /// <summary>Whether a picture at <paramref name="scale"/> is kept or still coming.</summary>
    public bool PictureComing(double scale)
    {
        lock (_pictureGate)
            return scale > 0 && scale == PictureScale && !_dropped && (_picture is not null || !PictureEnded.IsCompleted);
    }

    /// <summary>The picture, once, if it was drawn at <paramref name="scale"/>: nothing is kept after it is taken (the taker disposes it).</summary>
    public ScreenImage? TakePicture(double scale)
    {
        lock (_pictureGate)
        {
            if (!(scale > 0) || scale != PictureScale) return null;
            var picture = _picture;
            _picture = null;
            _dropped = true;
            return picture;
        }
    }

    /// <summary>No one will take the picture (another page's took its place): its memory goes. <see cref="PageCheckPlan.DropPicture"/> also unasks one not sent yet.</summary>
    public void DropPicture()
    {
        ScreenImage? dropped;
        lock (_pictureGate)
        {
            dropped = _picture;
            _picture = null;
            _dropped = true;
        }
        dropped?.Dispose();
    }

    /// <summary>Decided; anything but fine draws no picture.</summary>
    public void Complete(PageVerdict verdict)
    {
        _done.TrySetResult(verdict);
        if (verdict != PageVerdict.Fine) EndPicture();
    }
}

/// <summary>
/// The check processes of one program to start, shared by every engine that uses it: at most <see cref="Workers"/>, each
/// with a thread here that sends it one page at a time, ends it past the limit, and lets it go after <see cref="Idle"/>.
/// <para>
/// When no check process starts (the program is missing, or something such as an antivirus scan holds up its start
/// past <see cref="ConnectMs"/>), pages run unchecked rather than not at all: failing open, as without page checks, since
/// failing safe would leave every document blank on that PC. Nothing is kept of it (<see cref="PageVerdict.Unchecked"/>
/// is never a page's verdict). No process is started again until <see cref="RetryAfter"/> has passed, doubled with each
/// failure in a row up to five minutes; meanwhile a check process that runs (the other one) takes the page the failed
/// one had and every page asked, and only when none runs do they run at once unchecked. The first one that starts
/// ends the pause.
/// </para>
/// </summary>
internal sealed class PageCheckPlan(string exe, IReadOnlyList<string> args) : IDisposable
{
    /// <summary>The program (settable for tests: one missing, then there).</summary>
    public string Exe { get; set; } = exe;

    public IReadOnlyList<string> Args { get; } = args;

    /// <summary>How long after a check process fails to start before one is tried again; doubled with each failure in a row, up to <see cref="MaxRetryAfter"/>.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>Test hook: check processes that failed to start in a row.</summary>
    internal int StartFailures
    {
        get
        {
            lock (_gate) return _startFailures;
        }
    }

    /// <summary>How long one page's check may take.</summary>
    public TimeSpan Limit { get; init; } = PageChecks.Limit;

    /// <summary>How long a check process may take to open a document (MuPDF reading its cross-reference table; the app has opened it already).</summary>
    public TimeSpan OpenLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a check process has to start and connect.</summary>
    public int ConnectMs { get; init; } = 15_000;

    /// <summary>
    /// Check processes at once: one for what is on screen and one for the background (text layers, thumbnails, Find)
    /// in the usual case; each takes about 50 MB.
    /// </summary>
    public int Workers { get; init; } = 2;

    /// <summary>
    /// Check processes at once while a document's pages take <see cref="SlowCheck"/> or longer each (a drawing set's sheet:
    /// its display list and its picture, 0.4 to 0.8 s): as many pages are checked ahead, so scrolling gets a sheet every
    /// 0.2 s or so where two processes gave one every 0.3 to 0.4 s. MuPDFCore's process-wide locks keep more threads in
    /// one process from helping (a sheet drawn on six threads is slower than on four), processes don't wait on each other.
    /// Each takes some 100 MB with a sheet; never more than <see cref="Workers"/> when that is under 2.
    /// </summary>
    public int SlowWorkers { get; init; } = Math.Clamp(Environment.ProcessorCount / 3, 2, 4);

    /// <summary>Pages whose checks (not their pictures) take this long or longer make their document's <see cref="CheckedDocument.Slow"/>.</summary>
    public TimeSpan SlowCheck { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Check processes at once for pages of <paramref name="doc"/>.</summary>
    internal int WorkersFor(CheckedDocument doc) => doc.Slow && Workers >= 2 ? Math.Max(Workers, SlowWorkers) : Workers;

    /// <summary>
    /// Check processes at once for what is queued: the most any queued page's document has, for pages drawn for the view
    /// (with a picture); others (Find, text, thumbnails) have <see cref="Workers"/>, as Find reads in its own workers. Under _gate.
    /// </summary>
    private int Cap()
    {
        var cap = Workers;
        foreach (var r in _queue)
            if (r.PictureScale > 0) cap = Math.Max(cap, WorkersFor(r.Doc));
        return cap;
    }

    /// <summary>A link with nothing to do: neither checking a page nor opening a document ahead. Under _gate.</summary>
    private static bool IsIdle(Link link) => link.Current is null && link.Preparing is null;

    /// <summary>A check process with nothing to do for this long ends (the next page starts one again).</summary>
    public TimeSpan Idle { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Test hook: called on the link's thread once a check process has started, before the link knows it.</summary>
    internal Action? TestAfterStart { get; set; }

    /// <summary>Test hook: called on the link's thread before a process is sent a document to open.</summary>
    internal Action<CheckedDocument>? TestBeforeOpen { get; set; }

    /// <summary>Test hook: called on the link's thread before it opens a document ahead (<see cref="Link.Prepare"/>).</summary>
    internal Action<CheckedDocument>? TestBeforePrepare { get; set; }

    /// <summary>Test hook: links that remember a document they failed to open ahead.</summary>
    internal int PreparesFailedHeld
    {
        get
        {
            lock (_gate) return _links.Count(l => l.PrepareFailed is not null);
        }
    }

    private readonly object _gate = new();
    private readonly LinkedList<CheckRequest> _queue = []; // under _gate
    private readonly List<Link> _links = [];               // under _gate
    private readonly List<int> _pids = [];                  // under _gate
    private int _startFailures;                             // under _gate
    private long _retryAt;                                  // under _gate: Stopwatch timestamp before which no start is tried
    private volatile bool _disposed;                        // set under _gate

    /// <summary>Test hook: how many checks a process has been given.</summary>
    internal int ChecksRun
    {
        get
        {
            lock (_gate) return _checksRun;
        }
    }

    private int _checksRun; // under _gate

    /// <summary>Test hook: how many times a document's bytes were copied to shared memory for a check process.</summary>
    internal int SharedCopies => Volatile.Read(ref _sharedCopies);

    private int _sharedCopies;

    /// <summary>Test hook: every check process started so far.</summary>
    internal IReadOnlyList<int> Pids
    {
        get
        {
            lock (_gate) return [.. _pids];
        }
    }

    /// <summary>
    /// Queues a check of <paramref name="page"/>; the request completes when it is decided. With a
    /// <paramref name="picture"/>, the check draws the whole page at that scale as well (<see cref="WantPicture"/>).
    /// </summary>
    public CheckRequest Ask(CheckedDocument doc, int page, bool speculative = false, double picture = 0)
    {
        var request = new CheckRequest(doc, page)
        {
            Speculative = speculative,
            PictureScale = Draws(doc, page, picture) ? picture : 0,
        };
        lock (_gate)
        {
            // While starts are paused, a check process that is running (or still starting) takes the page; with none, it
            // runs unchecked now (failing open).
            if (_disposed || doc.Closed || doc.Unopenable || (Pausing() && _links.Count == 0))
            {
                request.Complete(PageVerdict.Unchecked);
                return request;
            }
            _queue.AddLast(request);
            var idle = _links.Count(IsIdle);
            // A second process starts before it takes a page: meanwhile the one running checks what is queued (a page of
            // text in some 15 ms, against the 200 ms a process takes to start and open the document). A preview's page
            // never starts a second.
            if (idle < _queue.Count && _links.Count < Cap() && !Pausing() && !(doc.Preview && _links.Count > 0))
                StartLink(now: _links.Count > 0);
            Monitor.PulseAll(_gate);
        }
        return request;
    }

    /// <summary>
    /// The copy of <paramref name="doc"/>'s bytes in shared memory a check process opens: one for both processes, kept
    /// while checks of the document are queued or under way (<see cref="ReleaseShared"/>), so the second process to open
    /// it doesn't copy the document again. Each process holds its own view once it has opened it.
    /// </summary>
    /// <returns>Null: the document was closed meanwhile (the check is withdrawn; nothing was sent to the process).</returns>
    private PdfEngine.SharedBytes? SharedOf(CheckedDocument doc)
    {
        // The copy is made under the document's own lock, not the plan's: asking for checks doesn't wait for it.
        lock (doc.SharedGate)
        {
            lock (_gate)
            {
                if (doc.Closed) return null;
                if (doc.Shared is { } kept) return kept;
            }
            var made = new PdfEngine.SharedBytes(doc.Data!);
            lock (_gate)
            {
                if (doc.Closed)
                {
                    made.Dispose();
                    return null;
                }
                Interlocked.Increment(ref _sharedCopies);
                return doc.Shared = made;
            }
        }
    }

    /// <summary>Lets go of a document's shared copy once no check of it is queued or under way. Under _gate.</summary>
    private void ReleaseShared(CheckedDocument doc)
    {
        if (doc.Shared is not { } shared || _links.Any(l => l.Current?.Doc == doc || l.Preparing == doc) || (!doc.Closed && _queue.Any(r => r.Doc == doc))) return;
        doc.Shared = null;
        shared.Dispose();
    }

    /// <summary>A check process failed to start a moment ago: none is tried until <see cref="RetryAfter"/> (doubled) has passed. Under _gate.</summary>
    private bool Pausing() => _startFailures > 0 && Stopwatch.GetTimestamp() < _retryAt;

    /// <summary>
    /// A check process failed to start: no other is started until the pause is over. Its link ends; a link whose
    /// process runs (or is starting) keeps checking what is queued. Under _gate.
    /// </summary>
    private void StartFailed()
    {
        // Both processes failing at once is one failure: the pause doubles once.
        if (!Pausing()) _startFailures++;
        var pause = RetryAfter * Math.Pow(2, Math.Min(_startFailures - 1, 16));
        _retryAt = Stopwatch.GetTimestamp() + (long)(Math.Min(pause.TotalSeconds, Math.Max(MaxRetryAfter.TotalSeconds, RetryAfter.TotalSeconds)) * Stopwatch.Frequency);
    }

    /// <summary>No link is left and none may start now: what is queued runs unchecked rather than wait for the pause (failing open). Under _gate.</summary>
    private void FailOpenIfNoLink()
    {
        if (_links.Count > 0 || !Pausing()) return;
        foreach (var r in _queue) r.Complete(PageVerdict.Unchecked);
        _queue.Clear();
    }

    /// <summary>A new link and its thread, its process started at once when <paramref name="now"/> (else with its first check). Under _gate.</summary>
    private void StartLink(bool now = false)
    {
        var link = new Link(this);
        _links.Add(link);
        new Thread(() => Serve(link, now)) { IsBackground = true, Name = "Inkvolt PDF page check" }.Start();
    }

    /// <summary>A check process started before any page is asked for, unless one runs or starts are paused.</summary>
    public void Prestart()
    {
        lock (_gate)
            if (!_disposed && _links.Count == 0 && !Pausing()) StartLink(now: true);
    }

    /// <summary>Whether a check of <paramref name="page"/> can draw its picture at <paramref name="scale"/>.</summary>
    private static bool Draws(CheckedDocument doc, int page, double scale) =>
        doc.Sizes is { } sizes && page >= 0 && page < sizes.Count && PageChecks.PictureSize(sizes[page], scale) is not null;

    /// <summary>
    /// Asks the check of <paramref name="request"/> to draw the whole page at <paramref name="scale"/> after its verdict
    /// (instead of another scale, or none); false once it has been sent to a check process, or when it can't.
    /// </summary>
    public bool WantPicture(CheckRequest request, double scale)
    {
        lock (_gate)
        {
            if (request.Sent || request.Done.IsCompleted || !Draws(request.Doc, request.Page, scale)) return false;
            request.PictureScale = scale;
            request.Rearm();
            return true;
        }
    }

    /// <summary>
    /// No one will take the picture of <paramref name="request"/>: one not sent yet isn't asked of the check process any
    /// more (some 25 MB drawn and sent for nothing), and one drawn already is let go of.
    /// </summary>
    public void DropPicture(CheckRequest request)
    {
        lock (_gate)
            if (!request.Sent) request.PictureScale = 0;
        request.DropPicture();
    }

    /// <summary>The request goes to a check process now: the picture it asks for, as it stands.</summary>
    private double Sending(CheckRequest request)
    {
        lock (_gate)
        {
            request.Sent = true;
            return request.PictureScale;
        }
    }

    /// <summary>Takes a request no one waits for any more off the queue; false if a check process has it already (its verdict is kept).</summary>
    public bool Withdraw(CheckRequest request)
    {
        lock (_gate)
        {
            if (request.Started || request.Done.IsCompleted) return false;
            _queue.Remove(request);
            request.Complete(PageVerdict.Unchecked);
            return true;
        }
    }

    /// <summary>
    /// The engine of <paramref name="doc"/> is gone: its queued checks end, and for a file opened in place, a process
    /// checking one of its pages is ended and an idle one that has it open lets it go (the file is held until then).
    /// </summary>
    public void Forget(CheckedDocument doc)
    {
        Link[] busy;
        lock (_gate)
        {
            doc.Closed = true;
            // A document opened ahead and failed isn't remembered past its close (its bytes and sizes would be kept).
            foreach (var l in _links)
                if (l.PrepareFailed == doc) l.PrepareFailed = null;
            for (var node = _queue.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Doc == doc)
                {
                    _queue.Remove(node);
                    node.Value.Complete(PageVerdict.Unchecked);
                }
                node = next;
            }
            ReleaseShared(doc);
            Monitor.PulseAll(_gate);
        }
        // Bytes in memory: a check under way ends within the limit, and its process goes on (an edit makes a new engine
        // and asks again at once). A file opened in place stays held until the process lets go: whoever closed the
        // document may save over it next.
        if (doc.Path is null) return;
        lock (_gate) busy = [.. _links.Where(l => l.Current?.Doc == doc || l.Preparing == doc)];
        foreach (var link in busy) link.Kill();
        lock (_gate)
        {
            var since = Stopwatch.GetTimestamp();
            while (_links.Any(l => l.Open == doc))
            {
                var left = CloseLimit - Stopwatch.GetElapsedTime(since);
                if (left <= TimeSpan.Zero) break;
                Monitor.Wait(_gate, left);
            }
            busy = [.. _links.Where(l => l.Open == doc)];
        }
        foreach (var link in busy) link.Kill();
    }

    /// <summary>How long a process has to let go of a document (closing it in MuPDF: milliseconds).</summary>
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

    public void Dispose()
    {
        Link[] links;
        lock (_gate)
        {
            _disposed = true;
            foreach (var r in _queue) r.Complete(PageVerdict.Unchecked);
            _queue.Clear();
            links = [.. _links];
            Monitor.PulseAll(_gate);
        }
        foreach (var link in links) link.Kill();
    }

    /// <summary>One check process's thread: takes the next page, checks it, and so on until it has been idle for <see cref="Idle"/>.</summary>
    private void Serve(Link link, bool startNow)
    {
        try
        {
            if (startNow && !link.Start())
            {
                lock (_gate)
                    if (link.StartFailed) StartFailed();
                return;
            }
            while (true)
            {
                CheckRequest? request = null;
                CheckedDocument? prepare = null;
                var close = false;
                lock (_gate)
                {
                    var since = Stopwatch.GetTimestamp();
                    while (true)
                    {
                        if (_disposed) return;
                        if (link.Open is { Closed: true })
                        {
                            close = true;
                            break;
                        }
                        if (Next(link.Open) is { } node)
                        {
                            // A document another process has open is opened here first, its page left to whichever
                            // process is free then: opening it (MuPDF reading every page's size, 0.1 to 0.3 s) takes
                            // longer than the other's check of a page of text, and the next pages find both ready.
                            if (node.Value.Doc != link.Open && link.PrepareFailed != node.Value.Doc && _links.Any(l => l != link && l.Open == node.Value.Doc))
                            {
                                link.Preparing = prepare = node.Value.Doc;
                                break;
                            }
                            request = node.Value;
                            _queue.Remove(node);
                            request.Started = true;
                            link.Current = request;
                            _checksRun++;
                            break;
                        }
                        var left = Idle - Stopwatch.GetElapsedTime(since);
                        if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left) && _queue.Count == 0) return;
                    }
                }
                if (close)
                {
                    link.Close();
                    lock (_gate) Monitor.PulseAll(_gate);
                    continue;
                }
                if (prepare is not null)
                {
                    var opened = false;
                    try
                    {
                        opened = link.Prepare(prepare);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            link.Preparing = null;
                            // Tried once: not again for this document, unless it closes meanwhile (not remembered then).
                            link.PrepareFailed = opened || prepare.Closed ? null : prepare;
                            if (link.StartFailed) StartFailed();
                            ReleaseShared(prepare);
                            Monitor.PulseAll(_gate);
                        }
                    }
                    if (link.StartFailed) return;
                    continue;
                }
                var verdict = PageVerdict.Unchecked;
                var failedToStart = false;
                try
                {
                    verdict = link.Check(request!);
                }
                finally
                {
                    var requeued = false;
                    lock (_gate)
                    {
                        link.Current = null;
                        if (verdict == PageVerdict.Unchecked && link.StartFailed)
                        {
                            // This link ends; the page goes back to the front of the queue for a link that runs, if any.
                            failedToStart = true;
                            StartFailed();
                            if (!_disposed && !request!.Doc.Closed && _links.Any(l => l != link))
                            {
                                request.Started = false;
                                _queue.AddFirst(request);
                                requeued = true;
                                Monitor.PulseAll(_gate);
                            }
                        }
                        ReleaseShared(request!.Doc);
                    }
                    if (!requeued)
                    {
                        request!.Complete(verdict);
                        request.EndPicture();
                    }
                }
                if (failedToStart) return;
            }
        }
        finally
        {
            link.Kill();
            lock (_gate)
            {
                _links.Remove(link);
                // Requests this thread would have taken: another thread, or a new one once starts may be tried again;
                // with no link left and none to start, they run unchecked.
                if (_queue.Count > 0 && !_disposed && _links.Count < Cap() && !Pausing()) StartLink();
                FailOpenIfNoLink();
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// The request to check next: one someone waits for before one asked ahead, and of those, one of the document the
    /// process has open (no opening another for each page), else the oldest. Under _gate.
    /// </summary>
    private LinkedListNode<CheckRequest>? Next(CheckedDocument? open)
    {
        LinkedListNode<CheckRequest>? best = null;
        var bestRank = int.MaxValue;
        for (var n = _queue.First; n is not null; n = n.Next)
        {
            var rank = (n.Value.Speculative ? 2 : 0) + (n.Value.Doc == open ? 0 : 1);
            if (rank >= bestRank) continue;
            best = n;
            bestRank = rank;
            if (rank == 0) break;
        }
        return best;
    }

    /// <summary>This process's end of one check process. A check process reads an untrusted file, so what it says is checked.</summary>
    private sealed class Link(PageCheckPlan plan)
    {
        private readonly Lock _processGate = new();
        private Process? _process;              // under _processGate
        private WorkerPipe? _pipe;
        private bool _killed;                   // under _processGate

        /// <summary>The request it is checking (under the plan's lock).</summary>
        public CheckRequest? Current { get; set; }

        /// <summary>The document it is opening ahead, taking no page (<see cref="Prepare"/>; under the plan's lock).</summary>
        public CheckedDocument? Preparing { get; set; }

        /// <summary>A document it failed to open ahead, not tried ahead again; forgotten when it closes (under the plan's lock).</summary>
        public CheckedDocument? PrepareFailed { get; set; }

        /// <summary>
        /// Opens a document another process checks pages of, without taking a page: the next one asked finds both ready.
        /// A failure decides nothing: the next check of one of its pages opens it again, and decides as it always did.
        /// </summary>
        /// <returns>Whether the process has it open.</returns>
        public bool Prepare(CheckedDocument doc)
        {
            if (doc.Closed || plan._disposed || !EnsureStarted(doc)) return false;
            StartFailed = false;
            try
            {
                plan.TestBeforePrepare?.Invoke(doc);
                return EnsureOpen(doc, decides: false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or AggregateException)
            {
                Kill();
                return false;
            }
        }

        /// <summary>
        /// Has the process open <paramref name="doc"/> (a check's, or one opened ahead): false when the document closed
        /// meanwhile or the process couldn't open it, which, when the check <paramref name="decides"/>, makes it unopenable
        /// (its pages run unchecked).
        /// </summary>
        private bool EnsureOpen(CheckedDocument doc, bool decides)
        {
            if (Open == doc) return true;
            plan.TestBeforeOpen?.Invoke(doc);
            // Closed since the check was taken: withdrawn before anything is sent, the process kept.
            var shared = doc.Data is null ? null : plan.SharedOf(doc);
            if (doc.Data is not null && shared is null) return false;
            return OpenDocument(doc, shared, decides);
        }

        /// <summary>The document the process has open; null if none.</summary>
        public CheckedDocument? Open { get; private set; }

        /// <summary>Its last start failed (the program isn't there, or didn't connect).</summary>
        public bool StartFailed { get; private set; }

        /// <summary>The page drawn in the process, within the limit; a process that ended on it is started again once.</summary>
        public PageVerdict Check(CheckRequest request)
        {
            var doc = request.Doc;
            for (var attempt = 0; ; attempt++)
            {
                if (doc.Closed || plan._disposed) return PageVerdict.Unchecked;
                if (!EnsureStarted(doc)) return PageVerdict.Unchecked;
                StartFailed = false;
                try
                {
                    if (!EnsureOpen(doc, decides: true)) return PageVerdict.Unchecked;
                    var scale = plan.Sending(request);
                    FindWorkers.WriteInt(_pipe!, PageChecks.AskCheck);
                    FindWorkers.WriteInt(_pipe!, request.Page);
                    FindWorkers.WriteLong(_pipe!, BitConverter.DoubleToInt64Bits(scale));
                    FindWorkers.WriteInt(_pipe!, (int)Math.Clamp(PageChecks.PictureLimit.TotalMilliseconds, 1, int.MaxValue));
                    _pipe!.Flush();
                    var sent = Stopwatch.GetTimestamp();
                    var page = ReadInt(plan.Limit);
                    var answer = ReadInt(plan.Limit);
                    if (page != request.Page || answer is not (PageChecks.Drawn or PageChecks.Failed)) throw new InvalidDataException("Not an answer.");
                    // MuPDF giving up there (a damaged page, an allocation past the process's memory limit) says nothing
                    // of what the page costs here, where nothing limits it: refused, not tried again.
                    if (answer != PageChecks.Drawn) return PageVerdict.Failed;
                    // The check's own time, not its picture's (a large one comes slowly on a busy PC, whatever the page).
                    doc.Checked(Stopwatch.GetElapsedTime(sent) >= plan.SlowCheck);
                    if (scale > 0)
                    {
                        // Decided: the render waiting for it knows at once, then waits for the picture only so long.
                        request.Complete(PageVerdict.Fine);
                        ReceivePicture(request, scale);
                    }
                    return PageVerdict.Fine;
                }
                catch (TimeoutException)
                {
                    Kill();
                    return doc.Closed || plan._disposed ? PageVerdict.Unchecked : PageVerdict.TooSlow;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or AggregateException)
                {
                    // The process ended on the page (a crash, its memory limit) or said something wrong: once more on a new one.
                    Kill();
                    if (doc.Closed || plan._disposed) return PageVerdict.Unchecked;
                    if (attempt > 0) return PageVerdict.Crashed;
                }
            }
        }

        /// <summary>
        /// After a page's verdict (fine, kept whatever comes next): its picture, if the process drew it in time and as asked.
        /// Anything else (none drawn, late, another size, the process gone) is dropped, and the render waiting for it draws
        /// the page here; a process that said something wrong or late is ended, since what it sends next can't be trusted.
        /// </summary>
        private void ReceivePicture(CheckRequest request, double scale)
        {
            var came = false;
            try
            {
                var size = PageChecks.PictureSize(request.Doc.Sizes![request.Page], scale)!.Value;
                var drew = ReadInt(PageChecks.PictureLimit + PageChecks.PictureSlack);
                if (drew is not (0 or 1)) throw new InvalidDataException("Not an answer.");
                if (drew == 1)
                {
                    // Only the size asked for is taken: the process read an untrusted file.
                    if (ReadInt(PageChecks.PictureSlack) != size.Width || ReadInt(PageChecks.PictureSlack) != size.Height)
                        throw new InvalidDataException("Not the picture asked for.");
                    request.Keep(ReadPicture(size.Width, size.Height));
                    came = true;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidDataException or ObjectDisposedException or AggregateException)
            {
                Kill();
            }
            finally
            {
                // The render waiting for it is told once this link is free (Serve): the document closed then is let go of
                // as usual, not ended mid-check.
                request.Doc.PictureLate = !came;
            }
        }

        /// <summary>Lets go of the document (the file it holds open in place, the shared bytes).</summary>
        public void Close()
        {
            try
            {
                FindWorkers.WriteInt(_pipe!, PageChecks.AskClose);
                _pipe!.Flush();
                if (ReadInt(CloseLimit) != PageChecks.Closed) throw new InvalidDataException("Not an answer.");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or TimeoutException or AggregateException)
            {
                Kill();
            }
            Open = null;
        }

        /// <summary>Its process started before any page is asked for (<see cref="PageCheckPlan.Prestart"/>); false when none starts.</summary>
        public bool Start() => EnsureStarted(null);

        /// <summary>
        /// A process to check <paramref name="doc"/> in (null: none yet), started if need be; false when none starts (<see cref="StartFailed"/>),
        /// or the document was closed or the link ended meanwhile (not a failure). Starting and <see cref="Kill"/> are one
        /// or the other: a process started while the link was ended, or for a document closed since, is ended before it
        /// can open anything, so whoever closed the document may save over its file at once.
        /// </summary>
        private bool EnsureStarted(CheckedDocument? doc)
        {
            lock (_processGate)
            {
                if (_process is { } p && !_killed) return true;
                _process?.Dispose();
                _pipe?.Dispose();
                _process = null;
                _pipe = null;
                _killed = false;
                Open = null;
            }
            try
            {
                var name = FindWorkers.NewPipeName();
                var pipe = FindWorkers.NewPipe(name);
                Process process;
                try
                {
                    process = FindWorkers.StartWithoutHandles(plan.Exe, [.. plan.Args, PageChecks.Switch, name], System.IO.Path.GetDirectoryName(plan.Exe) ?? "");
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                lock (plan._gate) plan._pids.Add(process.Id);
                plan.TestAfterStart?.Invoke();
                lock (_processGate)
                {
                    if (_killed || doc is { Closed: true } || plan._disposed)
                    {
                        // Ended (or its document closed) while it started: nothing found it to end, so here.
                        _killed = true;
                        EndNow(process);
                        process.Dispose();
                        pipe.Dispose();
                        return false;
                    }
                    _process = process;
                    _pipe = pipe;
                }
                // It reads untrusted content: a page made to take all the memory stops at the job's limit, not the PC's.
                FindWorkers.Job.AddLimited(process);
                FindWorkers.AwaitConnection(pipe, process, plan.ConnectMs, CancellationToken.None);
                // Starting works again: the pause ends.
                lock (plan._gate) plan._startFailures = 0;
                return true;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // The program isn't there or didn't connect: no check to be had (unless it was ended on purpose meanwhile).
                lock (_processGate) StartFailed = !_killed && doc is not { Closed: true } && !plan._disposed;
                Kill();
                return false;
            }
        }

        private bool OpenDocument(CheckedDocument doc, PdfEngine.SharedBytes? shared, bool decides)
        {
            Open = null;
            FindWorkers.WriteInt(_pipe!, PageChecks.AskOpen);
            new PageChecks.OpenRequest(doc.Data is null ? doc.Path : null, shared?.Name, shared?.Bytes ?? 0, doc.Type, doc.Pages).Write(_pipe!);
            _pipe!.Flush();
            int answer;
            try
            {
                answer = ReadInt(plan.OpenLimit);
            }
            catch (TimeoutException)
            {
                Kill();
                answer = PageChecks.NotOpened;
            }
            if (answer != PageChecks.Opened)
            {
                if (decides)
                    lock (plan._gate) doc.Unopenable = true;
                return false;
            }
            Open = doc;
            return true;
        }

        /// <summary>The next int from the process, within <paramref name="limit"/>.</summary>
        /// <exception cref="TimeoutException">Nothing came in time.</exception>
        private int ReadInt(TimeSpan limit)
        {
            var buffer = new byte[4];
            ReadExactly(buffer, limit);
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer);
        }

        /// <summary>
        /// A picture's packed BGR24 rows from the process, all within <see cref="PageChecks.PictureSlack"/>, read a band at a
        /// time straight into the screen's 32-bit form: no page-sized array on the managed heap.
        /// </summary>
        /// <exception cref="TimeoutException">It didn't come in time.</exception>
        private ScreenImage ReadPicture(int width, int height)
        {
            var image = new ScreenImage(width, height);
            var rowBytes = width * 3;
            var rows = Math.Max(1, (1 << 18) / rowBytes);
            var band = System.Buffers.ArrayPool<byte>.Shared.Rent(rows * rowBytes);
            var since = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                for (var y = 0; y < height; y += rows)
                {
                    var bytes = Math.Min(rows, height - y) * rowBytes;
                    var left = PageChecks.PictureSlack - System.Diagnostics.Stopwatch.GetElapsedTime(since);
                    if (left <= TimeSpan.Zero) throw new TimeoutException();
                    _pipe!.ReadExactly(band.AsSpan(0, bytes), left);
                    image.WriteBgr(y, band.AsSpan(0, bytes));
                }
                return image;
            }
            catch
            {
                image.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(band);
            }
        }

        /// <summary>Fills <paramref name="buffer"/> from the process, within <paramref name="limit"/>.</summary>
        /// <exception cref="TimeoutException">It didn't come in time.</exception>
        /// <remarks>Waited for without the thread pool (<see cref="WorkerPipe"/>): a busy pool doesn't make a page too slow.</remarks>
        private void ReadExactly(byte[] buffer, TimeSpan limit) => _pipe!.ReadExactly(buffer, limit);

        /// <summary>Ends the process and waits for it, so its hold on the document's file is gone too. Any number of times.</summary>
        public void Kill()
        {
            lock (_processGate)
            {
                if (_killed) return;
                _killed = true;
                Open = null;
                if (_process is not { } process) return; // one starting is ended as it is taken on (EnsureStarted)
                EndNow(process);
                _pipe?.Dispose();
            }
        }

        private static void EndNow(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Already gone.
            }
        }
    }
}
