using MuPDFCore;
using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

public class EngineTests
{
    /// <summary>
    /// The Mac's pre-release review, checked here: MuPDF opens an EPUB, CBZ or XPS with no cookie, allocating each zip entry
    /// at the size its directory says and laying an EPUB out whole, so a zip bomb's entry was inflated whole. An entry that
    /// says it unpacks to more than a gigabyte is refused before MuPDF reads the file; an ordinary comic book opens.
    /// </summary>
    [Fact]
    public void AZipEntryClaimingGigabytesIsRefusedBeforeMuPdfReadsIt()
    {
        static byte[] Zip(params (string Name, byte[] Data)[] entries)
        {
            using var memory = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(memory, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                foreach (var (name, data) in entries)
                    using (var s = zip.CreateEntry(name).Open()) s.Write(data);
            return memory.ToArray();
        }
        // The uncompressed size of entry `name`, in its local header (offset 22) and the central directory (offset 24).
        static void Claim(byte[] zip, string name, uint size)
        {
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
            foreach (var (signature, nameAt, lengthAt, sizeAt) in new[] { (0x04034B50u, 30, 26, 22), (0x02014B50u, 46, 28, 24) })
                for (var i = 0; i + nameAt + nameBytes.Length <= zip.Length; i++)
                    if (BitConverter.ToUInt32(zip, i) == signature && BitConverter.ToUInt16(zip, i + lengthAt) == nameBytes.Length
                        && zip.AsSpan(i + nameAt, nameBytes.Length).SequenceEqual(nameBytes))
                        BitConverter.TryWriteBytes(zip.AsSpan(i + sizeAt), size);
        }
        var red = TestImages.Png(40, 20, (_, _) => (220, 20, 20, 255));
        using (var comic = PdfEngine.Open(Zip(("001.png", red), ("002.png", red)), InputFileTypes.CBZ, null))
            Assert.Equal(2, comic.PageCount);

        var container = """<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="book.opf" media-type="application/oebps-package+xml"/></rootfiles></container>"""u8.ToArray();
        var bomb = Zip(("mimetype", "application/epub+zip"u8.ToArray()), ("META-INF/container.xml", container));
        Claim(bomb, "META-INF/container.xml", 2_000_000_000);
        Assert.Throws<InsufficientMemoryException>(() => PdfEngine.Open(bomb, InputFileTypes.EPUB, null));
        var path = Path.Combine(Path.GetTempPath(), $"inkvolt-bomb-{Guid.NewGuid():N}.epub");
        File.WriteAllBytes(path, bomb);
        try
        {
            Assert.Throws<InsufficientMemoryException>(() => PdfEngine.OpenFile(path, InputFileTypes.EPUB, null));
            Assert.Throws<InsufficientMemoryException>(() => PdfEngine.OpenPreview(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AFileMuPdfCantOpenDoesntCrashTheProcessLater()
    {
        // MuPDFCore's document constructor throws after the object exists; its finalizer used to throw (and end the
        // process) once the context was gone. Every opener now lets it finalize while the context still lives.
        var junk = "%PDF-1.7\nthis is not a pdf at all"u8.ToArray();
        Assert.ThrowsAny<Exception>(() => PdfEngine.Open(junk, InputFileTypes.PDF, null).Dispose());
        Assert.False(PdfSecurity.NeedsOpenPassword(junk));
        Assert.Throws<InvalidOperationException>(() => ImageImport.ImagesToPdf([(junk, "x.png")]));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void RunningOutOfMemoryWhileOpeningLeavesTheDocumentUnusableNotTheProcess()
    {
        using var ctx = new MuPDFContext();
        var ex = Assert.Throws<InsufficientMemoryException>(() => PdfEngine.NewDocument(ctx, () => throw new OutOfMemoryException()));
        Assert.IsType<OutOfMemoryException>(ex.InnerException);
    }

    [Fact]
    public void RendersPageAtScale()
    {
        using var engine = PdfEngine.Open(TestPdf.Make(2), InputFileTypes.PDF, null);
        Assert.Equal(2, engine.PageCount);
        var g = engine.GetPage(0);
        Assert.Equal(612, g.Width, 0.5);
        Assert.Equal(792, g.Height, 0.5);

        var img = engine.Render(0, 0.5);
        Assert.Equal(306, img.Width, 1.0);
        Assert.Equal(396, img.Height, 1.0);
        Assert.Equal(img.Width * img.Height * 3, img.Pixels.Length);
        Assert.Equal(255, img.Pixels[0]); // white background at the corner
        Assert.Contains(img.Pixels, b => b < 64); // some dark text pixels
    }

    [Theory]
    [InlineData(0.5, false)] // one piece
    [InlineData(2.0, false)] // in strips
    [InlineData(2.0, true)]
    public void AScreenRenderIsTheRenderIn32BitsAndOpaque(double scale, bool region)
    {
        // The view draws 32-bit renders as WPF's premultiplied BGRA: the page must be opaque everywhere, a half-transparent
        // fill and a picture with a soft mask included (MuPDF's own 32-bit render leaves the paper transparent), and the
        // same pixels as the 24-bit render.
        var file = Core2Pdf.Build([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> /ExtGState << /G1 6 0 R >> /XObject << /Im1 7 0 R >> >> >>",
            Core2Pdf.Stream("BT /F1 18 Tf 72 700 Td (Visit notes) Tj ET q /G1 gs 1 0 0 rg 100 300 300 200 re f Q q 200 0 0 100 300 450 cm /Im1 Do Q"),
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Type /ExtGState /ca 0.4 >>",
            Core2Pdf.Stream("\x00\x80\xff\x40\x40\x40\xff\x00\x00\x00\x00\xff", "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask 8 0 R"),
            Core2Pdf.Stream("\x00\x80\xc0\xff", "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8"),
        ]);
        using var engine = PdfEngine.Open(file, InputFileTypes.PDF, null);
        RectD? area = region ? new RectD(50.3, 250.7, 400.1, 300.9) : null;
        var bgr = engine.Render(0, scale, area);
        using var screen = engine.RenderScreen(0, scale, area);
        Assert.Equal((bgr.Width, bgr.Height), (screen.Width, screen.Height));
        Assert.Equal(screen.Width * 4, screen.Stride);
        var px = screen.Span;
        for (var i = 3; i < px.Length; i += 4) Assert.Equal(255, px[i]);
        Assert.True(bgr.Pixels.AsSpan().SequenceEqual(screen.ToBgr().Pixels));
        Assert.Contains(bgr.Pixels, b => b is > 64 and < 192); // the half-transparent red and the picture drew
    }

    [Fact]
    public void RendersRegion()
    {
        using var engine = PdfEngine.Open(TestPdf.Make(1), InputFileTypes.PDF, null);
        var img = engine.Render(0, 2, new RectD(100, 100, 50, 25));
        Assert.Equal(100, img.Width, 1.0);
        Assert.Equal(50, img.Height, 1.0);
    }

    [Fact]
    public void ExtractsTextWithBoxesAndFinds()
    {
        using var engine = PdfEngine.Open(TestPdf.Make(3), InputFileTypes.PDF, null);
        var text = engine.GetText(1);
        Assert.Contains("Page 2 alpha", text.Text);

        var hits = text.Find("QUICK brown", matchCase: false, wholeWord: true);
        Assert.Single(hits);
        var rects = text.GetRects(hits[0].Start, hits[0].End);
        Assert.Single(rects);
        Assert.InRange(rects[0].X, 100, 125);  // "The " starts at x = 72pt, so "quick" sits near 112pt
        Assert.InRange(rects[0].Y, 110, 145);  // baseline at y = 140pt, top-down

        // Whitespace in the query spans line breaks.
        Assert.Single(text.Find("fox jumps", false, false));
        Assert.Empty(text.Find("QUICK", matchCase: true, false));
        Assert.Empty(text.Find("qui", false, wholeWord: true));

        var caret = text.HitTest(rects[0].X + 1, rects[0].CenterY);
        Assert.Equal(hits[0].Start, caret);
        var word = text.WordAt(caret + 1);
        Assert.Equal("quick", text.GetString(word.Start, word.End));
    }

    [Fact]
    public void DisposedEnginesLeaveNothingForTheFinalizer()
    {
        // MuPDFCore crashes the process from a finalizer if a page outlives its context.
        for (var i = 0; i < 3; i++)
        {
            using var engine = PdfEngine.Open(TestPdf.Make(4), InputFileTypes.PDF, null);
            engine.Render(1, 0.3);
            engine.GetText(2);
            engine.GetLinks(3);
            engine.GetOutline();
        }
        Assert.Throws<PasswordRequiredException>(() => PdfEngine.Open(TestPdf.Encrypted(2, "pw"), InputFileTypes.PDF, null));
        Assert.Throws<PasswordRequiredException>(() => PdfEngine.Open(TestPdf.Encrypted(2, "pw"), InputFileTypes.PDF, "wrong"));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void UnencryptedDocumentIgnoresPassword()
    {
        using var engine = PdfEngine.Open(TestPdf.Make(1), InputFileTypes.PDF, "whatever");
        Assert.False(engine.IsEncrypted);
    }
}
