using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

/// <summary>
/// The views' readers over one read of a content (<see cref="DocumentReads"/>): the same results as each reader reading
/// the bytes alone, one parse for all of them, none for a reader whose names the bytes never mention, kept for the
/// content an undo goes back to.
/// </summary>
public class DocumentReadsTests
{
    private static string Json(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static byte[] Form() => Annotations.AddNote(PageLabels.Write(Core1TestPdf.Navigation(), null, [0], new PageLabelStyle(PageNumbering.LowerRoman, "", 1)),
        null, 1, 100, 100, "Note", "Ana");

    [Fact]
    public async Task EveryReaderAskedTogetherRunsOverOneReadAndReadsWhatItWouldAlone()
    {
        var data = Form();
        var reads = DocumentReads.Of(data, null);
        var widgets = reads.ReadAsync(DocumentReaders.Widgets);
        var stamps = reads.ReadAsync(DocumentReaders.TextStamps);
        var labels = reads.ReadAsync(DocumentReaders.Labels);
        var marks = reads.ReadAsync(DocumentReaders.Marks);
        var bookmarks = reads.ReadAsync(DocumentReaders.Bookmarks);
        var design = reads.ReadAsync(DocumentReaders.FormDesignFields);
        var prefs = reads.ReadAsync(DocumentReaders.ViewerPrefs);

        Assert.Equal(Json(FormEditor.Read(data, null)), Json(await widgets));
        Assert.Equal(Json(TextStamps.Read(data, null)), Json(await stamps));
        Assert.Equal(DocumentFeatures.PageLabels(data, null), await labels);
        Assert.Equal(Json(Annotations.ReadPages(data, null, (_, ex) => throw ex)), Json(await marks));
        Assert.Equal(Json(Bookmarks.Read(data, null)), Json(await bookmarks));
        Assert.Equal(Json(FormDesign.Read(data, null)), Json(await design));
        Assert.Equal(DocumentFeatures.ReadViewerPrefs(data, null), await prefs);
        Assert.Equal(1, reads.Parses);
        Assert.Same(await widgets, await reads.ReadAsync(DocumentReaders.Widgets)); // asked again: kept
    }

    [Fact]
    public async Task AReaderWhoseNamesTheBytesNeverMentionIsntRun()
    {
        var reads = DocumentReads.Of(TestPdf.Make(2), null);
        Assert.Empty(await reads.ReadAsync(DocumentReaders.Widgets));
        Assert.Empty((await reads.ReadAsync(DocumentReaders.Marks)).Comments);
        Assert.Empty(await reads.ReadAsync(DocumentReaders.Layers));
        Assert.Null(await reads.ReadAsync(DocumentReaders.Labels));
        Assert.Equal(0, reads.Parses);
    }

    [Fact]
    public async Task AReadThatFailsFaultsEveryReaderAskedAndTheRestOfTheProcessGoesOn()
    {
        var broken = "%PDF-1.7\n1 0 obj << /Type /Catalog /AcroForm << >> /Pages 9 0 R >> endobj\n"u8.ToArray();
        var reads = DocumentReads.Of(broken, null);
        var widgets = reads.ReadAsync(DocumentReaders.Widgets);
        var design = reads.ReadAsync(DocumentReaders.FormDesignFields);
        await Assert.ThrowsAnyAsync<Exception>(() => widgets);
        await Assert.ThrowsAnyAsync<Exception>(() => design);
    }

    [Fact]
    public async Task AReadThatFailedIsntKeptTheNextAskReadsAgain()
    {
        // A file opened in place, read while another program held it: the next view to ask reads it again, not the failure.
        var data = Form();
        var calls = 0;
        var reads = DocumentReads.Of(() => ++calls == 1 ? throw new IOException("in use") : data, null);
        await Assert.ThrowsAsync<IOException>(() => reads.ReadAsync(DocumentReaders.Widgets));
        Assert.Equal(Json(FormEditor.Read(data, null)), Json(await reads.ReadAsync(DocumentReaders.Widgets))); // at once, not after the worker lingers
        Assert.Equal(2, calls);

        var failing = DocumentReads.Of(() => throw new InvalidOperationException("reader"), null);
        await Assert.ThrowsAnyAsync<Exception>(() => failing.ReadAsync(DocumentReaders.Bookmarks));
        await Assert.ThrowsAnyAsync<Exception>(() => failing.ReadAsync(DocumentReaders.Bookmarks)); // asked again: tried again, failed again
    }

    [Fact]
    public async Task OneDocumentsEditsDontPushAnothersReadsOut()
    {
        using var other = DocumentSession.FromBytes(Form(), "other.pdf");
        var kept = DocumentReads.For(other);
        await kept.ReadAsync(DocumentReaders.Widgets);

        using var session = DocumentSession.FromBytes(Form(), "f.pdf");
        for (var i = 0; i < 5; i++)
        {
            DocumentReads.For(session);
            session.Commit(Annotations.AddNote(session.Data, null, 0, 10 + i, 10, "n", "a"), "Add note");
        }
        Assert.Same(kept, DocumentReads.For(other)); // the other tab's content is read once, whatever this one does
        Assert.Equal(1, kept.Parses);
    }

    [Fact]
    public async Task TheContentAnUndoGoesBackToIsntReadAgain()
    {
        using var session = DocumentSession.FromBytes(Form(), "f.pdf");
        var before = DocumentReads.For(session);
        var widgets = await before.ReadAsync(DocumentReaders.Widgets);
        session.Commit(Annotations.AddNote(session.Data, null, 0, 10, 10, "n", "a"), "Add note");
        var after = DocumentReads.For(session);
        Assert.NotSame(before, after);
        session.Undo();
        Assert.Same(before, DocumentReads.For(session));
        Assert.Same(widgets, await DocumentReads.For(session).ReadAsync(DocumentReaders.Widgets));
        Assert.Equal(1, before.Parses);

        Assert.True(DocumentReads.Holds(session));
        session.Dispose(); // a closed document's bytes aren't kept by its reads
        Assert.False(DocumentReads.Holds(session));
    }
}
