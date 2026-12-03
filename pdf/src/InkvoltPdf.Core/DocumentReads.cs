using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace InkvoltPdf.Core;

/// <summary>
/// A reader of one view of a document (<see cref="DocumentReaders"/>): what it reads from the document read for import, and
/// what it returns for a document whose bytes mention none of its <see cref="Names"/> (it isn't run then).
/// </summary>
public sealed class DocumentReader<T>
{
    internal DocumentReader(string what, string[] names, T absent, Func<PdfDocument, T> read)
    {
        What = what;
        Names = names;
        Absent = absent;
        Read = read;
    }

    /// <summary>What it reads, for the log ("page labels").</summary>
    public string What { get; }

    /// <summary>Names (<see cref="DocumentSession.ScannedNames"/>) at least one of which the bytes mention for there to be anything to read; empty: always read.</summary>
    internal string[] Names { get; }

    /// <summary>What a document without any of <see cref="Names"/> holds.</summary>
    public T Absent { get; }

    internal Func<PdfDocument, T> Read { get; }
}

/// <summary>The readers of the views a tab shows (<see cref="DocumentViews"/>), each through <see cref="DocumentReads"/>.</summary>
public static class DocumentReaders
{
    public static DocumentReader<IReadOnlyList<FormWidget>> Widgets { get; } = new("form fields", ["/AcroForm", "/Annots"], [], FormEditor.ReadWidgets);

    public static DocumentReader<IReadOnlyList<TextStamp>> TextStamps { get; } = new("Fill & Sign items", ["/Annots"], [], Core.TextStamps.Read);

    /// <summary>Each page's /Rotate (field editors on turned pages follow it).</summary>
    public static DocumentReader<int[]> PageRotations { get; } = new("page rotations", ["/AcroForm", "/Annots"], [], d => [.. Enumerable.Range(0, d.PageCount).Select(i => d.Pages[i].Rotate)]);

    public static DocumentReader<string[]?> Labels { get; } = new("page labels", ["/PageLabels"], null, DocumentFeatures.PageLabels);

    /// <summary>Comments, attachments, signature stamps and links (each part failing alone, logged).</summary>
    public static DocumentReader<PageAnnotations> Marks { get; } = new("page annotations", ["/Annots", "/EmbeddedFiles"], new PageAnnotations([], [], [], []),
        d => Annotations.ReadPages(d, (what, ex) => DocumentSession.Log?.Invoke($"Reading {what} failed: {ex.Message}")));

    public static DocumentReader<IReadOnlyList<LayerInfo>> Layers { get; } = new("layers", ["/OCProperties"], [], Core.Layers.ListIn);

    public static DocumentReader<IReadOnlyList<LayerOrderNode>> LayerOrder { get; } = new("layer order", ["/OCProperties"], [], Core.Layers.ReadOrder);

    public static DocumentReader<(bool HasXfa, bool XfaOnly)> Xfa { get; } = new("XFA", ["/XFA"], (false, false), FormEditor.HasXfa);

    public static DocumentReader<ViewerPrefs> ViewerPrefs { get; } = new("opening settings", ["/PageMode", "/PageLayout", "/ViewerPreferences", "/OpenAction"],
        new ViewerPrefs(null, null, null, false), DocumentFeatures.ReadViewerPrefs);

    public static DocumentReader<string?> Title { get; } = new("title", ["/Title"], "", d => PageEditor.ReadMetadata(d).Title);

    /// <summary>A file recognized by Batch or a scan with suspect words left (<see cref="TextLayer"/>).</summary>
    public static DocumentReader<bool> SuspectWords { get; } = new("suspect words", [TextLayer.FontPrefix], false, TextLayer.HasSuspectWords);

    public static DocumentReader<IReadOnlyList<Bookmark>> Bookmarks { get; } = new("bookmarks", [], [], Core.Bookmarks.Read);

    public static DocumentReader<IReadOnlyList<DesignField>> FormDesignFields { get; } = new("Prepare Form's fields", [], [], FormDesign.ReadIn);

    /// <summary>The catalog's /Lang as a language tag (null when it has none or it isn't one).</summary>
    public static DocumentReader<string?> Language { get; } = new("language", [], null, SpellChecker.DocumentLanguage);
}

/// <summary>
/// What the views of one content of a document read from it, read once (ADR 0002's hostile-input rules hold: every read
/// goes through <see cref="PdfObj.Open"/>). The readers asked for are run on one worker over one import read of the
/// document, those whose names the bytes never mention not at all (<see cref="DocumentSession.MayContain"/>); each result
/// is kept with the content, so the same content (an undo or redo back to it) isn't read again while it is among the last
/// few. A reader that throws, or a read of the document that fails, faults that reader's task.
/// </summary>
public sealed class DocumentReads
{
    /// <summary>How many contents' reads are kept (the one shown, and the steps an undo or redo goes back to).</summary>
    private const int Kept = 3;

    /// <summary>How long the worker waits for another reader before it lets the document read go: each view asks from its own task.</summary>
    private static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(60);

    private static readonly Lock CacheGate = new();
    private static readonly LinkedList<DocumentReads> Recent = []; // under CacheGate, the newest first

    private readonly object _key;
    private readonly string? _password;
    private readonly Func<byte[]> _data;
    private readonly Func<string, bool> _mayContain;
    private readonly object _gate = new();                       // Monitor: the worker waits on it for more readers
    private readonly Dictionary<object, Task> _results = [];     // under _gate, by reader
    private readonly Queue<Work> _queue = new();                 // under _gate
    private bool _working;                                       // under _gate
    private int _parses;

    /// <summary>Test hook: how many times the document was read for these readers.</summary>
    internal int Parses => Volatile.Read(ref _parses);

    private DocumentReads(object key, string? password, Func<byte[]> data, Func<string, bool> mayContain, DocumentSession? session = null)
    {
        _key = key;
        _password = password;
        _data = data;
        _mayContain = mayContain;
        _session = session;
    }

    private readonly DocumentSession? _session;

    /// <summary>Test hook: whether reads of <paramref name="session"/>'s contents are kept.</summary>
    internal static bool Holds(DocumentSession session)
    {
        lock (CacheGate) return Recent.Any(r => ReferenceEquals(r._session, session));
    }

    /// <summary>A session closed: its contents' reads (and the bytes they hold) go now, not when newer ones push them out.</summary>
    internal static void Forget(DocumentSession session)
    {
        lock (CacheGate)
            for (var node = Recent.First; node is not null;)
            {
                var next = node.Next;
                if (ReferenceEquals(node.Value._session, session)) Recent.Remove(node);
                node = next;
            }
    }

    /// <summary>The reads of <paramref name="session"/>'s content as it is now (call on the session's thread).</summary>
    public static DocumentReads For(DocumentSession session)
    {
        var (key, password) = (session.ContentKey, session.Password);
        lock (CacheGate)
        {
            for (var node = Recent.First; node is not null; node = node.Next)
                if (ReferenceEquals(node.Value._key, key) && node.Value._password == password)
                {
                    Recent.Remove(node);
                    Recent.AddFirst(node);
                    return node.Value;
                }
            var reads = new DocumentReads(key, password, () => session.DataOf(key), name => session.MayContain(key, name), session);
            Recent.AddFirst(reads);
            while (Recent.Count > Kept) Recent.RemoveLast();
            return reads;
        }
    }

    /// <summary>The reads of bytes outside a session (tests).</summary>
    internal static DocumentReads Of(byte[] data, string? password) =>
        new(data, password, () => data, name => PdfNames.MayContain(PdfNames.ScanOnce(data), name));

    /// <summary>What <paramref name="reader"/> reads: kept from before, or read on this content's worker with the other readers asked for meanwhile.</summary>
    public Task<T> ReadAsync<T>(DocumentReader<T> reader)
    {
        lock (_gate)
        {
            if (_results.TryGetValue(reader, out var known)) return (Task<T>)known;
            var work = new Work<T>(reader);
            _results[reader] = work.Done.Task;
            _queue.Enqueue(work);
            if (_working) Monitor.Pulse(_gate);
            else
            {
                _working = true;
                Task.Run(Drain);
            }
            return work.Done.Task;
        }
    }

    /// <summary>Runs the readers asked for over one read of the document, then lets it go.</summary>
    private void Drain()
    {
        PdfDocument? doc = null;
        Exception? failed = null;
        try
        {
            while (true)
            {
                Work work;
                lock (_gate)
                {
                    if (_queue.Count == 0) Monitor.Wait(_gate, Linger);
                    if (_queue.Count == 0)
                    {
                        _working = false;
                        return;
                    }
                    work = _queue.Dequeue();
                }
                if (work.Names.Length > 0 && !work.Names.Any(_mayContain))
                {
                    work.SetAbsent();
                    continue;
                }
                if (doc is null && failed is null)
                {
                    Interlocked.Increment(ref _parses);
                    try
                    {
                        doc = PdfObj.Open(_data(), _password, PdfDocumentOpenMode.Import);
                    }
                    catch (Exception ex)
                    {
                        failed = ex;
                    }
                }
                if (failed is not null) work.Fail(failed);
                else work.Run(doc!);
            }
        }
        finally
        {
            doc?.Dispose();
        }
    }

    private abstract class Work
    {
        public abstract string[] Names { get; }
        public abstract void SetAbsent();
        public abstract void Run(PdfDocument doc);
        public abstract void Fail(Exception ex);
    }

    private sealed class Work<T>(DocumentReader<T> reader) : Work
    {
        public TaskCompletionSource<T> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string[] Names => reader.Names;
        public override void SetAbsent() => Done.TrySetResult(reader.Absent);
        public override void Fail(Exception ex) => Failed(ex);

        /// <summary>Faults the reader's task, marked observed: a view that never awaits it (one not needed after all) isn't logged as lost.</summary>
        private void Failed(Exception ex)
        {
            Done.TrySetException(ex);
            _ = Done.Task.Exception;
        }

        public override void Run(PdfDocument doc)
        {
            try
            {
                Done.TrySetResult(reader.Read(doc));
            }
            catch (Exception ex)
            {
                Failed(ex);
            }
        }
    }
}
