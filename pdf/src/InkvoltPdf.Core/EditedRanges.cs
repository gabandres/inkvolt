namespace InkvoltPdf.Core;

/// <summary>
/// The stretches of a text a person typed or changed since its editor opened (roadmap 4.1): spell check underlines only
/// the words in these, never the text the field already held, so opening a filled field costs no spell check. Each change
/// is told as the text before and after (<see cref="Change"/>): the part that differs becomes edited, the edited stretches
/// after it move with the text, and a deletion leaves the place it was at edited (the words joined there are checked).
/// </summary>
public sealed class EditedRanges
{
    /// <summary>Stretches kept at most: past that the closest two become one (a long session stays small).</summary>
    public const int MaxRanges = 64;

    private readonly List<(int Start, int End)> _ranges = [];

    /// <summary>The edited stretches, [Start, End) in the current text, in order, apart from one another.</summary>
    public IReadOnlyList<(int Start, int End)> Ranges => _ranges;

    /// <summary>
    /// Where the last change ended when it put text in (the caret, as someone types), else null: the word there is being
    /// typed and isn't underlined yet (<see cref="Underlined"/>).
    /// </summary>
    public int? TypingAt { get; private set; }

    /// <summary>Nothing edited yet.</summary>
    public bool IsEmpty => _ranges.Count == 0;

    /// <summary>
    /// The text changed from <paramref name="before"/> to <paramref name="after"/>: the stretch between their common start and
    /// common end is edited (two changes told as one cover everything between them, never less).
    /// </summary>
    public void Change(string before, string after)
    {
        if (ReferenceEquals(before, after) || before == after) return;
        var prefix = 0;
        var max = Math.Min(before.Length, after.Length);
        while (prefix < max && before[prefix] == after[prefix]) prefix++;
        var suffix = 0;
        while (suffix < max - prefix && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix]) suffix++;
        var removedEnd = before.Length - suffix; // in the old text
        var insertedEnd = after.Length - suffix; // in the new text
        Replace(prefix, removedEnd, insertedEnd);
        TypingAt = insertedEnd > prefix ? insertedEnd : null;
    }

    /// <summary>Old [start, removedEnd) became new [start, insertedEnd): stretches after it move; the new stretch is edited.</summary>
    private void Replace(int start, int removedEnd, int insertedEnd)
    {
        var delta = insertedEnd - removedEnd;
        var merged = (Start: start, End: insertedEnd);
        var result = new List<(int, int)>(_ranges.Count + 1);
        foreach (var (s, e) in _ranges)
        {
            if (e < start) result.Add((s, e));
            else if (s > removedEnd) result.Add((s + delta, e + delta));
            else merged = (Math.Min(merged.Start, s), Math.Max(merged.End, Math.Max(start, e + delta)));
        }
        result.Add(merged);
        result.Sort();
        _ranges.Clear();
        _ranges.AddRange(result);
        while (_ranges.Count > MaxRanges) JoinClosest();
    }

    private void JoinClosest()
    {
        var at = 0;
        for (var i = 1; i < _ranges.Count - 1; i++)
            if (_ranges[i + 1].Start - _ranges[i].End < _ranges[at + 1].Start - _ranges[at].End) at = i;
        _ranges[at] = (_ranges[at].Start, _ranges[at + 1].End);
        _ranges.RemoveAt(at + 1);
    }

    /// <summary>
    /// The misspellings to underline with the caret at <paramref name="caret"/>: all of <paramref name="found"/> but the word
    /// being typed (the caret at its end or inside it, right where text was just put in), which is underlined once the caret
    /// leaves it.
    /// </summary>
    public IReadOnlyList<Misspelling> Underlined(IReadOnlyList<Misspelling> found, int caret) =>
        TypingAt is { } t && t == caret && found.Any(m => m.Start <= caret && caret <= m.End)
            ? [.. found.Where(m => !(m.Start <= caret && caret <= m.End))]
            : found;
}
