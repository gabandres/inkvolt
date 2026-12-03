using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using InkvoltPdf.Core;

namespace InkvoltPdf.App.Viewer;

/// <summary>
/// The paragraph editor's text as spell check reads it: each run's text in order, a line break (and a new block) as "\n",
/// so an offset into it is a place in the editor and back.
/// </summary>
internal sealed class EditorText
{
    private readonly List<(int Offset, Run Run)> _runs = [];

    public string Text { get; }

    private EditorText(RichTextBox box)
    {
        var sb = new System.Text.StringBuilder();
        void Walk(InlineCollection inlines)
        {
            foreach (var inline in inlines)
                switch (inline)
                {
                    case Run r:
                        _runs.Add((sb.Length, r));
                        sb.Append(r.Text);
                        break;
                    case LineBreak:
                        sb.Append('\n');
                        break;
                    case Span s:
                        Walk(s.Inlines);
                        break;
                    default:
                        sb.Append(TextParagraph.PictureMark); // a picture or a control: no word
                        break;
                }
        }
        var first = true;
        foreach (var block in box.Document.Blocks)
        {
            if (!first) sb.Append('\n');
            first = false;
            if (block is Paragraph p) Walk(p.Inlines);
        }
        Text = sb.ToString();
    }

    public static EditorText Of(RichTextBox box) => new(box);

    /// <summary>The place <paramref name="offset"/> characters in (inside a run), or null.</summary>
    public TextPointer? Pointer(int offset)
    {
        for (var i = _runs.Count - 1; i >= 0; i--)
        {
            var (at, run) = _runs[i];
            if (offset >= at && offset <= at + run.Text.Length) return run.ContentStart.GetPositionAtOffset(offset - at);
        }
        return null;
    }

    /// <summary>How far into the text a place is, or null when it is in no run.</summary>
    public int? Offset(TextPointer p)
    {
        foreach (var (at, run) in _runs)
            if (p.CompareTo(run.ContentStart) >= 0 && p.CompareTo(run.ContentEnd) <= 0)
                return at + run.ContentStart.GetOffsetToPosition(p);
        return null;
    }

    /// <summary>The stretch from <paramref name="start"/> to <paramref name="end"/> as it shows: on each line, its left and right edges and its bottom (the editor's coordinates).</summary>
    public List<(double Left, double Right, double Bottom)> Lines(int start, int end)
    {
        // A word on one line (nearly always): its two ends, measured once.
        if (Pointer(start) is { } first && Pointer(end) is { } last)
        {
            var l = first.GetCharacterRect(LogicalDirection.Forward);
            var r = last.GetCharacterRect(LogicalDirection.Backward);
            if (!l.IsEmpty && !r.IsEmpty && r.X >= l.X && Math.Abs(l.Bottom - r.Bottom) < Math.Max(1, l.Height / 2)) return [(l.X, r.X, l.Bottom)];
        }
        var result = new List<(double, double, double)>();
        for (var i = start; i < end; i++)
        {
            if (Pointer(i) is not { } a || Pointer(i + 1) is not { } b) continue;
            var left = a.GetCharacterRect(LogicalDirection.Forward);
            var right = b.GetCharacterRect(LogicalDirection.Backward);
            if (left.IsEmpty || right.IsEmpty) continue;
            if (result.Count > 0 && Math.Abs(result[^1].Item3 - left.Bottom) < left.Height / 2)
                result[^1] = (result[^1].Item1, Math.Max(result[^1].Item2, right.X), result[^1].Item3);
            else result.Add((left.X, Math.Max(left.X, right.X), left.Bottom));
        }
        return result;
    }
}

/// <summary>
/// A wavy red line under each word of the paragraph editor the spell checker doesn't know, drawn on the page view's
/// editor canvas through the editor's own transform (so it follows the zoom, the scroll and a turned page).
/// </summary>
internal sealed class SpellingUnderlines : FrameworkElement
{
    private static readonly Pen Wave = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23)), 1));
    private static readonly Pen WaveHighContrast = new(SystemColors.HighlightBrush, 1.5);

    private readonly RichTextBox _box;
    private IReadOnlyList<Misspelling> _found = [];
    private IReadOnlyList<Misspelling> _shown = [];
    private List<(double Left, double Right, double Bottom)> _lines = [];
    private (Point, Point) _drawnAt;

    public SpellingUnderlines(RichTextBox box)
    {
        _box = box;
        IsHitTestVisible = false;
    }

    public bool HighContrast { get; set; }

    /// <summary>Every misspelling found in what was typed (the menu's), the word being typed included.</summary>
    public IReadOnlyList<Misspelling> Found => _found;

    /// <summary>The words underlined.</summary>
    public IReadOnlyList<Misspelling> Shown => _shown;

    /// <summary>
    /// The words to underline in <paramref name="text"/>, measured once now (the editor's coordinates); drawing only moves
    /// them with the editor.
    /// </summary>
    public void Show(IReadOnlyList<Misspelling> found, IReadOnlyList<Misspelling> shown, EditorText text)
    {
        _found = found;
        _shown = shown;
        var lines = new List<(double, double, double)>();
        foreach (var w in shown.Take(500))
            if (w.End <= text.Text.Length && string.CompareOrdinal(text.Text, w.Start, w.Word, 0, w.Word.Length) == 0)
                lines.AddRange(text.Lines(w.Start, w.End));
        _lines = lines;
        InvalidateVisual();
    }

    /// <summary>After a layout pass: drawn again only when the editor moved (redrawing on every pass would never settle).</summary>
    public void Follow()
    {
        if (_lines.Count == 0 || !_box.IsVisible || VisualParent is null) return;
        if (WhereIsBox() is { } t && Corners(t) != _drawnAt) InvalidateVisual();
    }

    private static (Point, Point) Corners(GeneralTransform t) => (t.Transform(new Point(0, 0)), t.Transform(new Point(100, 100)));

    private GeneralTransform? WhereIsBox()
    {
        try
        {
            return _box.TransformToVisual(this);
        }
        catch (InvalidOperationException)
        {
            return null; // not in the same tree (closing)
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_lines.Count == 0 || !_box.IsVisible || WhereIsBox() is not { } m) return;
        _drawnAt = Corners(m);
        var pen = HighContrast ? WaveHighContrast : Wave;
        foreach (var (left, right, bottom) in _lines)
            if (right - left >= 1) Spelling.DrawWave(dc, pen, left, right, bottom, m);
    }

    private static Pen Frozen(Pen p)
    {
        p.Freeze();
        return p;
    }
}

/// <summary>
/// Spell check in the page view's editors (roadmap 4.1, <see cref="Spelling"/>): WPF's for the plain text boxes, and for
/// Edit Text &amp; Images' paragraph editor its own underlines (<see cref="SpellingUnderlines"/>) from Core's
/// <see cref="SpellChecker"/>, with suggestions, Ignore and Add to dictionary on right-click or the context menu key.
/// </summary>
public sealed partial class PageViewer
{
    private SpellChecker? _paraSpeller;
    private SpellingUnderlines? _paraUnderlines;
    private EditedRanges _paraEdited = new();
    private string _paraText = "";
    private System.Windows.Threading.DispatcherOperation? _paraPending;

    /// <summary>The language the document's text is in, for spell check (the tab reads it); null: the interface's.</summary>
    public Func<string?>? DocumentLanguage { get; set; }

    /// <summary>WPF's spell check on a plain text box the page view opens.</summary>
    private void AttachSpelling(TextBox box) => Spelling.Attach(box, DocumentLanguage?.Invoke());

    /// <summary>
    /// The paragraph editor's own underlines, and its menu (suggestions when spell check is on and Windows has a
    /// dictionary; Cut, Copy and Paste always). The text it opens with isn't checked: only what is typed or changed.
    /// </summary>
    private void AttachParagraphSpelling(RichTextBox box)
    {
        DetachParagraphSpelling();
        Spelling.HookMenu(box, (menu, clicked) =>
        {
            var at = clicked ? box.GetPositionFromPoint(Mouse.GetPosition(box), snapToText: true) : box.CaretPosition;
            FillParagraphMenu(menu, box, at, clicked);
        });
        if (!Spelling.On) return;
        _paraEdited = new EditedRanges();
        _paraText = EditorText.Of(box).Text;
        _paraUnderlines = new SpellingUnderlines(box) { HighContrast = _highContrast };
        _overlay.Children.Add(_paraUnderlines);
        box.SizeChanged += (_, _) => CheckParagraphSpelling(); // the words wrap elsewhere: measured again
        box.SelectionChanged += (_, _) =>
        {
            if (_paraEdited.TypingAt is not null && ReferenceEquals(_editor, box)) CheckParagraphSpelling(); // the word typed shows once the caret leaves it
        };
        // The dictionary of the paragraph's language, ready before the first word is typed (made once per language).
        var language = DocumentLanguage?.Invoke();
        var text = _paraText;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (ReferenceEquals(_editor, box)) Spelling.For(language, text.Length > Spelling.MaxChars ? null : text);
        });
    }

    /// <summary>Settings › "Check spelling as I type" changed: the open editor's underlines go, or come.</summary>
    public void RefreshSpelling()
    {
        switch (_editor)
        {
            case RichTextBox box when _editorParagraph is not null:
                if (!Spelling.On) DetachParagraphSpelling();
                else if (_paraUnderlines is null) AttachParagraphSpelling(box);
                break;
            case TextBox tb:
                if (Spelling.On) AttachSpelling(tb);
                else Spelling.Detach(tb);
                break;
        }
    }

    private void DetachParagraphSpelling()
    {
        if (_paraUnderlines is not null) _overlay.Children.Remove(_paraUnderlines);
        _paraUnderlines = null;
        _paraSpeller = null;
        _paraPending?.Abort();
        _paraPending = null;
    }

    /// <summary>
    /// The paragraph editor's text changed: its spell check runs at Background priority once the typing pauses for a
    /// frame (one pass at a time), never in the keystroke itself.
    /// </summary>
    private void CheckParagraphSpelling()
    {
        if (_paraUnderlines is null || _paraPending is not null) return;
        _paraPending = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, ParagraphSpellingPass);
    }

    /// <summary>
    /// One pass: the editor's text read once, what changed since the last pass marked edited, the words typed looked up
    /// (at most <see cref="Spelling.LookupsPerPass"/> new ones; another pass goes on) in the text's language, and measured.
    /// </summary>
    private void ParagraphSpellingPass()
    {
        _paraPending = null;
        if (_paraUnderlines is not { } lines || _editor is not RichTextBox box) return;
        var text = EditorText.Of(box);
        if (text.Text.Length > Spelling.MaxChars) _paraEdited = new EditedRanges();
        else _paraEdited.Change(_paraText, text.Text);
        _paraText = text.Text;
        if (_paraEdited.IsEmpty || Spelling.For(DocumentLanguage?.Invoke(), text.Text) is not { } speller)
        {
            _paraSpeller = null;
            lines.Show([], [], text);
            return;
        }
        _paraSpeller = speller;
        var (found, complete) = speller.Check(text.Text, _paraEdited.Ranges, Spelling.LookupsPerPass);
        var caret = box.Selection.IsEmpty && text.Offset(box.CaretPosition) is { } c ? c : -1;
        lines.Show(found, _paraEdited.Underlined(found, caret), text);
        if (!complete) CheckParagraphSpelling();
    }

    /// <summary>Fills the paragraph editor's menu about the word at <paramref name="at"/> (right-clicked: the caret goes there).</summary>
    private void FillParagraphMenu(ContextMenu menu, RichTextBox box, TextPointer? at, bool clicked)
    {
        if (_paraSpeller is not { } speller || !ReferenceEquals(_editor, box))
        {
            Spelling.Fill(menu, box, null, [], _ => { }, () => { }, () => { });
            return;
        }
        var text = EditorText.Of(box);
        var found = _paraUnderlines?.Found ?? [];
        var word = at is not null && text.Offset(at) is { } offset ? SpellChecker.At(found, offset) : null;
        if (word is { } still && SpellChecker.Correct(text.Text, still, still.Word) is null) word = null; // typed over since
        if (word is not null && clicked && !box.Selection.Contains(at!))
            box.CaretPosition = at!; // the right-clicked word is the one the menu is about
        Spelling.Fill(menu, box, word?.Word, word is { } m ? speller.Suggestions(m.Word) : [],
            s => CorrectParagraphWord(box, word!.Value, s),
            () =>
            {
                speller.Ignore(word!.Value.Word);
                CheckParagraphSpelling();
            },
            () =>
            {
                if (!speller.Add(word!.Value.Word)) Spelling.AddFailed(this, word.Value.Word);
                CheckParagraphSpelling();
            });
    }

    /// <summary>A suggestion in place of the misspelled word (in the word's own look), when the word is still there.</summary>
    private void CorrectParagraphWord(RichTextBox box, Misspelling word, string suggestion)
    {
        var text = EditorText.Of(box);
        if (SpellChecker.Correct(text.Text, word, suggestion) is null || text.Pointer(word.Start) is not { } from || text.Pointer(word.End) is not { } to) return;
        var range = new TextRange(from, to) { Text = suggestion };
        box.CaretPosition = range.End;
        box.Focus();
    }

    // ───────────────────────────── Dev entries ─────────────────────────────

    /// <summary>The open editor's spell check: its language and the words underlined (dev script).</summary>
    internal string DevSpelling()
    {
        if (_editor is RichTextBox && _paraUnderlines is { } u)
            return $"paragraph {_paraSpeller?.Language ?? "-"}: [{string.Join(", ", u.Shown.Select(m => $"{m.Word}@{m.Start}"))}]";
        if (_editor is RichTextBox) return "paragraph: no spell check";
        if (_editor is TextBox tb) return Spelling.DevState(tb);
        return "spelling: no editor open";
    }

    /// <summary>The menu the open editor would show at an offset of its text (dev script): its items, by header.</summary>
    internal string DevSpellingMenu(int offset)
    {
        Control editor;
        switch (_editor)
        {
            case RichTextBox box when EditorText.Of(box).Pointer(offset) is { } p:
                box.CaretPosition = p;
                box.ContextMenu ??= new ContextMenu();
                FillParagraphMenu(box.ContextMenu, box, p, clicked: false);
                editor = box;
                break;
            case TextBox tb:
                tb.CaretIndex = Math.Clamp(offset, 0, tb.Text.Length);
                tb.ContextMenu ??= new ContextMenu();
                Spelling.FillAt(tb, tb.ContextMenu, tb.CaretIndex);
                editor = tb;
                break;
            default:
                return "spellmenu: no editor open";
        }
        return "spellmenu: " + string.Join(" | ", editor.ContextMenu?.Items.OfType<MenuItem>().Select(i => i.Header as string ?? (i.Command as RoutedUICommand)?.Text) ?? []);
    }

    /// <summary>Runs the open editor's menu item with that header (dev script; after <see cref="DevSpellingMenu"/>).</summary>
    internal void DevSpellingChoose(string header)
    {
        if ((_editor as Control)?.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(i => (i.Header as string) == header) is { } item)
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }
}
