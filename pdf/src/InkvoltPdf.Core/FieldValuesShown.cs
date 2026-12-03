namespace InkvoltPdf.Core;

/// <summary>
/// Field values the page view draws over their widgets after the document took them (an optimistic paint): the pictures
/// of the pages they are on were made before, so the value would go back to the old one between the fields' new read and
/// the pages' new pictures. Each goes once every page its field is on is settled (shows no picture older than the
/// document: a new picture, or none at all while off screen), or as soon as the document holds another value.
/// </summary>
public sealed class FieldValuesShown
{
    private readonly Dictionary<string, (string Value, int[] Pages)> _values = [];

    public bool IsEmpty => _values.Count == 0;

    /// <summary>The value drawn over <paramref name="field"/>'s widgets, or null.</summary>
    public string? Value(string field) => _values.TryGetValue(field, out var v) ? v.Value : null;

    /// <summary>
    /// The document now holds <paramref name="value"/> for <paramref name="field"/>, whose widgets are on
    /// <paramref name="pages"/>: it stays drawn unless each of those pages is settled already (<paramref name="settled"/>).
    /// </summary>
    public void Taken(string field, string value, IEnumerable<int> pages, Func<int, bool> settled)
    {
        var on = pages.Distinct().ToArray();
        if (on.All(settled)) _values.Remove(field);
        else _values[field] = (value, on);
    }

    /// <summary>
    /// A page's new picture landed (or an old one was let go): values all of whose pages are settled now go. True when one
    /// went.
    /// </summary>
    public bool Pictured(Func<int, bool> settled)
    {
        var gone = false;
        foreach (var (field, (_, pages)) in _values.ToList())
            if (pages.All(settled)) gone |= _values.Remove(field);
        return gone;
    }

    /// <summary>
    /// The fields were read again: a value the document no longer holds (<paramref name="documentValue"/> gives another
    /// value, or null for a field that is gone) goes, whatever its pages show: Undo, Redo, Reset Form, an import or a
    /// script changed it after it was drawn. True when one went.
    /// </summary>
    public bool Read(Func<string, string?> documentValue)
    {
        var gone = false;
        foreach (var (field, (value, _)) in _values.ToList())
            if (documentValue(field) != value) gone |= _values.Remove(field);
        return gone;
    }

    /// <summary>The value was refused or reverted: the document's shows again.</summary>
    public void Forget(string field) => _values.Remove(field);

    /// <summary>The fields may be elsewhere now (pages moved), or every value was taken back.</summary>
    public void Clear() => _values.Clear();
}
