namespace InkvoltPdf.Core;

/// <summary>
/// Field values the page view draws over their widgets after the document took them (an optimistic paint): the pictures
/// of the pages they are on were made before, so the value would go back to the old one between the fields' new read and
/// the pages' new pictures. Each goes once every page its field is on has a picture made from the document now.
/// </summary>
public sealed class FieldValuesShown
{
    private readonly Dictionary<string, (string Value, int[] Pages)> _values = [];

    public bool IsEmpty => _values.Count == 0;

    /// <summary>The value drawn over <paramref name="field"/>'s widgets, or null.</summary>
    public string? Value(string field) => _values.TryGetValue(field, out var v) ? v.Value : null;

    /// <summary>
    /// The document now holds <paramref name="value"/> for <paramref name="field"/>, whose widgets are on
    /// <paramref name="pages"/>: it stays drawn unless each of those pages already has a picture made since
    /// (<paramref name="pictured"/>).
    /// </summary>
    public void Taken(string field, string value, IEnumerable<int> pages, Func<int, bool> pictured)
    {
        var on = pages.Distinct().ToArray();
        if (on.All(pictured)) _values.Remove(field);
        else _values[field] = (value, on);
    }

    /// <summary><paramref name="page"/>'s new picture landed: values all of whose pages have theirs now go. True when one went.</summary>
    public bool Pictured(int page, Func<int, bool> pictured)
    {
        var gone = false;
        foreach (var (field, (_, pages)) in _values.ToList())
            if (pages.Contains(page) && pages.All(pictured)) gone |= _values.Remove(field);
        return gone;
    }

    /// <summary>The value was refused or reverted: the document's shows again.</summary>
    public void Forget(string field) => _values.Remove(field);

    /// <summary>The fields may be elsewhere now (pages moved), or every value was taken back.</summary>
    public void Clear() => _values.Clear();
}
