using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using InkvoltPdf.Core;

namespace InkvoltPdf.App;

/// <summary>A bookmark in the Bookmarks pane: what it shows, where it leads, and its place in the tree.</summary>
public sealed class BookmarkNode : INotifyPropertyChanged
{
    private string _title;
    private bool _expanded;
    private bool _selected;
    private bool _editing;
    private string _editText = "";

    public BookmarkNode(string title, int pageIndex, double? top, BookmarkNode? parent, bool bold = false, bool italic = false)
    {
        _title = title;
        PageIndex = pageIndex;
        Top = top;
        Parent = parent;
        Weight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        Style = italic ? FontStyles.Italic : FontStyles.Normal;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public int PageIndex { get; }
    public double? Top { get; }
    public BookmarkNode? Parent { get; }
    public FontWeight Weight { get; }
    public FontStyle Style { get; }
    public ObservableCollection<BookmarkNode> Children { get; } = [];

    /// <summary>Not in the file yet: added with Ctrl+B and waiting for its title (Enter commits, Esc drops it).</summary>
    public bool IsNew { get; init; }

    public bool IsExpanded
    {
        get => _expanded;
        set => Set(ref _expanded, value);
    }

    public bool IsSelected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    public bool IsEditing
    {
        get => _editing;
        set
        {
            if (!Set(ref _editing, value)) return;
            OnChanged(nameof(TitleVisibility));
            OnChanged(nameof(EditorVisibility));
        }
    }

    public string EditText
    {
        get => _editText;
        set => Set(ref _editText, value);
    }

    public Visibility TitleVisibility => _editing ? Visibility.Hidden : Visibility.Visible;
    public Visibility EditorVisibility => _editing ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Index path from the top level ([2, 0] = first child of the third top-level bookmark).</summary>
    public int[] PathIn(IList<BookmarkNode> roots)
    {
        var path = new List<int>();
        for (var n = this; n is not null; n = n.Parent)
            path.Insert(0, (n.Parent?.Children ?? roots).IndexOf(n));
        return [.. path];
    }

    public IEnumerable<BookmarkNode> SelfAndDescendants() => Children.SelectMany(c => c.SelfAndDescendants()).Prepend(this);

    public override string ToString() => Title;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(name!);
        return true;
    }

    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// The Bookmarks pane: the outline as an editable tree. Shown at once from MuPDF's outline, then replaced by the
/// document's own bookmarks (read with <see cref="Bookmarks.Read"/>), which can be edited: add for the current view
/// (Ctrl+B), rename (F2 or double-click, inline), delete (Del), drag to reorder or nest, set the destination to the current
/// view. Each change is one undoable edit, made on the bookmarks read from the bytes being edited (by index path).
/// </summary>
public partial class DocumentTab
{
    private const string BookmarkFormat = "InkvoltPdf.Bookmark";

    private readonly ObservableCollection<BookmarkNode> _bookmarks = [];
    /// <summary>The bytes the tree was read from (edits need the tree to match the document); null = read-only outline.</summary>
    private byte[]? _bookmarksFrom;
    private int _outlineGeneration;
    /// <summary>The outline wasn't read for the content now shown (the pane was hidden): <see cref="LoadOutline"/> when the pane shows.</summary>
    private bool _outlineStale = true;
    private int[]? _selectAfterLoad;
    private bool _outlineJustNavigated;
    private bool _suppressNavigate;
    private Point _bookmarkDragStart;
    private BookmarkNode? _bookmarkDragNode;
    private BookmarkDropAdorner? _bookmarkDrop;

    private bool BookmarksEditable => Session.IsPdf && _bookmarksFrom is not null && ReferenceEquals(_bookmarksFrom, Session.Data);

    private void InitBookmarks()
    {
        Outline.ItemsSource = _bookmarks;
        // Screen readers name each bookmark by its title; selection and expansion live in the node.
        var style = new Style(typeof(TreeViewItem), Outline.TryFindResource(typeof(TreeViewItem)) as Style);
        style.Setters.Add(new Setter(System.Windows.Automation.AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(BookmarkNode.Title))));
        style.Setters.Add(new Setter(TreeViewItem.IsExpandedProperty, new System.Windows.Data.Binding(nameof(BookmarkNode.IsExpanded)) { Mode = System.Windows.Data.BindingMode.TwoWay }));
        style.Setters.Add(new Setter(TreeViewItem.IsSelectedProperty, new System.Windows.Data.Binding(nameof(BookmarkNode.IsSelected)) { Mode = System.Windows.Data.BindingMode.TwoWay }));
        Outline.ItemContainerStyle = style;

        // A click that changes the selection navigates once; clicking the already-selected bookmark navigates again.
        Outline.SelectedItemChanged += (_, e) =>
        {
            BookmarkDeleteButton.IsEnabled = e.NewValue is BookmarkNode { IsNew: false } && BookmarksEditable;
            if (e.NewValue is not BookmarkNode n || _suppressNavigate || n.IsEditing) return;
            _outlineJustNavigated = Mouse.LeftButton == MouseButtonState.Pressed;
            NavigateTo(n);
        };
        Outline.PreviewMouseLeftButtonUp += (_, e) =>
        {
            var again = !_outlineJustNavigated;
            _outlineJustNavigated = false;
            _bookmarkDragNode = null;
            // Only a click on the selected bookmark's own header re-navigates (not the expander, the scroll bar or blank space).
            if (again && Outline.SelectedItem is BookmarkNode { IsEditing: false } n && HeaderItemUnder(e.OriginalSource) is { IsSelected: true } item && ReferenceEquals(item.DataContext, n))
                NavigateTo(n);
        };
        Outline.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var item = HeaderItemUnder(e.OriginalSource);
            if (e.ClickCount == 2 && item?.DataContext is BookmarkNode { IsEditing: false } dbl)
            {
                BeginRename(dbl);
                e.Handled = true;
                return;
            }
            _bookmarkDragStart = e.GetPosition(Outline);
            _bookmarkDragNode = item?.DataContext as BookmarkNode;
        };
        Outline.PreviewMouseMove += OnBookmarkDragMove;
        Outline.DragOver += OnBookmarkDragOver;
        Outline.DragLeave += (_, _) => HideBookmarkDrop();
        Outline.Drop += OnBookmarkDrop;
        // Right-click selects the bookmark under the pointer (without jumping to it) for the context menu.
        Outline.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (HeaderItemUnder(e.OriginalSource)?.DataContext is not BookmarkNode n) return;
            _suppressNavigate = true;
            n.IsSelected = true;
            _suppressNavigate = false;
        };
        Outline.KeyDown += (_, e) =>
        {
            if (Outline.SelectedItem is not BookmarkNode n || n.IsEditing || Keyboard.Modifiers != ModifierKeys.None) return;
            switch (e.Key)
            {
                case Key.F2:
                    BeginRename(n);
                    e.Handled = true;
                    break;
                case Key.Delete:
                    _ = DeleteBookmark(n);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    NavigateTo(n);
                    e.Handled = true;
                    break;
            }
        };
        Outline.ContextMenu = BuildBookmarkMenu();
        BookmarkDeleteButton.Click += (_, _) =>
        {
            if (Outline.SelectedItem is BookmarkNode n) _ = DeleteBookmark(n);
        };
        BookmarkExpandButton.Click += (_, _) => ExpandAll(true);
        BookmarkCollapseButton.Click += (_, _) => ExpandAll(false);
    }

    private ContextMenu BuildBookmarkMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action<BookmarkNode?> run, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => run(Outline.SelectedItem as BookmarkNode);
            menu.Items.Add(mi);
            return mi;
        }
        var add = Item(Strings.Bookmarks_MenuAdd, _ => AddBookmarkForView(), Cmd.GestureText(Cmd.AddBookmark));
        var child = Item(Strings.Bookmarks_MenuAddChild, n => AddBookmarkForView(asChildOf: n));
        var rename = Item(Strings.Bookmarks_MenuRename, n => { if (n is not null) BeginRename(n); }, "F2");
        var delete = Item(Strings.Bookmarks_MenuDelete, n => { if (n is not null) _ = DeleteBookmark(n); }, "Del");
        var retarget = Item(Strings.Bookmarks_MenuSetDestination, n => { if (n is not null) _ = SetBookmarkDestination(n); });
        var fromHeadings = Item(Strings.Cmd_BookmarksFromHeadings.Replace("_", ""), n => _ = BookmarksFromHeadings());
        menu.Items.Add(new Separator());
        Item(Strings.Bookmarks_MenuExpandAll, _ => ExpandAll(true));
        Item(Strings.Bookmarks_MenuCollapseAll, _ => ExpandAll(false));
        menu.Opened += (_, _) =>
        {
            var editable = BookmarksEditable && !IsBusy;
            var hasNode = Outline.SelectedItem is BookmarkNode { IsNew: false };
            add.IsEnabled = fromHeadings.IsEnabled = editable;
            child.IsEnabled = rename.IsEnabled = delete.IsEnabled = retarget.IsEnabled = editable && hasNode;
        };
        return menu;
    }

    // ───────────────────────────── Loading ─────────────────────────────

    /// <summary>
    /// Shows the outline: MuPDF's at once (first load), then the document's bookmarks read in the background, which can
    /// be edited. Expanded bookmarks stay expanded across edits. Read only while the Bookmarks pane is shown, else when it
    /// next is (<see cref="_outlineStale"/>): a file opened in place isn't read into memory, nor any file parsed, for a
    /// pane no one looks at.
    /// </summary>
    private void LoadOutline(bool now = false)
    {
        var generation = ++_outlineGeneration;
        _bookmarksFrom = null;
        BookmarkTools.IsEnabled = false;
        if (_pane != NavPaneKind.Bookmarks && !now)
        {
            _outlineStale = true;
            return;
        }
        _outlineStale = false;
        var expanded = _bookmarks.SelectMany(b => b.SelfAndDescendants()).Where(b => b.IsExpanded).Select(b => PathKey(b.PathIn(_bookmarks))).ToHashSet();
        if (_bookmarks.Count == 0 || !Session.IsPdf)
        {
            // MuPDF's outline is read off the UI thread (it opens the document's text instance); the editable bookmarks
            // read below win should they arrive first.
            var engine = Session.Engine;
            _ = Task.Run(engine.GetOutline).ContinueWith(t =>
            {
                if (_disposed || generation != _outlineGeneration || _bookmarksFrom is not null || !ReferenceEquals(engine, Session.Engine)) return;
                if (t.Exception is not null) return; // the engine was replaced or closed meanwhile
                Fill(t.Result.Select(FromEngine).ToList(), expanded);
            }, TaskScheduler.FromCurrentSynchronizationContext());
            if (!Session.IsPdf) return;
        }

        var session = Session;
        var key = session.ContentKey;
        // With the other views' readers, over one read on the content's worker: a file opened in place is read there, not on
        // the UI thread.
        _ = DocumentReads.For(session).ReadAsync(DocumentReaders.Bookmarks).ContinueWith(t =>
        {
            if (_disposed || generation != _outlineGeneration || !ReferenceEquals(key, Session.ContentKey)) return;
            if (t.IsFaulted)
            {
                Log.Write($"Bookmarks unreadable for editing: {t.Exception?.GetBaseException().Message}");
                return; // MuPDF's outline stays, read-only
            }
            var data = Session.Data; // already read, by the worker
            Fill(t.Result.Select(b => FromCore(b, null)).ToList(), expanded);
            _bookmarksFrom = data;
            BookmarkTools.IsEnabled = true;
            if (_selectAfterLoad is { } path && Find(path) is { } select)
            {
                for (var p = select.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
                _suppressNavigate = true;
                select.IsSelected = true;
                _suppressNavigate = false;
            }
            _selectAfterLoad = null;
        }, TaskScheduler.FromCurrentSynchronizationContext());

        static BookmarkNode FromEngine(OutlineNode o) => Build(new BookmarkNode(o.Title, o.PageIndex, o.TargetY, null), o.Children, FromEngineChild);
        static BookmarkNode FromEngineChild(OutlineNode o, BookmarkNode parent) => Build(new BookmarkNode(o.Title, o.PageIndex, o.TargetY, parent), o.Children, FromEngineChild);
        static BookmarkNode FromCore(Bookmark b, BookmarkNode? parent)
        {
            var node = new BookmarkNode(b.Title, b.PageIndex, b.Top, parent, b.Bold, b.Italic) { IsExpanded = b.Open };
            foreach (var c in b.Children) node.Children.Add(FromCore(c, node));
            return node;
        }
        static BookmarkNode Build(BookmarkNode node, IReadOnlyList<OutlineNode> children, Func<OutlineNode, BookmarkNode, BookmarkNode> make)
        {
            foreach (var c in children) node.Children.Add(make(c, node));
            return node;
        }
    }

    private static string PathKey(int[] path) => string.Join('/', path);

    private void Fill(List<BookmarkNode> roots, HashSet<string> expanded)
    {
        _bookmarks.Clear();
        foreach (var r in roots) _bookmarks.Add(r);
        if (expanded.Count > 0)
            foreach (var n in _bookmarks.SelectMany(b => b.SelfAndDescendants()))
                if (expanded.Contains(PathKey(n.PathIn(_bookmarks)))) n.IsExpanded = true;
        NoBookmarks.Visibility = _bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoBookmarksText.Text = Session.IsPdf
            ? Loc.Format(Strings.Bookmarks_NoneAdd, Cmd.GestureText(Cmd.AddBookmark))
            : Strings.Bookmarks_None;
    }

    private BookmarkNode? Find(int[] path)
    {
        IList<BookmarkNode> list = _bookmarks;
        BookmarkNode? node = null;
        foreach (var i in path)
        {
            if (i < 0 || i >= list.Count) return null;
            node = list[i];
            list = node.Children;
        }
        return node;
    }

    private void NavigateTo(BookmarkNode node)
    {
        if (node.PageIndex >= 0 && node.PageIndex < Viewer.PageCount) ActiveView.GoToPage(node.PageIndex, node.Top);
    }

    private void ExpandAll(bool expand)
    {
        foreach (var n in _bookmarks.SelectMany(b => b.SelfAndDescendants()))
            if (n.Children.Count > 0) n.IsExpanded = expand;
    }

    // ───────────────────────────── Editing ─────────────────────────────

    /// <summary>True when the tree matches the document and no edit is running; else says why not.</summary>
    private bool CanEditBookmarks()
    {
        if (BookmarksEditable && !IsBusy) return true;
        Notify(!Session.IsPdf ? Strings.Bookmarks_OnlyPdf : IsBusy ? Strings.Bookmarks_WaitForChange : Strings.Bookmarks_StillLoading);
        return false;
    }

    /// <summary>
    /// Bookmarks from Headings: finds the headings (<see cref="HeadingBookmarks"/>), shows the bookmarks they make, nested
    /// by level, then writes them in place of the bookmarks or after them, as one undoable edit.
    /// </summary>
    public async Task BookmarksFromHeadings()
    {
        if (!Session.IsPdf || Viewer.PageCount == 0 || !await SettleAsync()) return;
        var owner = Window.GetWindow(this);
        var engine = Session.Engine;
        var data = Session.Data;
        IReadOnlyList<FoundHeading> headings;
        int existing;
        // Every page's text is read: on a long file that takes a while, so it shows its progress and can be stopped.
        using (BeginBusy(null))
        using (var progress = new ProgressPrompt(owner, Strings.Bookmarks_FindingHeadings, Strings.Review_Starting))
        {
            try
            {
                var password = Session.Password;
                (headings, existing) = await Task.Run(() => (HeadingBookmarks.Find(engine, PageProgress(progress, Strings.Bookmarks_FindingHeadings), progress.Token),
                    Count(Bookmarks.Read(data, password))), progress.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // The document closed under the search, or something in it stopped MuPDF or PDFsharp: said, nothing changed.
                Log.Write($"Bookmarks from headings: {ex}");
                if (!_disposed) Prompt.Error(owner, Strings.Organize_PagesUnreadableTitle, Strings.Organize_PagesUnreadableBody);
                return;
            }
        }
        if (_disposed || !ReferenceEquals(data, Session.Data)) return;
        if (headings.Count == 0)
        {
            Prompt.Info(owner, Strings.Bookmarks_NoHeadingsTitle, Strings.Bookmarks_NoHeadingsBody);
            return;
        }

        var dlg = new FormDialog(owner, Strings.Bookmarks_FromHeadingsTitle, Strings.Bookmarks_MakeButton, 520);
        dlg.AddNote(Loc.Plural(headings.Count, Strings.Bookmarks_HeadingsFound_One, Strings.Bookmarks_HeadingsFound_Many));
        var preview = dlg.Add(null, new TextBox
        {
            IsReadOnly = true, Height = 220, TextWrapping = TextWrapping.NoWrap, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        System.Windows.Automation.AutomationProperties.SetName(preview, Strings.Bookmarks_PreviewName);
        var deepest = headings.Max(h => h.Level);
        var levels = dlg.AddChoice(Strings.Bookmarks_HeadingLevels, [Strings.Bookmarks_AllLevels, Strings.Bookmarks_Level1, Strings.Bookmarks_Levels2, Strings.Bookmarks_Levels3]);
        levels.IsEnabled = deepest > 1;
        var replace = existing > 0
            ? dlg.AddChoice(Loc.Plural(existing, Strings.Bookmarks_ExistingCount_One, Strings.Bookmarks_ExistingCount_Many), [Strings.Bookmarks_ReplaceThem, Strings.Bookmarks_AddAfterThem])
            : null;
        int Deepest() => levels.SelectedIndex is > 0 and var i ? i : 6;
        void Show()
        {
            var lines = new List<string>();
            void Walk(IReadOnlyList<Bookmark> nodes, int depth)
            {
                foreach (var b in nodes)
                {
                    lines.Add(new string(' ', depth * 4) + Loc.Format(Strings.Bookmarks_PreviewLine, b.Title, PageLabel(b.PageIndex)));
                    Walk(b.Children, depth + 1);
                }
            }
            Walk(HeadingBookmarks.Tree(headings, Deepest()), 0);
            preview.Text = lines.Count > 0 ? string.Join("\n", lines) : Strings.Bookmarks_PreviewNone;
        }
        levels.SelectionChanged += (_, _) => Show();
        Show();
        dlg.Validate(() => headings.Any(h => h.Level <= Deepest()) ? null : Strings.Bookmarks_PreviewNone);
        if (!dlg.ShowModal() || _disposed || !ReferenceEquals(data, Session.Data)) return;
        var depthLimit = Deepest();
        var made = headings.Count(h => h.Level <= depthLimit);
        var replacing = replace is null || replace.SelectedIndex == 0;
        _selectAfterLoad = null;
        await RunEdit(Loc.Plural(made, Strings.Bookmarks_EditFromHeadings_One, Strings.Bookmarks_EditFromHeadings_Many),
            (d, pw) => HeadingBookmarks.Write(d, pw, headings, replacing, depthLimit), change: DocumentChange.Bookmarks);
        ShowPane(NavPaneKind.Bookmarks);

        static int Count(IReadOnlyList<Bookmark> tree) => tree.Sum(b => 1 + Count(b.Children));
    }

    /// <summary>One undoable edit of the bookmarks, applied to those read from the bytes being edited.</summary>
    private Task<bool> EditBookmarks(string label, Func<IReadOnlyList<Bookmark>, IReadOnlyList<Bookmark>> change, int[]? selectAfter = null)
    {
        _selectAfterLoad = selectAfter;
        return RunEdit(label, (d, pw) => Bookmarks.SetOutline(d, pw, change(Bookmarks.Read(d, pw))), change: DocumentChange.Bookmarks);
    }

    /// <summary>
    /// Ctrl+B: a new bookmark for the page (and spot) in view, after the selected one (or as its child), titled with the
    /// selected text or the page; its title is typed in place and the bookmark is added on Enter.
    /// </summary>
    public void AddBookmarkForView(BookmarkNode? asChildOf = null)
    {
        if (!Session.IsPdf || Viewer.PageCount == 0) return;
        ShowPane(NavPaneKind.Bookmarks);
        if (!CanEditBookmarks()) return;
        CancelNewBookmarks();
        var (page, top) = Viewer.ViewTarget();
        var title = Viewer.HasSelection && Viewer.SelectionIsOnOnePage ? Viewer.GetSelectedText().ReplaceLineEndings(" ").Trim() : "";
        if (title.Length is 0 or > 120) title = Loc.Format(Strings.Bookmarks_PageTitle, page + 1);

        var selected = Outline.SelectedItem as BookmarkNode;
        BookmarkNode node;
        if (asChildOf is not null)
        {
            node = new BookmarkNode(title, page, top, asChildOf) { IsNew = true };
            asChildOf.Children.Add(node);
            asChildOf.IsExpanded = true;
        }
        else if (selected is { IsNew: false })
        {
            var siblings = selected.Parent?.Children ?? _bookmarks;
            node = new BookmarkNode(title, page, top, selected.Parent) { IsNew = true };
            siblings.Insert(siblings.IndexOf(selected) + 1, node);
        }
        else
        {
            node = new BookmarkNode(title, page, top, null) { IsNew = true };
            _bookmarks.Add(node);
        }
        NoBookmarks.Visibility = Visibility.Collapsed;
        BeginRename(node);
    }

    private void BeginRename(BookmarkNode node)
    {
        if (!node.IsNew && !CanEditBookmarks()) return;
        foreach (var other in _bookmarks.SelectMany(b => b.SelfAndDescendants()).Where(n => n.IsEditing && n != node)) other.IsEditing = false;
        _suppressNavigate = true;
        node.IsSelected = true;
        _suppressNavigate = false;
        node.EditText = node.Title;
        node.IsEditing = true;
        if (Outline.ItemContainerGenerator.ContainerFromItem(node) is TreeViewItem tvi) tvi.BringIntoView();
    }

    private void OnBookmarkEditorVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                box.Focus();
                box.SelectAll();
            });
    }

    private void OnBookmarkEditorKey(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: BookmarkNode node }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = CommitRename(node);
            Outline.Focus();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelRename(node);
            Outline.Focus();
        }
    }

    private void OnBookmarkEditorLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: BookmarkNode { IsEditing: true } node }) _ = CommitRename(node);
    }

    private void CancelRename(BookmarkNode node)
    {
        node.IsEditing = false;
        if (node.IsNew) Detach(node);
    }

    private void CancelNewBookmarks()
    {
        foreach (var n in _bookmarks.SelectMany(b => b.SelfAndDescendants()).Where(n => n.IsNew).ToList()) Detach(n);
    }

    private void Detach(BookmarkNode node)
    {
        (node.Parent?.Children ?? _bookmarks).Remove(node);
        NoBookmarks.Visibility = _bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CommitRename(BookmarkNode node)
    {
        if (!node.IsEditing) return;
        node.IsEditing = false;
        var title = node.EditText.ReplaceLineEndings(" ").Trim();
        if (node.IsNew)
        {
            var path = node.PathIn(_bookmarks);
            Detach(node); // the reload after the edit shows the real one
            if (title.Length == 0 || !CanEditBookmarks()) return;
            var bookmark = new Bookmark(title, node.PageIndex, node.Top);
            await EditBookmarks(Loc.Format(Strings.Bookmarks_UndoAdd, Short(title)), t => BookmarkTree.Insert(t, path[..^1], path[^1], bookmark), path);
            return;
        }
        if (title.Length == 0 || title == node.Title || !CanEditBookmarks()) return;
        var at = node.PathIn(_bookmarks);
        node.Title = title; // shown at once; the reload confirms it
        await EditBookmarks(Loc.Format(Strings.Bookmarks_UndoRename, Short(title)), t => BookmarkTree.Replace(t, at, b => b with { Title = title }), at);
    }

    private async Task DeleteBookmark(BookmarkNode node)
    {
        if (node.IsNew)
        {
            CancelRename(node);
            return;
        }
        if (!CanEditBookmarks()) return;
        var path = node.PathIn(_bookmarks);
        var count = node.SelfAndDescendants().Count();
        var siblings = node.Parent?.Children ?? _bookmarks;
        // Select the next bookmark afterwards (or the previous, or the parent).
        int[]? next = siblings.Count > 1 ? [.. path[..^1], Math.Min(path[^1], siblings.Count - 2)] : path.Length > 1 ? path[..^1] : null;
        await EditBookmarks(count == 1 ? Loc.Format(Strings.Bookmarks_UndoDelete, Short(node.Title)) : Loc.Format(Strings.Bookmarks_UndoDeleteWithInside, Short(node.Title), count - 1),
            t => BookmarkTree.Remove(t, path), next);
    }

    private async Task SetBookmarkDestination(BookmarkNode node)
    {
        if (!CanEditBookmarks()) return;
        var (page, top) = Viewer.ViewTarget();
        var path = node.PathIn(_bookmarks);
        await EditBookmarks(Loc.Format(Strings.Bookmarks_UndoSetDestination, Short(node.Title), page + 1),
            t => BookmarkTree.Replace(t, path, b => b with { PageIndex = page, Top = top }), path);
    }

    private static string Short(string title) => title.Length <= 40 ? title : title[..39] + "…";

    // ───────────────────────────── Dev script ─────────────────────────────

    /// <summary>The tree as "Title[page]{children}", with whether it can be edited.</summary>
    internal string DevBookmarks()
    {
        if (_outlineStale) LoadOutline(now: true);
        static string Show(IEnumerable<BookmarkNode> nodes) => string.Join(" ", nodes.Select(n =>
            $"{n.Title}[{n.PageIndex + 1}{(n.Top is { } t ? $"@{t:0}" : "")}]{(n.Children.Count > 0 ? "{" + Show(n.Children) + "}" : "")}"));
        return $"{(BookmarksEditable ? "editable" : "read-only")}: {Show(_bookmarks)}";
    }

    /// <summary>Runs a bookmark command the way the pane does (see <see cref="DevScript"/>: <c>bookmark …</c>).</summary>
    internal async Task<string> DevBookmark(string arg)
    {
        if (_outlineStale) LoadOutline(now: true);
        for (var i = 0; i < 40 && !BookmarksEditable; i++) await Task.Delay(100);
        var parts = arg.Split(' ', 3);
        int[] P(string s) => [.. s.Split('.').Select(int.Parse)];
        BookmarkNode N(string s) => Find(P(s)) ?? throw new InvalidOperationException($"no bookmark at {s}");
        switch (parts[0])
        {
            case "add" or "child":
            {
                var title = parts[0] == "add" ? arg[4..] : parts[2];
                AddBookmarkForView(parts[0] == "child" ? N(parts[1]) : null);
                var node = _bookmarks.SelectMany(b => b.SelfAndDescendants()).First(n => n.IsNew);
                node.EditText = title;
                await CommitRename(node);
                break;
            }
            case "rename":
            {
                var node = N(parts[1]);
                BeginRename(node);
                node.EditText = parts[2];
                await CommitRename(node);
                break;
            }
            case "delete": await DeleteBookmark(N(parts[1])); break;
            case "dest": await SetBookmarkDestination(N(parts[1])); break;
            case "move":
            {
                var a = arg.Split(' ');
                var from = P(a[1]);
                int[] parent = a[2] == "-" ? [] : P(a[2]);
                await EditBookmarks("Move bookmark", t => BookmarkTree.Move(t, from, parent, int.Parse(a[3])));
                break;
            }
            default: return $"unknown: {arg}";
        }
        for (var i = 0; i < 40 && !BookmarksEditable; i++) await Task.Delay(100);
        return DevBookmarks();
    }

    // ───────────────────────────── Drag to reorder and nest ─────────────────────────────

    private enum DropPlace { Before, Inside, After }

    private void OnBookmarkDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _bookmarkDragNode is not { IsNew: false, IsEditing: false } node) return;
        var pos = e.GetPosition(Outline);
        if (Math.Abs(pos.X - _bookmarkDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _bookmarkDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _bookmarkDragNode = null;
        if (!BookmarksEditable || IsBusy) return;
        try
        {
            DragDrop.DoDragDrop(Outline, new DataObject(BookmarkFormat, node), DragDropEffects.Move);
        }
        finally
        {
            HideBookmarkDrop();
        }
    }

    /// <summary>The bookmark under the pointer and where a drop there puts the dragged one.</summary>
    private (BookmarkNode Target, DropPlace Place, FrameworkElement Header)? DropTargetAt(DragEventArgs e, BookmarkNode dragged)
    {
        if (HeaderItemUnder(e.OriginalSource) is not { DataContext: BookmarkNode target } item) return null;
        if (dragged.SelfAndDescendants().Contains(target)) return null; // not onto or into itself
        var header = HeaderOf(item);
        var y = e.GetPosition(header).Y / Math.Max(1, header.ActualHeight);
        var place = y < 0.28 ? DropPlace.Before : y > 0.72 ? DropPlace.After : DropPlace.Inside;
        return (target, place, header);
    }

    /// <summary>The element showing an item's own row (not its children).</summary>
    private static FrameworkElement HeaderOf(TreeViewItem item) =>
        item.Template?.FindName("PART_Header", item) as FrameworkElement ?? item;

    private void OnBookmarkDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (e.Data.GetData(BookmarkFormat) is not BookmarkNode dragged || DropTargetAt(e, dragged) is not { } t)
        {
            HideBookmarkDrop();
            return;
        }
        e.Effects = DragDropEffects.Move;
        var layer = AdornerLayer.GetAdornerLayer(Outline);
        if (layer is null) return;
        if (_bookmarkDrop is null)
        {
            _bookmarkDrop = new BookmarkDropAdorner(Outline);
            layer.Add(_bookmarkDrop);
        }
        var box = t.Header.TransformToAncestor(Outline).TransformBounds(new Rect(t.Header.RenderSize));
        _bookmarkDrop.Show(box, t.Place == DropPlace.Inside ? null : t.Place == DropPlace.Before ? box.Top : box.Bottom);
    }

    private void OnBookmarkDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HideBookmarkDrop();
        if (e.Data.GetData(BookmarkFormat) is not BookmarkNode dragged || DropTargetAt(e, dragged) is not { } t || !CanEditBookmarks()) return;
        var from = dragged.PathIn(_bookmarks);
        var target = t.Target.PathIn(_bookmarks);
        int[] parent;
        int index;
        switch (t.Place)
        {
            case DropPlace.Inside:
                parent = target;
                index = t.Target.Children.Count;
                break;
            case DropPlace.Before:
                parent = target[..^1];
                index = target[^1];
                break;
            default:
                parent = target[..^1];
                index = target[^1] + 1;
                break;
        }
        var label = t.Place == DropPlace.Inside ? Loc.Format(Strings.Bookmarks_UndoMoveInto, Short(dragged.Title), Short(t.Target.Title)) : Loc.Format(Strings.Bookmarks_UndoMove, Short(dragged.Title));
        // Run after the drop completes, so the drag source isn't held while the edit runs.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            _ = EditBookmarks(label, tree => BookmarkTree.Move(tree, from, parent, index)));
    }

    private void HideBookmarkDrop()
    {
        if (_bookmarkDrop is null) return;
        AdornerLayer.GetAdornerLayer(Outline)?.Remove(_bookmarkDrop);
        _bookmarkDrop = null;
    }

    /// <summary>Where a dragged bookmark lands: a line between bookmarks, or a box around the one it goes into.</summary>
    private sealed class BookmarkDropAdorner(UIElement adorned) : Adorner(adorned)
    {
        private Rect _box;
        private double? _line;

        public void Show(Rect box, double? line)
        {
            _box = box;
            _line = line;
            IsHitTestVisible = false;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var brush = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? SystemColors.HighlightBrush;
            if (_line is { } y) dc.DrawLine(new Pen(brush, 2), new Point(_box.Left, y), new Point(AdornedElement.RenderSize.Width - 6, y));
            else dc.DrawRoundedRectangle(null, new Pen(brush, 1.5), _box, 4, 4);
        }
    }
}
