namespace InkvoltPdf.Core;

/// <summary>What a document view reads from the document, and goes stale when its part changes (see <see cref="ContentRefresh"/>).</summary>
[Flags]
public enum DocumentViews
{
    None = 0,
    /// <summary>Page count, sizes and rotations: the layout of every page view, the thumbnails, the organizer, guides.</summary>
    PageLayout = 1 << 0,
    /// <summary>The pages' pictures and thumbnails (of <see cref="Refresh.Pages"/>).</summary>
    PagePictures = 1 << 1,
    /// <summary>MuPDF's text of the pages (of <see cref="Refresh.Pages"/>): selection, Find, Read Aloud, Reflow, suspect words.</summary>
    PageText = 1 << 2,
    /// <summary>What Edit Text and Pictures reads from the pages' content (of <see cref="Refresh.Pages"/>).</summary>
    PageObjects = 1 << 3,
    /// <summary>The fill view: field widgets (<see cref="FormEditor.Read"/>), Fill &amp; Sign items (<see cref="TextStamps.Read"/>), page rotations.</summary>
    Fields = 1 << 4,
    /// <summary>Prepare Form's fields (<see cref="FormDesign.Read"/>).</summary>
    FormDesign = 1 << 5,
    /// <summary>The comment list, links, signature stamps and attachments (<see cref="Annotations.ReadPages"/>).</summary>
    Comments = 1 << 6,
    /// <summary>The bookmarks pane (<see cref="Bookmarks.Read"/>, MuPDF's outline).</summary>
    Outline = 1 << 7,
    /// <summary>The page labels (<see cref="DocumentFeatures.PageLabels"/>).</summary>
    Labels = 1 << 8,
    /// <summary>The layers pane and the view of chosen layers (<see cref="Layers.List"/>, <see cref="Layers.ReadOrder"/>).</summary>
    Layers = 1 << 9,
    /// <summary>The signatures pane (<see cref="Signatures.Verify"/>).</summary>
    Signatures = 1 << 10,
    /// <summary>The title shown, the opening settings, the document's language (spell check).</summary>
    Metadata = 1 << 11,
    /// <summary>The structure the Reading Order panel and the accessibility check read.</summary>
    Structure = 1 << 12,
    All = (1 << 13) - 1,
}

/// <summary>What a change makes stale: <see cref="What"/>, and for the page views (pictures, text, objects) on <see cref="Pages"/> only (null: every page).</summary>
public sealed record Refresh(DocumentViews What, IReadOnlyList<int>? Pages)
{
    public static Refresh All { get; } = new(DocumentViews.All, null);

    public bool Has(DocumentViews views) => (What & views) != 0;

    /// <summary>Whether <paramref name="page"/>'s page views (picture, text, objects) are stale.</summary>
    public bool Touches(int page) => Pages is null || Pages.Contains(page);
}

/// <summary>
/// Maps what changed in a document (<see cref="DocumentChange"/>) to what each view of it reloads (<see cref="Refresh"/>): the
/// one place that says it, so the tab, the page view and the panes reload what a change made stale and keep the rest.
/// The corpus test (DocumentChangeTests) reads every view before and after each kind of edit and fails when a view that
/// differs isn't in the refresh of the change the edit declared.
/// </summary>
public static class ContentRefresh
{
    /// <summary>
    /// What <paramref name="change"/> makes stale. Signatures are always read again: any edit of a signed document changes
    /// what its signatures cover (and reading them is skipped for a document with none).
    /// </summary>
    public static Refresh For(DocumentChange change)
    {
        if (change.Has(DocumentParts.PageStructure)) return Refresh.All;
        var views = DocumentViews.Signatures;
        var drawn = DocumentViews.None; // views of the pages the change is on
        if (change.Has(DocumentParts.FieldValues))
        {
            views |= DocumentViews.Fields | DocumentViews.FormDesign;
            drawn |= DocumentViews.PagePictures | DocumentViews.PageText;
        }
        if (change.Has(DocumentParts.Annotations))
        {
            // Fill & Sign items are annotations; Prepare Form names a field by its place among the page's annotations.
            views |= DocumentViews.Comments | DocumentViews.Fields | DocumentViews.FormDesign;
            drawn |= DocumentViews.PagePictures | DocumentViews.PageText;
        }
        if (change.Has(DocumentParts.Fields))
        {
            views |= DocumentViews.Fields | DocumentViews.FormDesign | DocumentViews.Comments | DocumentViews.Structure;
            drawn |= DocumentViews.PagePictures | DocumentViews.PageText;
        }
        if (change.Has(DocumentParts.PageContent))
        {
            views |= DocumentViews.Structure;
            drawn |= DocumentViews.PagePictures | DocumentViews.PageText | DocumentViews.PageObjects;
        }
        if (change.Has(DocumentParts.Outline)) views |= DocumentViews.Outline;
        if (change.Has(DocumentParts.Labels)) views |= DocumentViews.Labels;
        if (change.Has(DocumentParts.Metadata)) views |= DocumentViews.Metadata;
        if (change.Has(DocumentParts.Attachments)) views |= DocumentViews.Comments;
        if (change.Has(DocumentParts.StructTree)) views |= DocumentViews.Structure | DocumentViews.Metadata;
        if (change.Has(DocumentParts.Protection)) views |= DocumentViews.Metadata;
        if (change.Has(DocumentParts.Signatures)) views |= DocumentViews.Fields | DocumentViews.Comments | DocumentViews.FormDesign;
        if (change.Has(DocumentParts.Signatures)) drawn |= DocumentViews.PagePictures | DocumentViews.PageText;
        IReadOnlyList<int>? pages = change.Pages;
        if (change.Has(DocumentParts.Layers))
        {
            // Each page may draw (and read) differently with other layers shown; the layers' own pane too.
            views |= DocumentViews.Layers;
            drawn |= DocumentViews.PagePictures | DocumentViews.PageText | DocumentViews.PageObjects;
            pages = null;
        }
        if (drawn != DocumentViews.None && pages is { Count: 0 }) drawn = DocumentViews.None;
        return new Refresh(views | drawn, drawn == DocumentViews.None ? [] : pages);
    }
}
