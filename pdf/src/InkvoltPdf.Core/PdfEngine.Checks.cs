using MuPDFCore;
using MuPDFCore.StructuredText;

namespace InkvoltPdf.Core;

/// <summary>
/// Page checks (<see cref="PageChecks"/>): before MuPDF runs a page's content in this process (a render, the text, an
/// export, Find), the page has been drawn within the limit in a check process, once per engine. A page refused there
/// throws <see cref="PageRefusedException"/> from every one of those calls, at once.
/// </summary>
public sealed partial class PdfEngine
{
    /// <summary>Test hook: this engine's own check processes instead of the app's.</summary>
    internal PageCheckPlan? CheckPlan { get; set; }

    private readonly Lock _checkGate = new();
    private byte[]? _verdicts;                  // PageVerdicts; written under _checkGate, read without it
    private CheckRequest?[]? _checking;         // under _checkGate
    private CheckedDocument? _checked;          // under _checkGate
    private PageCheckPlan? _checkedBy;          // under _checkGate
    private bool _checkAhead = true;            // the next page is checked while one is used (not for a preview)

    /// <summary>Test hook: whether <paramref name="page"/>'s check was asked for (or decided) in this engine.</summary>
    internal bool CheckAsked(int page)
    {
        lock (_checkGate) return _checking?[page] is not null || VerdictOf(page) != PageVerdict.Unknown;
    }

    /// <summary>Test hook: what the check of each page found so far.</summary>
    internal PageVerdict VerdictOf(int page) => Volatile.Read(ref _verdicts) is { } v ? (PageVerdict)Volatile.Read(ref v[page]) : PageVerdict.Unknown;

    /// <summary>
    /// Returns once this process may run <paramref name="page"/>'s content: its check found it fine (now or before), or no
    /// check can be had (no check processes, none starting now, a document a check process can't open from here: one with
    /// a password, or not a PDF). Waits for the check, which is shared by every caller asking about the page meanwhile.
    /// </summary>
    /// <exception cref="PageRefusedException">The page took too long in its check, MuPDF ran out of memory on it there, or it ended the check process.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> fired while the check went on (it goes on without the caller).</exception>
    private void Vet(int page, CancellationToken cancel) => Vet(page, 0, null, cancel);

    /// <summary>
    /// <see cref="Vet(int, CancellationToken)"/> for a render of the whole page with its comments at
    /// <paramref name="scale"/>: after its verdict the check draws the page at that scale too, when the picture isn't too
    /// large (<see cref="PageChecks.PictureSize"/>), and each page asked ahead at the scale <paramref name="view"/> gives it.
    /// </summary>
    /// <returns>The check's picture of the page at <paramref name="scale"/>; null when the page is to be drawn here.</returns>
    private RenderedImage? Vet(int page, double scale, ViewScale? view, CancellationToken cancel)
    {
        if (Volatile.Read(ref _verdicts) is { } known)
            switch ((PageVerdict)Volatile.Read(ref known[page]))
            {
                case PageVerdict.Fine: return null;
                case var v when PageRefusedException.Refuses(v): throw new PageRefusedException(page, v);
            }
        CheckRequest request;
        PageCheckPlan plan;
        var picture = PictureOf(page, scale);
        lock (_checkGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ChecksPlan() is not { } p) return null;
            plan = p;
            if ((PageVerdict)_verdicts![page] != PageVerdict.Unknown)
            {
                Decided(page);
                return null;
            }
            request = _checking![page] ??= plan.Ask(_checked!, page, picture: picture);
            request.Speculative = false;
            request.Waiters++; // before Pictured: a picture someone waits for is never let go of
            if (picture > 0 && (request.PictureScale == picture || plan.WantPicture(request, picture))) Pictured(request);
            if (_checkAhead) AskAfter(page, request, view);
        }
        RenderedImage? taken = null;
        try
        {
            request.Done.Wait(cancel);
            // The picture comes after the verdict, within its own limit: waited for only so long, then drawn here. Taken
            // while this render still counts as waiting, so no newer picture takes its place meanwhile.
            if (picture > 0 && request.Result == PageVerdict.Fine && request.PictureScale == picture)
            {
                request.PictureEnded.Wait(PageChecks.PictureLimit + 3 * PageChecks.PictureSlack, cancel);
                taken = request.TakePicture(picture);
            }
        }
        finally
        {
            lock (_checkGate)
            {
                if (--request.Waiters == 0 && !request.Done.IsCompleted)
                {
                    // Given up on (scrolled past): withdrawn unless a check process has it, and so are the pages asked
                    // ahead of it, unless someone waits for one of them now.
                    Withdraw(plan, request);
                    for (var ahead = request.Ahead; ahead is { Waiters: 0 }; ahead = ahead.Ahead) Withdraw(plan, ahead);
                    request.Ahead = null;
                }
            }
        }
        lock (_checkGate)
        {
            if (_checking![page] == request)
            {
                _checking[page] = null;
                // A check that couldn't be had (no check process started, the engine went away, the wait was given up)
                // decides nothing: the page runs now, and is asked about again next time (PageCheckPlan: failing open).
                if (request.Result != PageVerdict.Unchecked) Volatile.Write(ref _verdicts![page], (byte)request.Result);
            }
            Decided(page);
            _pictured.Remove(request);
        }
        return taken;
    }

    /// <summary>
    /// The pages after <paramref name="page"/> are checked meanwhile, one in each check process: the next two, or as many
    /// as there are processes for a document whose pages are slow to check (<see cref="CheckedDocument.Slow"/>).
    /// Scrolling, Find and thumbnails go on in page order. Each is asked ahead of the one before it, so a page given up on
    /// takes those after it back with it; one known already ends the run. Under _checkGate.
    /// </summary>
    /// <param name="request">The check of <paramref name="page"/>.</param>
    private void AskAfter(int page, CheckRequest request, ViewScale? view)
    {
        var ahead = view is null ? 2 : PagesAhead(); // further only for the view's pages (scrolling), not for Find or text
        for (var (next, before) = (page + 1, (CheckRequest?)request); next <= page + ahead && next < _pages.Length && before is not null; next++)
        {
            before.Ahead ??= AskAhead(next, view);
            before = _checking![next];
        }
    }

    /// <summary>
    /// Whether a render of the whole page with its comments at <paramref name="scale"/> would come from the page's check
    /// (not decided yet, the picture small enough, and still to be asked for or still coming at that scale; none of this
    /// document's late): the viewer asks for it at once instead of a quick preview first, which would leave the full
    /// render here to make the display list again.
    /// </summary>
    public bool CheckDraws(int page, double scale)
    {
        if (PictureOf(page, scale) <= 0) return false;
        lock (_checkGate)
        {
            if (_disposed || ChecksPlan() is null || (PageVerdict)_verdicts![page] != PageVerdict.Unknown || _checked!.PictureLate) return false;
            return _checking![page] switch
            {
                null => true,
                { Sent: false, Done.IsCompleted: false } => true, // asked for at this scale when its render waits
                var asked => asked.PictureComing(scale),
            };
        }
    }

    /// <summary>Requests whose check draws a picture not taken yet (under _checkGate), oldest first.</summary>
    private readonly List<CheckRequest> _pictured = [];

    /// <summary>
    /// Pages checked ahead of one asked for (<see cref="AskAfter"/>): two, or as many as there are check processes for a
    /// document whose pages are slow to check. Under _checkGate, once checks are planned.
    /// </summary>
    private int PagesAhead() => _checked!.Slow ? Math.Max(2, _checkedBy!.WorkersFor(_checked)) : 2;

    /// <summary>
    /// Pictures kept for pages no render waits for yet (asked ahead): the last few, so pages scrolled past don't keep
    /// theirs; one more than are asked ahead (three for two). Under _checkGate.
    /// </summary>
    private int PicturesAhead() => PagesAhead() + 1;

    /// <summary>
    /// A request now draws a picture: the oldest of those no render waits for, beyond <see cref="PicturesAhead"/>, let go
    /// of theirs. One a render waits for is kept, however many pages are on screen. Under _checkGate.
    /// </summary>
    private void Pictured(CheckRequest request)
    {
        _pictured.Remove(request);
        _pictured.Add(request);
        var ahead = _pictured.Count(r => r.Waiters == 0);
        var kept = PicturesAhead();
        for (var i = 0; ahead > kept && i < _pictured.Count;)
        {
            if (_pictured[i].Waiters > 0)
            {
                i++;
                continue;
            }
            _checkedBy!.DropPicture(_pictured[i]);
            _pictured.RemoveAt(i);
            ahead--;
        }
    }

    /// <summary>The scale a check of <paramref name="page"/> draws its picture at for a render at <paramref name="scale"/>: 0 for none (too large).</summary>
    private double PictureOf(int page, double scale) =>
        page >= 0 && page < _pages.Length && PageChecks.PictureSize(_pages[page], scale) is not null ? scale : 0;

    /// <summary>The plan this engine's pages are checked by, its state made on first use; null when they aren't. Under _checkGate.</summary>
    private PageCheckPlan? ChecksPlan()
    {
        if (_checkedBy is not null) return _checkedBy;
        if (_source is null || (CheckPlan ?? PageChecks.Plan) is not { } plan) return null;
        _checkedBy = plan;
        _checked = new CheckedDocument(_source.Data, _source.Path, _source.Type, _pages.Length, _pages) { Preview = !_checkAhead };
        _checking = new CheckRequest?[_pages.Length];
        Volatile.Write(ref _verdicts, new byte[_pages.Length]);
        return plan;
    }

    /// <summary>
    /// Asks for a check of <paramref name="page"/> that no one waits for yet, unless it is known or asked for; returns the
    /// request asked. Under _checkGate.
    /// </summary>
    /// <param name="view">The view whose render asks: the page's picture is drawn at the scale it gives this page.</param>
    private CheckRequest? AskAhead(int page, ViewScale? view = null)
    {
        if (page < 0 || page >= _pages.Length || _checkedBy is not { } plan) return null;
        if ((PageVerdict)_verdicts![page] != PageVerdict.Unknown || _checking![page] is not null) return null;
        var picture = view is { } v ? PictureOf(page, v.For(_pages[page])) : 0;
        var request = _checking[page] = plan.Ask(_checked!, page, speculative: true, picture);
        if (request.PictureScale > 0) Pictured(request);
        return request;
    }

    /// <summary>Takes back a check no one waits for, if no check process has begun it. Under _checkGate.</summary>
    private void Withdraw(PageCheckPlan plan, CheckRequest request)
    {
        if (plan.Withdraw(request) && _checking![request.Page] == request) _checking[request.Page] = null;
    }

    /// <summary>
    /// The document the user opened: its first page is checked now, while the app gets ready to show it. Not done by every
    /// engine as it opens: one opened to read page sizes, try a password or make a thumbnail would start a check for nothing.
    /// </summary>
    public void CheckFirstPage()
    {
        lock (_checkGate)
        {
            if (!_disposed && ChecksPlan() is not null) AskAhead(0);
        }
    }

    /// <summary>The most pages <see cref="CheckShown"/> asks for with their pictures (what an edit drew anew on screen).</summary>
    private const int ShownPictures = 3;

    /// <summary>
    /// An edit's engine, before it is shown: the pages the view shows (<paramref name="shown"/>, drawn at
    /// <paramref name="view"/>'s scale) are asked of the check processes now, the ones <paramref name="change"/> drew anew
    /// first and with their pictures, so they are checked and drawn while the edit is committed rather than after it.
    /// Nothing is carried from the engine before: these are the new bytes' own checks (ROADMAP 3.6).
    /// </summary>
    public void CheckShown(IReadOnlyList<int> shown, DocumentChange change, ViewScale view)
    {
        var refresh = ContentRefresh.For(change);
        var drawn = refresh.Has(DocumentViews.PagePictures);
        lock (_checkGate)
        {
            if (_disposed || ChecksPlan() is null) return;
            var pictured = 0;
            foreach (var page in shown)
                if (drawn && refresh.Touches(page) && pictured < ShownPictures && AskAhead(page, view) is not null) pictured++;
            foreach (var page in shown) AskAhead(page);
        }
    }

    /// <summary>Returns or throws as the page's verdict says. Under _checkGate.</summary>
    private void Decided(int page)
    {
        if ((PageVerdict)_verdicts![page] is var v && PageRefusedException.Refuses(v)) throw new PageRefusedException(page, v);
    }

    /// <summary>Whether a page is refused already (Find doesn't hand it to a worker): without asking for a check.</summary>
    private bool IsRefused(int page) => PageRefusedException.Refuses(VerdictOf(page));

    /// <summary>
    /// In a check process, after the page was drawn: decodes each picture on <paramref name="page"/> of more than
    /// <paramref name="abovePixels"/> at its full size. Drawing the page small decodes a JPEG at an eighth of its size and
    /// a JPEG 2000 at its smallest level, so what an export (pictures at their own size) or a deep zoom costs here is only
    /// found out this way. The pictures are MuPDF's own view of the page: its structured text, made from the display list
    /// the drawing made (nothing is read or inflated again), lists those of forms, patterns, comments and a soft mask of
    /// the graphics state; not an image's own /SMask (<see cref="PageMasks"/>).
    /// </summary>
    /// <param name="largest">Raised to the pixels of each picture before it is decoded (what a failure asked for).</param>
    /// <returns>Whether the page has any picture.</returns>
    /// <exception cref="MuPDFException">MuPDF couldn't decode one (its memory past the process's limit, say).</exception>
    internal bool DecodeLargePictures(int page, long abovePixels, ref long largest)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var any = false;
            using var st = _doc.GetStructuredTextPage(page, includeAnnotations: true, StructuredTextFlags.PreserveImages);
            foreach (var block in st)
                if (block is MuPDFImageStructuredTextBlock { Image: { } image })
                {
                    any = true;
                    var pixels = (long)image.Width * image.Height;
                    if (pixels <= abovePixels) continue;
                    largest = Math.Max(largest, pixels);
                    _ = image.GetBytes(PixelFormats.RGB);
                }
            return any;
        }
    }

    /// <summary>In a check process: the pixels of the largest picture on <paramref name="page"/> as MuPDF lists them; 0 if it can't.</summary>
    internal long LargestPicture(int page)
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            try
            {
                using var st = _doc.GetStructuredTextPage(page, includeAnnotations: true, StructuredTextFlags.PreserveImages);
                long largest = 0;
                foreach (var block in st)
                    if (block is MuPDFImageStructuredTextBlock { Image: { } image }) largest = Math.Max(largest, (long)image.Width * image.Height);
                return largest;
            }
            catch (MuPDFException)
            {
                return 0;
            }
        }
    }

    /// <summary>
    /// In a check process: the one picture of <paramref name="pdf"/> (a mask <see cref="PageMasks"/> found) decoded by
    /// MuPDF at its full size, one component a pixel as MuPDF holds a mask.
    /// </summary>
    /// <exception cref="MuPDFException">MuPDF couldn't decode it.</exception>
    internal static void DecodeAlone(byte[] pdf)
    {
        using var engine = Open(pdf, InputFileTypes.PDF, null);
        lock (engine._gate)
        {
            using var st = engine._doc.GetStructuredTextPage(0, includeAnnotations: false, StructuredTextFlags.PreserveImages);
            foreach (var block in st)
                if (block is MuPDFImageStructuredTextBlock { Image: { } image }) _ = image.GetBytes();
        }
    }

    /// <summary>The engine is going away: its checks end, and the check processes let go of its document.</summary>
    private void ForgetChecks()
    {
        PageCheckPlan? plan;
        CheckedDocument? doc;
        lock (_checkGate)
        {
            plan = _checkedBy;
            doc = _checked;
        }
        if (plan is not null && doc is not null) plan.Forget(doc);
    }
}
