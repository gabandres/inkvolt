using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InkvoltPdf.Core;
using MuPDFCore;
using PdfSharp.Pdf.IO;

namespace InkvoltPdf.Tests;

/// <summary>
/// What each kind of edit declares it changed (<see cref="DocumentChange"/>) against what it did: every view of the
/// document (<see cref="DocumentViews"/>) is read whole before and after the edit, and a view that differs must be one the
/// declared change refreshes (<see cref="ContentRefresh"/>), on the page it differs on. The views kept after an edit (the
/// pages' pictures, the panes) are kept on the strength of these declarations.
/// </summary>
public class DocumentChangeTests
{
    // ───────────────────────────── The views, read whole ─────────────────────────────

    private sealed record Views(
        string Layout,
        string[] Pictures,
        string[] Text,
        string Fields,
        string FormDesign,
        string Comments,
        string Outline,
        string Labels,
        string Layers,
        string Metadata);

    private static readonly JsonSerializerOptions Json = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private static string S(Func<object?> read)
    {
        try
        {
            return JsonSerializer.Serialize(read(), Json);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return "unreadable: " + ex.GetType().Name;
        }
    }

    private static Views Read(byte[] data)
    {
        using var engine = PdfEngine.Open(data, InputFileTypes.PDF, null);
        var n = engine.PageCount;
        int[] rotations;
        using (var doc = PdfObj.Read(data, null, PdfDocumentOpenMode.Import))
            rotations = [.. Enumerable.Range(0, doc.PageCount).Select(i => doc.Pages[i].Rotate)];
        var layout = S(() => new { n, sizes = Enumerable.Range(0, n).Select(i => engine.GetPage(i)).ToList(), rotations });
        var pictures = Enumerable.Range(0, n).Select(i => Convert.ToHexString(SHA256.HashData(engine.Render(i, 0.3).Pixels))).ToArray();
        var text = Enumerable.Range(0, n).Select(i => engine.GetText(i).Text).ToArray();
        var marks = Annotations.ReadPages(data, null, (_, ex) => throw ex);
        return new Views(
            layout,
            pictures,
            text,
            S(() => new { widgets = FormEditor.Read(data, null), stamps = TextStamps.Read(data, null) }),
            S(() => FormDesign.Read(data, null)),
            S(() => marks),
            S(() => new { bookmarks = Bookmarks.Read(data, null), engine = engine.GetOutline() }),
            S(() => DocumentFeatures.PageLabels(data, null)),
            S(() => new { list = Layers.List(data, null), order = Layers.ReadOrder(data, null) }),
            S(() =>
            {
                var m = PageEditor.ReadMetadata(data, null);
                return new { m.Title, m.Author, m.Subject, m.Keywords, prefs = DocumentFeatures.ReadViewerPrefs(data, null), lang = SpellChecker.DocumentLanguage(data, null) };
            }));
    }

    /// <summary>
    /// Runs <paramref name="edit"/> on <paramref name="data"/> and fails for every view that changed outside what its
    /// declared change refreshes. Returns the edited bytes (an edit that changed nothing is a broken case, so it fails).
    /// </summary>
    private static byte[] Check(string name, byte[] data, Func<byte[], Edited> edit)
    {
        var before = Read(data);
        var edited = edit(data);
        Assert.False(ReferenceEquals(edited.Data, data), $"{name}: the edit changed nothing");
        var after = Read(edited.Data);
        var refresh = ContentRefresh.For(edited.Change);
        var missed = new List<string>();

        void Whole(string view, DocumentViews flag, string a, string b)
        {
            if (a != b && !refresh.Has(flag)) missed.Add(view);
        }
        Whole("layout", DocumentViews.PageLayout, before.Layout, after.Layout);
        if (before.Layout == after.Layout)
            for (var p = 0; p < before.Pictures.Length; p++)
            {
                if (before.Pictures[p] != after.Pictures[p] && !(refresh.Has(DocumentViews.PagePictures) && refresh.Touches(p))) missed.Add($"picture of page {p + 1}");
                if (before.Text[p] != after.Text[p] && !(refresh.Has(DocumentViews.PageText) && refresh.Touches(p))) missed.Add($"text of page {p + 1}");
            }
        Whole("fields", DocumentViews.Fields, before.Fields, after.Fields);
        Whole("Prepare Form's fields", DocumentViews.FormDesign, before.FormDesign, after.FormDesign);
        Whole("comments", DocumentViews.Comments, before.Comments, after.Comments);
        Whole("outline", DocumentViews.Outline, before.Outline, after.Outline);
        Whole("labels", DocumentViews.Labels, before.Labels, after.Labels);
        Whole("layers", DocumentViews.Layers, before.Layers, after.Layers);
        Whole("metadata", DocumentViews.Metadata, before.Metadata, after.Metadata);
        Assert.True(missed.Count == 0, $"{name} declared {edited.Change}, but changed: {string.Join(", ", missed)}");
        return edited.Data;
    }

    // ───────────────────────────── Documents ─────────────────────────────

    /// <summary>
    /// Five pages with an outline, links and a text field on page 1, a radio group on pages 2 and 3 (Core1TestPdf), a note
    /// on page 4, Fill &amp; Sign text on page 5, page labels and an attachment.
    /// </summary>
    private static byte[] Rich()
    {
        var data = Core1TestPdf.Navigation();
        data = Annotations.AddNote(data, null, 3, 100, 600, "A note", "Ana");
        data = TextStamps.Put(data, null, 4, new RectD(100, 100, 200, 20), StampKind.Text, "Ana Ruiz", 12);
        data = PageLabels.Write(data, null, [0, 1], new PageLabelStyle(PageNumbering.LowerRoman, "", 1), restartAfter: true);
        return Attachments.Add(data, null, "notes.txt", "hello"u8.ToArray(), "Notes");
    }

    /// <summary>Two pages whose widgets are only in the pages' /Annots (/Fields empty), as the owner's government form: one on each page.</summary>
    private static byte[] OrphanWidgets() => Core2Pdf.Build([
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 5 0 R >> >> >> >>",
        "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [6 0 R] /Contents 8 0 R /Resources << /Font << /Helv 5 0 R >> >> >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [7 0 R] /Contents 9 0 R /Resources << /Font << /Helv 5 0 R >> >> >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (first) /Rect [72 600 300 620] /DA (/Helv 12 Tf 0 g) /F 4 /P 3 0 R >>",
        "<< /Type /Annot /Subtype /Widget /FT /Tx /T (second) /Rect [72 600 300 620] /DA (/Helv 12 Tf 0 g) /F 4 /P 4 0 R >>",
        Core2Pdf.Stream("BT /Helv 20 Tf 72 700 Td (Page one) Tj ET"),
        Core2Pdf.Stream("BT /Helv 20 Tf 72 700 Td (Page two) Tj ET"),
    ]);

    private static string IdOf(byte[] data, Func<AnnotationInfo, bool> which) => Annotations.Read(data, null).First(which).Id;

    // ───────────────────────────── The edits ─────────────────────────────

    [Fact]
    public void FieldValuesAreDeclaredOnTheWidgetsPages()
    {
        var data = Rich();
        var filled = Check("fill a text field", data, d => FormEditor.Fill(d, null, new Dictionary<string, string> { ["name"] = "Bob" }).Edited);
        Assert.Equal([0], FormEditor.Fill(data, null, new Dictionary<string, string> { ["name"] = "Bob" }).Change.Pages);
        filled = Check("choose a radio button", filled, d => FormEditor.Fill(d, null, new Dictionary<string, string> { ["color"] = "Blue" }).Edited);
        Check("reset the form", filled, d => new Edited(FormEditor.ResetForm(d, null), DocumentChange.FieldValues()));

        var orphans = OrphanWidgets();
        var second = Check("fill an orphan widget", orphans, d => FormEditor.Fill(d, null, new Dictionary<string, string> { ["second"] = "Two" }).Edited);
        // Widgets without an appearance of their own draw from the form's state, which the fill changed: theirs are said too.
        Assert.Equal([0, 1], FormEditor.Fill(orphans, null, new Dictionary<string, string> { ["second"] = "Two" }).Change.Pages);
        Check("fill both orphan widgets", second, d => FormEditor.Fill(d, null, new Dictionary<string, string> { ["first"] = "One", ["second"] = "2" }).Edited);
        // The same value again changes nothing, and says so.
        var same = FormEditor.Fill(second, null, new Dictionary<string, string> { ["second"] = "Two" });
        Assert.False(ContentRefresh.For(same.Change).Has(DocumentViews.PagePictures) && same.Change.Pages is null);
    }

    [Fact]
    public void FillAndSignItemsAreDeclaredOnTheirPage()
    {
        var data = Rich();
        var put = Check("add Fill & Sign text", data, d => new Edited(TextStamps.Put(d, null, 1, new RectD(100, 300, 150, 20), StampKind.Text, "Hola", 12), DocumentChange.Annotation(1)));
        var check = Check("add a check mark", put, d => new Edited(TextStamps.Put(d, null, 2, new RectD(100, 300, 14, 14), StampKind.Check, "", 12), DocumentChange.Annotation(2)));
        var id = TextStamps.Read(check, null).First(s => s.PageIndex == 1).Id;
        Check("edit Fill & Sign text", check, d => new Edited(TextStamps.Put(d, null, 1, new RectD(100, 300, 150, 20), StampKind.Text, "Adiós", 12, id), DocumentChange.Annotations(null)));
        Check("remove Fill & Sign text", check, d => new Edited(TextStamps.Remove(d, null, id), DocumentChange.Annotations(null)));
    }

    [Fact]
    public void CommentsAndDrawingsAreDeclaredOnTheirPage()
    {
        var data = Rich();
        var note = Check("add a note", data, d => new Edited(Annotations.AddNote(d, null, 2, 300, 300, "Look", "Ana"), DocumentChange.Annotation(2)));
        var ink = Check("draw", note, d => new Edited(Annotations.AddInk(d, null, 1, [[new(100, 300), new(150, 350)]], AnnotStyle.Pen(new AnnotColor(0, 0, 1), 3), "Ana"), DocumentChange.Annotation(1)));
        var inkId = IdOf(ink, a => a.PageIndex == 1 && a.Subtype.TrimStart('/') == "Ink");
        Check("move a drawing", ink, d => new Edited(Annotations.SetBounds(d, null, inkId, new RectD(300, 400, 60, 60)), DocumentChange.Annotation(1)));
        Check("move a note", ink, d => Annotations.MoveToEdit(d, null, IdOf(d, a => a.PageIndex == 2 && a.Contents == "Look"), 50, 50));
        Check("delete a drawing", ink, d => Annotations.DeleteEdit(d, null, inkId));
        Check("add a text box", ink, d => new Edited(Annotations.AddFreeText(d, null, 0, new RectD(300, 300, 120, 40), "Box", AnnotStyle.Pen(new AnnotColor(1, 0, 0), 1), "Ana"), DocumentChange.Annotation(0)));
        Check("highlight", ink, d => new Edited(Annotations.AddTextMarkup(d, null, 0, TextMarkupKind.Highlight, [new RectD(72, 72, 100, 20)], new AnnotColor(1, 1, 0), null, "Ana"),
            DocumentChange.Annotations([0])));
        var noteId = IdOf(ink, a => a.PageIndex == 2 && a.Contents == "Look");
        Check("edit a comment", ink, d => new Edited(Annotations.SetContents(d, null, noteId, "Look again"), DocumentChange.Annotations(null)));
        Check("reply", ink, d => new Edited(Annotations.AddReply(d, null, noteId, "Done", "Bea"), DocumentChange.Annotations(null)));
        Check("add a link", ink, d => new Edited(Links.Put(d, null, 4, new RectD(72, 300, 100, 20), "https://example.com/", -1), DocumentChange.Annotation(4)));
        Check("highlight Find's hits", ink, d => SearchMarks.Apply(d, null, [new HitToMark(1, [new RectD(72, 72, 80, 20)])], TextMarkupKind.Highlight, "Ana") is var r
            ? new Edited(r.Data, DocumentChange.Annotations([1])) : null!);
    }

    [Fact]
    public void DocumentPartsAreDeclaredOnNoPage()
    {
        var data = Rich();
        Check("edit bookmarks", data, d => new Edited(Bookmarks.SetOutline(d, null, [.. Bookmarks.Read(d, null), new Bookmark("End", 4)]), DocumentChange.Bookmarks));
        var labels = Check("number pages", data, d => new Edited(PageLabels.Write(d, null, [2, 3, 4], new PageLabelStyle(PageNumbering.Decimal, "A-", 1)), DocumentChange.PageLabels));
        Check("remove page numbers", labels, d => new Edited(PageLabels.Remove(d, null), DocumentChange.PageLabels));
        Check("write properties", data, d => new Edited(PageEditor.WriteMetadata(d, null, "Title", "Ana", "Subject", "k1, k2"), DocumentChange.Metadata));
        var attached = Check("attach", data, d => new Edited(Attachments.Add(d, null, "more.txt", "more"u8.ToArray()), DocumentChange.DocumentAttachments));
        var key = Attachments.List(attached, null).First(a => a.FileName == "more.txt").Key;
        Check("remove an attachment", attached, d => new Edited(Attachments.Remove(d, null, key), DocumentChange.AttachmentRemoved));
        Check("show a layer by default", Core2FeatureTests.LayeredPdf(), d => new Edited(Layers.SetDefaultVisibility(d, null, new Dictionary<int, bool> { [6] = true }), DocumentChange.Layers));
    }

    [Fact]
    public void PrepareFormsEditsAreDeclaredOnTheirPages()
    {
        var data = Rich();
        var added = Check("add a field", data, d =>
            FormDesign.AddEdit(d, null, [FormDesign.NewField(DesignFieldKind.Text, 3, new RectD(72, 200, 200, 20), [], "added")]));
        var fields = FormDesign.Read(added, null);
        var onFirst = fields.Where(f => f.PageIndex == 0).Select(f => f.Id).Reverse().ToList();
        if (onFirst.Count > 1) Check("tab order", added, d => new Edited(FormDesign.SetTabOrder(d, null, 0, onFirst), DocumentChange.FormFields([0])));
        var gone = fields.First(f => f.Name == "added").Id;
        Check("delete a field", added, d => new Edited(FormDesign.Delete(d, null, [gone]), DocumentChange.FormFields(null)));
    }

    /// <summary>The annotation with id <paramref name="id"/> also listed in page <paramref name="page"/>'s /Annots (a file that lists one on several pages).</summary>
    private static byte[] ListAlsoOn(byte[] data, string id, int page)
    {
        using var doc = PdfObj.Open(data, null, PdfDocumentOpenMode.Modify);
        var (_, annot) = Annotations.Find(doc, id)!.Value;
        PdfObj.Annots(doc, doc.Pages[page]).Elements.Add(annot.Reference!);
        return PdfObj.Save(doc);
    }

    /// <summary>Makes the annotation <paramref name="replyId"/> a reply (/IRT) to <paramref name="parentId"/>, wherever each is.</summary>
    private static byte[] ReplyTo(byte[] data, string replyId, string parentId)
    {
        using var doc = PdfObj.Open(data, null, PdfDocumentOpenMode.Modify);
        var (_, parent) = Annotations.Find(doc, parentId)!.Value;
        var (_, reply) = Annotations.Find(doc, replyId)!.Value;
        reply.Elements["/IRT"] = parent.Reference!;
        return PdfObj.Save(doc);
    }

    [Fact]
    public void EditsByIdDeclareEveryPageTheirAnnotationsAreOn()
    {
        var data = Rich();
        data = Annotations.AddInk(data, null, 1, [[new(100, 300), new(150, 350)]], AnnotStyle.Pen(new AnnotColor(0, 0, 1), 3), "Ana", "ink");
        data = Annotations.AddNote(data, null, 0, 300, 300, "On another page", "Bea", id: "far");
        // A reply drawn on another page than what it answers: deleting the drawing takes it along.
        var replied = ReplyTo(data, "far", "ink");
        Check("delete a drawing whose reply is on another page", replied, d => Annotations.DeleteEdit(d, null, "ink"));
        // A note listed on two pages moves on both; a drawing listed on two is drawn again on both.
        var twice = ListAlsoOn(Annotations.AddNote(data, null, 2, 300, 300, "Twice", "Ana", id: "twice"), "twice", 4);
        Check("move a note listed on two pages", twice, d => Annotations.MoveToEdit(d, null, "twice", 50, 50));
        var inkTwice = ListAlsoOn(data, "ink", 3);
        Check("reshape a drawing listed on two pages", inkTwice, d => Annotations.UpdateGeometryEdit(d, null, "ink", new AnnotGeometry { Paths = [[new(200, 200), new(260, 280)]] }));
        Check("delete a drawing listed on two pages", inkTwice, d => Annotations.DeleteEdit(d, null, "ink"));
    }

    [Fact]
    public void AddingAFieldDeclaresThePagesItChanges()
    {
        var chosen = FormEditor.Fill(Rich(), null, new Dictionary<string, string> { ["color"] = "Blue" }).Data;
        // A button joining a group on other pages: the group's value is the new button's default, every button shows it.
        var radio = FormDesign.NewField(DesignFieldKind.Radio, 3, new RectD(72, 300, 18, 18), [], "color") with { ExportValue = "Green" };
        Check("add a radio button to a group", chosen, d => FormDesign.AddEdit(d, null, [radio]));
        Check("add a text field", chosen, d => FormDesign.AddEdit(d, null, [FormDesign.NewField(DesignFieldKind.Text, 4, new RectD(72, 200, 200, 20), [], "more")]));
        // A form without /DR fonts gets them: widgets drawn from the form's state (no appearance of their own) may draw anew.
        Check("add a field to a form of bare widgets", OrphanWidgets(), d => FormDesign.AddEdit(d, null, [FormDesign.NewField(DesignFieldKind.CheckBox, 0, new RectD(72, 300, 14, 14), [], "agree")]));
    }

    [Fact]
    public void SizesTakenFromTheEngineBeforeAreReadAgainAsEachPageLoads()
    {
        // An edit that kept the pages opens its engine with the sizes the engine shown knows; should one be wrong (a
        // declaration that missed a page change), the page's own size replaces it when the page is loaded, and it is said.
        var data = TestPdf.Make(3);
        using var before = PdfEngine.Open(data, InputFileTypes.PDF, null);
        using (var same = PdfEngine.Open(Annotations.AddNote(data, null, 1, 50, 50, "n", "a"), InputFileTypes.PDF, null, before))
        {
            Assert.Equal(before.GetPage(1), same.GetPage(1));
            same.Render(1, 0.2);
            Assert.Equal(before.GetPage(1), same.GetPage(1));
        }

        var resized = PageEditor.Rotate(data, null, [2], 90); // the page turned, as an edit that didn't say so would leave it
        using var wrong = PdfEngine.Open(resized, InputFileTypes.PDF, null, before);
        var told = new List<int>();
        using var said = new ManualResetEventSlim();
        wrong.PageSizeChanged += (_, page) =>
        {
            lock (told) told.Add(page);
            said.Set();
        };
        Assert.Equal(before.GetPage(2), wrong.GetPage(2)); // taken as it was
        wrong.Render(0, 0.2);
        var picture = wrong.Render(2, 0.2);
        Assert.True(said.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal([2], told);
        Assert.Equal(before.GetPage(2).Height, wrong.GetPage(2).Width, 3); // its own size now
        Assert.True(picture.Width > picture.Height); // drawn at it
        before.Dispose();
        using var fresh = PdfEngine.Open(data, InputFileTypes.PDF, null, before); // the engine before is gone: every size read here
        Assert.Equal(612, fresh.GetPage(2).Width, 3);
    }

    // ───────────────────────────── The declarations themselves ─────────────────────────────

    [Fact]
    public void AChangeSaysItsPartsAndPagesAndUnknownIsEverything()
    {
        Assert.Same(DocumentChange.Everything, new EditRequest("x", (d, _) => d).Change);
        Assert.Equal(Refresh.All, ContentRefresh.For(DocumentChange.Everything));
        // A page structure change is on every page, whatever pages it names.
        Assert.Null(DocumentChange.Of(DocumentParts.PageStructure | DocumentParts.Annotations, [2]).Pages);
        Assert.Equal(Refresh.All, ContentRefresh.For(DocumentChange.Of(DocumentParts.PageStructure, [1])));

        var fill = DocumentChange.FieldValues([3, 1, 3, -1]);
        Assert.Equal([1, 3], fill.Pages);
        Assert.True(fill.Touches(3) && !fill.Touches(2));
        var r = ContentRefresh.For(fill);
        Assert.True(r.Has(DocumentViews.PagePictures | DocumentViews.Fields | DocumentViews.Signatures));
        Assert.False(r.Has(DocumentViews.PageLayout | DocumentViews.Outline | DocumentViews.Labels | DocumentViews.Layers | DocumentViews.Comments));
        Assert.Equal([1, 3], r.Pages);

        // A document part no page draws refreshes no page.
        var outline = ContentRefresh.For(DocumentChange.Bookmarks);
        Assert.False(outline.Has(DocumentViews.PagePictures | DocumentViews.PageText));
        Assert.True(outline.Has(DocumentViews.Outline));
        Assert.False(outline.Touches(0));
        // Layers: every page draws again.
        Assert.Null(ContentRefresh.For(DocumentChange.Layers).Pages);
        Assert.Null(DocumentChange.Annotation(1).With(DocumentChange.FieldValues()).Pages);
        Assert.Equal([1, 4], DocumentChange.Annotation(1).With(DocumentChange.FieldValues([4])).Pages);
    }

    [Fact]
    public async Task UndoAndRedoReportTheEditsChange()
    {
        using var session = DocumentSession.FromBytes(Rich(), "rich.pdf");
        var seen = new List<(ContentChange, DocumentChange)>();
        session.ContentChanged += (_, e) => seen.Add((e.Change, e.What));
        var prompts = new NoPrompts();
        var fill = await session.EditAsync(EditRequest.Saying("Fill", (d, pw) => FormEditor.Fill(d, pw, new Dictionary<string, string> { ["name"] = "Bob" }).Edited), prompts);
        Assert.Equal(EditOutcome.Done, fill.Outcome);
        await session.EditAsync(new EditRequest("Delete", (d, pw) => PageEditor.Delete(d, pw, [4])), prompts);
        Assert.True(await session.UndoAsync());
        Assert.True(await session.UndoAsync());
        Assert.True(await session.RedoAsync());

        Assert.Equal([ContentChange.Edit, ContentChange.Edit, ContentChange.Undo, ContentChange.Undo, ContentChange.Redo], seen.Select(s => s.Item1));
        Assert.Equal([0], seen[0].Item2.Pages);
        Assert.Same(DocumentChange.Everything, seen[1].Item2); // a page edit doesn't say: everything
        Assert.Same(DocumentChange.Everything, seen[2].Item2); // undoing it is everything too
        Assert.Equal(seen[0].Item2, seen[3].Item2);            // undoing the fill changes what the fill did
        Assert.Equal(seen[0].Item2, seen[4].Item2);
    }

    private sealed class NoPrompts : IEditPrompts
    {
        public bool ConfirmSignedEdit() => true;
        public OpenPasswordAnswer? AskOpenPassword(byte[] data) => null;
        public string? AskOwnerPassword(bool wrong) => null;
        public bool ConfirmSignatureRewrite(string label, int signatures, string reason) => true;
        public bool ConfirmBreakingEdit(string label, IReadOnlyList<SignatureInfo> broken) => true;
    }
}
