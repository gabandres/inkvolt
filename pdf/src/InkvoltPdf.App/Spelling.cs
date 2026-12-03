using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using InkvoltPdf.Core;
using InkvoltPrint.Windows.Ocr;

namespace InkvoltPdf.App;

/// <summary>
/// Spell check where people type (roadmap 4.1): Windows' own spell checker (its dictionaries and the user's own words), in
/// the language of the text typed (<see cref="TextLanguage"/>: Spanish typed in an English interface is checked in
/// Spanish), else the document's, else the interface's (<see cref="SpellChecker.Languages"/>). Only what a person types or
/// changes is checked (<see cref="EditedRanges"/>): opening a filled field checks nothing. Plain text boxes (sticky notes,
/// text boxes, callouts, Fill &amp; Sign text, form fields, a run of page text) get our own underlines
/// (<see cref="Attach"/>), never WPF's speller (it walked every error on the UI thread and kept a speller per box);
/// Edit Text &amp; Images' paragraph editor draws its own the same way (<c>PageViewer.Spelling.cs</c>). Both offer the
/// same menu: suggestions, Ignore, Add to dictionary; Ignore goes through the one <see cref="SpellChecker"/> of the
/// language, so a word ignored anywhere is left alone everywhere. Settings › "Check spelling as I type" turns it all off.
/// </summary>
internal static class Spelling
{
    /// <summary>Windows' dictionary for one language, as Core's <see cref="ISpellingDictionary"/>.</summary>
    private sealed class WindowsDictionary(WindowsSpelling windows) : ISpellingDictionary
    {
        private readonly HashSet<string> _addedThisRun = new(StringComparer.Ordinal);
        public string Language => windows.Language;
        public bool IsKnown(string word) => _addedThisRun.Contains(word) || windows.IsKnown(word);
        public IReadOnlyList<string> Suggest(string word) => windows.Suggest(word);
        public bool Add(string word)
        {
            if (!KeepUserDictionary) return windows.Add(word);
            _addedThisRun.Add(word);
            return true;
        }
    }

    /// <summary>The dev script's runs: Add to dictionary keeps the word for the run only, and never writes the user's dictionary.</summary>
    public static bool KeepUserDictionary { get; set; }

    /// <summary>New words looked up in Windows' dictionary per pass on the UI thread; more wait for the next pass.</summary>
    public const int LookupsPerPass = 40;

    /// <summary>A text longer than this (a pasted book) isn't spell checked.</summary>
    public const int MaxChars = 100_000;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, SpellChecker?> ByKey = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, SpellChecker> ByLanguage = new(StringComparer.OrdinalIgnoreCase);
    private static IReadOnlyList<string>? _available;

    /// <summary>Settings › "Check spelling as I type".</summary>
    public static bool On => AppSettings.Current.SpellCheck;

    /// <summary>The languages Windows has a dictionary for (read once).</summary>
    private static IReadOnlyList<string> Available
    {
        get
        {
            lock (Gate) return _available ??= WindowsSpelling.SupportedLanguages();
        }
    }

    /// <summary>
    /// The spell checker for <paramref name="text"/> typed into a document whose text is in
    /// <paramref name="documentLanguage"/> (null: it doesn't say): the text's own language when it tells
    /// (<see cref="TextLanguage"/>), else the document's, the interface's or Windows'. One per language for the app's
    /// session (so Ignore holds everywhere); null when spell check is off or Windows has a dictionary for none of them.
    /// </summary>
    public static SpellChecker? For(string? documentLanguage, string? text = null)
    {
        if (!On) return null;
        var ui = AppLanguage.Current.Name;
        var preferred = SpellChecker.Languages(documentLanguage, ui, CultureInfo.CurrentCulture.Name);
        if (!string.IsNullOrEmpty(text) && TextLanguage.Tag(text, Available, preferred) is { } guessed
            && Make("text|" + guessed, [guessed]) is { } own)
            return own;
        return Make(ui + "|" + documentLanguage, preferred);
    }

    /// <summary>The checker of the first of <paramref name="tags"/> Windows has a dictionary for, remembered by <paramref name="key"/>.</summary>
    private static SpellChecker? Make(string key, IReadOnlyList<string> tags)
    {
        lock (Gate)
        {
            if (ByKey.TryGetValue(key, out var known)) return known;
            SpellChecker? found = null;
            foreach (var tag in tags)
            {
                if (ByLanguage.TryGetValue(tag, out found)) break;
                // Its own checker, made and used on the UI thread (Recognize Text's, PageOcr's, are used on its workers).
                WindowsSpelling? windows;
                try
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    windows = WindowsSpelling.Create(tag);
                    if (windows is not null) Log.Write($"Spell check: {windows.Language} dictionary ready in {clock.ElapsedMilliseconds} ms.");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Write($"Spell check: no spell checker for {tag}: {ex.Message}");
                    windows = null;
                }
                if (windows is null) continue;
                if (!ByLanguage.TryGetValue(windows.Language, out found))
                    ByLanguage[windows.Language] = found = new SpellChecker(new WindowsDictionary(windows));
                ByLanguage.TryAdd(tag, found);
                break;
            }
            if (found is null) Log.Write($"Spell check: Windows has no dictionary for {string.Join(", ", tags)}.");
            return ByKey[key] = found;
        }
    }

    // ───────────────────────────── Plain text boxes ─────────────────────────────

    /// <summary>
    /// One text box's spell check: what was typed in it (<see cref="EditedRanges"/>), the words of that its checker
    /// doesn't know, and the layer that underlines them. A pass runs at Background priority after a change, one at a
    /// time, and looks up at most <see cref="LookupsPerPass"/> new words (another pass goes on).
    /// </summary>
    private sealed class BoxSpelling
    {
        public readonly TextBox Box;
        public readonly string? DocumentLanguage;
        public EditedRanges Edited = new();
        public string Text;
        public SpellChecker? Checker;
        public IReadOnlyList<Misspelling> Found = [];
        public bool Enabled = true;
        private DispatcherOperation? _pending;
        private Underlines? _layer;

        public BoxSpelling(TextBox box, string? documentLanguage)
        {
            Box = box;
            DocumentLanguage = documentLanguage;
            Text = box.Text;
        }

        public void Changed()
        {
            if (!Enabled) return;
            var now = Box.Text;
            if (now.Length > MaxChars || Text.Length > MaxChars) Edited = new EditedRanges(); // too long: nothing checked
            else Edited.Change(Text, now);
            Text = now;
            _layer?.InvalidateVisual(); // the words moved: those no longer where they were aren't drawn
            Schedule();
        }

        public void Schedule()
        {
            if (_pending is not null || !Enabled) return;
            if (Edited.IsEmpty)
            {
                Show([]);
                return;
            }
            _pending = Box.Dispatcher.BeginInvoke(DispatcherPriority.Background, Pass);
        }

        private void Pass()
        {
            _pending = null;
            if (!Enabled) return;
            if (!On || Text.Length > MaxChars || For(DocumentLanguage, Text) is not { } checker)
            {
                Checker = null;
                Show([]);
                return;
            }
            Checker = checker;
            var (found, complete) = checker.Check(Text, Edited.Ranges, LookupsPerPass);
            Show(found);
            if (!complete) Schedule();
        }

        private void Show(IReadOnlyList<Misspelling> found)
        {
            Found = found;
            if (found.Count > 0 && _layer is null && Box.IsLoaded && AdornerLayer.GetAdornerLayer(Box) is { } adorners)
                adorners.Add(_layer = new Underlines(this));
            _layer?.InvalidateVisual();
        }

        /// <summary>The words underlined now: the word being typed waits for the caret to leave it.</summary>
        public IReadOnlyList<Misspelling> Underlined => Edited.Underlined(Found, Box.SelectionLength > 0 ? -1 : Box.CaretIndex);

        public void Redraw() => _layer?.InvalidateVisual();

        public void Shown()
        {
            if (Enabled && Found.Count > 0) Show(Found);
        }

        /// <summary>Off the screen (the editor closed): the layer goes, and with it the only thing holding the box.</summary>
        public void Hidden()
        {
            if (_layer is not null) AdornerLayer.GetAdornerLayer(Box)?.Remove(_layer);
            _layer = null;
        }

        public void Stop()
        {
            Enabled = false;
            _pending?.Abort();
            _pending = null;
            Found = [];
            Checker = null;
            Hidden();
        }

        public void Start()
        {
            Enabled = true;
            Text = Box.Text;
            Schedule();
        }
    }

    /// <summary>A wavy red line under each misspelled word of a text box, over it (its adorner).</summary>
    private sealed class Underlines(BoxSpelling spelling) : Adorner(spelling.Box)
    {
        private static readonly Pen Wave = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23)), 1));

        protected override void OnRender(DrawingContext dc)
        {
            var box = spelling.Box;
            var words = spelling.Underlined;
            if (words.Count == 0 || !box.IsVisible) return;
            var text = spelling.Text;
            var pen = SystemParameters.HighContrast ? new Pen(SystemColors.HighlightBrush, 1.5) : Wave;
            var inside = new Rect(box.RenderSize);
            inside.Inflate(-box.BorderThickness.Left, -box.BorderThickness.Top);
            if (inside.IsEmpty) return;
            dc.PushClip(new RectangleGeometry(inside)); // scrolled out of the box: not drawn
            foreach (var w in words.Take(500))
            {
                // Typed over since it was checked: not underlined until it is checked again.
                if (w.End > text.Length || string.CompareOrdinal(text, w.Start, w.Word, 0, w.Word.Length) != 0) continue;
                foreach (var (left, right, bottom) in Lines(box, w))
                    if (right - left >= 1 && bottom > inside.Top && bottom - 20 < inside.Bottom) DrawWave(dc, pen, left, right, bottom, null);
            }
            dc.Pop();
        }

        /// <summary>The word as it shows: one stretch on its line, or one per line when it wraps.</summary>
        private static List<(double Left, double Right, double Bottom)> Lines(TextBox box, Misspelling w)
        {
            var a = box.GetRectFromCharacterIndex(w.Start);
            var b = box.GetRectFromCharacterIndex(w.End - 1, trailingEdge: true);
            if (a.IsEmpty || b.IsEmpty) return [];
            if (Math.Abs(a.Bottom - b.Bottom) < Math.Max(1, a.Height / 2) && b.X >= a.X) return [(a.X, b.X, a.Bottom)];
            var result = new List<(double, double, double)>();
            for (var i = w.Start; i < w.End; i++)
            {
                var l = box.GetRectFromCharacterIndex(i);
                var r = box.GetRectFromCharacterIndex(i, trailingEdge: true);
                if (l.IsEmpty || r.IsEmpty) continue;
                if (result.Count > 0 && Math.Abs(result[^1].Item3 - l.Bottom) < l.Height / 2)
                    result[^1] = (Math.Min(result[^1].Item1, Math.Min(l.X, r.X)), Math.Max(result[^1].Item2, Math.Max(l.X, r.X)), result[^1].Item3);
                else result.Add((Math.Min(l.X, r.X), Math.Max(l.X, r.X), l.Bottom));
            }
            return result;
        }
    }

    /// <summary>The wavy line from <paramref name="left"/> to <paramref name="right"/> just above <paramref name="bottom"/>, through <paramref name="to"/> when given.</summary>
    public static void DrawWave(DrawingContext dc, Pen pen, double left, double right, double bottom, GeneralTransform? to)
    {
        Point P(double x, double y) => to?.Transform(new Point(x, y)) ?? new Point(x, y);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            var y = bottom - 1.5;
            c.BeginFigure(P(left, y), false, false);
            var up = true;
            for (var x = left + 2; x <= right + 0.5; x += 2, up = !up)
                c.LineTo(P(x, up ? y - 1.5 : y), true, false);
        }
        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }

    private static Pen Frozen(Pen p)
    {
        p.Freeze();
        return p;
    }

    private static readonly ConditionalWeakTable<TextBox, BoxSpelling> Attached = new();

    /// <summary>
    /// Spell check on a text box people type into, with <see cref="Menu"/> on right-click, the context menu key and
    /// Shift+F10. What the box holds now is never checked: only what is typed or changed from here on. Nothing when spell
    /// check is off; again on a box already attached, it turns its spell check back on.
    /// </summary>
    public static void Attach(TextBox box, string? documentLanguage)
    {
        if (!On) return;
        if (Attached.TryGetValue(box, out var known))
        {
            if (!known.Enabled) known.Start();
            return;
        }
        var s = new BoxSpelling(box, documentLanguage);
        Attached.Add(box, s);
        box.TextChanged += (_, _) => s.Changed();
        box.SelectionChanged += (_, _) =>
        {
            if (s.Found.Count > 0) s.Redraw(); // the word being typed shows once the caret leaves it
        };
        box.SizeChanged += (_, _) => s.Redraw();
        box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => s.Redraw()));
        box.Loaded += (_, _) => s.Shown();
        box.Unloaded += (_, _) => s.Hidden();
        HookMenu(box, (menu, clicked) =>
        {
            var index = clicked ? box.GetCharacterIndexFromPoint(Mouse.GetPosition(box), snapToText: true) : box.CaretIndex;
            FillAt(box, menu, index < 0 ? box.CaretIndex : index);
        });
        // The dictionary of the language the box is in, ready before the first word is typed (made once per language).
        box.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (s.Enabled && box.IsLoaded) For(documentLanguage, s.Text.Length > MaxChars ? null : s.Text);
        });
    }

    /// <summary>Spell check off in a text box: the setting was turned off, or its editor closed (its underlines go).</summary>
    public static void Detach(TextBox box)
    {
        if (Attached.TryGetValue(box, out var s)) s.Stop();
    }

    /// <summary>Fills a text box's menu (<see cref="Attach"/>) about the word at <paramref name="index"/>.</summary>
    public static void FillAt(TextBox box, ContextMenu menu, int index)
    {
        if (!Attached.TryGetValue(box, out var s) || !s.Enabled || s.Checker is not { } checker
            || SpellChecker.At(s.Found, index) is not { } m || SpellChecker.Correct(box.Text, m, m.Word) is null)
        {
            Fill(menu, box, null, [], _ => { }, () => { }, () => { });
            return;
        }
        Fill(menu, box, m.Word, checker.Suggestions(m.Word),
            suggestion =>
            {
                if (SpellChecker.Correct(box.Text, m, suggestion) is null) return; // typed over since
                box.Select(m.Start, m.Word.Length);
                box.SelectedText = suggestion;
                box.Select(m.Start + suggestion.Length, 0);
            },
            () =>
            {
                checker.Ignore(m.Word);
                s.Schedule();
            },
            () =>
            {
                if (!checker.Add(m.Word)) AddFailed(box, m.Word);
                s.Schedule();
            });
    }

    /// <summary>A text box's spell check as the dev script logs it: its language and the words underlined.</summary>
    public static string DevState(TextBox box) =>
        Attached.TryGetValue(box, out var s)
            ? $"textbox {s.Enabled} {s.Checker?.Language ?? "-"}: [{string.Join(", ", s.Underlined.Select(m => $"{m.Word}@{m.Start}"))}]"
            : "textbox: no spell check";

    private static readonly ConditionalWeakTable<Control, ContextMenu> Hooked = new();

    /// <summary>
    /// The context menu of an editor that spell checks. It is set at once: WPF's text editor puts up its own Cut, Copy and
    /// Paste menu (and says the opening was handled) when a box has none. It is filled just before it opens, from the input
    /// that opens it: a right-button press (the word under the pointer), the context menu key or Shift+F10 (the word at
    /// the caret); and on ContextMenuOpening, for any other way, when it isn't open yet. Once per editor.
    /// </summary>
    /// <param name="fill">Fills the menu; true: opened with the mouse (the word under the pointer), false: from the keyboard.</param>
    public static ContextMenu HookMenu(Control box, Action<ContextMenu, bool> fill)
    {
        if (Hooked.TryGetValue(box, out var hooked)) return hooked;
        var menu = new ContextMenu { PlacementTarget = box };
        // The menu takes the focus while it is open; the box gets it back after (the page view's editors close when it leaves).
        menu.Closed += (_, _) => box.Dispatcher.BeginInvoke(() =>
        {
            if (box.IsVisible) box.Focus();
        });
        Fill(menu, box, null, [], _ => { }, () => { }, () => { });
        box.ContextMenu = menu;
        Hooked.Add(box, menu);
        box.PreviewMouseRightButtonDown += (_, _) => fill(menu, true);
        box.PreviewKeyDown += (_, e) =>
        {
            var shiftF10 = (e.Key == Key.F10 || (e.Key == Key.System && e.SystemKey == Key.F10)) && Keyboard.Modifiers == ModifierKeys.Shift;
            if (e.Key == Key.Apps || shiftF10) fill(menu, false);
        };
        box.AddHandler(FrameworkElement.ContextMenuOpeningEvent, new ContextMenuEventHandler((_, e) =>
        {
            if (!menu.IsOpen) fill(menu, !(e.CursorLeft < 0 && e.CursorTop < 0));
        }), handledEventsToo: true);
        return menu;
    }

    /// <summary>A new menu for a word (the developer script's look at one).</summary>
    public static ContextMenu Menu(Control target, string? word, IReadOnlyList<string> suggestions, Action<string> correct, Action ignore, Action add)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        Fill(menu, target, word, suggestions, correct, ignore, add);
        return menu;
    }

    /// <summary>
    /// The menu for a word: its suggestions (or "No suggestions"), Ignore and Add to dictionary when
    /// <paramref name="word"/> is misspelled, then Cut, Copy and Paste on <paramref name="target"/>.
    /// </summary>
    public static void Fill(ContextMenu menu, Control target, string? word, IReadOnlyList<string> suggestions, Action<string> correct, Action ignore, Action add)
    {
        menu.Items.Clear();
        if (word is not null)
        {
            foreach (var s in suggestions)
            {
                var item = new MenuItem { Header = s, FontWeight = FontWeights.SemiBold };
                item.Click += (_, _) => correct(s);
                menu.Items.Add(item);
            }
            if (suggestions.Count == 0) menu.Items.Add(new MenuItem { Header = Strings.Spell_NoSuggestions, IsEnabled = false });
            menu.Items.Add(new Separator());
            var ig = new MenuItem { Header = Strings.Spell_Ignore };
            ig.Click += (_, _) => ignore();
            menu.Items.Add(ig);
            var ad = new MenuItem { Header = Strings.Spell_AddToDictionary };
            ad.Click += (_, _) => add();
            menu.Items.Add(ad);
            menu.Items.Add(new Separator());
        }
        foreach (var command in new[] { ApplicationCommands.Cut, ApplicationCommands.Copy, ApplicationCommands.Paste })
            menu.Items.Add(new MenuItem { Command = command, CommandTarget = target });
    }

    /// <summary>Windows didn't take the word: said, never silently dropped.</summary>
    public static void AddFailed(FrameworkElement owner, string? word) =>
        Prompt.Error(Window.GetWindow(owner), Strings.Spell_AddFailedTitle, Loc.Format(Strings.Spell_AddFailed, word ?? ""));
}
