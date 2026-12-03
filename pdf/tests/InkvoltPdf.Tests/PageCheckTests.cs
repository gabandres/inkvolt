using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Inkvolt.Testing;
using InkvoltPdf.Bench;
using InkvoltPdf.Core;
using MuPDFCore;

namespace InkvoltPdf.Tests;

/// <summary>
/// Page checks (<see cref="PageChecks"/>): MuPDF's own inflating, bounded by time. A page is first drawn in a check
/// process (the bench tool, which takes the app's switch) and refused if that takes past the limit; the rest of the
/// document draws, reads and searches as before. Timed, so alone.
/// </summary>
[Collection(Timing.Alone)]
public sealed class PageCheckTests : IDisposable
{
    private static string CheckExe => Path.Combine(AppContext.BaseDirectory, "Bench.exe");

    /// <summary>Short, so the bombs give up quickly here; the app's is <see cref="PageChecks.Limit"/>.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>What a refusal may take past the limit: starting the check process and opening the document in it.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(5);

    /// <summary>Pages here are quick to check: a loaded PC mustn't make them slow ones, checked further ahead (tested on its own).</summary>
    private readonly PageCheckPlan _plan = new(CheckExe, []) { Limit = Limit, SlowCheck = TimeSpan.FromHours(1) };

    public void Dispose() => _plan.Dispose();

    private static byte[] Zlib(byte[] head, long zeros)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(head);
            var chunk = new byte[1 << 20];
            for (var left = zeros; left > 0; left -= chunk.Length) z.Write(chunk, 0, (int)Math.Min(chunk.Length, left));
        }
        return output.ToArray();
    }

    private static readonly byte[] Drawn = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 600 Td (Hidden) Tj ET ");

    /// <summary>About 4 KB that inflate twice to 4 GB: MuPDF took 116 s of one core to draw its page, memory flat.</summary>
    private static readonly Lazy<byte[]> TwiceTo4Gb = new(() => Zlib(Zlib(Drawn, 4L << 30), 0));

    /// <summary>About 1 MB that inflates once to 1 GB: 12 s a draw.</summary>
    private static readonly Lazy<byte[]> OnceTo1Gb = new(() => Zlib(Drawn, 1L << 30));

    /// <summary>
    /// Three pages that each draw "Visit notes"; the second has <paramref name="packed"/> as a second content stream with
    /// <paramref name="dict"/>.
    /// </summary>
    private static byte[] ThreePages(byte[] packed, string dict) => Core2Pdf.Build([
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents [6 0 R 8 0 R] /Resources << /Font << /F1 7 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
        Core2Pdf.Stream("BT /F1 18 Tf 72 700 Td (Visit notes) Tj ET"),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        Core2Pdf.Stream(Encoding.Latin1.GetString(packed), dict),
    ]);

    /// <summary>A page drawing <paramref name="picture"/> (its dictionary <paramref name="dict"/>) over most of it.</summary>
    private static byte[] Picture(byte[] picture, string dict) => Core2Pdf.Build([
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /Im 5 0 R >> >> >>",
        Core2Pdf.Stream("q 500 0 0 500 50 150 cm /Im Do Q"),
        Core2Pdf.Stream(Encoding.Latin1.GetString(picture), dict),
    ]);

    private PdfEngine Open(byte[] file)
    {
        var engine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        engine.CheckPlan = _plan;
        return engine;
    }

    public static TheoryData<string> Bombs => ["7 KB, Flate twice to 4 GB", "1 MB, Flate once to 1 GB"];

    private static byte[] Bomb(string name) => name.StartsWith("7 KB")
        ? ThreePages(TwiceTo4Gb.Value, "/Filter [/FlateDecode /FlateDecode]")
        : ThreePages(OnceTo1Gb.Value, "/Filter /FlateDecode");

    [Theory]
    [MemberData(nameof(Bombs))]
    public void AFlateBombsPageIsRefusedWithinTheLimitAndTheRestOfTheDocumentWorks(string name)
    {
        var file = Bomb(name);
        Assert.True(file.Length < (name.StartsWith("7 KB") ? 8 << 10 : (1 << 20) + (64 << 10)), $"{file.Length} bytes");
        using var engine = Open(file);

        var time = Stopwatch.StartNew();
        var refused = Assert.Throws<PageRefusedException>(() => engine.Render(1, 0.5));
        Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{name}: refused after {time.Elapsed}");
        Assert.True(refused.TooSlow);
        Assert.Equal(1, refused.Page);
        Assert.Contains("2", refused.Message); // the page number, as the user counts

        // Refused at once from then on, for its text too; the check process that read it is gone.
        time.Restart();
        Assert.Throws<PageRefusedException>(() => engine.Render(1, 2));
        Assert.Throws<PageRefusedException>(() => engine.GetText(1));
        Assert.Throws<PageRefusedException>(() => engine.GetExportPage(1, images: true));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(1), $"{time.Elapsed}");
        Assert.Contains(_plan.Pids, pid => Exited(pid));

        // The other pages draw and read.
        foreach (var page in new[] { 0, 2 })
        {
            Assert.True(engine.Render(page, 0.5).Pixels.Any(b => b < 128), $"page {page + 1} drew nothing");
            Assert.Contains("Visit notes", engine.GetText(page).Text);
        }
    }

    [Fact]
    public async Task BatchsPageImagesLeaveOutARefusedPageAndSayWhich()
    {
        var dir = Directory.CreateTempSubdirectory("inkvolt-check-batch-").FullName;
        try
        {
            var file = Path.Combine(dir, "visit.pdf");
            File.WriteAllBytes(file, Bomb("7 KB"));
            var output = Path.Combine(dir, "out");
            using var app = PageChecks.UseForTests(_plan);
            var summary = await BatchRunner.RunAsync([new BatchFile(file)],
                new BatchPlan { Steps = [new ExportStep(BatchExportFormat.Png, 36)], OutputFolder = output, Date = new DateTime(2026, 11, 5) }, new BatchHost(), null, default);
            Assert.Equal(1, summary.Done);
            Assert.True(File.Exists(Path.Combine(output, "visit - page 1.png")));
            Assert.False(File.Exists(Path.Combine(output, "visit - page 2.png")));
            Assert.True(File.Exists(Path.Combine(output, "visit - page 3.png")));
            Assert.Equal(Loc.Format(PdfStrings.Batch_PageUnreadable, 2), Assert.Single(summary.Items[0].Notes));
            Assert.Empty(Directory.GetFiles(output, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AnEditsEngineChecksItsPagesAgainAsTheyAreDrawn()
    {
        // Nothing is carried from the engine before: the new bytes are what MuPDF reads now, so each page is checked
        // again when it is first used (no other parser vouches for what MuPDF will read).
        using var app = PageChecks.UseForTests(_plan);
        using var session = DocumentSession.FromBytes(Bomb("1 MB"), "visit.pdf");
        session.Engine.Render(0, 0.25);
        Assert.Throws<PageRefusedException>(() => session.Engine.Render(1, 0.25));
        session.Commit(Annotations.AddNote(session.Data, null, 2, 100, 100, "Signed", "Visit"), "Add note");
        for (var page = 0; page < 3; page++) Assert.Equal(PageVerdict.Unknown, session.Engine.VerdictOf(page));
        Assert.Throws<PageRefusedException>(() => session.Engine.Render(1, 0.25));
        session.Undo();
        Assert.Equal(PageVerdict.Unknown, session.Engine.VerdictOf(1));
        Assert.Throws<PageRefusedException>(() => session.Engine.Render(1, 0.25));
        Assert.Equal(PageVerdict.TooSlow, session.Engine.VerdictOf(1));
    }

    [Fact]
    public async Task AnEditsShownPagesAreAskedOfTheCheckProcessesBeforeItIsShown()
    {
        // The view's pages of the new bytes are asked for while the edit commits, the one it drew anew first: their checks
        // run before (not after) the engine is swapped in. They are the new bytes' own checks: a bomb is still refused.
        using var app = PageChecks.UseForTests(_plan);
        using var session = DocumentSession.FromBytes(Bomb("1 MB"), "visit.pdf");
        session.Shown = () => ([0, 1], new ViewScale(0.25, long.MaxValue));
        session.Engine.Render(0, 0.25);
        var note = new EditRequest("Add note", (d, pw) => Annotations.AddNote(d, pw, 0, 100, 100, "Signed", "Visit")) { Change = DocumentChange.Annotation(0) };
        Assert.Equal(EditOutcome.Done, (await session.EditAsync(note, new NoPrompts())).Outcome);
        Assert.True(session.Engine.CheckAsked(0));
        Assert.True(session.Engine.CheckAsked(1));
        Assert.False(session.Engine.CheckAsked(2)); // not shown
        session.Engine.Render(0, 0.25);
        Assert.Throws<PageRefusedException>(() => session.Engine.Render(1, 0.25));

        session.Shown = null;
        Assert.True(await session.UndoAsync());
        Assert.False(session.Engine.CheckAsked(0)); // nothing shown, nothing asked: each page is checked as it is drawn
    }

    private sealed class NoPrompts : IEditPrompts
    {
        public bool ConfirmSignedEdit() => true;
        public OpenPasswordAnswer? AskOpenPassword(byte[] data) => null;
        public string? AskOwnerPassword(bool wrong) => null;
        public bool ConfirmSignatureRewrite(string label, int signatures, string reason) => true;
        public bool ConfirmBreakingEdit(string label, IReadOnlyList<SignatureInfo> broken) => true;
    }

    [Fact]
    public async Task AReloadNoLongerWantedStartsNoCheck()
    {
        // A copy read from disk in the background and thrown away (the tab closed meanwhile, say) asks for nothing; one
        // kept has its first page asked for as it is swapped in.
        using var app = PageChecks.UseForTests(_plan);
        var path = Path.Combine(Path.GetTempPath(), $"inkvolt-check-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, ThreePages(Drawn, ""));
        try
        {
            using var session = DocumentSession.Open(path);
            session.Engine.Render(0, 0.25);
            var since = Stopwatch.StartNew();
            while (_plan.ChecksRun < 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
            Thread.Sleep(300);
            var before = _plan.ChecksRun;
            Assert.False(await session.ReloadFromDiskAsync(stillWanted: () => false));
            Thread.Sleep(500);
            Assert.Equal(before, _plan.ChecksRun);
            Assert.True(await session.ReloadFromDiskAsync());
            while (_plan.ChecksRun == before && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
            Assert.Equal(before + 1, _plan.ChecksRun);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ADocumentOpenedToBeShownHasItsFirstPageCheckedWhileItsBytesAreStillRead()
    {
        // PDFsharp's read of the bytes (0.7 s for 10,000 comments) and the first page's check overlap: the first page
        // waits for the longer of the two, not both.
        using var app = PageChecks.UseForTests(_plan);
        var file = ThreePages(Drawn, "");
        var checkedMeanwhile = false;
        var (_, engine, _) = DocumentSession.OpenReadable(file, InputFileTypes.PDF, null, DocumentSession.Opener(InputFileTypes.PDF, null, shown: true),
            () => Task.Run(() =>
            {
                var since = Stopwatch.StartNew();
                while (_plan.ChecksRun == 0 && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(10);
                checkedMeanwhile = _plan.ChecksRun > 0;
                return PdfRepair.Normalize(file, null);
            }), TimeSpan.FromSeconds(60));
        using (engine)
        {
            Assert.True(checkedMeanwhile);
            engine.Render(0, 0.25);
            Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
            var since = Stopwatch.StartNew();
            while (_plan.ChecksRun < 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
            Thread.Sleep(300);
            Assert.Equal(3, _plan.ChecksRun); // the first page once, then the two after it
        }
    }

    [Fact]
    public void AShownDocumentsRepairedCopyTakesTheFirstPagesCheckFromTheBytesAsTheyAre()
    {
        // The bytes as they are go before the repaired copy opens: their first page's check is taken back (or let go of
        // with its shared copy once done) rather than kept beside the repaired copy's, which is the one checked and shown.
        using var app = PageChecks.UseForTests(_plan);
        var file = ThreePages(Drawn, "");
        var repaired = ThreePages(Drawn, "");
        var opener = DocumentSession.Opener(InputFileTypes.PDF, null, shown: true);
        PdfEngine? first = null;
        var firstGone = false;
        var (bytes, engine, _) = DocumentSession.OpenReadable(file, InputFileTypes.PDF, null, b =>
        {
            if (ReferenceEquals(b, file)) return first = opener(b);
            try
            {
                first!.Render(0, 0.25);
            }
            catch (ObjectDisposedException)
            {
                firstGone = true;
            }
            return opener(b);
        }, () => Task.FromResult(new PdfRepair.Result(repaired, PdfRepair.Outcome.Repaired)), TimeSpan.FromSeconds(60));
        using (engine)
        {
            Assert.True(firstGone);
            Assert.Same(repaired, bytes);
            engine.Render(0, 0.25);
            Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        }
    }

    [Fact]
    public void ADocumentAProcessFailsToOpenAheadIsStillCheckedAndForgottenOnClose()
    {
        // The second process fails to open the document ahead (here: its pipe breaks): that decides nothing. The page goes to
        // a check as before, the document isn't marked unopenable, and the failed document isn't kept once closed.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-slow"]) { Limit = Limit, SlowCheck = TimeSpan.FromHours(1) };
        using var engine = PdfEngine.Open(Pages(8), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        var prepares = 0;
        plan.TestBeforePrepare = _ =>
        {
            Interlocked.Increment(ref prepares);
            throw new IOException("The pipe broke.");
        };
        // The first process runs before the document opens (as the app starts one with its window), and each check takes
        // 0.4 s: it has the document open, with pages queued, when the second one is up, which opens it ahead of taking one.
        plan.Prestart();
        var since = Stopwatch.StartNew();
        while (plan.Pids.Count == 0 && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(10);
        Thread.Sleep(500); // connected
        foreach (var page in Enumerable.Range(0, 8))
        {
            engine.Render(page, 0.25);
            Assert.Equal(PageVerdict.Fine, engine.VerdictOf(page)); // checked, not run unchecked as for a document no process can open
        }
        Assert.Equal(1, Volatile.Read(ref prepares)); // tried once
        Assert.Equal(1, plan.PreparesFailedHeld);
        engine.Dispose();
        Assert.Equal(0, plan.PreparesFailedHeld);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PagesSlowToCheckAreCheckedFurtherAheadOnMoreProcesses(bool slow)
    {
        // A drawing set's sheets take 0.4 to 0.8 s each to check and draw: as many pages are checked ahead as there are
        // processes for them, and a process more starts when the two have pages waiting. Pages quick to check have the
        // next two checked, in two processes.
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = Limit, Workers = 2, SlowWorkers = 3, SlowCheck = slow ? TimeSpan.Zero : TimeSpan.FromHours(1) };
        using var engine = PdfEngine.Open(TestPdf.Make(10), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        using var plain = PdfEngine.Open(TestPdf.Make(10), InputFileTypes.PDF, null);
        Assert.Equal(plain.Render(0, 0.5).Pixels, engine.Render(0, 0.5).Pixels); // pages 2 and 3 asked ahead
        var since = Stopwatch.StartNew();
        while (plan.ChecksRun < 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
        Thread.Sleep(500); // three checks in: slow ones in a row, when they are
        Assert.Equal(plain.Render(3, 0.5).Pixels, engine.Render(3, 0.5).Pixels); // pages 5 and 6 asked ahead, and when slow page 7
        while (plan.ChecksRun < (slow ? 7 : 6) && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
        Thread.Sleep(500); // nothing more is asked
        Assert.Equal(slow ? 7 : 6, plan.ChecksRun);
        Assert.Equal(slow ? 3 : 2, plan.Pids.Count);
        foreach (var page in new[] { 4, 5, 6 }) Assert.Equal(plain.Render(page, 0.5).Pixels, engine.Render(page, 0.5).Pixels);
    }

    [Fact]
    public void BothCheckProcessesOpenOneCopyOfTheDocument()
    {
        using var engine = Open(ThreePages(Drawn, ""));
        engine.Render(0, 0.25); // page 2 is checked ahead, in the other process
        engine.Render(1, 0.25);
        Assert.Equal(2, _plan.Pids.Count);
        Assert.Equal(1, _plan.SharedCopies);
    }

    [Fact]
    public void FindOverADocumentWithABombFinishes()
    {
        using var engine = Open(Bomb("7 KB"));
        var time = Stopwatch.StartNew();
        var pages = engine.FindAll("Visit notes", matchCase: false, wholeWord: false).ToList();
        Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
        Assert.Equal([0, 1, 2], pages.Select(p => p.Page));
        Assert.Single(pages[0].Hits);
        Assert.IsType<PageRefusedException>(pages[1].Error);
        Assert.Single(pages[2].Hits);

        // Searched again: the refused page isn't asked about twice.
        time.Restart();
        Assert.Equal(2, engine.FindAll("notes", false, false).Sum(p => p.Hits.Count));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(2), $"{time.Elapsed}");
    }

    [Fact]
    public void APictureThatInflatesForSecondsIsRefusedAndOneMuPdfStopsAtItsSizeDraws()
    {
        // 20,000 x 20,000 RGB is 1.2 GB of samples: MuPDF inflates all of them for every draw, whatever the zoom (9 s a
        // draw here), and doesn't look at the render's cookie while it does. 1.2 MB of file; inflating twice, 1.2 KB.
        const long samples = 20_000L * 20_000 * 3;
        var bomb = Picture(Zlib([], samples), "/Type /XObject /Subtype /Image /Width 20000 /Height 20000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /FlateDecode");
        Assert.True(bomb.Length < 2 << 20, $"{bomb.Length} bytes");
        using (var engine = Open(bomb))
        {
            var time = Stopwatch.StartNew();
            Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.25));
            Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
        }

        // A picture of 10 x 10 whose data inflates to 1 GB: MuPDF reads no more than its size says (milliseconds).
        var small = Picture(OnceTo1Gb.Value, "/Type /XObject /Subtype /Image /Width 10 /Height 10 /BitsPerComponent 8 /ColorSpace /DeviceGray /Filter /FlateDecode");
        using (var engine = Open(small))
        {
            engine.Render(0, 0.25);
            Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        }
    }

    [Fact]
    public void AJpegIsCheckedAtItsFullSizeNotTheSizeTheCheckDrawsItAt()
    {
        // A JPEG whose header says 30,000 x 30,000: MuPDF decodes it at an eighth of that for the check's 64 pixels
        // (milliseconds), but at its full 900 million pixels for an export or a deep zoom here.
        var jpeg = JpegEncoder.EncodeGray(new byte[16 * 16], 16, 16, 75, 72);
        var sof = jpeg.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]);
        Assert.True(sof > 0);
        jpeg[sof + 5] = jpeg[sof + 7] = 30_000 >> 8;
        jpeg[sof + 6] = jpeg[sof + 8] = 30_000 & 0xFF;
        using (var engine = Open(Picture(jpeg, "/Type /XObject /Subtype /Image /Width 30000 /Height 30000 /BitsPerComponent 8 /ColorSpace /DeviceGray /Filter /DCTDecode")))
        {
            var time = Stopwatch.StartNew();
            Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.25));
            Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
        }

        // A real scan's page, 2,550 x 3,300, is decoded in full and drawn.
        var scan = new byte[2550 * 3300];
        new Random(7).NextBytes(scan);
        using (var engine = Open(Picture(JpegEncoder.EncodeGray(scan, 2550, 3300, 75, 300), "/Type /XObject /Subtype /Image /Width 2550 /Height 3300 /BitsPerComponent 8 /ColorSpace /DeviceGray /Filter /DCTDecode")))
        {
            engine.Render(0, 0.25);
            Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        }
    }

    /// <summary>A JPEG whose header says <paramref name="side"/> pixels square, gray (16 x 16 of data): milliseconds at the check's size.</summary>
    private static byte[] JpegSquare(int side)
    {
        var jpeg = JpegEncoder.EncodeGray(new byte[16 * 16], 16, 16, 75, 72);
        var sof = jpeg.AsSpan().IndexOf([(byte)0xFF, (byte)0xC0]);
        jpeg[sof + 5] = jpeg[sof + 7] = (byte)(side >> 8);
        jpeg[sof + 6] = jpeg[sof + 8] = (byte)(side & 0xFF);
        return jpeg;
    }

    private static string JpegSquareDict(int side) => $"/Type /XObject /Subtype /Image /Width {side} /Height {side} /BitsPerComponent 8 /ColorSpace /DeviceGray /Filter /DCTDecode";

    public static TheoryData<string> HiddenPictures => ["a small picture's soft mask", "a pattern's picture"];

    [Theory]
    [MemberData(nameof(HiddenPictures))]
    public void APictureMuPdfDrawsOnlyThroughAnotherIsCheckedAtItsFullSizeToo(string where)
    {
        // Refused for its memory, not its time, so on any PC: at its full size the picture, 50,000 x 50,000, is 2.5 GB at
        // one byte a pixel (MuPDF's mask, or its gray before the pattern's RGB), more than a check process may hold; at the
        // check's size, a few MB. One of 30,000 x 30,000 (900 MB) fits, and is refused or drawn by how fast the PC
        // decodes it (6 s here, under this test's 3 s limit on CI's runner), so it can't show the check reached it.
        var file = where.Contains("mask")
            ? Core2Pdf.Build([
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /Im 5 0 R >> >> >>",
                Core2Pdf.Stream("q 500 0 0 500 50 150 cm /Im Do Q"),
                Core2Pdf.Stream(new string('\x80', 100 * 100), "/Type /XObject /Subtype /Image /Width 100 /Height 100 /BitsPerComponent 8 /ColorSpace /DeviceGray /SMask 6 0 R"),
                Core2Pdf.Stream(Encoding.Latin1.GetString(JpegSquare(50_000)), JpegSquareDict(50_000)),
            ])
            : Core2Pdf.Build([
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Pattern << /P1 5 0 R >> >> >>",
                Core2Pdf.Stream("/Pattern cs /P1 scn 0 0 612 792 re f"),
                Core2Pdf.Stream("q 100 0 0 100 0 0 cm /Im Do Q", "/Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 100 100] /XStep 100 /YStep 100 /Resources << /XObject << /Im 6 0 R >> >>"),
                Core2Pdf.Stream(Encoding.Latin1.GetString(JpegSquare(50_000)), JpegSquareDict(50_000)),
            ]);
        using var engine = Open(file);
        var time = Stopwatch.StartNew();
        Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.25));
        Assert.Equal(PageVerdict.Failed, engine.VerdictOf(0)); // out of memory, not too slow
        Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
    }

    [Fact]
    public void ReducingTheSizeLeavesAPictureThatInflatesForSeconds()
    {
        // The same picture, drawn small (2,880 dpi), so Reduce File Size would resample it through MuPDF: 8 s here.
        const long samples = 20_000L * 20_000 * 3;
        var file = Picture(Zlib([], samples), "/Type /XObject /Subtype /Image /Width 20000 /Height 20000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /FlateDecode");
        Optimizer.CheckPlan = _plan;
        try
        {
            var time = Stopwatch.StartNew();
            var result = Optimizer.Optimize(file, null, new OptimizeOptions { MaxImageDpi = 150 });
            Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
            Assert.Equal(0, result.ImagesDownsampled); // left as it is

            // A real picture of 2,000 x 2,000 shown at 288 dpi is resampled as before (it isn't large enough to be checked).
            var real = new byte[2000 * 2000 * 3];
            new Random(5).NextBytes(real);
            var photo = Picture(Zlib(real, 0), "/Type /XObject /Subtype /Image /Width 2000 /Height 2000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /FlateDecode");
            Assert.Equal(1, Optimizer.Optimize(photo, null, new OptimizeOptions { MaxImageDpi = 150 }).ImagesDownsampled);
        }
        finally
        {
            Optimizer.CheckPlan = null;
        }
    }

    [Fact]
    public void ReducingTheSizeMeasuresASoftMaskAsItsPicture()
    {
        // A 2,000 x 2,000 picture (16 M samples, as MuPDF holds it: not checked) whose soft mask is 5,000 x 5,000 gray: the
        // mask is drawn through MuPDF just the same, so it is measured by the same rule (100 M samples: checked first).
        var real = new byte[2000 * 2000 * 3];
        new Random(5).NextBytes(real);
        var file = Core2Pdf.Build([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /Im 5 0 R >> >> >>",
            Core2Pdf.Stream("q 500 0 0 500 50 150 cm /Im Do Q"),
            Core2Pdf.Stream(Encoding.Latin1.GetString(Zlib(real, 0)), "/Type /XObject /Subtype /Image /Width 2000 /Height 2000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /FlateDecode /SMask 6 0 R"),
            Core2Pdf.Stream(Encoding.Latin1.GetString(Zlib([], 5000L * 5000)), "/Type /XObject /Subtype /Image /Width 5000 /Height 5000 /BitsPerComponent 8 /ColorSpace /DeviceGray /Filter /FlateDecode"),
        ]);
        Optimizer.CheckPlan = _plan;
        try
        {
            Optimizer.Optimize(file, null, new OptimizeOptions { MaxImageDpi = 150 });
            Assert.Equal(1, _plan.ChecksRun);
        }
        finally
        {
            Optimizer.CheckPlan = null;
        }
    }

    [Fact]
    public void ARealDrawingSheetStillDrawsInFull()
    {
        // A sheet of the bench's drawing set: 72,000 paths, ARCH D, Flate content (about 0.3 s to draw small here).
        var content = Zlib(Corpus.SheetContent(3, 72_000), 0);
        var file = Core2Pdf.Build([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Corpus.SheetWidth} {Corpus.SheetHeight}] /Contents 4 0 R /Resources << /Font << /F2 5 0 R /F3 5 0 R >> >> >>",
            Core2Pdf.Stream(Encoding.Latin1.GetString(content), "/Filter /FlateDecode"),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        ]);
        using var plan = new PageCheckPlan(CheckExe, []); // the app's limit
        using var checkedEngine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        checkedEngine.CheckPlan = plan;
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        var scale = 1200 / Corpus.SheetWidth;
        Assert.Equal(plain.Render(0, scale).Pixels, checkedEngine.Render(0, scale).Pixels);
        Assert.Equal(PageVerdict.Fine, checkedEngine.VerdictOf(0));
        Assert.Contains("A-103", checkedEngine.GetText(0).Text);
    }

    [Fact]
    public void ACheckProcessThatEndsOnAPageRefusesItAfterASecondTry()
    {
        using var plan = new PageCheckPlan(CheckExe, ["page-check-fault"]) { Limit = Limit };
        using var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        var refused = Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.5));
        Assert.False(refused.TooSlow);
        Assert.Equal(PageVerdict.Crashed, engine.VerdictOf(0));
        Assert.True(plan.Pids.Count >= 2, $"{plan.Pids.Count} started");
    }

    [Fact]
    public void APageThatRunsOutOfMemoryInItsCheckIsRefusedNotDrawnHereUnlimited()
    {
        // The check process running out of the memory it may hold says nothing about what the page costs here, where
        // nothing limits it.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-out-of-memory"]) { Limit = Limit };
        using var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        var refused = Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.5));
        Assert.False(refused.TooSlow);
        Assert.Equal(PageVerdict.Failed, engine.VerdictOf(0));
        Assert.Throws<PageRefusedException>(() => engine.GetText(0));
        Assert.DoesNotContain(plan.Pids, Exited); // an answer, not a crash: the process goes on, the page isn't tried again
    }

    [Fact]
    public void APictureTooBigForTheCheckProcessIsRefused()
    {
        // 30,000 x 30,000 RGB: 2.7 GB of samples, which MuPDF can't hold in the check's 2 GB even to draw it small.
        var file = Picture(Zlib([], 30_000L * 30_000 * 3), "/Type /XObject /Subtype /Image /Width 30000 /Height 30000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /FlateDecode");
        using var engine = Open(file);
        var time = Stopwatch.StartNew();
        Assert.Throws<PageRefusedException>(() => engine.Render(0, 0.25));
        Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}");
        Assert.True(PageRefusedException.Refuses(engine.VerdictOf(0))); // too slow here; one MuPDF can't allocate is refused as Failed
    }

    [Fact]
    public void APageMuPdfCantFullyReadInItsCheckIsDrawnAsBefore()
    {
        // Any other failure (a page or picture MuPDF reads only in part) isn't a cost: the app draws what MuPDF can, as
        // it did without page checks.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-fail"]) { Limit = Limit };
        using var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        engine.Render(0, 0.5);
        Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        Assert.Contains("Visit notes", engine.GetText(0).Text);
    }

    [Theory]
    [InlineData(false, 100L * 100, 0L, 0L, false)]                  // a damaged picture: drawn here
    [InlineData(true, 100L * 100, 0L, 0L, false)]                   // MuPDF giving up on a small one: drawn here
    [InlineData(true, 30_000L * 30_000, 0L, 0L, true)]              // MuPDF giving up on a picture past half the process's memory
    [InlineData(false, 0L, 100L << 20, 1200L << 20, true)]          // the process's memory spent past half during the check
    [InlineData(false, 0L, 1800L << 20, 1800L << 20, false)]        // spent before it, not by this page
    public void OnlyRunningOutOfMemoryRefusesAPage(bool mupdf, long largestPixels, long peakBefore, long peakAfter, bool refused)
    {
        var ex = mupdf ? (Exception)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MuPDFException)) : new InvalidOperationException("Damaged.");
        Assert.Equal(refused, PageChecks.OutOfResources(ex, largestPixels, peakBefore, peakAfter, 2048L << 20));
    }

    [Fact]
    public void WithoutACheckProcessPagesDrawAsBeforeAndAreCheckedOnceOneStarts()
    {
        // No check process starts (the program is missing, or something holds up its start past ConnectMs): pages draw
        // as before rather than none at all (fail open), nothing about them is kept, and a start is tried again after a
        // pause that grows with each failure, not on every page meanwhile.
        using var plan = new PageCheckPlan(Path.Combine(AppContext.BaseDirectory, "no-such-program.exe"), []) { Limit = Limit, RetryAfter = TimeSpan.FromMilliseconds(500) };
        using var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        for (var page = 0; page < 3; page++) engine.Render(page, 0.25);
        Assert.Contains("Hidden", engine.GetText(1).Text);
        for (var i = 0; i < 5; i++) engine.Render(0, 0.25);
        Assert.Equal(PageVerdict.Unknown, engine.VerdictOf(0));
        Assert.Equal(1, plan.StartFailures);

        // The program is there again: once the pause is over, the pages are checked.
        plan.Exe = CheckExe;
        Thread.Sleep(TimeSpan.FromMilliseconds(600));
        engine.Render(0, 0.25);
        Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        Assert.Equal(0, plan.StartFailures);
    }

    [Fact]
    public async Task AProcessThatFailsToStartLeavesItsPageToTheOneThatWorks()
    {
        // One check process works (on a page that takes a second or two); the second one to start fails. The page it
        // took waits for the one that works instead of running unchecked, and so does what is asked meanwhile.
        var file = ThreePages(Zlib(Drawn, 200L << 20), "/Filter /FlateDecode");
        var doc = new CheckedDocument(file, null, InputFileTypes.PDF, 3);
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = TimeSpan.FromSeconds(20) };
        try
        {
            var slow = plan.Ask(doc, 1);
            var since = Stopwatch.StartNew();
            while (plan.Pids.Count == 0 && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(5);
            plan.Exe = Path.Combine(AppContext.BaseDirectory, "no-such-program.exe");
            var first = plan.Ask(doc, 0);
            while (plan.StartFailures == 0 && !first.Done.IsCompleted && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(5);
            var second = plan.Ask(doc, 2);
            await Task.WhenAll(slow.Done, first.Done, second.Done).WaitAsync(Timing.Limit(TimeSpan.FromSeconds(30)));
            Assert.Equal(PageVerdict.Fine, slow.Result);
            Assert.Equal(PageVerdict.Fine, first.Result);
            Assert.Equal(PageVerdict.Fine, second.Result);
            Assert.Single(plan.Pids);
        }
        finally
        {
            plan.Forget(doc);
        }
    }

    [Fact]
    public void ACheckDrawsThePictureItsRenderWaitsForAndTheNextPagesAhead()
    {
        // The whole page at the render's scale comes from the check process, as this process draws it: the display list
        // is made once, there. The next two pages are drawn ahead at that scale, one in each process.
        var file = ThreePages(Drawn, "");
        using var engine = Open(file);
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        foreach (var page in new[] { 0, 1, 2 })
            Assert.Equal(plain.Render(page, 1.5).Pixels, engine.Render(page, 1.5).Pixels);
        Assert.Equal(0, engine.LoadedCounts().Render.Lists);
        Assert.Equal(3, _plan.ChecksRun);

        // Drawn here: a checked page at another scale, a part of a page, a page without its comments.
        Assert.Equal(plain.Render(0, 0.5).Pixels, engine.Render(0, 0.5).Pixels);
        Assert.Equal(1, engine.LoadedCounts().Render.Lists);
        using var other = Open(file);
        var part = new RectD(10, 20, 300, 200);
        Assert.Equal(plain.Render(1, 1.5, part).Pixels, other.Render(1, 1.5, part).Pixels);
        Assert.Equal(plain.Render(2, 1.5, annotations: false).Pixels, other.Render(2, 1.5, annotations: false).Pixels);
        Assert.Equal(2, other.LoadedCounts().Render.Lists);
    }

    [Fact]
    public void APageAskedAheadIsDrawnAtTheScaleTheViewGivesIt()
    {
        // A letter page, then a sheet four times its width: the view draws the sheet smaller (its pixels capped), and so
        // does the check that draws it ahead.
        var file = Core2Pdf.Build([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 2592 1728] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>",
            Core2Pdf.Stream("BT /F1 18 Tf 72 700 Td (Visit notes) Tj ET"),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        ]);
        using var engine = Open(file);
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        var view = new ViewScale(1.5, 2_000_000);
        Assert.Equal(1.5, view.For(engine.GetPage(0)));
        Assert.True(view.For(engine.GetPage(1)) < 0.7);
        engine.Render(0, view);
        var since = Stopwatch.StartNew();
        while (_plan.ChecksRun < 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
        Thread.Sleep(300); // both sent and answered: what they draw can't change any more
        Assert.Equal(plain.Render(1, view.For(plain.GetPage(1))).Pixels, engine.Render(1, view).Pixels);
        Assert.Equal(0, engine.LoadedCounts().Render.Lists);
    }

    [Fact]
    public void TheViewerAsksAtOnceForAPageItsCheckDraws()
    {
        // A page not checked yet, at a size the check draws: no quick preview first (its full render here would make the
        // display list again). Once decided, or too large a picture, or with no checks, the preview comes first as before.
        using var engine = Open(ThreePages(Drawn, ""));
        Assert.True(engine.CheckDraws(0, 1.5));
        var tooLarge = Math.Sqrt(PageChecks.MaxPicturePixels / (612.0 * 792)) * 1.01;
        Assert.False(engine.CheckDraws(0, tooLarge));
        engine.Render(0, 1.5);
        Assert.False(engine.CheckDraws(0, 1.5));
        using var plain = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        Assert.False(plain.CheckDraws(0, 1.5));
    }

    [Fact]
    public void TheChecksPictureIsTheScreenRenderToo()
    {
        // The check's 24-bit picture comes over the pipe into the view's 32-bit form: the same pixels, opaque, and the
        // page isn't drawn here as well.
        var file = ThreePages(Drawn, "");
        using var engine = Open(file);
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        using var screen = engine.RenderScreen(0, 1.5);
        Assert.Equal(0, engine.LoadedCounts().Render.Lists);
        var px = screen.Span;
        for (var i = 3; i < px.Length; i += 4) Assert.Equal(255, px[i]);
        Assert.Equal(plain.Render(0, 1.5).Pixels, screen.ToBgr().Pixels);
    }

    [Fact]
    public void APictureOfAnotherSizeThanAskedIsNeverShown()
    {
        // A check process reads an untrusted file: a picture it wasn't asked for is never shown, and the process is ended
        // (what it sends next can't be trusted). The picture is only a shortcut: the page's verdict came before it, so the
        // page is drawn here as it would have been without it.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-wrong-picture"]) { Limit = Limit };
        var file = ThreePages(Drawn, "");
        using var engine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        Assert.Equal(plain.Render(0, 1.5).Pixels, engine.Render(0, 1.5).Pixels);
        Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        Assert.Equal(1, engine.LoadedCounts().Render.Lists);
        Assert.Contains(plan.Pids, Exited);
        // Checked small, with no picture to send, a page reads.
        using var reader = PdfEngine.Open(file, InputFileTypes.PDF, null);
        reader.CheckPlan = plan;
        Assert.Contains("Visit notes", reader.GetText(2).Text);
    }

    /// <summary><paramref name="count"/> pages that each draw "Visit notes".</summary>
    private static byte[] Pages(int count) => Core2Pdf.Build([
        "<< /Type /Catalog /Pages 2 0 R >>",
        $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(0, count).Select(i => $"{5 + i} 0 R"))}] /Count {count} >>",
        Core2Pdf.Stream("BT /F1 18 Tf 72 700 Td (Visit notes) Tj ET"),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        .. Enumerable.Range(0, count).Select(_ => "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 3 0 R /Resources << /Font << /F1 4 0 R >> >> >>"),
    ]);

    [Fact]
    public void AFinePageWhosePictureCantBeDrawnInTimeIsDrawnHereAndPreviewsComeBack()
    {
        // The picture is drawn after the verdict is sent, so its time never counts against the limit: a fine page stays
        // fine. A render waits for it only so long, then draws the page here; and the viewer asks for quick previews
        // again, since this document's pictures don't come in time.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-slow-picture"]) { Limit = Limit };
        var file = ThreePages(Drawn, "");
        using var engine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        using var plain = PdfEngine.Open(file, InputFileTypes.PDF, null);
        Assert.True(engine.CheckDraws(0, 1.5));
        var time = Stopwatch.StartNew();
        Assert.Equal(plain.Render(0, 1.5).Pixels, engine.Render(0, 1.5).Pixels);
        Assert.True(time.Elapsed < Timing.Limit(Slack + PageChecks.PictureLimit + TimeSpan.FromSeconds(1)), $"{time.Elapsed}");
        Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        Assert.False(engine.CheckDraws(1, 1.5));
        Assert.False(engine.CheckDraws(2, 1.5));
    }

    [Fact]
    public async Task TwoPagesOnScreenKeepTheirPicturesWhileTheirRendersWait()
    {
        // Each render asks two pages ahead with pictures; the pictures kept for pages no one waits for are few, but a
        // picture a render waits for is never let go of.
        using var plan = new PageCheckPlan(CheckExe, ["page-check-slow"]) { Limit = Limit };
        using var engine = PdfEngine.Open(Pages(8), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        var top = Task.Run(() => engine.Render(0, 1.5));
        Thread.Sleep(100);
        var bottom = Task.Run(() => engine.Render(5, 1.5));
        await Task.WhenAll(top, bottom).WaitAsync(Timing.Limit(Limit + Slack + Slack));
        Assert.Equal(0, engine.LoadedCounts().Render.Lists);
    }

    [Fact]
    public async Task APictureLetGoOfBeforeItsCheckIsSentIsNotDrawn()
    {
        // The process is busy with one page; the next is let go of its picture while still queued: the check process
        // isn't asked for it (some 25 MB drawn and sent for nothing).
        var file = ThreePages(Drawn, "");
        var doc = new CheckedDocument(file, null, InputFileTypes.PDF, 3, [.. Enumerable.Repeat(new PageGeometry(0, 0, 612, 792), 3)]);
        using var plan = new PageCheckPlan(CheckExe, ["page-check-slow"]) { Limit = Limit, Workers = 1 };
        try
        {
            var busy = plan.Ask(doc, 0);
            var queued = plan.Ask(doc, 1, picture: 1.5);
            Assert.Equal(1.5, queued.PictureScale);
            plan.DropPicture(queued);
            Assert.Equal(0, queued.PictureScale);
            await Task.WhenAll(busy.Done, queued.Done).WaitAsync(Timing.Limit(Limit + Slack));
            Assert.Equal(PageVerdict.Fine, queued.Result);
            Assert.Null(queued.TakePicture(1.5));
        }
        finally
        {
            plan.Forget(doc);
        }
    }

    [Fact]
    public void ThePreviewIsSkippedOnlyForAPictureStillComing()
    {
        // Page 2's picture, drawn ahead and let go of for newer ones (three are kept, two pages asked ahead), is not
        // coming: the viewer shows its preview first.
        using var engine = Open(Pages(8));
        engine.Render(0, 1.5);
        var since = Stopwatch.StartNew();
        while (_plan.ChecksRun < 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(10);
        Thread.Sleep(300); // their answers in
        engine.Render(5, 1.5);
        Assert.False(engine.CheckDraws(1, 1.5));
        Assert.True(engine.CheckDraws(2, 1.5));
    }

    [Fact]
    public async Task ARenderOfADocumentClosedMeanwhileNeverReturnsItsPicture()
    {
        using var plan = new PageCheckPlan(CheckExe, ["page-check-slow"]) { Limit = Limit };
        var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        var render = Task.Run(() => engine.Render(0, 1.5));
        Thread.Sleep(150);
        engine.Dispose();
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => render);
    }

    [Fact]
    public void APageTheLimitRefusedDrawnSmoothIsRefusedStill()
    {
        // The limit stands for what drawing the page costs here, smoothed: a page that takes some one and a half to three
        // times the limit drawn so is refused, however much faster MuPDF would draw it without anti-aliasing. One path of
        // 100,000 edges, each across the whole page: it takes some 15 times as long smoothed as without.
        var zigzag = new StringBuilder("0 0 m ");
        for (var i = 1; i <= 100_000; i++) zigzag.Append(FormattableString.Invariant($"{i * 612.0 / 100_000:0.####} {(i % 2 == 0 ? 0 : 792)} l "));
        zigzag.Append("f");
        var file = ThreePages(Zlib(Encoding.ASCII.GetBytes(zigzag.ToString()), 0), "/Filter /FlateDecode");
        var small = 64 / 792.0; // as the check draws it

        // Both drawings timed here by this thread's processor time, best of two each, taken in turn: the full run's load
        // stretches neither (the wall clock once made the limit four times what the check took), and only lengthens the
        // check's wait, towards a refusal. The limit sits between them (their geometric mean, some four times each): a
        // check drawn smoothed is refused, one drawn without smoothing would pass it.
        var (smoothed, unsmoothed) = (TimeSpan.MaxValue, TimeSpan.MaxValue);
        for (var i = 0; i < 2; i++)
        {
            smoothed = Min(smoothed, DrawTime(file, small, smooth: true));
            unsmoothed = Min(unsmoothed, DrawTime(file, small, smooth: false));
        }
        var about = $"{smoothed.TotalMilliseconds:0} ms smoothed, {unsmoothed.TotalMilliseconds:0} ms without";
        Assert.True(smoothed > unsmoothed * 6, $"The page no longer tells them apart: {about}.");
        var limit = TimeSpan.FromTicks((long)Math.Sqrt((double)smoothed.Ticks * unsmoothed.Ticks));
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = limit, Workers = 1 };
        using var engine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        Assert.Contains("Visit notes", engine.GetText(0).Text); // the process started and the document open
        var checking = Stopwatch.StartNew();
        var refused = Record.Exception(() => engine.GetText(1));
        Assert.True(refused is PageRefusedException { TooSlow: true }, $"{about}, limit {limit.TotalMilliseconds:0} ms: {checking.Elapsed.TotalMilliseconds:0} ms to {refused?.GetType().Name ?? "fine"}");
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>This thread's processor time to draw page 2 of <paramref name="file"/>, with or without anti-aliasing (MuPDF's own default: smoothed).</summary>
    private static TimeSpan DrawTime(byte[] file, double scale, bool smooth)
    {
        using var context = new MuPDFContext();
        if (!smooth) (context.GraphicsAntiAliasing, context.TextAntiAliasing) = (0, 0);
        using var document = new MuPDFDocument(context, file, InputFileTypes.PDF);
        var clock = new ThreadClock.Stopwatch();
        clock.Start();
        document.Render(1, scale, PixelFormats.RGB);
        return clock.Elapsed;
    }

    [Fact]
    public void ACheckProcessStartedWithTheAppTakesTheFirstPage()
    {
        // Started before any document is open (as the window is made): the first page is checked in it, not in one started then.
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = Limit, Workers = 1 };
        plan.Prestart();
        var since = Stopwatch.StartNew();
        while (plan.Pids.Count == 0 && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(10);
        var pid = Assert.Single(plan.Pids);
        Thread.Sleep(500); // connected
        plan.Prestart(); // one runs: no other
        using var engine = PdfEngine.Open(ThreePages(Drawn, ""), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        engine.GetText(0);
        Assert.Equal(PageVerdict.Fine, engine.VerdictOf(0));
        Assert.Equal(pid, Assert.Single(plan.Pids));
        Assert.False(Exited(pid));
    }

    [Fact]
    public void AWaitGivenUpLeavesTheCheckGoingAndItsVerdictKept()
    {
        using var engine = Open(Bomb("1 MB"));
        var time = Stopwatch.StartNew();
        using (var cancel = Timing.CancelAfter(TimeSpan.FromMilliseconds(300)))
            Assert.ThrowsAny<OperationCanceledException>(() => engine.Render(1, 0.5, cancel: cancel.Token));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(2), $"{time.Elapsed}");
        Assert.Throws<PageRefusedException>(() => engine.Render(1, 0.5));
        Assert.True(time.Elapsed < Timing.Limit(Limit + Slack), $"{time.Elapsed}: the check began again");
    }

    [Fact]
    public void APageAskedAheadIsWithdrawnWithThePageItWasAskedFor()
    {
        // Scrolling fast: page 2's render is given up on while its check runs. Page 3, asked ahead of it, isn't checked
        // after it: nobody is looking at either any more.
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = Limit, Workers = 1 };
        using var engine = PdfEngine.Open(Bomb("1 MB"), InputFileTypes.PDF, null);
        engine.CheckPlan = plan;
        using (var cancel = Timing.CancelAfter(TimeSpan.FromMilliseconds(300)))
            Assert.ThrowsAny<OperationCanceledException>(() => engine.Render(1, 0.5, cancel: cancel.Token));
        Thread.Sleep(Limit + TimeSpan.FromSeconds(2)); // page 2's check runs out its limit; page 3 left queued would begin after it
        Assert.Equal(1, plan.ChecksRun);
        Assert.Throws<PageRefusedException>(() => engine.Render(1, 0.5)); // its own check went on, and is kept

        // Page 3 is checked when it is asked for.
        engine.Render(2, 0.5);
        Assert.Equal(2, plan.ChecksRun);
    }

    [Fact]
    public void ClosingADocumentOpenedInPlaceLetsTheCheckProcessGoOfItsFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"inkvolt-check-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, ThreePages(Drawn, ""));
        try
        {
            using (var engine = PdfEngine.OpenFile(path, InputFileTypes.PDF, null))
            {
                engine.CheckPlan = _plan;
                // Every page drawn, so no check of it is under way (one would be ended with the document, as below).
                for (var page = 0; page < 3; page++)
                {
                    engine.Render(page, 0.25);
                    Assert.Equal(PageVerdict.Fine, engine.VerdictOf(page));
                }
            }
            File.Delete(path); // the check process (still running, for the next document) has let go of it
            Assert.Contains(_plan.Pids, pid => !Exited(pid));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ADocumentClosedWhileItsCheckProcessStartsIsNeverOpenedThere()
    {
        // The document is closed (and its file may be saved over) after the process started but before it was known
        // to the link: closing found nothing to end, and the process then opened the file and checked the page.
        var path = Path.Combine(Path.GetTempPath(), $"inkvolt-check-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, ThreePages(Drawn, ""));
        var doc = new CheckedDocument(null, path, InputFileTypes.PDF, 3);
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = Limit };
        plan.TestAfterStart = () => plan.Forget(doc);
        try
        {
            var request = plan.Ask(doc, 0);
            await request.Done.WaitAsync(Timing.Limit(Limit + Slack));
            Assert.Equal(PageVerdict.Unchecked, request.Result);
            var pid = Assert.Single(plan.Pids);
            Assert.True(Exited(pid), "the process started meanwhile goes on");
            File.Delete(path); // nothing holds it
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ADocumentClosedJustBeforeItsOpenIsWithdrawnAndTheProcessGoesOn()
    {
        // The process is running (it checked another document); the next document is closed between its check being
        // taken and its bytes being copied for the process. Nothing was sent: the check is withdrawn, the process kept.
        using var plan = new PageCheckPlan(CheckExe, []) { Limit = Limit };
        var first = new CheckedDocument(ThreePages(Drawn, ""), null, InputFileTypes.PDF, 3);
        var closed = new CheckedDocument(ThreePages(Drawn, ""), null, InputFileTypes.PDF, 3);
        try
        {
            var request = plan.Ask(first, 0);
            await request.Done.WaitAsync(Timing.Limit(Limit + Slack));
            Assert.Equal(PageVerdict.Fine, request.Result);
            plan.TestBeforeOpen = doc =>
            {
                if (doc == closed) plan.Forget(doc);
            };
            request = plan.Ask(closed, 0);
            await request.Done.WaitAsync(Timing.Limit(Limit + Slack));
            Assert.Equal(PageVerdict.Unchecked, request.Result);
            var pid = Assert.Single(plan.Pids);
            Assert.False(Exited(pid));
            request = plan.Ask(first, 1);
            await request.Done.WaitAsync(Timing.Limit(Limit + Slack));
            Assert.Equal(PageVerdict.Fine, request.Result);
            Assert.Single(plan.Pids);
        }
        finally
        {
            plan.Forget(first);
        }
    }

    [Fact]
    public async Task APreviewWaitsForTheCheckProcessRunningAndStartsNoOther()
    {
        // The start page's previews are drawn while a document's page may be in its check: they wait for that process
        // rather than start a second (some 50 MB and a second of processor time).
        var path = Path.Combine(Path.GetTempPath(), $"inkvolt-check-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, ThreePages(Drawn, ""));
        using var app = PageChecks.UseForTests(_plan);
        try
        {
            using var busy = Open(Core2Pdf.Build([
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>",
                Core2Pdf.Stream(Encoding.Latin1.GetString(TwiceTo4Gb.Value), "/Filter [/FlateDecode /FlateDecode]"),
            ]));
            var refused = Task.Run(() => Assert.Throws<PageRefusedException>(() => busy.Render(0, 0.5)));
            var since = Stopwatch.StartNew();
            while (_plan.ChecksRun < 1 && since.Elapsed < Timing.Limit(Slack)) Thread.Sleep(10);
            using (var preview = PdfEngine.OpenPreview(path)!)
            {
                var drawn = Task.Run(() => preview.Render(0, 0.1));
                Thread.Sleep(500);
                Assert.Single(_plan.Pids);
                Assert.False(drawn.IsCompleted);
                await refused;
                await drawn.WaitAsync(Timing.Limit(Limit + Slack));
                Assert.Equal(PageVerdict.Fine, preview.VerdictOf(0));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EnginesThatDrawNothingCheckNothingAndThumbnailsShareOneProcess()
    {
        var paths = Enumerable.Range(0, 3).Select(_ => Path.Combine(Path.GetTempPath(), $"inkvolt-check-{Guid.NewGuid():N}.pdf")).ToList();
        foreach (var path in paths) File.WriteAllBytes(path, ThreePages(Drawn, ""));
        using var app = PageChecks.UseForTests(_plan);
        try
        {
            // Opened for a page's size (Batch's largest page) or to try a password: nothing is drawn, nothing checked.
            using (var preview = PdfEngine.OpenPreview(paths[0])!) Assert.Equal(612, preview.GetPage(2).Width);
            using (PdfEngine.Open(File.ReadAllBytes(paths[0]), InputFileTypes.PDF, null)) { }
            Thread.Sleep(500);
            Assert.Empty(_plan.Pids);

            // The recent files' thumbnails: each first page checked in the same process, nothing ahead of it, each file let go.
            foreach (var path in paths)
            {
                using (var preview = PdfEngine.OpenPreview(path)!)
                {
                    preview.Render(0, 0.1);
                    Assert.Equal(PageVerdict.Fine, preview.VerdictOf(0));
                }
                File.Delete(path);
            }
            var pid = Assert.Single(_plan.Pids);
            Assert.False(Exited(pid));

            Assert.Equal(3, _plan.ChecksRun);

            // A document the user opens has its first page checked as it opens, before anything is drawn.
            using var session = DocumentSession.FromBytes(ThreePages(Drawn, ""), "opened.pdf");
            var since = Stopwatch.StartNew();
            while (_plan.ChecksRun == 3 && since.Elapsed < Timing.Limit(Limit + Slack)) Thread.Sleep(20);
            Assert.Equal(4, _plan.ChecksRun);
        }
        finally
        {
            foreach (var path in paths)
                if (File.Exists(path)) File.Delete(path);
        }
    }

    private static bool Exited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
