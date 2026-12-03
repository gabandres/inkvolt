using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InkvoltPdf.App.Viewer;
using InkvoltPdf.Core;

namespace InkvoltPdf.App;

/// <summary>A page thumbnail. The image renders lazily the first time a visible list item binds to it.</summary>
public sealed class ThumbItem(int index, double width, double height, Action<ThumbItem> request) : INotifyPropertyChanged
{
    private BitmapSource? _image;
    private readonly ThumbPicture _picture = new();

    public int Index { get; } = index;
    public string Label { get; private set; } = (index + 1).ToString();
    public string AccessibleName { get; private set; } = Loc.Format(Strings.Tab_ThumbPage, index + 1);
    public override string ToString() => AccessibleName;

    /// <summary>Shows the page's label (e.g. "iv") instead of its number.</summary>
    public void SetLabel(string label, int pageCount)
    {
        if (label == Label) return;
        Label = label;
        AccessibleName = label == (Index + 1).ToString() ? Loc.Format(Strings.Tab_ThumbPage, Index + 1) : Loc.Format(Strings.Tab_ThumbPageLabel, label, Index + 1, pageCount);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
    }
    public double Width { get; } = width;
    public double Height { get; } = height;

    public BitmapSource? Image
    {
        get
        {
            if (_picture.Shown()) request(this);
            return _image;
        }
    }

    /// <summary>The picture asked for landed.</summary>
    public void Show(BitmapSource image)
    {
        _image = image;
        _picture.Landed();
        RaiseImage();
    }

    /// <summary>Drops the bitmap; it renders again if a visible list item asks for it.</summary>
    public void Release()
    {
        _picture.Released();
        _image = null;
        RaiseImage();
    }

    /// <summary>
    /// The render failed or was interrupted: an old picture shown after a change is asked again once at once, any other
    /// the next time a list item binds to it (no retry loop).
    /// </summary>
    public void MarkFailed()
    {
        if (_picture.Failed()) RaiseImage();
    }

    /// <summary>
    /// The document changed: a page <paramref name="drawnAnew"/> asks for its picture again and shows the old one until the
    /// new one lands, asking again at every change until it does (the next change drops the job asked for); one without a
    /// picture (never shown, or its render cancelled) asks again when a list item binds to it.
    /// </summary>
    public void Refresh(bool drawnAnew)
    {
        switch (_picture.Changed(drawnAnew))
        {
            case ThumbStep.Ask:
                request(this);
                break;
            case ThumbStep.Notify:
                RaiseImage(); // a list item showing it asks again
                break;
        }
    }

    private void RaiseImage() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Drag payload for thumbnails: pages of a document, possibly dropped into another tab.</summary>
public sealed record PageDragData(DocumentTab Source, int[] Pages);

/// <summary>A transient message for the toast area, optionally with an action such as Undo, and a second one after it ("Show in folder · Change options…").</summary>
public sealed record Toast(string Message, string? ActionLabel = null, Action? Action = null, bool IsError = false, string? Action2Label = null, Action? Action2 = null);

public enum NavPaneKind { None, Pages, Bookmarks, Search, Comments, Attachments, Layers, Signatures, Accessibility, ReadingOrder, SuspectWords }

/// <summary>How <see cref="DocumentTab.TryEdit"/> ended.</summary>
public partial class DocumentTab : UserControl, IDisposable
{
    private const double ThumbBox = 130;
    private const string PagesFormat = "InkvoltPdf.Pages";

    private readonly RenderScheduler _scheduler;
    private readonly ObservableCollection<ThumbItem> _thumbs = [];
    private readonly ObservableCollection<SearchHit> _results = [];
    private int _thumbGeneration;
    private bool _syncingSelection;
    private readonly LinkedList<ThumbItem> _thumbsWithImages = new();
    private const int MaxThumbImages = 300;
    /// <summary>Thumbnail pixels kept at most (16 MB in 32 bits): some 80 Letter pages at 150 %, far more than the pane shows.</summary>
    private const long MaxThumbPixels = 4_000_000;

    // Search state
    private CancellationTokenSource? _searchCts;
    private (string Query, bool Case, bool Words, bool Accents)? _searched;
    private int _activeHit = -1;
    private bool _jumpWhenFound;
    private bool _searchBackwards;

    // Panes, busy veil, view-state persistence
    private NavPaneKind _pane = NavPaneKind.None;
    private readonly System.Windows.Threading.DispatcherTimer _busyDelay = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly System.Windows.Threading.DispatcherTimer _saveViewDelay = new() { Interval = TimeSpan.FromSeconds(2) };
    // The thumbnail list follows the current page at most this often: scrolling it lays it out, and a scroll passes many pages.
    private readonly System.Windows.Threading.DispatcherTimer _thumbScrollDelay = new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _updatingPill;

    // Forms and Fill & Sign
    private readonly FormValueQueue _formQueue = new();
    private bool _formSaving;
    private int _annotationLoad;
    private object? _annotationsData; // the content (DocumentSession.ContentKey) the fields and Fill & Sign items were read from
    private object? _viewsContent;    // the content the tab's views follow (OnContentChanged)
    private bool _formBarDismissed;
    private NavPaneKind _paneBeforeOrganize;

    // Pending writes (form values, Fill & Sign stamps, page edits): Save and Close wait for them.
    private int _pendingWrites;
    private TaskCompletionSource? _writesDone;
    private TaskCompletionSource? _idle;

    // Watching the file on disk for changes by other programs.
    private FileSystemWatcher? _watcher;
    private string? _watchedPath;
    private readonly System.Windows.Threading.DispatcherTimer _diskDelay = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private int _reloadAttempts;
    private bool _diskAcknowledged;
    private Action? _diskPrimary, _diskSecondary;

    // Thumbnail drag state
    private Point _dragStart;
    private bool _dragArmed;
    private InsertionAdorner? _insertion;

    public DocumentSession Session { get; }
    /// <summary>Where the edit transaction asks its questions: dialogs, or a dev script's answers (<see cref="DevScript"/>).</summary>
    internal IEditPrompts EditPrompts { get; set; }
    public PageViewer PageView => Viewer;
    /// <summary>True while any long operation (edit, print, export, save, reload, a warning prompt) holds the tab.</summary>
    public bool IsBusy => _busy.Count > 0;
    private readonly List<BusyLease> _busy = [];

    /// <summary>
    /// Tool, selection, dirty state, busy state or anything else the window's commands and header show changed (refresh
    /// toolbar/status/header). Raised once per dispatcher pass however many changes it holds (<see cref="RaiseState"/>).
    /// </summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Only the page or the zoom changed (a scroll, Ctrl+wheel): the window's view checks, not its commands or tab labels.
    /// Not raised when <see cref="StateChanged"/> is raised for the same pass.
    /// </summary>
    public event EventHandler? ViewChanged;
    public event EventHandler<Toast>? Toast;
    public bool IsOrganizing { get; private set; }

    private void Notify(string message, string? actionLabel = null, Action? action = null, bool error = false) =>
        Toast?.Invoke(this, new Toast(message, actionLabel, action, error));

    public DocumentTab(DocumentSession session)
    {
        InitializeComponent();
        Session = session;
        EditPrompts = new TabEditPrompts(this);
        _scheduler = new RenderScheduler(Dispatcher);

        // Shortcuts in tooltips come from the commands' gestures (never typed by hand, so they can't drift).
        Cmd.AddShortcutsToTips(this);
        PageBox.ToolTip = Cmd.Tip((string)PageBox.ToolTip, Cmd.GoToPage);
        SearchRail.ToolTip = Cmd.Tip(Strings.Tab_Search, Cmd.SearchPane);
        ClosePaneButton.ToolTip = Cmd.Tip(Strings.Tab_ClosePane, Cmd.NavPane);
        FindPrevButton.ToolTip = Cmd.Tip(Strings.Tab_PreviousMatch, Cmd.FindPrevious);
        FindNextButton.ToolTip = Cmd.Tip(Strings.Tab_NextMatch, Cmd.FindNext);

        Thumbs.ItemsSource = _thumbs;
        SearchResults.ItemsSource = _results;

        var settings = AppSettings.Current;
        ShowPane(settings.NavPaneVisible ? NavPaneKind.Pages : NavPaneKind.None);
        if (Enum.TryParse<ViewLayout>(settings.Layout, out var layout)) Viewer.SetLayout(layout);
        if (Enum.TryParse<ZoomMode>(settings.ZoomMode, out var zoomMode) && zoomMode != ZoomMode.Custom) Viewer.SetZoomMode(zoomMode);
        Viewer.InvertColors = settings.DarkPages;

        Viewer.SetEngine(session.Engine, _scheduler, keepPosition: false);
        _viewsContent = session.ContentKey;
        Viewer.PageSizesChanged += (_, _) => RebuildThumbs(); // a size taken from before an edit turned out different
        session.Shown = () => ActiveView.Shown(); // an edit's pages on screen are checked before it is shown
        RebuildThumbs();
        RestoreViewState();
        Viewer.FieldEdited += (_, e) =>
        {
            _formQueue.Set(e.FieldName, e.Value);
            _ = FlushFormQueue();
        };
        Viewer.StampEdited += (_, e) => _ = SaveStamp(e);
        InitFormActions();
        FormBarClose.Click += (_, _) =>
        {
            _formBarDismissed = true;
            FormBar.Visibility = Visibility.Collapsed;
        };
        HighlightFieldsBox.Click += (_, _) => Viewer.HighlightFields = HighlightFieldsBox.IsChecked == true;
        _ = LoadAnnotationsAsync();

        // Rail and pane
        PagesRail.Click += (_, _) => TogglePane(NavPaneKind.Pages);
        BookmarksRail.Click += (_, _) => TogglePane(NavPaneKind.Bookmarks);
        SearchRail.Click += (_, _) => TogglePane(NavPaneKind.Search);
        ClosePaneButton.Click += (_, _) => ShowPane(NavPaneKind.None, remember: true);

        // Page / zoom pill
        ZoomBox.ItemsSource = new[] { Strings.Tab_FitWidth, Strings.Tab_FitPage, "25%", "50%", "75%", "100%", "125%", "150%", "200%", "300%", "400%", "800%" };
        ZoomBox.SelectionChanged += (_, _) => { if (!_updatingPill && ZoomBox.SelectedItem is string z) ApplyZoomText(z); };
        ZoomBox.AddHandler(KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ApplyZoomText(ZoomBox.Text);
            ActiveView.Focus();
            e.Handled = true;
        }), handledEventsToo: true);
        ZoomBox.LostKeyboardFocus += (_, _) =>
        {
            UpdatePill();
            WriteZoomText();
        };
        _zoomTextDelay.Tick += (_, _) => WriteZoomText();
        PageBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && FindPage(PageBox.Text) is { } target)
            {
                ActiveView.GoToPage(target);
                ActiveView.Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                UpdatePill();
                ActiveView.Focus();
                e.Handled = true;
            }
        };
        PageBox.GotKeyboardFocus += (_, _) => PageBox.SelectAll();
        PageBox.LostKeyboardFocus += (_, _) => UpdatePill();

        _busyDelay.Tick += (_, _) =>
        {
            _busyDelay.Stop();
            if (BusyText.Text.Length > 0) BusyOverlay.Visibility = Visibility.Visible;
        };
        _saveViewDelay.Tick += (_, _) =>
        {
            _saveViewDelay.Stop();
            SaveViewState();
        };

        _thumbScrollDelay.Tick += (_, _) =>
        {
            _thumbScrollDelay.Stop();
            ScrollThumbIntoView();
        };
        Viewer.CurrentPageChanged += (_, _) => { SyncThumbSelection(); RaiseViewState(); _saveViewDelay.Stop(); _saveViewDelay.Start(); };
        Viewer.ZoomChanged += (_, _) => RaiseViewState();
        Viewer.SelectionChanged += (_, _) => RaiseState();
        Viewer.ToolChanged += (_, _) => RaiseState();
        Viewer.StatusMessage += (_, m) => Notify(m);
        WatchSnapshots(Viewer);
        InitSplit();
        InitReflow(); // the Reflow view (DocumentTab.Reflow.cs)
        Session.ContentChanged += OnContentChanged;
        Session.StateChanged += (_, _) => RaiseState();

        Thumbs.SelectionChanged += OnThumbSelectionChanged;
        Thumbs.PreviewMouseLeftButtonDown += OnThumbPreviewDown;
        Thumbs.PreviewMouseMove += OnThumbPreviewMove;
        Thumbs.DragOver += OnThumbDragOver;
        Thumbs.DragLeave += (_, _) => HideInsertion();
        Thumbs.Drop += OnThumbDrop;
        Thumbs.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            {
                Cmd.DeleteSelected.Execute(null, this);
                e.Handled = true;
            }
        };

        DiskBarClose.Click += (_, _) =>
        {
            _diskAcknowledged = true;
            DiskBar.Visibility = Visibility.Collapsed;
        };
        DiskBarPrimary.Click += (_, _) => _diskPrimary?.Invoke();
        DiskBarSecondary.Click += (_, _) => _diskSecondary?.Invoke();
        _diskDelay.Tick += (_, _) =>
        {
            _diskDelay.Stop();
            CheckDisk();
        };
        Session.StateChanged += (_, _) =>
        {
            if (!string.Equals(_watchedPath, Session.FilePath, StringComparison.OrdinalIgnoreCase)) StartWatching();
        };
        StartWatching();

        FindBox.KeyDown += OnFindKey;
        FindNextButton.Click += (_, _) => FindNext(false);
        FindPrevButton.Click += (_, _) => FindNext(true);
        FindCloseButton.Click += (_, _) => HideFindBar();
        SearchButton.Click += (_, _) => _ = RunSearchFromPane();
        SearchBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            _ = RunSearchFromPane();
            e.Handled = true;
        };
        SearchResults.SelectionChanged += (_, _) =>
        {
            if (SearchResults.SelectedIndex >= 0 && SearchResults.SelectedIndex != _activeHit) ShowHit(SearchResults.SelectedIndex);
        };

        // Windows' Text size changed: the pane's width follows its scaled contents (ShowPane). Unhooked when the tab goes.
        EventHandler rescale = (_, _) => { if (_pane != NavPaneKind.None) ShowPane(_pane); };
        Loaded += (_, _) => { TextScale.Changed -= rescale; TextScale.Changed += rescale; };
        Unloaded += (_, _) => TextScale.Changed -= rescale;
        NavSplitter.DragCompleted += (_, _) =>
        {
            AppSettings.Current.NavPaneWidth = NavColumn.ActualWidth / TextScale.Factor; // as at 100 % text size
            AppSettings.Current.Save();
        };
        InitReview();
        InitEditContent(); // Edit Text & Images (DocumentTab.EditContent.cs)
        InitLayoutAids(); // rulers, guides, a grid and snapping (DocumentTab.Layout.cs)
        UpdatePill();
        // What no page shown at open needs waits for the first frame (EnsureFeatures).
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, EnsureFeatures);
    }

    private bool _featuresReady;

    /// <summary>
    /// Wires the panes and tools a document doesn't show as it opens: the Bookmarks, Accessibility, Reading Order and
    /// Suspect words panes, Prepare Form, the AI assistant's menu item. Run once the tab has drawn its first frame (a
    /// document's first page doesn't wait for them), or sooner by the first command, pane or dev script step that needs them.
    /// </summary>
    internal void EnsureFeatures()
    {
        if (_featuresReady || _disposed) return;
        _featuresReady = true;
        InitBookmarks(); // the Bookmarks pane: navigation and editing (DocumentTab.Bookmarks.cs)
        InitAccessibility();
        InitReadingOrder();
        InitSuspectWords();
        InitFormDesign(); // Prepare Form (DocumentTab.FormDesign.cs)
        InitAi();
    }

    public string Header => (Session.IsDirty ? "● " : "") + DisplayTitle;

    private bool _stateQueued, _stateFull;

    /// <summary>
    /// The tab's state changed: the pill, the pane's detail and <see cref="StateChanged"/>, once for every change made in
    /// this dispatcher pass (a commit makes 5-7), at Normal priority so the window shows it before the next frame and input.
    /// </summary>
    private void RaiseState()
    {
        UiCounters.StateRaised++;
        _stateFull = true;
        QueueState();
    }

    /// <summary>Only the page or zoom changed: the pill and <see cref="ViewChanged"/>, coalesced like <see cref="RaiseState"/>.</summary>
    private void RaiseViewState()
    {
        UiCounters.ViewRaised++;
        QueueState();
    }

    private void QueueState()
    {
        if (_stateQueued) return;
        _stateQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal, ShowState);
    }

    private void ShowState()
    {
        _stateQueued = false;
        if (_disposed) return;
        var full = _stateFull;
        _stateFull = false;
        UpdatePill();
        UpdatePaneDetail(); // the Reading Order pane names the page
        if (full)
        {
            UiCounters.StateShown++;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            UiCounters.ViewShown++;
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Pages the organize commands act on: the organizer or thumbnail selection, else the current page.</summary>
    public int[] SelectedPages
    {
        get
        {
            // In the organizer only explicitly selected pages count (nothing selected = nothing to act on).
            if (IsOrganizing) return Organizer.SelectedPages;
            int[] sel = [.. Thumbs.SelectedItems.Cast<ThumbItem>().Select(t => t.Index).Order()];
            return sel.Length > 0 ? sel : Viewer.PageCount == 0 ? [] : [Math.Clamp(ActiveView.CurrentPage, 0, Viewer.PageCount - 1)];
        }
    }

    // ───────────────────────────── Panes ─────────────────────────────

    public bool NavPaneVisible => _pane != NavPaneKind.None;
    public NavPaneKind CurrentPane => _pane;

    /// <summary>F4: show the pages pane, or hide the open one.</summary>
    public void SetNavPaneVisible(bool visible) => ShowPane(visible ? NavPaneKind.Pages : NavPaneKind.None, remember: true);

    private void TogglePane(NavPaneKind kind) => ShowPane(_pane == kind ? NavPaneKind.None : kind, remember: true);

    public void ShowPane(NavPaneKind kind, bool remember = false)
    {
        if (kind is not (NavPaneKind.None or NavPaneKind.Pages)) EnsureFeatures();
        _pane = kind;
        var open = kind != NavPaneKind.None;
        NavPane.Visibility = NavSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // Wider with Windows' Text size, as the pane's contents are scaled (TextScale): the same words fit on a line.
        NavColumn.Width = open ? new GridLength(Math.Clamp(AppSettings.Current.NavPaneWidth, 160, 600) * TextScale.Factor) : new GridLength(0);
        Thumbs.Visibility = kind == NavPaneKind.Pages ? Visibility.Visible : Visibility.Collapsed;
        BookmarksPanel.Visibility = kind == NavPaneKind.Bookmarks ? Visibility.Visible : Visibility.Collapsed;
        SearchPanel.Visibility = kind == NavPaneKind.Search ? Visibility.Visible : Visibility.Collapsed;
        CommentsPanel.Visibility = kind == NavPaneKind.Comments ? Visibility.Visible : Visibility.Collapsed;
        AttachmentsPanel.Visibility = kind == NavPaneKind.Attachments ? Visibility.Visible : Visibility.Collapsed;
        LayersPanel.Visibility = kind == NavPaneKind.Layers ? Visibility.Visible : Visibility.Collapsed;
        SignaturesPanel.Visibility = kind == NavPaneKind.Signatures ? Visibility.Visible : Visibility.Collapsed;
        AccessibilityPanel.Visibility = kind == NavPaneKind.Accessibility ? Visibility.Visible : Visibility.Collapsed;
        ReadingOrderPanel.Visibility = kind == NavPaneKind.ReadingOrder ? Visibility.Visible : Visibility.Collapsed;
        SuspectPanel.Visibility = kind == NavPaneKind.SuspectWords ? Visibility.Visible : Visibility.Collapsed;
        PagesRail.IsChecked = kind == NavPaneKind.Pages;
        BookmarksRail.IsChecked = kind == NavPaneKind.Bookmarks;
        SearchRail.IsChecked = kind == NavPaneKind.Search;
        CommentsRail.IsChecked = kind == NavPaneKind.Comments;
        AttachmentsRail.IsChecked = kind == NavPaneKind.Attachments;
        LayersRail.IsChecked = kind == NavPaneKind.Layers;
        SignaturesRail.IsChecked = kind == NavPaneKind.Signatures;
        AccessibilityRail.IsChecked = kind == NavPaneKind.Accessibility;
        ReadingOrderRail.IsChecked = kind == NavPaneKind.ReadingOrder;
        SuspectRail.IsChecked = kind == NavPaneKind.SuspectWords;
        PaneTitle.Text = kind switch
        {
            NavPaneKind.Pages => Strings.Common_Pages,
            NavPaneKind.Bookmarks => Strings.Tab_Bookmarks,
            NavPaneKind.Search => Strings.Tab_Search,
            NavPaneKind.Comments => Strings.Tab_Comments,
            NavPaneKind.Attachments => Strings.Tab_Attachments,
            NavPaneKind.Layers => Strings.Tab_Layers,
            NavPaneKind.Signatures => Strings.Tab_Signatures,
            NavPaneKind.Accessibility => Strings.Tab_PaneAccessibility,
            NavPaneKind.ReadingOrder => Strings.Tab_PaneReadingOrder,
            NavPaneKind.SuspectWords => Strings.Tab_SuspectWords,
            _ => "",
        };
        ReadingOrderShown(kind == NavPaneKind.ReadingOrder);
        if (kind == NavPaneKind.Bookmarks && _outlineStale) LoadOutline();
        UpdatePaneDetail();
        if (kind == NavPaneKind.Pages) SyncThumbSelection();
        if (remember)
        {
            AppSettings.Current.NavPaneVisible = open;
            AppSettings.Current.Save();
        }
        RaiseState();
    }

    private void UpdatePaneDetail()
    {
        PaneDetail.Text = _pane switch
        {
            NavPaneKind.Pages when Thumbs.SelectedItems.Count > 1 => Loc.Format(Strings.Tab_PaneSelected, Thumbs.SelectedItems.Count),
            NavPaneKind.Pages => $"{Viewer.PageCount}",
            NavPaneKind.Comments => _commentItems.Count > 0 ? $"{_commentItems.Count}" : "",
            NavPaneKind.Attachments => _attachments.Count > 0 ? $"{_attachments.Count}" : "",
            NavPaneKind.Layers => $"{_layers.Count}",
            NavPaneKind.Signatures => Loc.Format(Strings.Tab_PaneSigned, _signatures.Count(s => s.Status != SignatureStatus.Unsigned)),
            NavPaneKind.Accessibility => "PDF/UA",
            NavPaneKind.ReadingOrder => Loc.Format(Strings.Tab_ThumbPage, Viewer.CurrentPage + 1),
            NavPaneKind.SuspectWords => SuspectList.Items.Count > 0 ? $"{SuspectList.Items.Count}" : "",
            _ => "",
        };
    }

    /// <summary>Opens one of the review panes (Comments, Attachments, Layers, Signatures).</summary>
    public void ShowReviewPane(ReviewPane pane)
    {
        SetOrganizing(false);
        ShowPane(pane switch
        {
            ReviewPane.Attachments => NavPaneKind.Attachments,
            ReviewPane.Layers => NavPaneKind.Layers,
            ReviewPane.Signatures => NavPaneKind.Signatures,
            _ => NavPaneKind.Comments,
        });
    }

    // ───────────────────────────── Page / zoom pill ─────────────────────────────

    private void UpdatePill()
    {
        var view = ActiveView; // split: the pill shows and moves the active pane
        var n = view.PageCount;
        var current = view.CurrentPage;
        var label = PageLabel(current);
        // A text box is written only when its text changes: Windows' Text Services Framework follows every WPF text box,
        // and a write went through it to the input service, now and then held up for 100-200 ms.
        var page = n > 0 ? label : "";
        if (!PageBox.IsKeyboardFocusWithin && PageBox.Text != page) PageBox.Text = page;
        // With page labels: "iii (3 of 120)"; without: "3 of 120".
        PageCountText.Text = n > 0 && label != (current + 1).ToString() ? Loc.Format(Strings.Tab_PillOfLabeled, current + 1, n) : Loc.Format(Strings.Tab_PillOf, n);
        // The zoom box once a zoom settles: a Ctrl+wheel burst or a pinch changes the zoom on every frame.
        if (ZoomBox.Text != ZoomText())
        {
            _zoomTextDelay.Stop();
            _zoomTextDelay.Start();
        }
        FitWidthButton.IsChecked = view.ZoomMode == ZoomMode.FitWidth;
        FitPageButton.IsChecked = view.ZoomMode == ZoomMode.FitPage;
    }

    private readonly System.Windows.Threading.DispatcherTimer _zoomTextDelay = new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };

    private string ZoomText() => $"{ActiveView.Zoom * 100:0}%";

    /// <summary>The zoom box shows the active view's zoom, unless the user is typing in it.</summary>
    private void WriteZoomText()
    {
        _zoomTextDelay.Stop();
        var text = ZoomText();
        if (ZoomBox.IsKeyboardFocusWithin || ZoomBox.Text == text) return;
        _updatingPill = true;
        ZoomBox.Text = text; // an item it matches ("100%") is selected, else none
        _updatingPill = false;
    }

    private void ApplyZoomText(string text)
    {
        text = text.Trim();
        if (text.Equals(Strings.Tab_FitWidth, StringComparison.CurrentCultureIgnoreCase)) SetZoomMode(ZoomMode.FitWidth);
        else if (text.Equals(Strings.Tab_FitPage, StringComparison.CurrentCultureIgnoreCase)) SetZoomMode(ZoomMode.FitPage);
        else if (double.TryParse(text.TrimEnd('%', ' '), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var pct) && pct > 0)
        {
            ActiveView.SetZoom(pct / 100);
            AppSettings.Current.ZoomMode = nameof(ZoomMode.Custom);
        }
        UpdatePill();
    }

    public void SetZoomMode(ZoomMode mode)
    {
        ActiveView.SetZoomMode(mode);
        AppSettings.Current.ZoomMode = mode.ToString();
        AppSettings.Current.Save();
        UpdatePill();
    }

    public void FocusPageBox()
    {
        PageBox.Focus();
        PageBox.SelectAll();
    }

    // ───────────────────────────── Forms and Fill & Sign ─────────────────────────────

    /// <summary>Reads form fields and Fill &amp; Sign items off the UI thread (the latest request wins).</summary>
    private async Task LoadAnnotationsAsync()
    {
        if (!Session.IsPdf) return;
        var ticket = ++_annotationLoad;
        var content = Session.ContentKey;
        IReadOnlyList<FormWidget> widgets = [];
        IReadOnlyList<TextStamp> stamps = [];
        IReadOnlyList<int>? rotations = null;
        // One read of the content for these and the other views' readers (a file without fields or annotations: none).
        var reads = DocumentReads.For(Session);
        var (readWidgets, readStamps, readRotations) =
            (reads.ReadAsync(DocumentReaders.Widgets), reads.ReadAsync(DocumentReaders.TextStamps), reads.ReadAsync(DocumentReaders.PageRotations));
        try
        {
            (widgets, stamps) = (await readWidgets, await readStamps);
        }
        catch (Exception ex)
        {
            Log.Write($"Reading form fields failed: {ex.Message}");
        }
        try
        {
            // Field editors on turned pages follow the page's /Rotate (only needed when there are fields).
            if (widgets.Count > 0) rotations = await readRotations;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Write($"Reading page rotations failed: {ex.Message}");
        }
        if (ticket != _annotationLoad || _disposed) return;
        _annotationsData = content;
        Viewer.SetPageRotations(rotations);
        Viewer.SetFormWidgets(widgets);
        FormWidgets = widgets;
        Viewer.SetStamps(stamps);

        var fields = widgets.Where(w => !w.ReadOnly && w.Kind is not (FormFieldKind.PushButton or FormFieldKind.Signature))
            .Select(w => w.FieldName).Distinct().Count();
        FormBar.Visibility = fields > 0 && !_formBarDismissed && !IsDesigningForm ? Visibility.Visible : Visibility.Collapsed;
        FormBarText.Text = Loc.Plural(fields, Strings.Tab_FormBar_One, Strings.Tab_FormBar_Many, Cmd.Tip(Strings.Common_Save, Cmd.Save));
        RaiseState();
    }

    /// <summary>Dev scripts (<c>slowfill</c>): how much longer each batch of field values takes, as on a PC under load.</summary>
    internal int DevFillDelayMs { get; set; }

    /// <summary>Writes queued field values one batch at a time, so quick clicks and typing never lose a change.</summary>
    private async Task FlushFormQueue()
    {
        if (_formSaving) return;
        _formSaving = true;
        BeginWrite();
        try
        {
            while (_formQueue.Count > 0 && !_disposed)
            {
                if (IsBusy)
                {
                    await WhenIdle();
                    continue;
                }
                var batch = _formQueue.Take();
                var label = batch.Count == 1 ? Strings.Tab_EditFillField : Loc.Format(Strings.Tab_EditFillFields, batch.Count);
                FormFillResult? fill = null;
                var host = FormHost;
                // No veil: it would swallow the click on the next field, and the keys typed after it, however long this takes.
                // The fill says which pages' widgets it wrote: only those are drawn again.
                var outcome = await TryEdit(EditRequest.Saying(label, (d, pw) =>
                {
                    if (DevFillDelayMs > 0) Thread.Sleep(DevFillDelayMs);
                    return (fill = FormEditor.Fill(d, pw, batch, host)).Edited;
                }), quiet: true, veil: false);
                if (fill is not null && outcome is EditOutcome.Done or EditOutcome.NoChange) ReportFormScripts(batch, fill);
                switch (_formQueue.Finished(batch, outcome))
                {
                    case FormBatchEnd.ShowDocumentValues:
                        Viewer.RevertPendingValues(batch);
                        break;
                    case FormBatchEnd.Stop:
                        // Declined the password/signature warning, or the write failed: the fields show the document's
                        // values again, so nothing on screen claims a change that isn't in the file.
                        Viewer.ClearPendingValues();
                        return;
                }
            }
        }
        finally
        {
            _formSaving = false;
            EndWrite();
        }
    }

    /// <summary>
    /// What the form's scripts said about a written batch: refused values go back to the document's value with the
    /// script's message; app.alert texts show as toasts; console output and script errors go to the log.
    /// </summary>
    private void ReportFormScripts(IReadOnlyDictionary<string, string> batch, FormFillResult fill)
    {
        foreach (var line in fill.Log) Log.Write(line);
        foreach (var r in fill.Rejected) Log.Write($"Form script refused the value of {r.FieldName}: {r.Message}");
        if (fill.Rejected.Count > 0)
        {
            Viewer.RevertPendingValues(fill.Rejected.Where(r => batch.ContainsKey(r.FieldName)).ToDictionary(r => r.FieldName, r => batch[r.FieldName]));
            // An empty message: the script already told the user in a dialog.
            foreach (var r in fill.Rejected.Where(r => r.Message.Length > 0)) Notify(r.Message, error: true);
        }
        foreach (var alert in fill.Alerts.Distinct().Take(3)) Notify(alert);
        if (fill.FocusField is { } focus && !Viewer.IsEditing) Viewer.FocusField(focus);
    }

    private async Task SaveStamp(StampEdit e)
    {
        BeginWrite();
        try
        {
            // Retry while another edit (or its warning prompt) holds the tab; a declined warning or a failure ends it
            // (the stamp only shows once it is in the document, so nothing needs reverting).
            while (true)
            {
                while (IsBusy)
                {
                    await WhenIdle();
                    if (_disposed) return;
                }
                var outcome = e.ReplaceId is { } id && e.Text.Length == 0 && e.Kind == StampKind.Text
                    ? await TryEdit(Strings.Tab_EditRemoveText, (d, pw) => TextStamps.Remove(d, pw, id), change: DocumentChange.Annotations(null))
                    : e.ReplaceId is { } markId && e.Kind != StampKind.Text
                        ? await TryEdit(e.Kind == StampKind.Check ? Strings.Tab_EditRemoveCheck : Strings.Tab_EditRemoveCross, (d, pw) => TextStamps.Remove(d, pw, markId), change: DocumentChange.Annotations(null))
                        : await TryEdit(e.Kind switch { StampKind.Check => Strings.Tab_EditAddCheck, StampKind.Cross => Strings.Tab_EditAddCross, _ => e.ReplaceId is null ? Strings.Tab_EditAddText : Strings.Tab_EditEditText },
                            (d, pw) => TextStamps.Put(d, pw, e.PageIndex, e.Rect, e.Kind, e.Text, e.FontSize, e.ReplaceId), quiet: e.Kind == StampKind.Text,
                            change: e.ReplaceId is null ? DocumentChange.Annotation(e.PageIndex) : DocumentChange.Annotations(null));
                if (outcome != EditOutcome.Busy || _disposed) return;
            }
        }
        finally
        {
            EndWrite();
        }
    }

    // ───────────────────────────── Pending writes ─────────────────────────────

    public bool IsDisposed => _disposed;

    /// <summary>An open form/Fill &amp; Sign editor, queued values, or an edit still being written.</summary>
    public bool HasPendingEdits => Viewer.IsEditing || _formQueue.Count > 0 || _pendingWrites > 0;

    private void BeginWrite() => _pendingWrites++;

    private void EndWrite()
    {
        if (--_pendingWrites > 0) return;
        _pendingWrites = 0;
        var done = _writesDone;
        _writesDone = null;
        done?.TrySetResult();
    }

    private Task WhenWritesDone()
    {
        if (_pendingWrites == 0 || _disposed) return Task.CompletedTask;
        _writesDone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _writesDone.Task;
    }

    private Task WhenIdle()
    {
        if (!IsBusy || _disposed) return Task.CompletedTask;
        _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _idle.Task;
    }

    /// <summary>
    /// Saves what the open field or Fill &amp; Sign editor holds, then waits until every queued value, stamp and page edit
    /// has been written into the document (and any other busy work has finished). Call before saving or closing.
    /// </summary>
    public async Task FlushPendingEditsAsync()
    {
        Viewer.CommitEditor();
        while (!_disposed && (_pendingWrites > 0 || IsBusy))
            await (_pendingWrites > 0 ? WhenWritesDone() : WhenIdle());
    }

    // ───────────────────────────── Organize mode ─────────────────────────────

    private OrganizerView? _organizer;

    /// <summary>The Organize pages grid: made the first time it is used, so a tab never organized doesn't build it.</summary>
    internal OrganizerView Organizer => _organizer ??= MakeOrganizer();

    private OrganizerView MakeOrganizer()
    {
        var view = new OrganizerView { Visibility = Visibility.Collapsed };
        view.Attach(this, _scheduler);
        view.SelectionChanged += (_, _) => RaiseState();
        view.OpenPage += (_, page) =>
        {
            SetOrganizing(false);
            Viewer.GoToPage(page);
        };
        view.Done += (_, _) => SetOrganizing(false);
        OrganizerHost.Content = view;
        return view;
    }

    public void SelectAllPages() => Organizer.SelectAll();

    public void SetOrganizing(bool on)
    {
        if (on == IsOrganizing) return;
        if (on && IsReflowing) SetReflow(false); // the pages, not the column, are organized
        if (on && !Session.IsPdf)
        {
            Notify(Strings.Tab_OrganizePdfOnly);
            return;
        }
        var selection = SelectedPages;
        IsOrganizing = on;
        // The grid needs the room; the side pane comes back when leaving.
        if (on)
        {
            _paneBeforeOrganize = _pane;
            ShowPane(NavPaneKind.None);
        }
        else if (_paneBeforeOrganize != NavPaneKind.None)
        {
            ShowPane(_paneBeforeOrganize);
        }
        ReadingView.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on || _organizer is not null) Organizer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            Organizer.Load(Session.Engine, selection.Length > 1 ? selection : [Viewer.CurrentPage], Viewer.CurrentPage);
            Organizer.Focus();
        }
        else
        {
            Viewer.Focus();
        }
        RaiseState();
        CommandManager.InvalidateRequerySuggested();
    }

    // ───────────────────────────── View state ─────────────────────────────

    private void RestoreViewState()
    {
        if (!AppSettings.Current.RestorePosition || Session.FilePath is null) return;
        if (!AppSettings.Current.Files.TryGetValue(Session.FilePath, out var state)) return;
        _hadViewState = true; // the reader's own position wins over the document's opening settings
        var (zoomMode, rotation) = SplitZoomState(state.ZoomMode);
        if (Enum.TryParse<ZoomMode>(zoomMode, out var mode))
        {
            if (mode == ZoomMode.Custom) Viewer.SetZoom(state.Zoom);
            else Viewer.SetZoomMode(mode);
        }
        Viewer.SetViewRotation(rotation);
        if (state.Page > 0 && state.Page < Viewer.PageCount)
        {
            var page = state.Page;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => Viewer.GoToPage(page, record: false));
        }
    }

    /// <summary>Remembers page and zoom for this file (reopened there next time).</summary>
    public void SaveViewState()
    {
        if (Session.FilePath is null || Viewer.PageCount == 0) return;
        var state = AppSettings.Current.StateOf(Session.FilePath);
        state.Page = Viewer.CurrentPage;
        state.ZoomMode = Viewer.ZoomMode + (Viewer.ViewRotation != 0 ? $"{RotationTag}{Viewer.ViewRotation}" : "");
        state.Zoom = Viewer.Zoom;
        AppSettings.Current.Save();
    }

    // The view rotation rides along in the saved zoom mode ("FitWidth;rotate=90") until the per-file state gets a
    // field of its own; an unturned view saves the plain mode, so older settings files read the same.
    private const string RotationTag = ";rotate=";

    private static (string ZoomMode, int Rotation) SplitZoomState(string? saved)
    {
        saved ??= "";
        var at = saved.IndexOf(RotationTag, StringComparison.Ordinal);
        if (at < 0) return (saved, 0);
        return (saved[..at], int.TryParse(saved.AsSpan(at + RotationTag.Length), out var r) ? r : 0);
    }

    // ───────────────────────────── Editing ─────────────────────────────

    /// <summary>Runs a page edit off the UI thread and commits it as one undo step. True when it was committed.</summary>
    /// <param name="newPasswords">The edit changes the protection (protect, unprotect): the passwords that open the result.</param>
    /// <param name="change">What the edit changes, as its Core module declares it (<see cref="DocumentChange"/>); null: everything.</param>
    public async Task<bool> RunEdit(string label, Func<byte[], string?, byte[]> edit, int? goToPage = null, bool quiet = false, DocumentChange? change = null,
        bool signaturesWarned = false, (string? Password, string? OpenPassword)? newPasswords = null) =>
        await TryEdit(label, edit, goToPage, quiet, change, signaturesWarned, newPasswords: newPasswords) is EditOutcome.Done or EditOutcome.NoChange;

    /// <summary>
    /// <see cref="RunEdit"/> that says why nothing was committed: <see cref="EditOutcome.NoChange"/> (the edit returned the
    /// same bytes), <see cref="EditOutcome.Busy"/> (another edit or its
    /// warning prompt holds the tab: try again once idle), <see cref="EditOutcome.Declined"/> (the user said no to the
    /// password/signature warning) or <see cref="EditOutcome.Failed"/> (the edit threw, or the file isn't a PDF).
    /// The edit policy (passwords, signatures, protection, the undo step) is the session's edit transaction
    /// (<see cref="DocumentSession.EditAsync"/>); this adds the tab's part: busy state, progress veil, toasts.
    /// </summary>
    /// <param name="signaturesWarned">The caller already said the edit breaks signatures (redaction): don't ask again.</param>
    /// <param name="newPasswords">The edit changes the protection (protect, unprotect): the passwords that open the result.</param>
    /// <param name="veil">Cover the tab with a progress veil if the edit takes long. Off for quick annotation edits made while
    /// drawing: the next stroke must reach the page (it waits for this edit, the tab stays busy meanwhile).</param>
    /// <param name="change">What the edit changes, as its Core module declares it (<see cref="DocumentChange"/>); null: everything.</param>
    public Task<EditOutcome> TryEdit(string label, Func<byte[], string?, byte[]> edit, int? goToPage = null, bool quiet = false, DocumentChange? change = null,
        bool signaturesWarned = false, bool veil = true, (string? Password, string? OpenPassword)? newPasswords = null) =>
        TryEdit(new EditRequest(label, edit) { Change = change ?? DocumentChange.Everything, SignaturesWarned = signaturesWarned, NewPasswords = newPasswords },
            goToPage, quiet, veil);

    /// <summary><see cref="TryEdit(string, Func{byte[], string?, byte[]}, int?, bool, DocumentChange?, bool, bool, ValueTuple{string?, string?}?)"/> of a request made by the caller.</summary>
    public async Task<EditOutcome> TryEdit(EditRequest request, int? goToPage = null, bool quiet = false, bool veil = true)
    {
        var label = request.Label;
        if (!Session.IsPdf)
        {
            Prompt.Info(Window.GetWindow(this), Strings.Tab_EditPdfOnlyTitle, Strings.Tab_EditPdfOnlyBody);
            return EditOutcome.Failed;
        }
        if (_disposed) return EditOutcome.Failed;
        if (IsBusy) return EditOutcome.Busy;
        // Hold the tab while a warning is open, so an edit started meanwhile waits (Busy) instead of slipping in or
        // opening a second prompt. No veil until the edit itself starts: the prompt is the only thing on screen.
        using var hold = BeginBusy(null);
        BusyLease? work = null;
        var writing = false;
        try
        {
            var result = await Session.EditAsync(request, EditPrompts, () =>
            {
                if (veil) work = BeginBusy(Loc.Format(Strings.Tab_EditWorking, label));
                BeginWrite();
                writing = true;
            });
            if (result.Error is { } ex) // top-level UI action: report any failure, never lose it
            {
                Log.Write($"{label} failed: {ex}");
                Prompt.Error(Window.GetWindow(this), Loc.Format(Strings.Tab_EditFailed, label), ex.Message);
            }
            if (result.Outcome != EditOutcome.Done) return result.Outcome;
            var id = result.StepId;
            try
            {
                if (goToPage is { } p) Viewer.GoToPage(Math.Clamp(p, 0, Viewer.PageCount - 1), record: false);
                if (!quiet)
                {
                    Notify(label, Strings.Common_Undo, () =>
                    {
                        // Only while this very edit is still the newest undo step (not an older or newer one at the same depth).
                        if (_disposed || IsBusy || Session.UndoStepId != id) return;
                        Undo();
                    });
                }
                if (result.RemovedItemKept) NotifyRemovedItemKept();
            }
            catch (Exception shown) // the edit is committed (and undoable); report a failure showing it, as before
            {
                Log.Write($"{label} failed: {shown}");
                Prompt.Error(Window.GetWindow(this), Loc.Format(Strings.Tab_EditFailed, label), shown.Message);
                return EditOutcome.Failed;
            }
            return EditOutcome.Done;
        }
        finally
        {
            if (writing) EndWrite();
            work?.Dispose();
        }
    }

    public Task Undo() => Session.CanUndo ? Step(Session.UndoAsync, Session.UndoLabel, Strings.Tab_UndoDone, Strings.Tab_UndoFailed) : Task.CompletedTask;

    public Task Redo() => Session.CanRedo ? Step(Session.RedoAsync, Session.RedoLabel, Strings.Tab_RedoDone, Strings.Tab_RedoFailed) : Task.CompletedTask;

    /// <summary>
    /// Takes back the last step, labelled <paramref name="label"/>, for certain: a signature or verification data the user
    /// didn't save goes, whatever was writing at that moment. <see cref="Undo"/> does nothing while the tab is busy, and the
    /// session refuses while an edit holds it: this waits for the tab to be idle and tries again. False (and logged) when the
    /// last step isn't <paramref name="label"/> any more or it couldn't be undone.
    /// </summary>
    public async Task<bool> UndoStepAsync(string label)
    {
        for (var attempt = 0; attempt < 40 && !_disposed; attempt++)
        {
            await WhenIdle();
            if (_disposed || Session.UndoLabel != label) break;
            if (IsBusy) continue;
            using (BeginBusy(null))
            {
                try
                {
                    if (await Session.UndoAsync()) return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or MuPDFCore.MuPDFException)
                {
                    Log.Write($"Undoing \"{label}\" failed: {ex.Message}");
                    return false;
                }
            }
            await Task.Delay(50); // another edit held the session: it ends soon
        }
        if (!_disposed) Log.Write($"Undoing \"{label}\" didn't happen: the last step is {(Session.UndoLabel is { } l ? $"\"{l}\"" : "none")}");
        return false;
    }

    /// <summary>
    /// Undo or redo: the step's engine opens off the UI thread while the tab is held (an edit started meanwhile waits), then
    /// the content is swapped in.
    /// </summary>
    /// <param name="done">"Undo: {0}", {0} the step's label.</param>
    /// <param name="failed">"Undo didn't work".</param>
    private async Task Step(Func<Task<bool>> action, string? label, string done, string failed)
    {
        if (IsBusy || _disposed) return;
        using var hold = BeginBusy(null);
        try
        {
            if (await action() && !_disposed) Notify(Loc.Format(done, label));
        }
        catch (Exception ex) when (ex is InvalidOperationException or MuPDFCore.MuPDFException)
        {
            if (!_disposed) Prompt.Error(Window.GetWindow(this), failed, ex.Message);
        }
    }

    /// <summary>
    /// Holds the tab busy until the returned lease is disposed (once; disposing again does nothing). Leases nest: the tab is
    /// idle only when every lease has ended, so one operation finishing never clears another's busy state. With
    /// <paramref name="text"/> a veil with that text appears if the work takes noticeably long; null holds without a veil.
    /// </summary>
    public BusyLease BeginBusy(string? text)
    {
        var lease = new BusyLease(this, text);
        _busy.Add(lease);
        UpdateBusy();
        return lease;
    }

    /// <summary>
    /// Before a long operation that asks for options first (print, export, extract): lets a value still being typed land
    /// and any edit in flight finish. Call it before the dialog and again after (opening a dialog commits the open field
    /// editor). False when the tab was closed meanwhile.
    /// </summary>
    public async Task<bool> SettleAsync()
    {
        await FlushPendingEditsAsync();
        return !_disposed;
    }

    private void EndBusy(BusyLease lease)
    {
        if (!_busy.Remove(lease) || _disposed) return;
        UpdateBusy();
    }

    private void UpdateBusy()
    {
        var text = _busy.LastOrDefault(b => b.Text is not null)?.Text;
        BusyText.Text = text ?? "";
        // Most edits finish in a blink; only show the veil if one takes noticeably long.
        if (text is null)
        {
            _busyDelay.Stop();
            BusyOverlay.Visibility = Visibility.Collapsed;
        }
        else if (BusyOverlay.Visibility != Visibility.Visible && !_busyDelay.IsEnabled)
        {
            _busyDelay.Start();
        }
        Cursor = text is not null ? Cursors.AppStarting : null;
        // The layers make a new view engine: not while a print or export reads the one shown.
        LayersPanel.IsEnabled = !IsBusy;
        if (!IsBusy)
        {
            DisposeRetiredEngines();
            var idle = _idle;
            _idle = null;
            idle?.TrySetResult();
        }
        RaiseState();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>One holder of the tab's busy state (see <see cref="BeginBusy"/>).</summary>
    public sealed class BusyLease(DocumentTab tab, string? text) : IDisposable
    {
        public string? Text { get; } = text;
        public void Dispose() => tab.EndBusy(this);
    }

    private void OnContentChanged(object? sender, ContentChangedEventArgs e)
    {
        _readAloud?.Stop(); // it reads the old pages' text
        CancelSearch();
        _results.Clear();
        _searched = null;
        _searchComplete = _searchFailed = false;
        _activeHit = -1;
        Viewer.SetSearchHits([]);
        Viewer.ShowHit(null);
        FindStatus.Text = SearchStatus.Text = "";

        // What the change made stale (ContentRefresh): each view reloads that and keeps the rest, following the content.
        var refresh = e.Refresh;
        // After undo/redo the same positions may hold different pages (e.g. undoing a Move): don't carry the selection over.
        int[] organizerSelection = IsOrganizing && !e.SteppedHistory && Organizer.PageCount == Session.Engine.PageCount ? Organizer.SelectedPages : [];
        _scheduler.Clear();
        // Undo and Redo take field values back: none drawn until its pages' pictures land is the document's now.
        if (e.SteppedHistory) Viewer.ForgetDrawnValues();
        // An edit that leaves the pages as they were keeps the open field editor (typing continues).
        // Pictures drawn with chosen layers (the view engine) aren't the document's: every page is drawn again.
        var drawn = _viewEngine is null ? refresh : refresh with { What = refresh.What | DocumentViews.PagePictures | DocumentViews.PageText, Pages = null };
        Viewer.SetEngine(Session.Engine, _scheduler, keepPosition: true, drawn);
        DropViewEngine(); // made from the old bytes; chosen layers are applied again once the review panes are read
        RefreshThumbs(drawn);
        // A view read from the content before, which the change left as it was, is the new content's too; one still being
        // read (or never read) is read again.
        var before = _viewsContent;
        _viewsContent = Session.ContentKey;
        if (!refresh.Has(DocumentViews.Outline) && before is not null && ReferenceEquals(_bookmarksFrom, before)) _bookmarksFrom = Session.Data;
        else LoadOutline();
        if (IsOrganizing) Organizer.Load(Session.Engine, organizerSelection, organizerSelection.FirstOrDefault(Viewer.CurrentPage));
        if (refresh.Has(DocumentViews.Fields) || !ReferenceEquals(_annotationsData, before)) _ = LoadAnnotationsAsync();
        else _annotationsData = _viewsContent;
        _ = LoadReviewAsync(refresh, before);
        if (!refresh.Has(DocumentViews.FormDesign) && before is not null && ReferenceEquals(_designData, before)) _designData = Session.Data;
        else _ = LoadFormDesignAsync();
        if (refresh.Has(DocumentViews.PageObjects)) ReloadEditContent();
        UpdateRedactBar();
        if (e.Change == ContentChange.Reload) ShowRepairBar(); // the file read again may be sound now, or damaged
        RaiseState();
    }

    // ───────────────────────────── Thumbnails ─────────────────────────────

    /// <summary>
    /// After a change: the thumbnails of the pages it drew anew render again (each keeping its old picture until then);
    /// the others stay. Pages laid out anew (or another count): built again.
    /// </summary>
    private void RefreshThumbs(Refresh refresh)
    {
        if (refresh.Has(DocumentViews.PageLayout) || _thumbs.Count != ViewEngine.PageCount)
        {
            RebuildThumbs();
            return;
        }
        _thumbGeneration++; // a picture of the content before, still coming, is dropped
        var redraw = refresh.Has(DocumentViews.PagePictures);
        foreach (var item in _thumbs) item.Refresh(redraw && refresh.Touches(item.Index));
    }

    private void RebuildThumbs()
    {
        _thumbGeneration++;
        _syncingSelection = true;
        _thumbs.Clear();
        _thumbsWithImages.Clear();
        var engine = ViewEngine;
        if (_labels is not null && _labels.Length != engine.PageCount) _labels = null; // pages changed; re-read soon
        for (var i = 0; i < engine.PageCount; i++)
        {
            var g = engine.GetPage(i);
            var dipPerPt = Math.Min(ThumbBox / g.Width, ThumbBox / g.Height);
            var item = new ThumbItem(i, Math.Round(g.Width * dipPerPt), Math.Round(g.Height * dipPerPt), RequestThumb);
            item.SetLabel(PageLabel(i), engine.PageCount);
            _thumbs.Add(item);
        }
        _syncingSelection = false;
        SyncThumbSelection();
    }

    private void RequestThumb(ThumbItem item)
    {
        var engine = ViewEngine;
        var gen = _thumbGeneration;
        var g = engine.GetPage(item.Index);
        var scale = item.Width / g.Width * VisualTreeHelper.GetDpi(this).DpiScaleX;
        var invert = Viewer.InvertColors;
        _scheduler.Enqueue($"t{item.Index}", 1000 + item.Index * 1e-6,
            ct => PageViewer.ToBitmap(engine.RenderScreen(item.Index, scale, cancel: ct), invert, ct),
            result =>
            {
                if (gen != _thumbGeneration) return;
                if (result is not BitmapSource bmp)
                {
                    item.MarkFailed();
                    return;
                }
                item.Show(bmp);
                _thumbsWithImages.Remove(item); // drawn anew after a change: once in the list
                // Keep the most recently rendered thumbnails; older ones re-render if scrolled back into view.
                _thumbsWithImages.AddLast(item);
                var pixels = _thumbsWithImages.Sum(t => t.Image is { } i ? (long)i.PixelWidth * i.PixelHeight : 0);
                while (_thumbsWithImages.Count > MaxThumbImages || pixels > MaxThumbPixels && _thumbsWithImages.Count > 1)
                {
                    var oldest = _thumbsWithImages.First!.Value;
                    if (oldest.Image is { } i) pixels -= (long)i.PixelWidth * i.PixelHeight;
                    oldest.Release();
                    _thumbsWithImages.RemoveFirst();
                }
            },
            // A failed (or interrupted) render asks again when the item scrolls back into view, instead of never.
            failed: ex =>
            {
                if (ex is not (ObjectDisposedException or OperationCanceledException)) Log.Write($"Thumbnail of page {item.Index + 1} failed: {ex.Message}");
                item.MarkFailed();
            });
    }

    private void SyncThumbSelection()
    {
        if (_syncingSelection || Thumbs.SelectedItems.Count > 1) return;
        var page = ActiveView.CurrentPage;
        if (page < 0 || page >= _thumbs.Count) return;
        _syncingSelection = true;
        Thumbs.SelectedIndex = page;
        _syncingSelection = false;
        if (!_thumbScrollDelay.IsEnabled) _thumbScrollDelay.Start(); // ScrollThumbIntoView, for the page current by then
    }

    /// <summary>The current page's thumbnail scrolled into view (<see cref="SyncThumbSelection"/>, throttled), while the list shows.</summary>
    private void ScrollThumbIntoView()
    {
        var page = ActiveView.CurrentPage;
        if (_disposed || !Thumbs.IsVisible || Thumbs.SelectedItems.Count > 1 || page < 0 || page >= _thumbs.Count) return;
        Thumbs.ScrollIntoView(_thumbs[page]);
        UiCounters.ThumbScroll++;
    }

    /// <summary>Selects several thumbnails (e.g. the pages just rotated), without moving the view.</summary>
    public void SelectPages(IEnumerable<int> pages)
    {
        var list = pages.Where(p => p >= 0 && p < _thumbs.Count).ToList();
        if (IsOrganizing) Organizer.Load(Session.Engine, list, list.FirstOrDefault(-1));
        if (list.Count <= 1) return;
        _syncingSelection = true;
        Thumbs.SelectedItems.Clear();
        foreach (var p in list) Thumbs.SelectedItems.Add(_thumbs[p]);
        _syncingSelection = false;
        RaiseState();
    }

    private void OnThumbSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Following the current page (SyncThumbSelection) keeps one page selected: what the page commands act on is unchanged.
        if (_syncingSelection) RaiseViewState();
        else RaiseState();
        if (_syncingSelection || e.AddedItems.Count != 1 || e.AddedItems[0] is not ThumbItem t) return;
        _syncingSelection = true;
        ActiveView.GoToPage(t.Index, record: false);
        _syncingSelection = false;
    }

    private void OnThumbPreviewDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(Thumbs);
        _dragArmed = ItemAt(_dragStart) is not null;
    }

    private void OnThumbPreviewMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(Thumbs);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _dragArmed = false;
        if (!Session.IsPdf || IsBusy) return;
        var data = new DataObject(PagesFormat, new PageDragData(this, SelectedPages));
        try
        {
            DragDrop.DoDragDrop(Thumbs, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            HideInsertion();
        }
    }

    private void OnThumbDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (!Session.IsPdf || IsBusy) return;

        if (e.Data.GetData(PagesFormat) is PageDragData d)
            e.Effects = d.Source == this ? DragDropEffects.Move : DragDropEffects.Copy;
        else if (DroppedPdfs(e).Length > 0 || FileTools.DroppedImages(e).Length > 0)
            e.Effects = DragDropEffects.Copy;
        else
            return;

        var (index, y) = InsertionPoint(e.GetPosition(Thumbs));
        _ = index;
        ShowInsertion(y);
    }

    private void OnThumbDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HideInsertion();
        var (before, _) = InsertionPoint(e.GetPosition(Thumbs));
        DropPages(e, before);
    }

    /// <summary>
    /// Handles pages dragged from this or another tab, or PDF files from Explorer, dropped before page <paramref name="before"/>.
    /// Only reads what was dropped here; the work (reading files, password or warning prompts) runs after the drop has
    /// completed, so the drag source (Explorer) isn't left frozen mid-drag.
    /// </summary>
    public void DropPages(DragEventArgs e, int before)
    {
        if (!Session.IsPdf || IsBusy) return;
        var pages = e.Data.GetData(PagesFormat) as PageDragData;
        if (pages is null && FileTools.DroppedImages(e) is { Length: > 0 } images)
        {
            // Image files become pages here (after the drop completes, so Explorer isn't held).
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => _ = FileTools.InsertImages(this, images, before));
            return;
        }
        var files = pages is null ? DroppedPdfs(e) : [];
        if (pages is null && files.Length == 0) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => _ = DropPagesAsync(pages, files, before));
    }

    private async Task DropPagesAsync(PageDragData? d, string[] files, int before)
    {
        if (_disposed || !Session.IsPdf) return;
        if (d is not null)
        {
            if (d.Source == this)
            {
                await MovePagesAsync(d.Pages, before);
            }
            else if (!d.Source.IsDisposed)
            {
                var src = new PdfSource(d.Source.Session.Data, d.Source.Session.Password, d.Source.Session.DisplayName);
                await RunEdit(Loc.Plural(d.Pages.Length, Strings.Tab_EditCopyPages_One, Strings.Tab_EditCopyPages_Many, src.Name),(data, pw) => PageEditor.Insert(data, pw, src, d.Pages, before), before);
            }
            return;
        }

        foreach (var path in files.Reverse())
        {
            if (_disposed || Window.GetWindow(this) is not { } owner) return;
            if (await PdfFiles.LoadForImportAsync(owner, path) is not { } source) continue;
            if (_disposed || Window.GetWindow(this) != owner) return; // closed or moved while the file was read
            await RunEdit(Loc.Format(Strings.Tab_EditInsertFile, Path.GetFileName(path)),(data, pw) => PageEditor.Insert(data, pw, source, null, before), before);
        }
    }

    /// <summary>
    /// Moves <paramref name="pages"/> so they sit before original page <paramref name="before"/> (one undo step) and keeps
    /// them selected. Returns where the first one landed, or null when nothing moved.
    /// </summary>
    public async Task<int?> MovePagesAsync(int[] pages, int before)
    {
        if (pages.Length == 0 || pages.Any(p => p < 0 || p >= Viewer.PageCount)) return null;
        var order = PageEditor.MoveOrder(Viewer.PageCount, pages, before);
        if (order.SequenceEqual(Enumerable.Range(0, order.Length))) return null;
        var newFirst = Array.IndexOf(order, pages.Min());
        if (!await RunEdit(Loc.Plural(pages.Length, Strings.Tab_EditMovePages_One, Strings.Tab_EditMovePages_Many), (data, pw) => PageEditor.Reorder(data, pw, order), newFirst)) return null;
        SelectPages(Enumerable.Range(newFirst, pages.Length));
        return newFirst;
    }

    public static string[] DroppedPdfs(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? [.. files.Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(f))]
            : [];

    private ListBoxItem? ItemAt(Point p)
    {
        var hit = Thumbs.InputHitTest(p) as DependencyObject;
        while (hit is not null and not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        return hit as ListBoxItem;
    }

    /// <summary>Index of the page the drop goes before, and the y (in list coordinates) for the insertion line.</summary>
    private (int Before, double Y) InsertionPoint(Point p)
    {
        if (ItemAt(p) is { } item && item.DataContext is ThumbItem t)
        {
            var top = item.TranslatePoint(new Point(0, 0), Thumbs).Y;
            var lower = p.Y > top + item.ActualHeight / 2;
            return lower ? (t.Index + 1, top + item.ActualHeight) : (t.Index, top);
        }

        // Below the last item (or empty space): append.
        if (_thumbs.Count > 0 && Thumbs.ItemContainerGenerator.ContainerFromIndex(_thumbs.Count - 1) is ListBoxItem last)
            return (_thumbs.Count, last.TranslatePoint(new Point(0, last.ActualHeight), Thumbs).Y);
        return (_thumbs.Count, p.Y);
    }

    private void ShowInsertion(double y)
    {
        if (_insertion is null)
        {
            var layer = AdornerLayer.GetAdornerLayer(Thumbs);
            if (layer is null) return;
            _insertion = new InsertionAdorner(Thumbs);
            layer.Add(_insertion);
        }
        _insertion.Y = y;
    }

    private void HideInsertion()
    {
        if (_insertion is null) return;
        AdornerLayer.GetAdornerLayer(Thumbs)?.Remove(_insertion);
        _insertion = null;
    }

    private sealed class InsertionAdorner(UIElement adorned) : Adorner(adorned)
    {
        private double _y;

        public double Y
        {
            get => _y;
            set
            {
                _y = value;
                InvalidateVisual();
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            IsHitTestVisible = false;
            // The theme's accent (the Windows accent color; the highlight color in high contrast).
            var brush = TryFindResource("AccentFillColorDefaultBrush") as Brush ?? SystemColors.HighlightBrush;
            dc.DrawLine(new Pen(brush, 3), new Point(8, _y), new Point(AdornedElement.RenderSize.Width - 8, _y));
        }
    }

    // ───────────────────────────── Bookmarks ─────────────────────────────

    /// <summary>The tree item whose header (not expander, not children, not a scroll bar) is under the mouse, if any.</summary>
    private static TreeViewItem? HeaderItemUnder(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            switch (d)
            {
                case System.Windows.Controls.Primitives.ToggleButton or System.Windows.Controls.Primitives.ScrollBar or ItemsPresenter:
                    return null;
                case TreeViewItem item:
                    return item;
                case TreeView:
                    return null;
            }
        }
        return null;
    }

    public void ShowBookmarks()
    {
        ShowPane(NavPaneKind.Bookmarks);
    }

    // ───────────────────────────── Search ─────────────────────────────

    public void ShowFindBar()
    {
        FindBar.Visibility = Visibility.Visible;
        if (Viewer.HasSelection && Viewer.SelectionIsOnOnePage)
        {
            var sel = Viewer.GetSelectedText().Trim();
            if (sel.Length is > 0 and < 80 && !sel.Contains('\n')) FindBox.Text = sel;
        }
        FindBox.Focus();
        FindBox.SelectAll();
    }

    /// <summary>Goes to <paramref name="page"/> (of a file changed since it was indexed: the nearest there is) and shows what was searched for there, in the find bar.</summary>
    public void ShowFoundAt(int page, string query, bool matchCase, bool wholeWords, bool ignoreAccents)
    {
        SetOrganizing(false);
        if (Viewer.PageCount > 0) Viewer.GoToPage(Math.Clamp(page, 0, Viewer.PageCount - 1));
        FindBar.Visibility = Visibility.Visible;
        FindBox.Text = query;
        FindMatchCase.IsChecked = matchCase;
        FindWholeWords.IsChecked = wholeWords;
        FindIgnoreAccents.IsChecked = ignoreAccents;
        _activeHit = -1; // from this page, even if the same search has been shown here before
        FindNext(false);
    }

    public void ShowSearchPane()
    {
        ShowPane(NavPaneKind.Search);
        if (string.IsNullOrEmpty(SearchBox.Text)) SearchBox.Text = FindBox.Text;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void HideFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        Viewer.Focus();
    }

    private void OnFindKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                FindNext((Keyboard.Modifiers & ModifierKeys.Shift) != 0);
                e.Handled = true;
                break;
            case Key.Escape:
                HideFindBar();
                e.Handled = true;
                break;
        }
    }

    /// <summary>Moves to the next (or previous) match, searching the document first if the query changed.</summary>
    public void FindNext(bool backwards)
    {
        var query = (FindBar.Visibility == Visibility.Visible ? FindBox.Text : SearchBox.Text.Length > 0 ? SearchBox.Text : FindBox.Text).Trim();
        if (query.Length == 0)
        {
            ShowFindBar();
            return;
        }

        var key = (query, FindMatchCase.IsChecked == true, FindWholeWords.IsChecked == true, FindIgnoreAccents.IsChecked == true);
        if (FindBar.Visibility != Visibility.Visible && SearchBox.Text.Trim() == query)
            key = (query, SearchMatchCase.IsChecked == true, SearchWholeWords.IsChecked == true, SearchIgnoreAccents.IsChecked == true);

        if (_searched != key)
        {
            _searchBackwards = backwards;
            _jumpWhenFound = true;
            _ = RunSearch(key.query, key.Item2, key.Item3, key.Item4);
            return;
        }
        if (_results.Count == 0) return;

        int next;
        if (_activeHit < 0)
        {
            next = FirstHitFrom(Viewer.CurrentPage, backwards);
        }
        else
        {
            next = backwards ? _activeHit - 1 : _activeHit + 1;
            if (next < 0 || next >= _results.Count)
            {
                next = (next + _results.Count) % _results.Count;
                Notify(backwards ? Strings.Tab_SearchWrappedEnd : Strings.Tab_SearchWrappedStart);
            }
        }
        ShowHit(next);
    }

    private int FirstHitFrom(int page, bool backwards)
    {
        if (backwards)
        {
            for (var i = _results.Count - 1; i >= 0; i--)
                if (_results[i].Page <= page) return i;
            return _results.Count - 1;
        }
        for (var i = 0; i < _results.Count; i++)
            if (_results[i].Page >= page) return i;
        return 0;
    }

    private void ShowHit(int index)
    {
        if (index < 0 || index >= _results.Count) return;
        _activeHit = index;
        ActivatePane(second: false); // search hits are shown in the main pane
        Viewer.ShowHit(_results[index]);
        if (SearchResults.SelectedIndex != index)
        {
            SearchResults.SelectedIndex = index;
            SearchResults.ScrollIntoView(_results[index]);
        }
        FindStatus.Text = Loc.Format(Strings.Tab_FindPosition, index + 1, _results.Count);
    }

    private Task RunSearchFromPane()
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return Task.CompletedTask;
        FindBox.Text = q;
        FindMatchCase.IsChecked = SearchMatchCase.IsChecked;
        FindWholeWords.IsChecked = SearchWholeWords.IsChecked;
        FindIgnoreAccents.IsChecked = SearchIgnoreAccents.IsChecked;
        _jumpWhenFound = true;
        _searchBackwards = false;
        return RunSearch(q, SearchMatchCase.IsChecked == true, SearchWholeWords.IsChecked == true, SearchIgnoreAccents.IsChecked == true);
    }

    private async Task RunSearch(string query, bool matchCase, bool wholeWords, bool ignoreAccents)
    {
        CancelSearch();
        var cts = _searchCts = new CancellationTokenSource();
        _searched = (query, matchCase, wholeWords, ignoreAccents);
        _searchComplete = _searchFailed = false;
        _results.Clear();
        _activeHit = -1;
        Viewer.SetSearchHits([]);
        Viewer.ShowHit(null);
        SearchBox.Text = query;
        SearchMatchCase.IsChecked = matchCase;
        SearchWholeWords.IsChecked = wholeWords;
        SearchIgnoreAccents.IsChecked = ignoreAccents;
        var failedPages = new List<int>();

        var engine = Session.Engine;
        var count = engine.PageCount;
        var startPage = Viewer.CurrentPage;
        var progress = new Progress<(int Page, List<SearchHit> Hits)>(update =>
        {
            if (cts.IsCancellationRequested) return;
            foreach (var h in update.Hits) _results.Add(h);
            if (update.Hits.Count > 0) Viewer.SetSearchHits(_results);
            SearchStatus.Text = FindStatus.Text = Loc.Format(Strings.Tab_Searching, update.Page + 1, count, _results.Count);

            // Jump to the first match at/after the current page as soon as it's known (not after the whole scan).
            if (_jumpWhenFound && !_searchBackwards && update.Hits.Exists(h => h.Page >= startPage))
            {
                _jumpWhenFound = false;
                ShowHit(FirstHitFrom(startPage, false));
            }
        });

        try
        {
            await Task.Run(() =>
            {
                var batch = new List<SearchHit>();
                var last = Environment.TickCount64;
                IProgress<(int, List<SearchHit>)> report = progress;
                // Pages are read on several threads and come back in order.
                foreach (var (p, text, hits, error) in engine.FindAll(query, matchCase, wholeWords, ignoreAccents, cts.Token))
                {
                    if (error is not null)
                    {
                        // A damaged page: skip it and keep searching the rest.
                        Log.Write($"Search on page {p + 1} failed: {error.Message}");
                        lock (failedPages) failedPages.Add(p + 1);
                    }
                    foreach (var (s, e) in hits)
                        batch.Add(new SearchHit(p, s, e, text!.GetRects(s, e), text.Excerpt(s, e)));
                    if (batch.Count > 0 || Environment.TickCount64 - last > 150 || p == count - 1)
                    {
                        report.Report((p, batch));
                        batch = [];
                        last = Environment.TickCount64;
                    }
                }
            }, cts.Token);

            // Let the last progress callback land before summarizing.
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            if (cts.IsCancellationRequested) return;
            _searchComplete = true;
            var summary = _results.Count == 0 ? Loc.Format(Strings.Tab_SearchNoMatchesFor, query)
                : Loc.Format(Strings.Tab_SearchSummary, _results.Count, _results.Select(r => r.Page).Distinct().Count());
            int[] failed;
            lock (failedPages) failed = [.. failedPages];
            if (failed.Length > 0)
                summary = failed.Length == 1
                    ? Loc.Format(Strings.Tab_SearchSummaryFailedPage, summary, failed[0])
                    : Loc.Format(Strings.Tab_SearchSummaryFailedPages, summary, failed.Length, string.Join(", ", failed.Take(10)) + (failed.Length > 10 ? "…" : ""));
            SearchStatus.Text = summary;
            RedactHitsButton.Visibility = HighlightHitsButton.Visibility = _results.Count > 0 && Session.IsPdf ? Visibility.Visible : Visibility.Collapsed;
            if (_results.Count == 0) FindStatus.Text = Strings.Tab_FindNoMatches;
            else if (_jumpWhenFound)
            {
                _jumpWhenFound = false;
                ShowHit(FirstHitFrom(startPage, _searchBackwards));
            }
            else if (_activeHit >= 0) FindStatus.Text = Loc.Format(Strings.Tab_FindPosition, _activeHit + 1, _results.Count);
            else FindStatus.Text = summary; // searched again without moving (after Mark All Matches): not left at "Searching…"
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_searchCts, cts) || _searchCts is null) _searchFailed = true; // stopped, not replaced by a new search
        }
        catch (ObjectDisposedException)
        {
            // Document edited mid-search; OnContentChanged already reset the results.
        }
        catch (Exception ex) // never leave "Searching…" up with an unobserved failure
        {
            Log.Write($"Search failed: {ex}");
            if (ReferenceEquals(_searchCts, cts) || _searchCts is null) _searchFailed = true;
            if (cts.IsCancellationRequested) return;
            SearchStatus.Text = FindStatus.Text = Strings.Tab_SearchFailed;
            Notify(Loc.Format(Strings.Tab_SearchFailedToast, ex.Message), error: true);
        }
    }

    private void CancelSearch()
    {
        _searchCts?.Cancel();
        _searchCts = null;
    }

    private bool _disposed;

    /// <summary>Night reading on or off: the page view, thumbnails and organizer cards all follow.</summary>
    public void SetDarkPages(bool on)
    {
        if (Viewer.InvertColors == on) return;
        Viewer.InvertColors = on;
        SplitFollowDarkPages(on);
        _scheduler.Clear(k => k[0] is 't' or 'o');
        RebuildThumbs();
        if (IsOrganizing) Organizer.Load(Session.Engine, Organizer.SelectedPages, Viewer.CurrentPage);
        Restyle(); // the Reflow view, light on dark or dark on light
    }

    public void FocusContent()
    {
        if (IsOrganizing) Organizer.Focus();
        else if (IsReflowing && ReflowHost.Children.Count > 0) ReflowHost.Children[0].Focus();
        else ActiveView.Focus();
    }

    /// <summary>True when keyboard focus is in the side pane or its icon rail (for F6 cycling).</summary>
    public bool IsPaneFocused => NavPane.IsKeyboardFocusWithin || Rail.IsKeyboardFocusWithin;

    /// <summary>F6: focus the open side pane (its selected item), or the icon rail when no pane is open.</summary>
    public void FocusPane()
    {
        switch (_pane)
        {
            case NavPaneKind.Pages:
                if (Thumbs.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, Thumbs.SelectedIndex)) is UIElement thumb) thumb.Focus();
                else Thumbs.Focus();
                break;
            case NavPaneKind.Bookmarks:
                if (Outline.Items.Count > 0 && Outline.ItemContainerGenerator.ContainerFromIndex(0) is UIElement first && Outline.SelectedItem is null) first.Focus();
                else Outline.Focus();
                break;
            case NavPaneKind.Search:
                SearchBox.Focus();
                break;
            case NavPaneKind.Comments:
                FocusList(CommentList, CommentFilter);
                break;
            case NavPaneKind.Attachments:
                FocusList(AttachmentList, AttachAddButton);
                break;
            case NavPaneKind.Layers:
                if (LayerTree.Items.Count > 0 && LayerTree.ItemContainerGenerator.ContainerFromIndex(0) is UIElement layer) layer.Focus();
                else LayerTree.Focus();
                break;
            case NavPaneKind.Signatures:
                if (SigAddVerification.IsEnabled) SigAddVerification.Focus();
                else if (FirstFocusable(SignatureList) is { } sig) sig.Focus();
                else PagesRail.Focus();
                break;
            default:
                PagesRail.Focus();
                break;
        }
    }

    private static UIElement? FirstFocusable(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement { Focusable: true, IsVisible: true } u and (TextBox or Button)) return u;
            if (FirstFocusable(child) is { } found) return found;
        }
        return null;
    }

    private static void FocusList(ListBox list, UIElement fallback)
    {
        var index = Math.Max(0, list.SelectedIndex);
        if (list.Items.Count > 0 && list.ItemContainerGenerator.ContainerFromIndex(index) is UIElement item) item.Focus();
        else fallback.Focus();
    }

    // ───────────────────────────── File on disk ─────────────────────────────

    /// <summary>Watches the file's folder (atomic saves replace the file) so changes by other programs show up.</summary>
    private void StartWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
        _watchedPath = Session.FilePath;
        if (_disposed || _watchedPath is not { } path || Path.GetDirectoryName(path) is not { } dir) return;
        try
        {
            var w = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            void OnEvent(object? sender, FileSystemEventArgs e)
            {
                var hit = string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase)
                          || e is RenamedEventArgs r && string.Equals(r.OldFullPath, path, StringComparison.OrdinalIgnoreCase);
                if (hit) Dispatcher.BeginInvoke(() =>
                {
                    _diskAcknowledged = false; // a new change: ask again even if the last one was dismissed
                    ScheduleDiskCheck();
                });
            }
            w.Changed += OnEvent;
            w.Created += OnEvent;
            w.Deleted += OnEvent;
            w.Renamed += OnEvent;
            w.Error += (_, _) => Dispatcher.BeginInvoke(ScheduleDiskCheck);
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Write($"Can't watch {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    /// <summary>
    /// True while a modal dialog is open: a WPF one (thread modal), or a Windows one such as a file picker or the print
    /// dialog (those disable the window they belong to).
    /// </summary>
    private bool IsDialogOpen()
    {
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) return true;
        var hwnd = Window.GetWindow(this) is { } w ? new System.Windows.Interop.WindowInteropHelper(w).Handle : IntPtr.Zero;
        return hwnd != IntPtr.Zero && !IsWindowEnabled(hwnd);
    }

    /// <summary>After our own save: the copy on disk is ours now, so any "changed on disk" bar is stale.</summary>
    public void NoteSaved()
    {
        _diskAcknowledged = false;
        _reloadAttempts = 0;
        DiskBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>Checks the file shortly (several change notifications from one save collapse into one check).</summary>
    public void ScheduleDiskCheck()
    {
        if (_disposed) return;
        _diskDelay.Stop();
        _diskDelay.Start();
    }

    private void CheckDisk()
    {
        if (_disposed || Session.FilePath is null) return;
        // A modal dialog (an edit's options, a prompt, a file picker) may hold page numbers or the engine of this content:
        // look again once the edit in progress is done and every dialog is closed.
        if (IsBusy || _pendingWrites > 0 || IsDialogOpen())
        {
            ScheduleDiskCheck();
            return;
        }
        bool missing, changed;
        try
        {
            missing = Session.IsMissingOnDisk();
            changed = !missing && Session.HasChangedOnDisk();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Checking {Session.DisplayName} on disk failed: {ex.Message}");
            return;
        }

        var name = Session.DisplayName;
        if (missing)
        {
            if (_diskAcknowledged) return;
            ShowDiskBar(Loc.Format(Strings.Tab_DiskMissing, name),
                Strings.Common_SaveAs,() => Cmd.SaveAs.Execute(null, this), null, null);
        }
        else if (!changed)
        {
            _reloadAttempts = 0;
            _diskAcknowledged = false;
            DiskBar.Visibility = Visibility.Collapsed;
        }
        else if (!Session.IsDirty && !HasPendingEdits)
        {
            _ = ReloadFromDiskAsync(Loc.Format(Strings.Tab_DiskReloadedAuto, name));
        }
        else if (!_diskAcknowledged)
        {
            ShowDiskBar(Loc.Format(Strings.Tab_DiskChanged, name),
                Strings.Tab_DiskReload, () => _ = ReloadFromDiskAsync(Loc.Format(Strings.Tab_DiskReloaded, name), manual: true), Strings.Tab_DiskKeepMine, () =>
                {
                    _diskAcknowledged = true;
                    DiskBar.Visibility = Visibility.Collapsed;
                });
        }
    }

    /// <summary>
    /// Reopens the file from disk in place (same page and zoom). Discards unsaved changes and undo history.
    /// <paramref name="manual"/>: the user asked (Reload, the bar's buttons): a file that now needs another password asks
    /// for it, and a failure says why instead of waiting for the next look at the file.
    /// </summary>
    public async Task ReloadFromDiskAsync(string? toast = null, bool manual = false)
    {
        // Let an open editor's value and any edit in flight land first, so nothing is written over the reloaded copy.
        await FlushPendingEditsAsync();
        if (_disposed || IsBusy || _pendingWrites > 0) return;
        string? password = null;
        var wrong = false;
        while (true)
        {
            // Read and parsed on a worker thread (big files don't freeze the window); busy meanwhile, so no edit cuts in.
            var busy = BeginBusy(Loc.Format(Strings.Tab_DiskReloading, Session.DisplayName));
            try
            {
                var reloaded = await Session.ReloadFromDiskAsync(() =>
                {
                    if (_disposed) return false;
                    // Values typed while the file was read are part of the copy being replaced.
                    _formQueue.Clear();
                    Viewer.ClearPendingValues();
                    _signatureBaselineStale = true;
                    busy.Dispose(); // idle again before the new content arrives, so its handlers see a normal tab
                    return true;
                }, password);
                if (!reloaded) return;
                _reloadAttempts = 0;
                DiskBar.Visibility = Visibility.Collapsed;
                if (toast is not null) Notify(toast);
                return;
            }
            catch (PasswordRequiredException ex) when (manual && !_disposed)
            {
                busy.Dispose();
                password = Window.GetWindow(this) is { } owner ? PdfFiles.PromptPassword(owner, Session.DisplayName, wrong || ex.WrongPassword) : null;
                if (password is null || _disposed) return;
                wrong = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Write($"Reload of {Session.DisplayName} failed: {ex.Message}");
                if (_disposed) return;
                if (manual)
                {
                    Prompt.Error(Window.GetWindow(this), Loc.Format(Strings.Tab_DiskReloadFailedTitle, Session.DisplayName),
                        $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{Strings.Tab_DiskReloadFailedBody}");
                    return;
                }
                if (ex is PasswordRequiredException)
                {
                    // Another program protected it with a password this tab doesn't know: Reload asks for it.
                    _reloadAttempts = 0;
                    ShowDiskBar(Loc.Format(Strings.Tab_DiskNeedsPassword, Session.DisplayName),
                        Strings.Tab_DiskReloadEllipsis,() => _ = ReloadFromDiskAsync(toast, manual: true), null, null);
                    return;
                }
                // Often the other program is still writing the file: try again a few times, then say so.
                if (++_reloadAttempts <= 3)
                {
                    ScheduleDiskCheck();
                    return;
                }
                _reloadAttempts = 0;
                ShowDiskBar(Loc.Format(Strings.Tab_DiskReloadFailed, Session.DisplayName, ex.Message),
                    Strings.Common_Retry,() => _ = ReloadFromDiskAsync(toast, manual: true), null, null);
                return;
            }
            finally
            {
                busy.Dispose();
            }
        }
    }

    private void ShowDiskBar(string text, string primary, Action primaryAction, string? secondary, Action? secondaryAction)
    {
        DiskBarText.Text = text;
        DiskBarPrimary.Content = primary;
        _diskPrimary = primaryAction;
        DiskBarSecondary.Content = secondary;
        DiskBarSecondary.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        _diskSecondary = secondaryAction;
        DiskBar.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(DiskBar, text);
        if (System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(DiskBar) is { } peer)
            peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveViewDelay.Stop();
        _busyDelay.Stop();
        _diskDelay.Stop();
        _zoomTextDelay.Stop();
        _watcher?.Dispose();
        _watcher = null;
        // Release anything still waiting on this tab (their loops see _disposed and stop).
        _idle?.TrySetResult();
        _writesDone?.TrySetResult();
        _formQueue.Clear();
        _readAloud?.Dispose();
        SaveViewState();
        CancelSearch();
        _scheduler.Dispose();
        DisposeSplit();
        DisposeAi();
        if (IsReflowing) EndReflow();
        _viewEngine?.Dispose();
        _viewEngine = null;
        DisposeRetiredEngines();
        Session.Dispose();
    }
}
