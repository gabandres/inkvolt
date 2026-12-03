namespace InkvoltPdf.Core;

/// <summary>The parts of a document an edit can change (see <see cref="DocumentChange"/>).</summary>
[Flags]
public enum DocumentParts
{
    None = 0,
    /// <summary>Field values and their widgets' appearances and states (/V, /AS, /AP), the form's NeedAppearances and XFA.</summary>
    FieldValues = 1 << 0,
    /// <summary>Annotations on pages other than field widgets: comments, markup, drawings, links, Fill &amp; Sign items, measurements.</summary>
    Annotations = 1 << 1,
    /// <summary>What the pages' own content draws: content streams and their resources (text, pictures, the OCR text layer).</summary>
    PageContent = 1 << 2,
    /// <summary>Pages added, removed, moved, resized, cropped or turned: every page index may now mean another page.</summary>
    PageStructure = 1 << 3,
    Outline = 1 << 4,
    Labels = 1 << 5,
    /// <summary>The Info dictionary and XMP (title, author...), the catalog's language and opening settings.</summary>
    Metadata = 1 << 6,
    /// <summary>Embedded files (the document's and file attachment annotations).</summary>
    Attachments = 1 << 7,
    /// <summary>Optional content: the layers, their order and default visibility (every page may draw differently).</summary>
    Layers = 1 << 8,
    /// <summary>Form fields themselves: added, removed, moved, renamed, their options, order and calculation order.</summary>
    Fields = 1 << 9,
    /// <summary>The structure tree (tags, reading order, alternate text).</summary>
    StructTree = 1 << 10,
    Protection = 1 << 11,
    Signatures = 1 << 12,
    Everything = (1 << 13) - 1,
}

/// <summary>
/// What an edit changed: the <see cref="Parts"/> it may have touched and, for the parts drawn on pages
/// (<see cref="DocumentParts.FieldValues"/>, <see cref="DocumentParts.Annotations"/>, <see cref="DocumentParts.PageContent"/>),
/// the <see cref="Pages"/> they are on (indices in the document after the edit, which are those before it as long as
/// <see cref="DocumentParts.PageStructure"/> isn't changed). Null pages: any page. A change may say more than happened,
/// never less: an edit that can't say is <see cref="Everything"/>. Stored with the undo step: undoing or redoing the edit
/// changes the same (<see cref="DocumentSession.ContentChanged"/>). What each part makes stale is <see cref="ContentRefresh"/>.
/// </summary>
public sealed record DocumentChange
{
    /// <summary>The most pages a change lists; more is any page.</summary>
    public const int MaxPages = 4096;

    private DocumentChange(DocumentParts parts, int[]? pages)
    {
        Parts = parts;
        Pages = pages;
    }

    public DocumentParts Parts { get; }

    /// <summary>The pages the page-drawn parts are on, ascending, no repeats; null for any page.</summary>
    public IReadOnlyList<int>? Pages { get; }

    /// <summary>Anything may have changed (an edit that doesn't say, a reload).</summary>
    public static DocumentChange Everything { get; } = new(DocumentParts.Everything, null);

    /// <summary>Nothing changed (the parts of a change no part of which is drawn on pages say no pages).</summary>
    public static DocumentChange Nothing { get; } = new(DocumentParts.None, []);

    /// <summary>
    /// A change of <paramref name="parts"/>, on <paramref name="pages"/> (null: any page; negative indices dropped). A
    /// page structure change is on every page.
    /// </summary>
    public static DocumentChange Of(DocumentParts parts, IEnumerable<int>? pages = null)
    {
        parts &= DocumentParts.Everything;
        if (pages is null || (parts & DocumentParts.PageStructure) != 0) return parts == DocumentParts.Everything ? Everything : new(parts, null);
        var list = new SortedSet<int>();
        foreach (var p in pages)
        {
            if (p < 0) continue;
            list.Add(p);
            if (list.Count > MaxPages) return new(parts, null);
        }
        return new(parts, [.. list]);
    }

    /// <summary>The parts on one page.</summary>
    public static DocumentChange OnPage(DocumentParts parts, int page) => Of(parts, [page]);

    public bool Has(DocumentParts parts) => (Parts & parts) != 0;

    /// <summary>Whether <paramref name="page"/>'s drawn parts may have changed.</summary>
    public bool Touches(int page) => Pages is null || BinarySearch(Pages, page);

    /// <summary>This change and <paramref name="other"/> together (two edits in a row, or an edit and its effects).</summary>
    public DocumentChange With(DocumentChange other) =>
        Pages is null || other.Pages is null ? Of(Parts | other.Parts) : Of(Parts | other.Parts, Pages.Concat(other.Pages));

    private static bool BinarySearch(IReadOnlyList<int> sorted, int value)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (sorted[mid] == value) return true;
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid - 1;
        }
        return false;
    }

    public override string ToString() => $"{Parts} on {(Pages is null ? "any page" : string.Join(',', Pages))}";

    public bool Equals(DocumentChange? other) =>
        other is not null && Parts == other.Parts && (Pages is null ? other.Pages is null : other.Pages is not null && Pages.SequenceEqual(other.Pages));

    public override int GetHashCode() => HashCode.Combine(Parts, Pages?.Count ?? -1);

    // ───────────── What each kind of edit declares (the corpus test, DocumentChangeTests, holds them to it) ─────────────

    /// <summary>Field values written (<see cref="FormEditor.Fill(byte[], string?, IReadOnlyDictionary{string, string}, IFormActionHost?)"/>
    /// reports its own pages; <see cref="FormEditor.ResetForm"/> and imported form data are on any page).</summary>
    public static DocumentChange FieldValues(IEnumerable<int>? pages = null) => Of(DocumentParts.FieldValues, pages);

    /// <summary>
    /// An annotation added, changed or removed on <paramref name="page"/>: a comment and its replies, a drawing, a Fill &amp;
    /// Sign item (<see cref="TextStamps"/>), a measurement, a proofreading mark, a link.
    /// </summary>
    public static DocumentChange Annotation(int page) => OnPage(DocumentParts.Annotations, page);

    /// <summary>Annotations on several pages, or on any (null): a comment found by id, a comment file imported.</summary>
    public static DocumentChange Annotations(IEnumerable<int>? pages) => Of(DocumentParts.Annotations, pages);

    /// <summary>The bookmarks rewritten (<see cref="Bookmarks.SetOutline"/>).</summary>
    public static DocumentChange Bookmarks { get; } = Of(DocumentParts.Outline, []);

    /// <summary>A document attachment added or removed (<see cref="Core.Attachments"/>).</summary>
    public static DocumentChange DocumentAttachments { get; } = Of(DocumentParts.Attachments, []);

    /// <summary>The page labels written or removed (<see cref="PageLabels"/>).</summary>
    public static DocumentChange PageLabels { get; } = Of(DocumentParts.Labels, []);

    /// <summary>Title, author, subject and keywords written (<see cref="PageEditor.WriteMetadata"/>).</summary>
    public static DocumentChange Metadata { get; } = Of(DocumentParts.Metadata, []);

    /// <summary>The layers' default visibility (<see cref="Core.Layers.SetDefaultVisibility"/>): every page may draw differently.</summary>
    public static DocumentChange Layers { get; } = Of(DocumentParts.Layers);

    /// <summary>
    /// Form fields added, removed, moved or changed in Prepare Form (<see cref="FormDesign"/>) on <paramref name="pages"/>
    /// (null: any; the calculation or tab order changes no page's drawing but is still said on any page).
    /// </summary>
    public static DocumentChange FormFields(IEnumerable<int>? pages) => Of(DocumentParts.Fields | DocumentParts.FieldValues | DocumentParts.Annotations, pages);

    /// <summary>The calculation order (<see cref="FormDesign.SetCalculationOrder"/>): no page draws differently.</summary>
    public static DocumentChange FieldOrder { get; } = Of(DocumentParts.Fields, []);

    /// <summary>An attachment removed (<see cref="Core.Attachments.Remove"/>): the document's, or a file attachment comment on any page.</summary>
    public static DocumentChange AttachmentRemoved { get; } = Of(DocumentParts.Attachments | DocumentParts.Annotations);

    /// <summary>A signature applied (<see cref="Signing.Sign"/>): its field and appearance on any page, and what the signatures cover.</summary>
    public static DocumentChange Signing { get; } = Of(DocumentParts.Signatures | DocumentParts.Fields | DocumentParts.FieldValues | DocumentParts.Annotations);

    /// <summary>Long-term validation data added (<see cref="Ltv"/>): the /DSS, which no page draws.</summary>
    public static DocumentChange LongTermData { get; } = Of(DocumentParts.Signatures, []);
}

/// <summary>An edit's bytes and what it changed in them (see <see cref="EditRequest"/>).</summary>
public sealed record Edited(byte[] Data, DocumentChange Change);
