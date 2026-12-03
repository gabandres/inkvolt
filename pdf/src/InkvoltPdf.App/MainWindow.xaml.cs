using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using InkvoltPdf.App.Viewer;
using InkvoltPdf.Core;

namespace InkvoltPdf.App;

/// <summary>A document tab in the title bar.</summary>
public sealed class TabModel(DocumentTab tab) : INotifyPropertyChanged
{
    private static long _lastId;

    public DocumentTab Tab { get; } = tab;
    /// <summary>The tab's number in <see cref="App.Hub"/>: it keeps it from window to window.</summary>
    public long Id { get; } = Interlocked.Increment(ref _lastId);
    public override string ToString() => Title;
    /// <summary>The file name, or the document title when the file asks to show it (the tooltip keeps the path).</summary>
    public string Title => Tab.DisplayTitle;

    /// <summary>What the tab shows: <see cref="Title"/>, plus the file name or folder when another tab has the same title (<see cref="TabLabels"/>).</summary>
    public string Label
    {
        get => _label ?? Title;
        set
        {
            if (value == _label) return;
            _label = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        }
    }
    private string? _label;
    public string ToolTip => Tab.Session.FilePath ?? Loc.Format(Strings.Main_TabNotSavedTip, Tab.Session.DisplayName);
    public Visibility DirtyVisibility => Tab.Session.IsDirty ? Visibility.Visible : Visibility.Collapsed;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToolTip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DirtyVisibility)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A recent file card on the start page; the first-page preview loads in the background.</summary>
public sealed class RecentItem(string path, string detail) : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;

    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Detail { get; } = detail;

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    /// <summary>Its preview was asked for (drawn, or checked against the one kept) since the list was made: not asked again.</summary>
    internal bool PreviewAsked { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>A command palette entry.</summary>
public sealed record PaletteItem(string Name, string Category, string Gesture, string Glyph, Action Run)
{
    /// <summary>The command's English name when the interface is in another language (AppLanguage.EnglishOf), also searched.</summary>
    public string English { get; init; } = AppLanguage.EnglishOf(Name);

    public override string ToString() => Gesture.Length > 0 ? $"{Name}, {Gesture}" : Name;
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TabModel> _tabs = [];
    private WindowState _preFullScreenState;
    private bool _fullScreen;
    private List<PaletteItem> _paletteAll = [];
    /// <summary>Start-page previews, valid while the file keeps this size and last-write time.</summary>
    private static readonly Dictionary<string, (long Size, DateTime Written, BitmapSource Image)> RecentThumbs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Start-page previews open files in place; saves wait for the one in progress so they never collide.</summary>
    private static readonly SemaphoreSlim PreviewGate = new(1, 1);

    private readonly Dictionary<DocumentTab, Task<bool>> _saves = [];
    private readonly HashSet<DocumentTab> _closingTabs = [];
    private readonly List<string> _forwardedWhileClosing = [];
    private int _openBusy;
    private bool _closeApproved;
    private bool _closeRunning;
    private bool _closed;
    private bool _finished;
    private readonly Autosave _autosave;
    private bool _sessionEnded;
    private bool _sessionPromptRunning;

    public static readonly DependencyProperty TabMaxWidthProperty =
        DependencyProperty.Register(nameof(TabMaxWidth), typeof(double), typeof(MainWindow), new PropertyMetadata(240.0));

    /// <summary>Widest a title-bar tab may be: tabs share the room left after the + button and a drag strip.</summary>
    public double TabMaxWidth
    {
        get => (double)GetValue(TabMaxWidthProperty);
        set => SetValue(TabMaxWidthProperty, value);
    }

    /// <summary>Asking about its unsaved documents because Windows is ending the session.</summary>
    internal bool SessionPromptRunning => _sessionPromptRunning;

    /// <summary>This window's number in <see cref="App.Hub"/>.</summary>
    internal int WindowId { get; }

    /// <summary>When this window was last activated (Environment.TickCount64): the order windows are in, front first.</summary>
    internal long LastActivated { get; private set; }

    public MainWindow()
    {
        WindowId = App.Hub.Open();
        LastActivated = Environment.TickCount64;
        InitializeComponent();
        _autosave = new Autosave(() => OpenTabs);
        // Shortcuts shown on buttons come from the commands' gestures, so they always match the bindings.
        Cmd.AddShortcutsToTips(this);
        PaletteKeyText.Text = Cmd.GestureText(Cmd.CommandPalette);
        AppearanceButton.ToolTip = Loc.Format(Strings.Main_AppearanceTip, Cmd.GestureText(Cmd.ToggleDarkMode));
        TabStrip.ItemsSource = _tabs;
        RestorePlacement();
        BindCommands();
        FillDrawMenu(DrawMenu);
        // The recent files' previews are drawn for the cards on screen, only while the start page shows.
        StartPage.IsVisibleChanged += (_, _) =>
        {
            if (StartPage.IsVisible) QueueVisiblePreviews();
            else ForgetWantedPreviews();
        };
        StartPage.ScrollChanged += (_, _) => QueueVisiblePreviews();
        RefreshRecent();
        AfterFirstFrame(() =>
        {
            _ = ShowInkvoltPrintMenuAsync();
            _ = ShowConvertMenuAsync();
        });

        TabArea.SizeChanged += (_, _) => LayoutTabs();
        // How long each command stays on the bar comes from the bar's table (CommandBarLayout), by the button's Tag.
        DocCommands.KeepsLabels = CommandBarLayout.KeepsLabels;
        foreach (var b in DocCommands.Children.OfType<System.Windows.Controls.Primitives.ButtonBase>())
            if (b.Tag is string id) ToolbarPanel.SetPriority(b, CommandBarLayout.Group(id).Priority);
        BuildBarGroups();
        BuildBarExtras();
        ArrangeBar();
        ScaleTitleBar();
        TextScale.Changed += (_, _) => ScaleTitleBar();
        FolderWatches.Changed += ShowWatchStatus;
        _tabs.CollectionChanged += (_, _) => LayoutTabs();
        Activated += (_, _) =>
        {
            // The window in use takes other launches' files, and owns dialogs that have no window of their own.
            App.Hub.Activate(WindowId);
            LastActivated = Environment.TickCount64;
            if (Application.Current is { } app && !_closed) app.MainWindow = this;
            ActiveTab?.ScheduleDiskCheck();
        };
        BindWindowCommands(); // MainWindow.Windows.cs
        WatchTabDrags();
        Application.Current.SessionEnding += OnSessionEnding;
        Closed += (_, _) =>
        {
            _closed = true;
            Application.Current.SessionEnding -= OnSessionEnding;
            FolderWatches.Changed -= ShowWatchStatus;
            if (!_finished) FinishClose();
        };

        TabStrip.SelectionChanged += (_, _) => ShowActiveTab();
        _tabs.CollectionChanged += (_, _) => RelabelTabs();
        TabStrip.ContextMenu = new ContextMenu(); // stand-in so ContextMenuOpening is raised; the real menu is made per tab
        TabStrip.ContextMenuOpening += OnTabMenuOpening;
        TabStrip.PreviewMouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && ItemUnder(e.OriginalSource) is { } t) _ = CloseTabAsync(t);
        };
        // Hovering a page drag over a tab switches to it, so pages can be dropped into another document.
        TabStrip.AllowDrop = true;
        TabStrip.DragOver += (_, e) =>
        {
            if (ItemUnder(e.OriginalSource) is { } t) TabStrip.SelectedItem = t;
        };

        DragOver += OnWindowDragOver;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnFileDrop;
        Closing += OnClosing;
        StateChanged += (_, _) => FitToScreenWhenMaximized();
        SourceInitialized += (_, _) =>
        {
            App.ApplyFrame(this);
            FitToScreenWhenMaximized();
            MeasureCaptionButtons();
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
        };
        DpiChanged += (_, _) => MeasureCaptionButtons();
        PreviewKeyDown += OnPreviewKey;

        CommandBar.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase && Mouse.LeftButton == MouseButtonState.Released)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    // A button that moved focus on purpose keeps it there: a menu it opened (taking focus back closes it),
                    // a dialog, the find box.
                    if (Keyboard.FocusedElement is DependencyObject f
                        && (PresentationSource.FromDependencyObject(f)?.RootVisual != this || !IsInside(f, CommandBar))) return;
                    FocusDocument();
                });
        }));
        KeyDown += OnWindowKey;
        TabStrip.PreviewMouseWheel += (_, e) =>
        {
            if (FindChild<ScrollViewer>(TabStrip) is { } sv) sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        PaletteBox.LostKeyboardFocus += (_, e) =>
        {
            if (Palette.Visibility == Visibility.Visible && e.NewFocus is DependencyObject d && !IsInside(d, Palette)) ClosePalette(focus: false);
        };
        PaletteBox.TextChanged += (_, _) => FilterPalette();
        PaletteBox.PreviewKeyDown += OnPaletteKey;
        PaletteList.MouseUp += (_, e) =>
        {
            // Only a click on an entry runs it (not the scroll bar).
            for (var d = e.OriginalSource as DependencyObject; d is not null && d != PaletteList;
                 d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is ListBoxItem)
                {
                    RunPaletteSelection();
                    return;
                }
        };
        Palette.MouseDown += (_, e) =>
        {
            if (e.OriginalSource == Palette) ClosePalette();
        };
        UpdateUi();
    }

    /// <summary>
    /// Runs <paramref name="work"/> once the window has drawn its first frame and the dispatcher has nothing more urgent
    /// (ContextIdle): start-up work the window and a document's first page needn't wait for. Not run if the window closes first.
    /// </summary>
    internal void AfterFirstFrame(Action work)
    {
        void Run(object? sender, EventArgs e)
        {
            ContentRendered -= Run;
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                if (!_closed) work();
            });
        }
        ContentRendered += Run;
    }

    public DocumentTab? ActiveTab => (TabStrip.SelectedItem as TabModel)?.Tab;
    internal TabModel? ActiveTabModel => TabStrip.SelectedItem as TabModel;
    internal IReadOnlyList<string> TabLabelsShown => [.. _tabs.Select(t => t.Label)];
    public int TabCount => _tabs.Count;
    private IEnumerable<DocumentTab> Tabs => _tabs.Select(t => t.Tab);

    /// <summary>The open documents, in tab order.</summary>
    public IReadOnlyList<DocumentTab> OpenTabs => [.. Tabs];

    /// <summary>Tabs that would read the same get their file name or folder added (a title from the document can repeat).</summary>
    private void RelabelTabs()
    {
        UiCounters.Relabel++;
        var labels = TabLabels.For([.. _tabs.Select(t => (t.Title, t.Tab.Session.FilePath))]);
        for (var i = 0; i < _tabs.Count; i++) _tabs[i].Label = labels[i];
    }

    /// <summary>Right-click on a tab (or Shift+F10 / the menu key on the selected one): close it or others, its file's path and folder.</summary>
    private void OnTabMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        var under = ItemUnder(e.OriginalSource);
        if ((under ?? TabStrip.SelectedItem as TabModel) is { } model) OpenTabMenu(model, atMouse: under is not null && e.CursorLeft >= 0); // from the keyboard the cursor is -1
    }

    /// <summary>The tab menu (DevScript's <c>tabmenu</c> opens it on the selected tab, as Shift+F10 does).</summary>
    internal void OpenTabMenu(TabModel model, bool atMouse)
    {
        var path = model.Tab.Session.FilePath;
        var index = _tabs.IndexOf(model);
        MenuItem Item(string header, Action run, bool enabled = true, string? gesture = null)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled, InputGestureText = gesture ?? "" };
            item.Click += (_, _) => run();
            return item;
        }
        var menu = new ContextMenu
        {
            // From the keyboard: under the tab, not at the mouse
            PlacementTarget = atMouse ? null : TabStrip.ItemContainerGenerator.ContainerFromItem(model) as UIElement ?? TabStrip,
            Placement = !atMouse ? System.Windows.Controls.Primitives.PlacementMode.Bottom : System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            Items =
            {
                Item(Strings.Main_TabClose, () => _ = CloseTabAsync(model), gesture: "Ctrl+W"),
                Item(Strings.Main_TabCloseOthers, () => _ = CloseTabsAsync(_tabs.Where(t => t != model).ToList()), _tabs.Count > 1),
                Item(Strings.Main_TabCloseRight, () => _ = CloseTabsAsync(_tabs.Skip(index + 1).ToList()), index < _tabs.Count - 1),
                new Separator(),
                Item(Strings.Main_TabMoveToNewWindow, () => TearOff(model, null), _tabs.Count > 1),
                MoveToWindowMenu(model),
                new Separator(),
                Item(Strings.Main_TabCopyPath, () => CopyPath(path!), path is not null),
                Item(Strings.Main_TabShowInFolder, () => Shell.ShowInFolder(path!), path is not null),
                new Separator(),
                Item(Strings.Main_TabReopenClosed, () => _ = ReopenClosedAsync(), gesture: "Ctrl+Shift+T"),
            },
        };
        menu.IsOpen = true;
    }

    private void CopyPath(string path)
    {
        try
        {
            Clipboard.SetText(path);
            ShowStatus(Strings.Main_PathCopied);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowStatus(Strings.Main_ClipboardBusy);
        }
    }

    /// <summary>Closes the tabs one after another, each asking to save as usual; stops at the first the user keeps open.</summary>
    private async Task CloseTabsAsync(IReadOnlyList<TabModel> models)
    {
        foreach (var m in models)
            if (_tabs.Contains(m) && !await CloseTabAsync(m)) return;
    }

    private static TabModel? ItemUnder(object source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is FrameworkElement { DataContext: TabModel t }) return t;
        return null;
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    // ───────────────────────────── Title bar ─────────────────────────────

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>Reserves exactly the width DWM uses for the minimize/maximize/close buttons.</summary>
    private void MeasureCaptionButtons()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        const int DWMWA_CAPTION_BUTTON_BOUNDS = 5;
        if (hwnd != IntPtr.Zero && DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, out var r, Marshal.SizeOf<RECT>()) == 0 && r.Right > r.Left)
            CaptionColumn.Width = new GridLength((r.Right - r.Left) / VisualTreeHelper.GetDpi(this).DpiScaleX + 8);
    }

    /// <summary>A maximized window overhangs the screen by its resize frame; pad the content so nothing is cut off.</summary>
    private void FitToScreenWhenMaximized()
    {
        var f = SystemParameters.WindowResizeBorderThickness;
        Root.Margin = WindowState == WindowState.Maximized && !_fullScreen
            ? new Thickness(f.Left + SystemParameters.FixedFrameVerticalBorderWidth, f.Top + SystemParameters.FixedFrameHorizontalBorderHeight,
                f.Right + SystemParameters.FixedFrameVerticalBorderWidth, f.Bottom + SystemParameters.FixedFrameHorizontalBorderHeight)
            : new Thickness(0);
    }

    /// <summary>The title bar's watched-folder status (hidden when no folder is watched).</summary>
    private void ShowWatchStatus()
    {
        var summary = FolderWatches.Summary;
        WatchButton.Visibility = summary is null ? Visibility.Collapsed : Visibility.Visible;
        WatchText.Text = summary ?? "";
        WatchButton.ToolTip = summary is null ? null : Loc.Format(Strings.Main_WatchTip, summary);
        System.Windows.Automation.AutomationProperties.SetName(WatchButton, summary ?? "");
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, LayoutTabs);
    }

    private void OnWatchButton(object sender, RoutedEventArgs e) => WatchWindow.Open(this);

    /// <summary>
    /// The title bar's height: 40 DIPs, times Windows' Text size, as its tabs are scaled (TextScale on TabArea); none in
    /// full screen, where there is no title-bar drag strip over the page either.
    /// </summary>
    private void ScaleTitleBar()
    {
        var height = _fullScreen ? 0 : Math.Round(40 * TextScale.Factor);
        Root.RowDefinitions[0].Height = new GridLength(height);
        if (System.Windows.Shell.WindowChrome.GetWindowChrome(this) is { } chrome) chrome.CaptionHeight = height;
    }

    /// <summary>Keeps the + button and a strip to drag the window visible: tabs shrink to share the rest, then scroll.</summary>
    private void LayoutTabs()
    {
        const double DragStrip = 56, TabMargin = 2, MinTab = 110, MaxTab = 240;
        if (TabArea.ActualWidth <= 0) return; // not laid out yet; SizeChanged comes next
        var plus = NewTabButton.ActualWidth + NewTabButton.Margin.Left + NewTabButton.Margin.Right;
        var progress = OpenProgress.Visibility == Visibility.Visible ? OpenProgress.Width + OpenProgress.Margin.Left : 0;
        var watch = WatchButton.Visibility == Visibility.Visible ? WatchButton.ActualWidth + WatchButton.Margin.Left : 0;
        var update = UpdateButton.Visibility == Visibility.Visible ? UpdateButton.ActualWidth + UpdateButton.Margin.Left : 0;
        var room = Math.Max(0, TabArea.ActualWidth - plus - progress - watch - update - DragStrip);
        TabStrip.MaxWidth = room;
        TabMaxWidth = _tabs.Count == 0 ? MaxTab : Math.Clamp(Math.Floor(room / _tabs.Count) - TabMargin, MinTab, MaxTab);
        if (TabStrip.SelectedItem is not null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (TabStrip.SelectedItem is { } sel) TabStrip.ScrollIntoView(sel);
        });
    }

    private const int WM_SETTINGCHANGE = 0x001A, WM_ENDSESSION = 0x0016;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SETTINGCHANGE && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            // Windows switched light/dark. WPF re-themes itself in System mode; the frame (DWM) and our icons need a nudge,
            // a moment later so the registry already holds the new value.
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (AppSettings.Current.Theme is "Light" or "Dark") return;
                foreach (Window w in Application.Current.Windows) App.ApplyFrame(w);
                UpdateUi();
            };
            timer.Start();
        }
        else if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
        {
            _sessionEnded = true; // Windows is ending the session now: close without prompts
        }
        else if (msg == WM_ENDSESSION)
        {
            // The sign-out or shutdown was cancelled (by this app or another): windows close one at a time again, once
            // no window is still asking about its documents for it.
            App.Current.SessionEndCancelled();
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hwnd, string reason);

    [DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hwnd);

    /// <summary>
    /// Sign-out or shutdown with unsaved work: refuse (WPF ignores Cancel in Closing during session end), tell Windows why,
    /// then ask about each document. When everything is settled the window closes, so signing out again goes through.
    /// </summary>
    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        // Windows may end the app before the questions below are answered: unsaved documents get their recovery copies now.
        _autosave.Copy(wait: true);
        if (!_tabs.Any(t => t.Tab.Session.IsDirty || t.Tab.HasPendingEdits))
        {
            if (RememberOpenTabs(everyWindow: true)) SavePlacement();
            return;
        }
        e.Cancel = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        ShutdownBlockReasonCreate(hwnd, Strings.Main_ShutdownReason);
        if (_sessionPromptRunning) return;
        _sessionPromptRunning = true;
        Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                BringToFront();
                await PrepareToCloseAll(() => [.. _tabs], () =>
                {
                    _closeApproved = true;
                    Close();
                });
            }
            finally
            {
                _sessionPromptRunning = false;
                // Settled (closed, or kept open by the user): a later close is one window's again, unless Windows did end it.
                if (!_sessionEnded) App.Current.SessionEndCancelled();
                ShutdownBlockReasonDestroy(hwnd);
                OpenForwardedWhileClosing();
            }
        });
    }

    // ───────────────────────────── Toasts ─────────────────────────────

    /// <summary>
    /// Shows a short message at the bottom; with an action (e.g. Undo) it stays a little longer, and an error stays until
    /// dismissed. A toast from a document (<paramref name="from"/>) goes when that document closes: its Undo would act on nothing.
    /// </summary>
    public void ShowToast(Toast toast, DocumentTab? from = null)
    {
        var text = new TextBlock { Text = toast.Message, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
        var icon = new TextBlock
        {
            Text = toast.IsError ? "" : toast.Action is not null ? "" : "",
            Style = (Style)FindResource("Icon"),
            Margin = new Thickness(0, 0, 12, 0),
        };
        // Resource references, not values: a toast still showing when the theme changes takes the new colors.
        icon.SetResourceReference(TextBlock.ForegroundProperty, toast.IsError ? "SystemFillColorCriticalBrush" : "AccentTextFillColorPrimaryBrush");
        var row = new DockPanel();
        var card = new Border
        {
            Child = row,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 8, 10),
            Margin = new Thickness(0, 8, 0, 0),
            BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.22 },
            Tag = from,
        };
        card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorQuarternaryBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        AutomationProperties.SetLiveSetting(card, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(card, toast.Message);

        // Errors stay until dismissed (they may need reading twice, or acting on); other toasts fade on their own.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(toast.Action is null ? 3.5 : 7) };
        var persistent = toast.IsError;
        void Dismiss()
        {
            timer.Stop();
            Toasts.Children.Remove(card);
        }
        timer.Tick += (_, _) => Dismiss();
        card.MouseEnter += (_, _) => timer.Stop();
        card.MouseLeave += (_, _) => { if (!persistent) timer.Start(); };
        if (persistent) AutomationProperties.SetLiveSetting(card, AutomationLiveSetting.Assertive);

        var close = new Button { Style = (Style)FindResource("IconButton"), Content = "", FontSize = 10, Height = 26, MinWidth = 26, ToolTip = Strings.Main_ToastDismiss };
        close.Click += (_, _) => Dismiss();
        DockPanel.SetDock(close, Dock.Right);
        row.Children.Add(close);
        // Docked right in reverse: the second link ends up after the first.
        foreach (var (label, action) in new[] { (toast.Action2Label, toast.Action2), (toast.ActionLabel, toast.Action) })
        {
            if (action is null) continue;
            var act = new Button { Content = label ?? Strings.Common_OK, Style = (Style)FindResource("TextButton"), Margin = new Thickness(12, 0, 0, 0), FontWeight = FontWeights.SemiBold };
            act.Click += (_, _) =>
            {
                Dismiss();
                action();
            };
            DockPanel.SetDock(act, Dock.Right);
            row.Children.Add(act);
        }
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(text);

        Toasts.Children.Add(card);
        Motion.Enter(card);
        while (Toasts.Children.Count > 3) Toasts.Children.RemoveAt(0);
        card.Loaded += (_, _) => System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(card)?
            .RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        if (!persistent) timer.Start();
    }

    public void ShowStatus(string text) => ShowToast(new Toast(text));

    // ───────────────────────────── Open / close ─────────────────────────────

    public void OpenFiles(IEnumerable<string> paths) => _ = OpenFilesAsync([.. paths]);

    public void OpenFile(string path) => _ = OpenFileAsync(path);

    /// <summary>Opens files one after another (folders: the PDFs directly inside them).</summary>
    public async Task OpenFilesAsync(IReadOnlyList<string> paths)
    {
        foreach (var path in ExpandFolders(paths.Where(p => !string.IsNullOrWhiteSpace(p))))
        {
            if (_closed) return;
            await OpenFileAsync(path);
        }
    }

    private List<string> ExpandFolders(IEnumerable<string> paths)
    {
        const int MaxFromFolder = 30;
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (!Directory.Exists(path))
            {
                result.Add(path);
                continue;
            }
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            List<string> pdfs;
            try
            {
                pdfs = [.. Directory.EnumerateFiles(path, "*.pdf", SearchOption.TopDirectoryOnly).Order(StringComparer.CurrentCultureIgnoreCase)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowToast(new Toast(Loc.Format(Strings.Main_FolderReadFailed, name, ex.Message), IsError: true));
                continue;
            }
            if (pdfs.Count == 0)
            {
                ShowToast(new Toast(Loc.Format(Strings.Main_FolderNoPdfs, name), IsError: true));
                continue;
            }
            if (pdfs.Count > MaxFromFolder)
            {
                ShowToast(new Toast(Loc.Format(Strings.Main_FolderOpeningFirst, MaxFromFolder, pdfs.Count, name)));
                pdfs = pdfs[..MaxFromFolder];
            }
            result.AddRange(pdfs);
        }
        return result;
    }

    /// <summary>Opens a file in a new tab, reading it off the UI thread (big files don't freeze the window).</summary>
    public async Task OpenFileAsync(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ShowToast(new Toast(Loc.Format(Strings.Main_OpenPathFailed, path, ex.Message), IsError: true));
            return;
        }

        if (_tabs.FirstOrDefault(t => string.Equals(t.Tab.Session.FilePath, full, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            TabStrip.SelectedItem = open;
            // Reopening a file that changed on disk: show the new version if nothing here would be lost.
            open.Tab.ScheduleDiskCheck();
            return;
        }
        // Open in another window: that window and tab come forward (a document is open once).
        if (App.Hub.FindFile(full) is { } elsewhere && App.Current.MainById(elsewhere.Window) is { } other && other != this)
        {
            other.ShowTab(elsewhere.Tab);
            return;
        }

        if (!File.Exists(full))
        {
            var recent = AppSettings.Current.RecentFiles.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
            ShowToast(new Toast(Loc.Format(recent ? Strings.Main_NotFoundRemovedFromRecent : Strings.Main_NotFound, Path.GetFileName(full)), IsError: true));
            if (recent)
            {
                AppSettings.Current.RemoveRecent(full);
                RefreshRecent();
            }
            return;
        }
        if (!App.Hub.BeginOpening(full)) return; // already on its way, in this window or another (e.g. double-clicked twice)

        // Office files and web pages are converted into a new, unsaved PDF tab (the file itself isn't changed).
        if (Converting.Handles(full))
        {
            try
            {
                await Converting.OpenConverted(this, full);
            }
            finally
            {
                App.Hub.EndOpening(full);
            }
            return;
        }

        SetOpenBusy(true);
        try
        {
            string? password = null;
            var wrong = false;
            while (true)
            {
                try
                {
                    var pw = password;
                    var session = await Task.Run(() => DocumentSession.Open(full, pw));
                    if (_closed)
                    {
                        session.Dispose();
                        return;
                    }
                    if (!OpenSession(session)) return;
                    // The recent list once the tab has drawn: saving the settings is a UI-thread pause of its own (75 ms
                    // the first time in a process), not added to the tab's construction.
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (_closed) return;
                    AppSettings.Current.AddRecent(full);
                    RefreshRecent();
                    return;
                }
                catch (PasswordRequiredException ex)
                {
                    if (_closed) return;
                    password = PdfFiles.PromptPassword(this, Path.GetFileName(full), wrong || ex.WrongPassword);
                    if (password is null) return;
                    wrong = true;
                }
                catch (Exception ex)
                {
                    Log.Write($"Open {Path.GetFileName(full)} failed: {ex}");
                    if (_closed) return;
                    Prompt.Error(this, Loc.Format(Strings.Main_OpenFailedTitle, Path.GetFileName(full)),
                        $"{Strings.Main_OpenFailedBody}{Environment.NewLine}{Environment.NewLine}{ex.Message}");
                    return;
                }
            }
        }
        finally
        {
            App.Hub.EndOpening(full);
            SetOpenBusy(false);
        }
    }

    private void SetOpenBusy(bool on)
    {
        _openBusy = Math.Max(0, _openBusy + (on ? 1 : -1));
        var busy = _openBusy > 0;
        OpenProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Mouse.OverrideCursor = busy ? Cursors.AppStarting : null;
        LayoutTabs();
        if (!busy) QueueVisiblePreviews(); // none were drawn while a file opened
    }

    /// <remarks>
    /// While the window asks about unsaved documents before closing, the new tab joins those questions (see
    /// <see cref="PrepareToCloseAll"/>); once the window has closed, the document is let go.
    /// </remarks>
    /// <summary>Shows <paramref name="session"/> in a new tab; false (and disposed) when the window has closed meanwhile.</summary>
    public bool OpenSession(DocumentSession session)
    {
        if (_closed || _finished)
        {
            Log.Write($"{session.DisplayName} finished opening after the window closed");
            session.Dispose();
            return false;
        }
        Attach(new TabModel(new DocumentTab(session)), _tabs.Count);
        return true;
    }

    // What each tab's events are wired to in this window, undone when the tab leaves it (closed, or moved to another).
    private readonly Dictionary<TabModel, Action> _unwire = [];

    /// <summary>Shows <paramref name="model"/>'s tab here at <paramref name="index"/> and selects it: a new tab, or one moved from another window.</summary>
    private void Attach(TabModel model, int index)
    {
        var tab = model.Tab;
        tab.Visibility = Visibility.Collapsed;
        EventHandler state = (_, _) =>
        {
            model.Refresh();
            App.Hub.SetPath(model.Id, tab.Session.FilePath);
            RelabelTabs();
            if (ActiveTab == tab) UpdateUi();
        };
        EventHandler view = (_, _) =>
        {
            if (ActiveTab == tab) UpdateViewUi();
        };
        EventHandler<Toast> toast = (_, t) => ShowToast(t, tab);
        EventHandler<string?> sign = (_, field) => { if (ActiveTab == tab && !tab.IsBusy) _ = SignDigitallyAsync(tab, field); };
        tab.StateChanged += state;
        tab.ViewChanged += view;
        tab.Toast += toast;
        tab.SignRequested += sign;
        _unwire[model] = () =>
        {
            tab.StateChanged -= state;
            tab.ViewChanged -= view;
            tab.Toast -= toast;
            tab.SignRequested -= sign;
        };
        if (App.Hub.WindowOf(model.Id) is null) App.Hub.Add(WindowId, model.Id, tab.Session.FilePath, index);
        DocsHost.Children.Add(tab);
        _tabs.Insert(Math.Clamp(index, 0, _tabs.Count), model);
        TabStrip.SelectedItem = model;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => tab.ActiveView.Focus());
    }

    /// <summary>
    /// Takes <paramref name="model"/>'s tab out of this window without closing its document: closed (it leaves
    /// <see cref="App.Hub"/> too), or going to another window (<paramref name="moving"/>: the hub has moved it).
    /// </summary>
    private void Release(TabModel model, bool moving = false)
    {
        if (_unwire.Remove(model, out var unwire)) unwire();
        if (!moving) App.Hub.Remove(model.Id);
        _tabs.Remove(model);
        DocsHost.Children.Remove(model.Tab);
    }

    private void ShowActiveTab()
    {
        var active = ActiveTab;
        foreach (var t in Tabs) t.Visibility = t == active ? Visibility.Visible : Visibility.Collapsed;
        if (TabStrip.SelectedItem is not null) TabStrip.ScrollIntoView(TabStrip.SelectedItem);
        UpdateUi();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusDocument);
        active?.ScheduleDiskCheck();
    }

    /// <summary>Puts keyboard focus where the user works: the organizer grid, the page view, or the window.</summary>
    private void FocusDocument()
    {
        if (ActiveTab is { } t) t.FocusContent();
        else Focus();
    }

    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (e.Key == Key.Escape && _fullScreen)
        {
            // Bubbling: only when nothing inside (find box, editor, organizer) used Esc first.
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (ctrl && !shift && e.Key is >= Key.D1 and <= Key.D9 && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt)
                 && !Keyboard.IsKeyDown(Key.RightAlt))
        {
            // Ctrl+Alt+1..9 picks a tab (Ctrl+digits are zoom/layout shortcuts). AltGr reports as Ctrl+Alt and types
            // characters such as @ # [ ] on many layouts, so leave it alone.
            var n = e.Key == Key.D9 ? _tabs.Count - 1 : e.Key - Key.D1;
            if (n < _tabs.Count) TabStrip.SelectedIndex = n;
            e.Handled = true;
        }
        else if (e.Key == Key.F6 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
        {
            CycleFocus(shift);
            e.Handled = true;
        }
    }

    /// <summary>F6 / Shift+F6: command bar → side pane → document (each pane of a split view) and back.</summary>
    private void CycleFocus(bool backwards)
    {
        var tab = ActiveTab;
        // 0 command bar, 1 side pane, 2 document (no pane without a document), 3 the second pane of a split view
        var split = tab is { Split: not SplitMode.None, IsOrganizing: false };
        var zones = tab is null ? 2 : split ? 4 : 3;
        var focused = Keyboard.FocusedElement as DependencyObject;
        var current = IsInside(focused, CommandBar) ? 0 : tab?.IsPaneFocused == true ? 1 : split && tab!.IsSecondPaneFocused ? 3 : tab is null ? 1 : 2;
        var next = (current + (backwards ? -1 : 1) + zones) % zones;
        if (tab is null)
        {
            if (next == 0) FocusCommandBar();
            else FocusDocument();
            return;
        }
        switch (next)
        {
            case 0:
                FocusCommandBar();
                break;
            case 1:
                if (tab.IsOrganizing) tab.FocusContent(); // the organizer hides the pane
                else tab.FocusPane();
                break;
            case 3:
                tab.FocusPaneView(second: true);
                break;
            default:
                if (split) tab.FocusPaneView(second: false);
                else FocusDocument();
                break;
        }
    }

    private void FocusCommandBar()
    {
        if (FindChild<System.Windows.Controls.Primitives.ButtonBase>(CommandBar) is { } first) first.Focus();
    }

    /// <summary>
    /// A menu dropping from an icon button. It would inherit the button's icon font and size from its placement target,
    /// drawing its text as boxes, so it takes the window's.
    /// </summary>
    /// <summary>A bar button's menu, at Windows' Text size like the bar it drops from (a popup isn't inside the bar's scaling).</summary>
    private ContextMenu IconButtonMenu(FrameworkElement button) => new()
    {
        PlacementTarget = button,
        Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        FontFamily = FontFamily,
        FontSize = FontSize,
        LayoutTransform = TextScale.Factor == 1 ? Transform.Identity : new ScaleTransform(TextScale.Factor, TextScale.Factor),
    };

    /// <summary>
    /// The "More" (…) button at the end of the command bar: the commands that didn't fit, a group as a submenu of its
    /// commands, then the page commands and the rest that live only here (CommandBarLayout.Secondary), all with labels.
    /// </summary>
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        var menu = IconButtonMenu(MoreButton);
        // What didn't fit, then what the person took off the bar (Customize Command Bar…).
        IEnumerable<UIElement> items = _barHidden.Count == 0 ? DocCommands.OverflowItems : [.. DocCommands.OverflowItems, new Border(), .. _barHidden];
        foreach (var item in items)
        {
            if (ToolbarPanel.IsSeparator(item))
            {
                if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); // a bar separator
                continue;
            }
            if (item is FrameworkElement { Tag: string id } && CommandBarLayout.Group(id) is { IsGroup: true } group)
            {
                // A group as a submenu of its commands, its main job first (as in its flyout).
                var icon = item is BarGroupButton split ? split.Icon.Text : item is System.Windows.Controls.Primitives.ButtonBase gb ? GlyphOf(gb) : null;
                var sub = new MenuItem { Header = group.Label, Icon = icon is not null ? MenuIcon(icon) : null };
                FillGroupMenu(sub, group);
                menu.Items.Add(sub);
                continue;
            }
            if (item is not System.Windows.Controls.Primitives.ButtonBase b) continue;
            // A command shows its own name and shortcut; the icon is the button's.
            var mi = new MenuItem { Command = b.Command, CommandTarget = b.CommandTarget };
            if (b.Command is not RoutedUICommand) mi.Header = b.ToolTip as string ?? AutomationProperties.GetName(b);
            if (GlyphOf(b) is { } glyph) mi.Icon = MenuIcon(glyph);
            if (b is System.Windows.Controls.Primitives.ToggleButton { IsChecked: true }) mi.IsChecked = true;
            if (b.Command is null) mi.Click += (_, _) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            menu.Items.Add(mi);
        }
        if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator());
        foreach (var c in CommandBarLayout.Secondary) menu.Items.Add(CommandMenuItem(c));
        if (AppearanceButton.Visibility != Visibility.Visible)
        {
            // Moved here when the bar is short of room (OnBarRowSizeChanged).
            menu.Items.Add(new Separator());
            var appearance = new MenuItem { Header = Strings.Main_MoreAppearance, Icon = MenuIcon("") };
            FillAppearanceMenu(appearance);
            menu.Items.Add(appearance);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Command = Cmd.CustomizeBar, CommandTarget = this });
        menu.IsOpen = true;
    }

    /// <summary>
    /// Short of room (under <see cref="CommandBarLayout.RoomyWidth"/>, as at Text size 150 % on a 1200-DIP window), the
    /// bar's right end gives its space to the commands: the palette button keeps its icon (Ctrl+K, its tooltip and its name
    /// stay) and Appearance moves into "…" (View › Theme has it too). Decided on the row's width, not on what fits in it,
    /// so it can't flip back and forth.
    /// </summary>
    private void OnBarRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shown = e.NewSize.Width >= CommandBarLayout.RoomyWidth ? Visibility.Visible : Visibility.Collapsed;
        if (PaletteLabel.Visibility == shown) return;
        PaletteLabel.Visibility = PaletteKey.Visibility = AppearanceButton.Visibility = shown;
    }

    private TextBlock MenuIcon(string glyph, string? brush = null)
    {
        var icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 14 };
        // A file type's color when App.xaml defines one (CommandBarLayout.Command.IconBrush); otherwise the text color.
        if (brush is not null && TryFindResource(brush) is not null) icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return icon;
    }

    private static RoutedUICommand CommandNamed(string name) => (RoutedUICommand)typeof(Cmd).GetField(name)!.GetValue(null)!;

    /// <summary>A menu item for one of the bar's commands: its name and shortcut (or page-view letter), icon, and whether its tool is on.</summary>
    private MenuItem CommandMenuItem(CommandBarLayout.Command c)
    {
        var mi = new MenuItem { Command = CommandNamed(c.Name), Icon = MenuIcon(c.Glyph, c.IconBrush), IsChecked = IsToolOn(c.Name) };
        // Convert's editable formats run at once from here (Shift+click asks), as the group's own button does.
        if (c.AtOnce) mi.CommandParameter = CommandBarLayout.RunAtOnce;
        if (c.Description.Length > 0) Describe(mi, c.Title ?? ((RoutedUICommand)mi.Command).Text, c.Description);
        if (c.Key is { } key && Cmd.GestureText(mi.Command) is null) mi.InputGestureText = key;
        if (c.Name == "RotateRight" && mi.Icon is TextBlock mirrored)
        {
            mirrored.RenderTransformOrigin = new Point(0.5, 0.5);
            mirrored.RenderTransform = new ScaleTransform(-1, 1);
        }
        return mi;
    }

    /// <summary>
    /// A flyout item, as WinUI's command bar flyouts show one: the command's name and under it a line saying what it does,
    /// in the secondary text color. Screen readers get the name as the item's name and the line as its help text.
    /// </summary>
    private static void Describe(MenuItem mi, string title, string description)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
        panel.Children.Add(new AccessText { Text = title });
        var line = new TextBlock { Text = description, FontSize = 12, Margin = new Thickness(0, 1, 0, 0) };
        line.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        panel.Children.Add(line);
        mi.Header = panel;
        AutomationProperties.SetName(mi, title.Replace("_", "", StringComparison.Ordinal));
        AutomationProperties.SetHelpText(mi, description);
    }

    private void FillGroupMenu(ItemsControl menu, CommandBarLayout.Entry group)
    {
        foreach (var c in group.Commands)
        {
            if (c.StartsSection && menu.Items.Count > 0) menu.Items.Add(new Separator());
            var mi = CommandMenuItem(c);
            // The group's main job (what its button runs) first, in semibold.
            if (group.HasMainJob && c == group.Main && mi.Header is StackPanel { Children: [AccessText main, ..] }) main.FontWeight = FontWeights.SemiBold;
            menu.Items.Add(mi);
        }
        if (group.Id == CommandBarLayout.DrawsIn)
        {
            menu.Items.Add(new Separator());
            var draw = new MenuItem { Header = Strings.Main_MoreDraw, Icon = MenuIcon("") };
            FillDrawMenu(draw);
            menu.Items.Add(draw);
        }
    }

    private readonly List<BarGroupButton> _barGroups = [];

    // ── Customize Command Bar (the Mac's Customize Toolbar…) ──

    /// <summary>Every customizable child of the bar by its CommandBarLayout id, on the bar or not.</summary>
    private readonly Dictionary<string, UIElement> _barItems = [];

    /// <summary>The entries the person took off the bar, in their order: listed in "…" after what didn't fit.</summary>
    private readonly List<UIElement> _barHidden = [];

    internal IReadOnlyList<UIElement> DevBarHidden => _barHidden;

    /// <summary>The entries Customize Command Bar… offers besides the bar's own (CommandBarLayout.Extras): icon buttons.</summary>
    private void BuildBarExtras()
    {
        foreach (var entry in CommandBarLayout.Extras)
        {
            var command = CommandNamed(entry.Main.Name);
            var button = new Button { Tag = entry.Id, Command = command, Content = entry.Main.Glyph, ToolTip = CommandText(command) };
            button.SetResourceReference(StyleProperty, "IconButton");
            AutomationProperties.SetName(button, CommandText(command));
            ToolbarPanel.SetPriority(button, entry.Priority);
            _barItems[entry.Id] = button;
        }
    }

    /// <summary>A command's menu name without its access key or "…", as a button or a list names it.</summary>
    internal static string CommandText(RoutedUICommand command) => command.Text.Replace("_", "").TrimEnd('…');

    /// <summary>
    /// Puts the bar's entries in the order the settings keep (<see cref="AppSettings.CommandBar"/>, through
    /// <see cref="CommandBarLayout.Arrange"/>), with the separators where the kind changes; the hidden ones go to "…".
    /// </summary>
    internal void ArrangeBar()
    {
        foreach (var child in DocCommands.Children.OfType<FrameworkElement>().ToList())
            if (child.Tag is string id) _barItems[id] = child;
        var arrangement = CommandBarLayout.Arrange(AppSettings.Current.CommandBar);
        foreach (var child in DocCommands.Children.OfType<UIElement>().Where(c => c != MoreButton).ToList())
            DocCommands.Children.Remove(child);
        var at = 0;
        foreach (var id in CommandBarLayout.WithSeparators(arrangement.Shown))
            DocCommands.Children.Insert(at++, id is null ? new Border { Style = (Style)FindResource("BarSeparator") } : _barItems[id]);
        _barHidden.Clear();
        _barHidden.AddRange(arrangement.Hidden.Select(id => _barItems[id]));
        DocCommands.InvalidateMeasure();
    }

    /// <summary>View › Customize Command Bar…: the person's choice, kept in the settings, for every window.</summary>
    private void CustomizeBar()
    {
        if (BarCustomizeDialog.Ask(this, CommandBarLayout.Arrange(AppSettings.Current.CommandBar), id => BarItemName(id)) is not { } chosen) return;
        AppSettings.Current.CommandBar = CommandBarLayout.IsDefault(chosen) ? null : CommandBarLayout.Save(chosen);
        AppSettings.Current.Save();
        Log.Write($"Command bar: {string.Join(' ', CommandBarLayout.Save(chosen))}");
        foreach (var w in Application.Current.Windows.OfType<MainWindow>()) w.ArrangeBar();
    }

    /// <summary>What Customize Command Bar… calls an entry: a group's label, the pointer tools, a command's name.</summary>
    private static string BarItemName(string id) => CommandBarLayout.Group(id) switch
    {
        { Id: CommandBarLayout.Pointer } => Strings.Main_PointerTools,
        { Label: { } label } => label,
        var e => CommandText(CommandNamed(e.Main.Name)),
    };

    /// <summary>A group's split button on the bar (where its menus drop from), by its CommandBarLayout id.</summary>
    private BarGroupButton? BarGroup(string id) => _barGroups.FirstOrDefault(g => g.Group.Id == id);

    /// <summary>
    /// The groups with a main job (Edit to Scan &amp; OCR), as split buttons from the bar's table, after the pointer group
    /// and before "…"; a null in the table is a separator. Their priorities are the table's.
    /// </summary>
    private void BuildBarGroups()
    {
        var at = DocCommands.Children.IndexOf(MoreButton);
        foreach (var entry in CommandBarLayout.Bar.SkipWhile(e => e?.Id != CommandBarLayout.Pointer).Skip(1))
        {
            if (entry is null)
            {
                if (at > 0 && !ToolbarPanel.IsSeparator(DocCommands.Children[at - 1]))
                    DocCommands.Children.Insert(at++, new Border { Style = (Style)FindResource("BarSeparator") });
                continue;
            }
            if (!entry.HasMainJob) continue;
            var group = new BarGroupButton(entry, CommandNamed(entry.Main.Name));
            ToolbarPanel.SetPriority(group, entry.Priority);
            group.FlyoutRequested += OpenGroupFlyout;
            group.Body.Click += (_, _) => UpdateUi(); // checked shows the tool in use, not the click
            _barGroups.Add(group);
            DocCommands.Children.Insert(at++, group);
        }
    }

    /// <summary>A group's flyout, under the whole split button (its arrow isn't checked: the accent means a tool in use).</summary>
    private void OpenGroupFlyout(BarGroupButton group)
    {
        var menu = IconButtonMenu(group);
        FillGroupMenu(menu, group.Group);
        menu.Closed += (_, _) => UpdateUi();
        menu.IsOpen = true;
    }

    /// <summary>The pointer group (Hand, Select text, Snapshot): no main job, its tools drop down under it.</summary>
    private void OnBarGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.ToggleButton { Tag: string id } button) return;
        var menu = IconButtonMenu(button);
        FillGroupMenu(menu, CommandBarLayout.Group(id));
        menu.Closed += (_, _) => UpdateUi();
        menu.IsOpen = true;
        UpdateUi(); // the button shows whether one of its tools is on, not the click
    }

    /// <summary>Whether the tool a bar command turns on is the one in use (false for commands that act at once).</summary>
    private bool IsToolOn(string command)
    {
        var v = ActiveTab?.PageView;
        var reading = ActiveTab?.ActiveView; // split: the reading tools show the active pane's
        return command switch
        {
            "ToolHand" => reading?.Tool == ViewerTool.Hand,
            "ToolSelect" => reading?.Tool == ViewerTool.SelectText,
            "ToolSnapshot" => reading?.Tool == ViewerTool.Snapshot,
            "ToolAddText" => v?.Tool == ViewerTool.AddText,
            "ToolCheck" => v?.Tool == ViewerTool.AddCheck,
            "ToolCross" => v?.Tool == ViewerTool.AddCross,
            "EditContent" => v?.Tool == ViewerTool.EditContent,
            "PrepareForm" => v?.Tool == ViewerTool.PrepareForm,
            "Redact" => v?.Tool == ViewerTool.Redact,
            "Organize" => ActiveTab?.IsOrganizing == true,
            "AddSignature" => v?.Tool is ViewerTool.AddSignature or ViewerTool.PlaceSignature,
            "AddNote" => v?.Tool == ViewerTool.AddNote,
            "AddImage" => v?.Tool == ViewerTool.AddImage,
            "ToolLink" => v?.Tool == ViewerTool.AddLink,
            "AddStamp" => v?.Tool == ViewerTool.AddStamp,
            _ => false,
        };
    }

    /// <summary>
    /// Each group's button shows the tool of its group in use (its icon, and checked), else the group's own icon; a
    /// drawing tool is Comment's (its Draw submenu).
    /// </summary>
    private void ShowGroupStates(ViewerTool? drawTool)
    {
        foreach (var group in _barGroups)
        {
            var on = group.Group.Commands.FirstOrDefault(c => IsToolOn(c.Name));
            var glyph = on?.Glyph;
            if (glyph is null && drawTool is { } dt && group.Group.Id == CommandBarLayout.DrawsIn) glyph = DrawTools.Glyph(dt);
            group.Body.IsChecked = glyph is not null;
            group.Icon.Text = glyph ?? group.Group.Glyph ?? group.Group.Main.Glyph;
        }
    }

    /// <summary>The icon a button shows (a Segoe Fluent Icons character), alone or before its label; null if it has none.</summary>
    private static string? GlyphOf(System.Windows.Controls.Primitives.ButtonBase b)
    {
        static bool IsGlyph(string? s) => s is { Length: 1 } && char.GetUnicodeCategory(s[0]) == System.Globalization.UnicodeCategory.PrivateUse;
        if (b.Content is string text) return IsGlyph(text) ? text : null;
        if (b.Content is Panel panel)
            foreach (var tb in panel.Children.OfType<TextBlock>())
                if (IsGlyph(tb.Text)) return tb.Text;
        return null;
    }

    /// <summary>Each command's icon from the command bar and start page buttons, for the command palette.</summary>
    private Dictionary<ICommand, string> CommandGlyphs()
    {
        var glyphs = new Dictionary<ICommand, string>();
        void Walk(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is System.Windows.Controls.Primitives.ButtonBase { Command: { } cmd } b && GlyphOf(b) is { } g) glyphs.TryAdd(cmd, g);
                Walk(child);
            }
        }
        Walk(CommandBar);
        Walk(StartPage);
        foreach (var c in CommandBarLayout.Bar.OfType<CommandBarLayout.Entry>().SelectMany(e => e.Commands).Concat(CommandBarLayout.Secondary))
            glyphs.TryAdd(CommandNamed(c.Name), c.Glyph);
        foreach (var tool in DrawTools.All) glyphs.TryAdd(Cmd.DrawTool(tool), DrawTools.Glyph(tool));
        return glyphs;
    }

    private static bool IsInside(DependencyObject? d, DependencyObject container)
    {
        for (var x = d; x is not null; x = VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x))
            if (x == container) return true;
        return false;
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t && (c is not UIElement u || u.IsVisible && u.IsEnabled)) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }

    private void OnTabCloseClick(object sender, RoutedEventArgs e)
    {
        if (ItemUnder(e.OriginalSource) is { } t) _ = CloseTabAsync(t);
        e.Handled = true;
    }

    /// <summary>
    /// Closes a tab: first lets a value still being typed and any edit in flight land, then offers to save. The active tab
    /// stays active when a background tab closes. False if the user cancelled.
    /// </summary>
    private async Task<bool> CloseTabAsync(TabModel model)
    {
        var tab = model.Tab;
        if (!_closingTabs.Add(tab)) return false;
        try
        {
            if (tab.IsBusy && !tab.HasPendingEdits)
            {
                // Printing or exporting: that work holds the document; closing now would pull it away.
                TabStrip.SelectedItem = model;
                ShowStatus(Loc.Format(Strings.Main_StillBusy, tab.Session.DisplayName));
                return false;
            }
            var previous = TabStrip.SelectedItem as TabModel;
            var wasActive = previous == model;
            await tab.FlushPendingEditsAsync();
            if (!_tabs.Contains(model)) return true;
            if (tab.Session.IsDirty)
            {
                TabStrip.SelectedItem = model;
                var choice = Prompt.SaveChanges(this, tab.Session.DisplayName);
                if (choice == SaveChoice.Cancel || (choice == SaveChoice.Save && !await SaveAsync(tab)))
                {
                    if (!wasActive && previous is not null && _tabs.Contains(previous)) TabStrip.SelectedItem = previous;
                    return false;
                }
                if (!_tabs.Contains(model)) return true;
            }

            var index = _tabs.IndexOf(model);
            RememberClosed(tab);
            Discard(model);
            // A toast about the closed document ("Delete 1 page · Undo") would offer an action on nothing.
            foreach (var card in Toasts.Children.OfType<FrameworkElement>().Where(c => c.Tag == tab).ToList()) Toasts.Children.Remove(card);
            if (!wasActive && previous is not null && _tabs.Contains(previous)) TabStrip.SelectedItem = previous;
            else if (_tabs.Count > 0) TabStrip.SelectedItem = _tabs[Math.Clamp(index, 0, _tabs.Count - 1)];
            UpdateUi();
            return true;
        }
        finally
        {
            _closingTabs.Remove(tab);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeApproved || _sessionEnded || _finished)
        {
            FinishClose();
            return;
        }
        // Saving may have to wait for a field value to land: say no now, close for real when it's settled. Started a moment
        // later, so when Windows or Application.Shutdown closes the window regardless, no prompt appears over a closed window.
        e.Cancel = true;
        if (_closeRunning) return;
        _closeRunning = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => _ = CloseWindowAsync());
    }

    /// <summary>Closes this window as its close button does, asking about its unsaved documents; false when it stays open.</summary>
    internal async Task<bool> CloseAsync()
    {
        if (_closed) return true;
        if (_closeRunning) return false;
        await CloseWindowAsync();
        return _closed;
    }

    private async Task CloseWindowAsync()
    {
        _closeRunning = true;
        try
        {
            if (_closed) return;
            await PrepareToCloseAll(() => [.. _tabs], () =>
            {
                if (_closed) return;
                if (_forwardedWhileClosing.Count > 0)
                {
                    // Another launch asked for a file while the window was closing: keep the window for it. The documents
                    // the user agreed to close still close.
                    foreach (var m in _tabs.ToList()) Discard(m);
                    UpdateUi();
                    return;
                }
                _closeApproved = true;
                Close();
            });
        }
        finally
        {
            _closeRunning = false;
            OpenForwardedWhileClosing();
        }
    }

    /// <summary>
    /// Files another launch forwarded ("Open with Inkvolt PDF" while it runs). While the window asks about unsaved changes
    /// before closing they wait, so a new tab can't appear only to be closed unasked; they open once the close is cancelled
    /// or has closed the documents (see <see cref="CloseWindowAsync"/>).
    /// </summary>
    public void OpenForwarded(IReadOnlyList<string> files)
    {
        if (_closeRunning || _sessionPromptRunning)
        {
            _forwardedWhileClosing.AddRange(files);
            return;
        }
        OpenFiles(files);
    }

    /// <summary>
    /// An Explorer conversion's Change options… (<see cref="ExplorerConvert"/>): opens <paramref name="pdf"/> (or selects
    /// its tab) and shows its Export window, as the one-click notice's link does.
    /// </summary>
    public async Task ExportWithOptions(string pdf, ExportFormat format)
    {
        await OpenFileAsync(pdf);
        string full;
        try
        {
            full = Path.GetFullPath(pdf);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return; // OpenFileAsync said so
        }
        if (_tabs.FirstOrDefault(t => string.Equals(t.Tab.Session.FilePath, full, StringComparison.OrdinalIgnoreCase)) is not { } open) return;
        TabStrip.SelectedItem = open;
        if (open.Tab.IsBusy) ShowStatus(Loc.Format(Strings.Main_StillBusy, open.Tab.Session.DisplayName));
        else await ExportActions.Export(this, open.Tab, this, format);
    }

    private void OpenForwardedWhileClosing()
    {
        if (_forwardedWhileClosing.Count == 0 || _closed || _closeApproved || _closeRunning || _sessionPromptRunning) return;
        var files = _forwardedWhileClosing.ToList();
        _forwardedWhileClosing.Clear();
        OpenFiles(files);
    }

    /// <summary>
    /// Flushes every tab's pending edits and asks about each unsaved document, then runs <paramref name="close"/> right
    /// after the last check, with nothing awaited in between. The pass repeats until it finds nothing new: Save isn't
    /// modal, so meanwhile the user may edit or type into a tab already passed, and Combine, a conversion or an extract may
    /// open a tab (which then gets asked about too). <paramref name="scope"/> gives the tabs to close, read anew each pass.
    /// False if anything should stay open.
    /// </summary>
    private async Task<bool> PrepareToCloseAll(Func<IReadOnlyList<TabModel>> scope, Action close)
    {
        var letGo = new Dictionary<DocumentTab, byte[]>(); // "Don't save": the content the user agreed to lose
        for (var pass = 0; ; pass++)
        {
            var models = scope().Where(_tabs.Contains).ToList();
            if (models.All(m => IsSettled(m.Tab, letGo)))
            {
                close();
                return true;
            }
            if (pass == 10) // a tab that never settles (shouldn't happen): don't spin
            {
                ShowStatus(Strings.Main_DocumentStillBusy);
                return false;
            }
            foreach (var model in models)
            {
                if (model.Tab.IsBusy && !model.Tab.HasPendingEdits)
                {
                    TabStrip.SelectedItem = model;
                    ShowStatus(Loc.Format(Strings.Main_StillBusy, model.Title));
                    return false;
                }
                await model.Tab.FlushPendingEditsAsync();
                if (_closed) return false;
            }
            if (!await ConfirmUnsavedAsync(scope(), letGo)) return false;
        }
    }

    /// <summary>Nothing left to flush or ask about: no pending edit, no busy work, and saved or let go as it is now.</summary>
    private static bool IsSettled(DocumentTab tab, Dictionary<DocumentTab, byte[]> letGo) =>
        tab.IsDisposed
        || (!tab.IsBusy && !tab.HasPendingEdits
            && (!tab.Session.IsDirty || (letGo.TryGetValue(tab, out var data) && ReferenceEquals(data, tab.Session.Data))));

    /// <summary>
    /// Asks about each unsaved document first; nothing closes unless every answer allows it. Documents in
    /// <paramref name="letGo"/> as they are now aren't asked about again; a "Don't save" answer is added there.
    /// </summary>
    private async Task<bool> ConfirmUnsavedAsync(IEnumerable<TabModel> models, Dictionary<DocumentTab, byte[]> letGo)
    {
        foreach (var model in models)
        {
            var session = model.Tab.Session;
            if (!_tabs.Contains(model) || !session.IsDirty || IsSettled(model.Tab, letGo)) continue;
            TabStrip.SelectedItem = model;
            var data = session.Data;
            switch (Prompt.SaveChanges(this, session.DisplayName))
            {
                case SaveChoice.Cancel:
                    return false;
                case SaveChoice.Save when !await SaveAsync(model.Tab):
                    return false;
                case SaveChoice.DontSave:
                    letGo[model.Tab] = data;
                    break;
            }
            if (_closed) return false;
        }
        return true;
    }

    /// <summary>
    /// Last step of closing the window: remember the open files (after any Save As), release everything. Recovery copies
    /// go when the user settled every document; when the window closes regardless (Windows ending the session), the
    /// unsaved ones keep theirs for the next start.
    /// </summary>
    private void FinishClose()
    {
        if (_finished) return;
        _finished = true;
        // The last window, or every window at once, remembers the files and where the window was; one of several doesn't.
        var remembered = RememberOpenTabs(everyWindow: _sessionEnded || App.ClosingAll);
        var unasked = !_closeApproved && _tabs.Any(t => t.Tab.Session.IsDirty || t.Tab.HasPendingEdits);
        if (unasked) _autosave.Copy(wait: true);
        foreach (var model in _tabs.ToList()) Discard(model);
        if (unasked) _autosave.Keep();
        else _autosave.Dispose(); // every document was saved or let go: no recovery copies to keep
        if (remembered) SavePlacement();
    }

    /// <summary>The files to reopen next time, as <see cref="DocumentWindows.Remember"/> decides; false when it left them.</summary>
    private bool RememberOpenTabs(bool everyWindow)
    {
        foreach (var model in _tabs) App.Hub.SetPath(model.Id, model.Tab.Session.FilePath); // after any Save As
        if (App.Hub.Remember(WindowId, everyWindow) is not { } files) return false;
        AppSettings.Current.OpenTabs = [.. files];
        return true;
    }

    private void Discard(TabModel model)
    {
        Release(model);
        model.Tab.Dispose();
    }

    /// <summary>
    /// On startup: documents a run of Inkvolt PDF left with unsaved changes (it crashed, was ended, or the PC lost power)
    /// are offered back as tabs with those changes, to save or close. "Not now" keeps them for the next start.
    /// </summary>
    public async Task OfferRecoveryAsync()
    {
        IReadOnlyList<LeftOverDocument> left;
        try
        {
            RecoveryStore.DiscardEmpty(Autosave.Root);
            left = RecoveryStore.FindLeftOver(Autosave.Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Looking for recovery copies failed: {ex.Message}");
            return;
        }
        if (left.Count == 0) return;
        var first = string.Join(", ", left.Select(d => d.Info.DisplayName).Take(5));
        var names = left.Count > 5 ? Loc.Format(Strings.Main_RecoveryNamesMore, first, left.Count - 5) : first;
        var choice = Prompt.Choose(this,
            Loc.Plural(left.Count, Strings.Main_RecoveryTitle_One, Strings.Main_RecoveryTitle_Many),
            Loc.Format(Strings.Main_RecoveryBody, names),
            (Strings.Main_RecoveryRestore, true), (Strings.Common_Discard, false), (Strings.Main_NotNow, false));
        if (choice == 2) return;
        if (choice == 1)
        {
            RecoveryStore.Discard(left);
            return;
        }
        var restored = new List<LeftOverDocument>();
        foreach (var document in left.OrderBy(d => d.Info.SavedUtc))
            if (await RestoreAsync(document)) restored.Add(document);
        // The old copies go once this run has its own, so a crash right now still finds them.
        _autosave.Copy(wait: true);
        foreach (var document in restored) RecoveryStore.Remove(document);
    }

    /// <summary>Opens a recovery copy as a tab with unsaved changes (asking for its password when it has one). False when it wasn't opened.</summary>
    private async Task<bool> RestoreAsync(LeftOverDocument document)
    {
        var info = document.Info;
        try
        {
            var data = await Task.Run(() => File.ReadAllBytes(document.PdfPath));
            (long, DateTime)? stamp = info is { OriginalLength: { } length, OriginalWriteTimeUtc: { } time } ? (length, time) : null;
            string? password = null;
            var wrong = false;
            while (true)
            {
                DocumentSession session;
                try
                {
                    var pw = password;
                    session = await Task.Run(() => DocumentSession.Recover(data, info.OriginalPath, info.DisplayName, stamp, pw, info.RepairedLength));
                }
                catch (PasswordRequiredException ex)
                {
                    password = PdfFiles.PromptPassword(this, info.DisplayName, wrong || ex.WrongPassword);
                    if (password is null) return false; // kept for the next start
                    wrong = true;
                    continue;
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or IOException or UnauthorizedAccessException))
                {
                    // The copy's bytes don't open as a PDF: offering it again would fail the same way.
                    Log.Write($"Restoring {info.DisplayName} failed: {ex}");
                    RecoveryStore.Remove(document);
                    ShowToast(new Toast(Loc.Format(Strings.Main_RestoreDamaged, info.DisplayName), IsError: true));
                    return false;
                }
                if (!OpenSession(session)) return false; // the window closed meanwhile: the copy stays for the next start
                if (ActiveTab is { } tab && info.Page > 0 && info.Page < tab.PageView.PageCount)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => tab.PageView.GoToPage(info.Page, record: false));
                ShowToast(new Toast(Loc.Format(Strings.Main_Restored, info.DisplayName)));
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reading the copy failed (in use, no access) or the tab couldn't be made: the copy may be fine, so it stays.
            Log.Write($"Restoring {info.DisplayName} failed: {ex}");
            ShowToast(new Toast(Loc.Format(Strings.Main_RestoreFailed, info.DisplayName, ex.Message), IsError: true));
            return false;
        }
    }

    /// <summary>On startup: reopen last session's documents if the user asked for that.</summary>
    public void ReopenLastSession()
    {
        if (AppSettings.Current.ReopenTabs) OpenFiles(AppSettings.Current.OpenTabs.Where(File.Exists).ToList());
    }

    // ───────────────────────────── Save ─────────────────────────────

    private bool IsSaving(DocumentTab tab) => _saves.ContainsKey(tab);

    /// <summary>
    /// Saves a document (Save As if it has no file yet). Waits for a value still being typed and any edit in flight first;
    /// a second request while one runs gets the same result instead of saving twice.
    /// </summary>
    private Task<bool> SaveAsync(DocumentTab tab, bool saveAs = false)
    {
        if (_saves.TryGetValue(tab, out var running)) return running;
        var done = new TaskCompletionSource<bool>();
        _saves[tab] = done.Task; // registered before anything runs, so Ctrl+S during the save can't start another
        UpdateUi();
        _ = Run();
        return done.Task;

        async Task Run()
        {
            var ok = false;
            try
            {
                ok = await SaveCoreAsync(tab, saveAs);
            }
            catch (Exception ex) // top-level UI action: report any failure, never lose it
            {
                Log.Write($"Save {tab.Session.DisplayName} failed: {ex}");
                Prompt.Error(this, Loc.Format(Strings.Main_SaveFailedTitle, tab.Session.DisplayName), ex.Message);
            }
            finally
            {
                _saves.Remove(tab);
                UpdateUi();
                done.TrySetResult(ok);
            }
        }
    }

    private async Task<bool> SaveCoreAsync(DocumentTab tab, bool saveAs)
    {
        try
        {
            if (tab.HasPendingEdits || tab.IsBusy) ShowStatus(Loc.Format(Strings.Main_SavingAfterChange, tab.Session.DisplayName));
            await tab.FlushPendingEditsAsync();
            if (tab.IsDisposed) return false;
            var s = tab.Session;
            if (saveAs || s.FilePath is null || !s.IsPdf) return await SaveAsDialogAsync(tab);
            if (!s.IsDirty) return true; // nothing new (e.g. the open field held the value it already had)

            var path = s.FilePath;
            if (!s.IsMissingOnDisk() && s.HasChangedOnDisk())
            {
                switch (AskChangedOnDisk(s.DisplayName))
                {
                    case DiskChoice.Cancel:
                        return false;
                    case DiskChoice.SaveAs:
                        return await SaveAsDialogAsync(tab);
                }
            }
            return await WriteToAsync(tab, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Save {tab.Session.DisplayName} failed: {ex}");
            Prompt.Error(this, Loc.Format(Strings.Main_SaveFailedTitle, tab.Session.DisplayName), ex.Message);
            return false;
        }
    }

    private enum DiskChoice { Overwrite, SaveAs, Cancel }

    private DiskChoice AskChangedOnDisk(string name)
    {
        var dlg = new FormDialog(this, Loc.Format(Strings.Main_ChangedOnDiskTitle, name), Strings.Main_Overwrite, 460);
        dlg.AddNote(Strings.Main_ChangedOnDiskNote);
        var choice = DiskChoice.Cancel;
        var saveAs = dlg.Add(null, new Button { Content = Strings.Main_SaveAsNewInstead, Style = (Style)FindResource("TextButton"), HorizontalAlignment = HorizontalAlignment.Left });
        saveAs.Click += (_, _) =>
        {
            choice = DiskChoice.SaveAs;
            dlg.DialogResult = false;
        };
        if (dlg.ShowModal()) choice = DiskChoice.Overwrite;
        return choice;
    }

    private async Task<bool> SaveAsDialogAsync(DocumentTab tab, string? suggestedName = null)
    {
        var s = tab.Session;
        var ext = s.IsPdf ? ".pdf" : Path.GetExtension(s.DisplayName);
        var dlg = new SaveFileDialog
        {
            Title = Strings.Main_SaveAsTitle,
            FileName = suggestedName ?? Path.GetFileNameWithoutExtension(s.DisplayName) + ext,
            Filter = s.IsPdf ? PdfFiles.PdfFilter : $"{Loc.Format(Strings.Main_FilesOfType, ext.TrimStart('.').ToUpperInvariant(), ext)}|*{ext}",
            DefaultExt = ext,
            AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(s.FilePath) ?? AppSettings.Current.LastFolder,
        };
        string? picked = DevScript.TakeSavePath(out var scripted) ? scripted : dlg.ShowDialog(this) == true ? dlg.FileName : null;
        if (picked is null || tab.IsDisposed) return false;
        var path = Path.GetFullPath(picked);

        // Two tabs must never share a file: the other tab's copy would silently go stale (and could overwrite this one).
        var other = _tabs.FirstOrDefault(t => t.Tab != tab && string.Equals(t.Tab.Session.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (other is not null)
        {
            if (other.Tab.IsBusy || other.Tab.HasPendingEdits || IsSaving(other.Tab))
            {
                Prompt.Info(this, Loc.Format(Strings.Main_BusyInOtherTabTitle, other.Title), Strings.Main_BusyInOtherTabBody);
                return false;
            }
            if (!Prompt.Confirm(this, Loc.Format(Strings.Main_OpenInOtherTabTitle, other.Title),
                    other.Tab.Session.IsDirty ? Strings.Main_OpenInOtherTabBodyUnsaved : Strings.Main_OpenInOtherTabBody,
                    Strings.Main_ReplaceAndClose, warning: true))
                return false;
        }

        if (!await WriteToAsync(tab, path)) return false;
        if (other is not null && _tabs.Contains(other))
        {
            var active = TabStrip.SelectedItem;
            Discard(other);
            if (active is TabModel a && _tabs.Contains(a)) TabStrip.SelectedItem = a;
            UpdateUi();
        }
        return true;
    }

    private async Task<bool> WriteToAsync(DocumentTab tab, string path)
    {
        await PreviewGate.WaitAsync(); // a start-page preview may have this very file open right now
        try
        {
            if (tab.IsDisposed) return false;
            // Written on a worker thread (big files don't freeze the window); busy meanwhile, so no edit or close cuts in.
            using var busy = tab.BeginBusy(Loc.Format(Strings.Main_SavingFile, Path.GetFileName(path)));
            await tab.Session.SaveAsAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Write($"Save {Path.GetFileName(path)} failed: {ex}");
            Prompt.Error(this, Loc.Format(Strings.Main_SaveFailedTitle, Path.GetFileName(path)),
                $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{Strings.Main_SaveFailedHint}");
            return false;
        }
        finally
        {
            PreviewGate.Release();
        }
        tab.NoteSaved();
        lock (RecentThumbs) RecentThumbs.Remove(path); // the start page shows the new first page
        AppSettings.Current.AddRecent(path);
        RefreshRecent();
        ShowToast(new Toast(Loc.Format(Strings.Main_Saved, Path.GetFileName(path)), Strings.Main_ShowInFolderAction, () => Shell.ShowInFolder(path)));
        NoteSavedForRating();
        return true;
    }

    // ───────────────────────────── Drag and drop ─────────────────────────────

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        // Thumbnails and the organizer handle their own drops (insert pages); elsewhere, files open in tabs.
        if (e.Handled)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Effects = DragDropEffects.Copy;
            DropText.Text = files.Length > 1 ? Loc.Format(Strings.Main_DropToOpenFiles, files.Length)
                : Directory.Exists(files[0]) ? Loc.Format(Strings.Main_DropToOpenFolder, Path.GetFileName(Path.TrimEndingDirectorySeparator(files[0])))
                : Loc.Format(Strings.Main_DropToOpenFile, Path.GetFileName(files[0]));
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Handled || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        e.Handled = true;
        // Open after the drop completes: a dialog shown inside the handler would leave Explorer hanging mid-drag.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Activate();
            if (FileTools.HandleWindowDrop(this, files)) return; // images: a new PDF of them, or pages of this one
            OpenFiles(files);
        });
    }

    private void ShowOpenDialog()
    {
        var dlg = new OpenFileDialog
        {
            Title = Strings.Common_Open,
            Filter = Converting.OpenFilter(),
            Multiselect = true,
            InitialDirectory = AppSettings.Current.LastFolder,
        };
        if (dlg.ShowDialog(this) == true) OpenFiles(dlg.FileNames);
    }

    // ───────────────────────────── Recent files ─────────────────────────────

    private void RefreshRecent()
    {
        var recent = AppSettings.Current.RecentFiles.ToList();
        var items = recent.Select(p => new RecentItem(p, Describe(p))).ToList();
        RecentList.ItemsSource = items;
        RecentHeader.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoRecent.Visibility = recent.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowKeptPreviews(items);
        QueueVisiblePreviews();

        RecentMenu.Items.Clear();
        for (var i = 0; i < recent.Count; i++)
        {
            var path = recent[i];
            var mi = new MenuItem { Header = $"_{(i + 1) % 10} {Path.GetFileName(path).Replace("_", "__")}", ToolTip = path }; // in every language: a recent file's name
            mi.Click += (_, _) => OpenFile(path);
            RecentMenu.Items.Add(mi);
        }
        if (recent.Count > 0)
        {
            RecentMenu.Items.Add(new Separator());
            var clear = new MenuItem { Header = Strings.Main_ClearRecent };
            clear.Click += OnClearRecent;
            RecentMenu.Items.Add(clear);
        }
        RecentMenu.IsEnabled = recent.Count > 0;
    }

    private static string Describe(string path)
    {
        var when = AppSettings.Current.Files.TryGetValue(path, out var s) && s.LastOpened != default ? Ago(s.LastOpened) : null;
        var folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        return when is null ? folder : $"{when} · {folder}";

        static string Ago(DateTime t)
        {
            var d = DateTime.Now - t;
            return d.TotalMinutes < 1 ? Strings.Main_AgoJustNow
                : d.TotalHours < 1 ? Loc.Format(Strings.Main_AgoMinutes, (int)d.TotalMinutes)
                : d.TotalDays < 1 ? Loc.Format(Strings.Main_AgoHours, (int)d.TotalHours)
                : d.TotalDays < 2 ? Strings.Main_AgoYesterday
                : d.TotalDays < 7 ? Loc.Format(Strings.Main_AgoDays, (int)d.TotalDays)
                : t.ToString(Strings.Main_AgoDateFormat);
        }
    }

    /// <summary>Shows the previews kept for <paramref name="items"/> at once (checked against their files when drawn); drops those of files no longer listed.</summary>
    private static void ShowKeptPreviews(List<RecentItem> items)
    {
        lock (RecentThumbs)
        {
            var listed = items.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var gone in RecentThumbs.Keys.Where(k => !listed.Contains(k)).ToList()) RecentThumbs.Remove(gone);
            foreach (var item in items)
                if (RecentThumbs.TryGetValue(item.Path, out var cached)) item.Thumbnail = cached.Image;
        }
    }

    // Recent files whose cards are on screen and whose previews aren't drawn yet, front first (under the list's lock).
    private readonly List<RecentItem> _previewsWanted = [];
    private bool _previewsDrawing; // under _previewsWanted
    private bool _previewsQueued;

    /// <summary>Looks for cards on screen once the start page has been laid out (it shows, scrolls or the list changes).</summary>
    private void QueueVisiblePreviews()
    {
        if (_previewsQueued || _closed || !StartPage.IsVisible) return;
        _previewsQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _previewsQueued = false;
            WantVisiblePreviews();
        });
    }

    /// <summary>
    /// Draws the first page of each recent file whose card is on screen, only while the start page shows and no file is
    /// opening: a window opened with a file draws none. One file at a time, on one worker (its page check waits for the
    /// check process running rather than start a second, <see cref="PdfEngine.OpenPreview"/>).
    /// </summary>
    private void WantVisiblePreviews()
    {
        if (_closed || _openBusy > 0 || !StartPage.IsVisible || RecentList.ItemsSource is not List<RecentItem> items) return;
        var view = new Rect(0, 0, StartPage.ActualWidth, StartPage.ActualHeight);
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        lock (_previewsWanted)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.PreviewAsked || RecentList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement { IsVisible: true } card
                    || !card.IsDescendantOf(StartPage)
                    || !view.IntersectsWith(card.TransformToAncestor(StartPage).TransformBounds(new Rect(card.RenderSize)))) continue;
                item.PreviewAsked = true;
                _previewsWanted.Add(item);
            }
            if (_previewsDrawing || _previewsWanted.Count == 0) return;
            _previewsDrawing = true;
        }
        _ = Task.Run(() => DrawPreviewsAsync(dpi));
    }

    /// <summary>DevScript's <c>recents</c>: the start page shown or not, recent files listed, previews asked for and shown.</summary>
    internal string DevRecentPreviews() => RecentList.ItemsSource is List<RecentItem> items
        ? $"recents: start page {(StartPage.IsVisible ? "shown" : "hidden")}, {items.Count} listed, {items.Count(i => i.PreviewAsked)} asked, {items.Count(i => i.Thumbnail is not null)} drawn"
        : "recents: none";

    /// <summary>The start page went away: previews not begun are asked again when it shows.</summary>
    private void ForgetWantedPreviews()
    {
        lock (_previewsWanted)
        {
            foreach (var item in _previewsWanted) item.PreviewAsked = false;
            _previewsWanted.Clear();
        }
    }

    /// <summary>
    /// Draws the wanted previews one after another (kept while the file keeps its size and last-write time). Each opens
    /// its file only while it renders, and never while a save is writing (see <see cref="PreviewGate"/>). A cloud file whose
    /// bytes aren't on this PC (OneDrive's online-only files) isn't opened: that would download it.
    /// </summary>
    private async Task DrawPreviewsAsync(double dpi)
    {
        while (true)
        {
            RecentItem item;
            lock (_previewsWanted)
            {
                if (_closed || _previewsWanted.Count == 0)
                {
                    _previewsDrawing = false;
                    return;
                }
                item = _previewsWanted[0];
                _previewsWanted.RemoveAt(0);
            }
            await PreviewGate.WaitAsync();
            try
            {
                var info = new FileInfo(item.Path);
                if (!info.Exists || FolderIndexer.IsCloudOnly(info.Attributes)) continue;
                var (size, written) = (info.Length, info.LastWriteTimeUtc);
                lock (RecentThumbs)
                    if (RecentThumbs.TryGetValue(item.Path, out var cached) && cached.Size == size && cached.Written == written) continue;
                BitmapSource bmp;
                using (var engine = PdfEngine.OpenPreview(item.Path))
                {
                    if (engine is null || engine.PageCount == 0) continue;
                    var g = engine.GetPage(0);
                    var scale = Math.Min(140 / g.Width, 170 / g.Height) * dpi;
                    bmp = PageViewer.ToBitmap(engine.RenderScreen(0, scale), invert: false);
                }
                lock (RecentThumbs) RecentThumbs[item.Path] = (size, written, bmp);
                _ = Dispatcher.BeginInvoke(() => item.Thumbnail = bmp);
            }
            catch (Exception ex)
            {
                Log.Write($"Preview of {Path.GetFileName(item.Path)} failed: {ex.Message}");
            }
            finally
            {
                PreviewGate.Release();
            }
        }
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path }) OpenFile(path);
    }

    private void OnRecentMenuOpen(object sender, RoutedEventArgs e) => OnRecentClick(sender, e);

    /// <summary>A recent file in a window of its own; one already open comes forward where it is (a document is open once).</summary>
    private void OnRecentMenuOpenNewWindow(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path }) return;
        if (App.Hub.FindFile(path) is { } open && App.Current.MainById(open.Window) is { } window) window.ShowTab(open.Tab);
        else App.Current.OpenNewWindow([path]);
    }

    private void OnRecentMenuShow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string path }) Shell.ShowInFolder(path);
    }

    private void OnRecentMenuRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path }) return;
        AppSettings.Current.RemoveRecent(path);
        RefreshRecent();
    }

    private void OnClearRecent(object sender, RoutedEventArgs e)
    {
        var snapshot = AppSettings.Current.ClearRecent();
        lock (RecentThumbs) RecentThumbs.Clear();
        RefreshRecent();
        ShowToast(new Toast(Strings.Main_RecentCleared, Strings.Common_Undo, () =>
        {
            AppSettings.Current.RestoreRecent(snapshot);
            RefreshRecent();
        }));
    }

    // ───────────────────────────── Commands ─────────────────────────────

    private void Bind(ICommand command, Action<DocumentTab> execute, Func<DocumentTab, bool>? can = null) =>
        CommandBindings.Add(new CommandBinding(command,
            (_, e) => { if (ActiveTab is { } t) Run(t, execute); e.Handled = true; },
            (_, e) => { e.CanExecute = ActiveTab is { IsBusy: false } t && RunsInView(t, command) && (can?.Invoke(t) ?? true); e.Handled = true; }));

    /// <summary>Like <see cref="Bind"/>, but also available while the tab is busy (the action waits for it).</summary>
    private void BindTab(ICommand command, Action<DocumentTab> execute, Func<DocumentTab, bool>? can = null) =>
        CommandBindings.Add(new CommandBinding(command,
            (_, e) => { if (ActiveTab is { } t) Run(t, execute); e.Handled = true; },
            (_, e) => { e.CanExecute = ActiveTab is { IsDisposed: false } t && RunsInView(t, command) && (can?.Invoke(t) ?? true); e.Handled = true; }));

    /// <summary>A command on a tab whose panes and tools may not be wired yet (it opened a moment ago): they are first.</summary>
    private static void Run(DocumentTab tab, Action<DocumentTab> execute)
    {
        tab.EnsureFeatures();
        execute(tab);
    }

    /// <summary>The Reflow view is read-only: a document command runs there only when <see cref="Reflow.Runs"/> says so.</summary>
    private static bool RunsInView(DocumentTab t, ICommand command) =>
        !t.IsReflowing || command is RoutedCommand { Name: var name } && Reflow.Runs(name);

    private async Task CloseAllAsync()
    {
        var models = _tabs.ToList(); // a file opened while the prompts are up stays open
        await PrepareToCloseAll(() => models, () =>
        {
            foreach (var m in models.Where(_tabs.Contains))
            {
                RememberClosed(m.Tab);
                Discard(m);
            }
            UpdateUi();
        });
    }

    private void BindAlways(ICommand command, Action execute) =>
        CommandBindings.Add(new CommandBinding(command, (_, e) => { execute(); e.Handled = true; }, (_, e) => { e.CanExecute = true; e.Handled = true; }));

    /// <summary>
    /// Like <see cref="Bind"/>, for a command a bar group's button (or Convert's flyout) runs with
    /// <see cref="CommandBarLayout.RunAtOnce"/>: <c>now</c> is true then, unless Shift is held (Shift+click asks, as the menus do).
    /// </summary>
    private void BindAtOnce(ICommand command, Action<DocumentTab, bool> execute, Func<DocumentTab, bool, bool> can) =>
        CommandBindings.Add(new CommandBinding(command,
            (_, e) => { if (ActiveTab is { } t) Run(t, tab => execute(tab, RunsAtOnce(e.Parameter))); e.Handled = true; },
            (_, e) => { e.CanExecute = ActiveTab is { IsBusy: false } t && RunsInView(t, command) && can(t, RunsAtOnce(e.Parameter)); e.Handled = true; }));

    internal static bool RunsAtOnce(object? parameter) =>
        CommandBarLayout.RunsAtOnce(parameter, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));

    private void BindEdit(ICommand command, Func<DocumentTab, Task> run, Func<DocumentTab, bool>? can = null) =>
        Bind(command, t => _ = run(t), t => t.Session.IsPdf && t.PageView.PageCount > 0 && (can?.Invoke(t) ?? true));

    private void BindCommands()
    {
        BindAlways(Cmd.Open, ShowOpenDialog);
        BindToolCommands(); // MainWindow.Tools.cs
        BindAlways(Cmd.Combine, () => _ = Organize.Combine(this, this));
        BindAlways(Cmd.Exit, () => _ = App.Current.ExitAllAsync());
        BindAlways(Cmd.CommandPalette, OpenPalette);
        BindAlways(Cmd.Settings, ShowSettings);
        BindAlways(Cmd.WhatsNew, () => AppHelp.ShowWhatsNew(this, AppHelp.Notes()));
        BindAlways(Cmd.ReportProblem, () => AppHelp.ShowReport(this, _tabs.Count));
        BindAlways(Cmd.CheckForUpdates, () => _ = CheckForUpdatesAsync(UpdateCheckTrigger.User));
        BindAlways(Cmd.InkvoltPro, () => ProWindow.Open(this, null));
        BindAlways(Cmd.Shortcuts, () => ShortcutsWindow.Show(this, MainMenu));
        BindAlways(Cmd.FullScreen, ToggleFullScreen);
        BindAlways(Cmd.ToggleDarkMode, () => SetTheme(App.IsDark ? "Light" : "Dark"));
        CommandBindings.Add(new CommandBinding(Cmd.NextTab, (_, e) => { SelectTabBy(1); e.Handled = true; },
            (_, e) => { e.CanExecute = _tabs.Count > 1; e.Handled = true; }));
        CommandBindings.Add(new CommandBinding(Cmd.PrevTab, (_, e) => { SelectTabBy(-1); e.Handled = true; },
            (_, e) => { e.CanExecute = _tabs.Count > 1; e.Handled = true; }));
        CommandBindings.Add(new CommandBinding(Cmd.ReopenClosed, (_, e) => { _ = ReopenClosedAsync(); e.Handled = true; },
            (_, e) => { e.CanExecute = _closedTabs.Count > 0; e.Handled = true; }));
        // Rulers, guides, a grid and snapping: app settings, on every tab's views (DocumentTab.Layout.cs).
        void Layout(Action<AppSettings> change)
        {
            change(AppSettings.Current);
            AppSettings.Current.Save();
            foreach (var t in Tabs) t.ApplyLayoutAids();
            UpdateUi();
        }
        BindAlways(Cmd.ShowRulers, () => Layout(s => s.ShowRulers = !s.ShowRulers));
        BindAlways(Cmd.ShowGrid, () => Layout(s => s.ShowGrid = !s.ShowGrid));
        BindAlways(Cmd.SnapToGuides, () => Layout(s => s.SnapToGuides = !s.SnapToGuides));
        BindAlways(Cmd.SnapToGrid, () => Layout(s => s.SnapToGrid = !s.SnapToGrid));
        BindAlways(Cmd.SnapToObjects, () => Layout(s => s.SnapToObjects = !s.SnapToObjects));
        BindAlways(Cmd.GridSpacing, () =>
        {
            if (DocumentTab.AskGridStep(this) is not { } step) return;
            Layout(s =>
            {
                s.GridStep = step;
                s.ShowGrid = true;
            });
        });
        BindAlways(Cmd.RulerUnits, () =>
        {
            Layout(s =>
            {
                var i = RulerUnit.Choices.ToList().IndexOf(s.RulerUnit);
                s.RulerUnit = RulerUnit.Choices[(i + 1) % RulerUnit.Choices.Count];
                s.ShowRulers = true;
            });
            ActiveTab?.SayRulerUnit();
        });
        Bind(Cmd.ClearGuides, t => t.ClearGuides(), t => t.HasGuides);
        BindAlways(Cmd.DarkPages, () =>
        {
            AppSettings.Current.DarkPages = !AppSettings.Current.DarkPages;
            AppSettings.Current.Save();
            foreach (var t in Tabs) t.SetDarkPages(AppSettings.Current.DarkPages);
            UpdateUi();
        });

        // Save works while a field value is still being written (it waits for it) and when the only change is the value in
        // the open field editor; a save already running isn't started twice.
        BindTab(Cmd.Save, t => _ = SaveAsync(t),
            t => !IsSaving(t) && (t.Session.IsDirty || t.Session.FilePath is null || t.HasPendingEdits));
        BindTab(Cmd.SaveAs, t => _ = SaveAsync(t, saveAs: true), t => !IsSaving(t));
        Bind(Cmd.ShowInFolder, t => Shell.ShowInFolder(t.Session.FilePath!), t => t.Session.FilePath is not null);
        Bind(Cmd.Share, t => _ = ShareActions.Share(this, t, d => SaveAsync(d)), t => t.Session.IsPdf && !IsSaving(t));
        BindAlways(Cmd.CustomizeBar, CustomizeBar);
        BindTab(Cmd.CloseDoc, t => { if (_tabs.FirstOrDefault(m => m.Tab == t) is { } m) _ = CloseTabAsync(m); });
        BindTab(Cmd.CloseAll, t => _ = CloseAllAsync());
        Bind(Cmd.ReloadFromDisk, t =>
        {
            if (t.Session.IsMissingOnDisk())
            {
                ShowToast(new Toast(Loc.Format(Strings.Main_NoLongerOnDisk, t.Session.DisplayName), IsError: true));
                return;
            }
            if ((t.Session.IsDirty || t.HasPendingEdits) && !Prompt.Confirm(this, Loc.Format(Strings.Main_ReloadTitle, t.Session.DisplayName),
                    Strings.Main_ReloadBody, Strings.Main_Reload, warning: true))
                return;
            _ = t.ReloadFromDiskAsync(Loc.Format(Strings.Main_Reloaded, t.Session.DisplayName), manual: true);
        }, t => t.Session.FilePath is not null && !IsSaving(t));
        Bind(Cmd.Print, t => _ = FileActions.Print(this, t), t => t.PageView.PageCount > 0);
        Bind(Cmd.PrintWithOptions, t => _ = FileActions.Print(this, t, withOptions: true), t => t.PageView.PageCount > 0);
        BindAlways(Cmd.Scan, () => Scanning.ScanToNewTab(this));
        Bind(Cmd.ExportImages, t => _ = FileActions.ExportImages(this, t, this), t => t.PageView.PageCount > 0);
        // The menus and Ctrl+K ask (the Export window); the bar's Convert runs at once: name.docx next to the PDF, opened.
        foreach (var (command, format) in new[] { (Cmd.ExportWord, ExportFormat.Word), (Cmd.ExportExcel, ExportFormat.Excel),
                     (Cmd.ExportText, ExportFormat.Text), (Cmd.ExportPowerPoint, ExportFormat.PowerPoint), (Cmd.ExportHtml, ExportFormat.Html) })
            BindAtOnce(command, (t, now) => _ = now ? ExportActions.ConvertAtOnce(this, t, this, format) : ExportActions.Export(this, t, this, format),
                (t, _) => t.PageView.PageCount > 0);
        Bind(Cmd.Properties, t => _ = FileActions.ShowProperties(this, t));

        Bind(Cmd.Undo, t => t.Undo(), t => t.Session.CanUndo);
        Bind(Cmd.Redo, t => t.Redo(), t => t.Session.CanRedo);
        Bind(Cmd.Copy, CopySelection, t => t.ActiveView.HasSelection || Keyboard.FocusedElement is TextBox);
        Bind(Cmd.SelectAll, t =>
        {
            if (Keyboard.FocusedElement is TextBox tb) tb.SelectAll();
            else if (t.IsOrganizing) t.SelectAllPages();
            else t.ActiveView.SelectAll();
        });
        Bind(Cmd.Find, t => { t.SetOrganizing(false); t.ShowFindBar(); });
        Bind(Cmd.FindNext, t => t.FindNext(false));
        Bind(Cmd.FindPrevious, t => t.FindNext(true));
        Bind(Cmd.Replace, t => _ = t.ShowReplaceAsync(), t => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.SearchPane, t => t.ShowSearchPane());
        // Reading tools act on the active pane of a split view; the tools that change the document on the main pane.
        Bind(Cmd.ToolHand, t => t.ActiveView.Tool = ViewerTool.Hand, t => !t.IsOrganizing);
        Bind(Cmd.ToolSelect, t => t.ActiveView.Tool = ViewerTool.SelectText, t => !t.IsOrganizing);
        Bind(Cmd.ToolSnapshot, t => t.ActiveView.Tool = ViewerTool.Snapshot, t => !t.IsOrganizing);
        Bind(Cmd.CopyAreaText, t => _ = t.CopyAreaAsync(AreaCopyKind.Text), t => !t.IsOrganizing);
        Bind(Cmd.CopyAreaTable, t => _ = t.CopyAreaAsync(AreaCopyKind.Table), t => !t.IsOrganizing);
        Bind(Cmd.ToolAddText, t => ToggleTool(t, ViewerTool.AddText), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.ToolCheck, t => ToggleTool(t, ViewerTool.AddCheck), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.ToolCross, t => ToggleTool(t, ViewerTool.AddCross), t => !t.IsOrganizing && t.Session.IsPdf);
        BindAtOnce(Cmd.AddSignature, (t, now) => { if (now) SignAtOnce(t); else ShowSignatureMenu(t); },
            (t, _) => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.Sign, t => _ = SignDigitallyAsync(t, null), t => t.Session.IsPdf && t.PageView.PageCount > 0 && !_signing);
        Bind(Cmd.AddVerification, t => _ = AddVerificationAsync(t), t => t.Session.IsPdf && t.IsSigned && !_signing);
        Bind(Cmd.CheckSignaturesOnline, t => _ = CheckSignaturesOnlineAsync(t), t => t.Session.IsPdf && t.IsSigned && !_signing);
        Bind(Cmd.HighlightFields, t => t.PageView.HighlightFields = !t.PageView.HighlightFields, t => t.PageView.HasFormFields);

        // In the Reflow view the zoom commands size its text.
        Bind(Cmd.ZoomIn, t => { if (t.IsReflowing) t.ReflowZoom(1); else t.ActiveView.ZoomStep(1); }, t => !t.IsOrganizing);
        Bind(Cmd.ZoomOut, t => { if (t.IsReflowing) t.ReflowZoom(-1); else t.ActiveView.ZoomStep(-1); }, t => !t.IsOrganizing);
        Bind(Cmd.ActualSize, t => { if (t.IsReflowing) t.ReflowZoom(0); else t.ActiveView.SetZoom(1); }, t => !t.IsOrganizing);
        Bind(Cmd.Reflow, t => t.SetReflow(!t.IsReflowing),
            t => t.IsReflowing || (t.PageView.PageCount > 0 && !t.IsDesigningForm && !t.IsEditingContent));
        Bind(Cmd.FitWidth, t => t.SetZoomMode(ZoomMode.FitWidth), t => !t.IsOrganizing);
        Bind(Cmd.FitPage, t => t.SetZoomMode(ZoomMode.FitPage), t => !t.IsOrganizing);
        Bind(Cmd.LayoutSingle, t => SetLayout(t, ViewLayout.SinglePage));
        Bind(Cmd.LayoutContinuous, t => SetLayout(t, ViewLayout.Continuous));
        Bind(Cmd.LayoutFacing, t => SetLayout(t, ViewLayout.Facing));
        Bind(Cmd.LayoutCover, t => SetLayout(t, ViewLayout.FacingCover));
        Bind(Cmd.RotateViewRight, t => t.ActiveView.RotateView(clockwise: true), t => !t.IsOrganizing && t.PageView.PageCount > 0);
        Bind(Cmd.RotateViewLeft, t => t.ActiveView.RotateView(clockwise: false), t => !t.IsOrganizing && t.PageView.PageCount > 0);
        Bind(Cmd.FirstPage, t => t.ActiveView.GoToPage(0), t => t.ActiveView.CurrentPage > 0);
        Bind(Cmd.PrevPage, t => t.ActiveView.PreviousPage(), t => t.ActiveView.CurrentPage > 0);
        Bind(Cmd.NextPage, t => t.ActiveView.NextPage(), t => t.ActiveView.CurrentPage < t.ActiveView.PageCount - 1);
        Bind(Cmd.LastPage, t => t.ActiveView.GoToPage(t.ActiveView.PageCount - 1), t => t.ActiveView.CurrentPage < t.ActiveView.PageCount - 1);
        Bind(Cmd.NextComment, t => t.SelectAdjacentComment(1), t => t.Session.IsPdf && !t.IsOrganizing && t.HasListedComments);
        Bind(Cmd.PrevComment, t => t.SelectAdjacentComment(-1), t => t.Session.IsPdf && !t.IsOrganizing && t.HasListedComments);
        Bind(Cmd.SplitHorizontal, t => t.SetSplit(t.Split == SplitMode.TopAndBottom ? SplitMode.None : SplitMode.TopAndBottom), t => !t.IsOrganizing && t.PageView.PageCount > 0);
        Bind(Cmd.SplitVertical, t => t.SetSplit(t.Split == SplitMode.SideBySide ? SplitMode.None : SplitMode.SideBySide), t => !t.IsOrganizing && t.PageView.PageCount > 0);
        Bind(Cmd.RemoveSplit, t => t.SetSplit(SplitMode.None), t => t.Split != SplitMode.None);
        Bind(Cmd.SwitchPane, t => t.SwitchPane(), t => t.Split != SplitMode.None && !t.IsOrganizing);
        Bind(Cmd.GoToPage, t => { t.SetOrganizing(false); t.FocusPageBox(); });
        Bind(Cmd.Back, t => t.ActiveView.GoBack(), t => t.ActiveView.CanGoBack);
        Bind(Cmd.Forward, t => t.ActiveView.GoForward(), t => t.ActiveView.CanGoForward);
        Bind(Cmd.NavPane, t =>
        {
            var show = !t.NavPaneVisible;
            foreach (var tab in Tabs) tab.SetNavPaneVisible(show);
            UpdateUi();
        });

        Bind(Cmd.Organize, t => t.SetOrganizing(!t.IsOrganizing), t => t.Session.IsPdf && t.PageView.PageCount > 0);
        BindEdit(Cmd.RotateRight, t => Organize.RotateSelected(t, 90), Organize.HasSelection);
        BindEdit(Cmd.RotateLeft, t => Organize.RotateSelected(t, -90), Organize.HasSelection);
        BindEdit(Cmd.RotatePages, t => Organize.RotateDialog(this, t));
        BindEdit(Cmd.DeletePages, t => Organize.DeleteDialog(this, t), t => t.PageView.PageCount > 1);
        BindEdit(Cmd.DeleteSelected, Organize.DeleteSelected, t => Organize.HasSelection(t) && t.SelectedPages.Length < t.PageView.PageCount);
        BindEdit(Cmd.InsertPages, t => Organize.InsertFromFile(this, t));
        BindEdit(Cmd.InsertBlank, t => Organize.InsertBlank(this, t));
        BindEdit(Cmd.InsertFromScanner, t => Scanning.InsertFromScanner(this, t));
        BindEdit(Cmd.ExtractPages, t => Organize.Extract(this, t, this));
        BindEdit(Cmd.SplitDocument, t => Organize.Split(this, t, this), t => t.PageView.PageCount > 1);
        BindEdit(Cmd.MovePages, t => Organize.Move(this, t), t => t.PageView.PageCount > 1);
        BindEdit(Cmd.DuplicatePages, Organize.Duplicate, Organize.HasSelection);
        BindEdit(Cmd.ReversePages, Organize.Reverse, t => t.PageView.PageCount > 1);
        BindEdit(Cmd.CropPages, t => Organize.Crop(this, t));
        BindEdit(Cmd.InterleavePages, t => Organize.Interleave(this, t));
        BindEdit(Cmd.ScanBacks, t => Scanning.ScanBacks(this, t));
        BindEdit(Cmd.RemoveBlankPages, t => Organize.BlankPagesCommand(this, t, this, split: false));
        BindEdit(Cmd.SplitAtBlankPages, t => Organize.BlankPagesCommand(this, t, this, split: true), t => t.PageView.PageCount > 1);
        BindEdit(Cmd.ResizePages, t => Organize.Resize(this, t));
        BindEdit(Cmd.ReplacePages, t => Organize.Replace(this, t));
        BindEdit(Cmd.EditPageLabels, t => Organize.EditPageLabels(this, t));

        // Review: panes, text markup, notes, redaction
        Bind(Cmd.ShowComments, t => t.ShowReviewPane(ReviewPane.Comments), t => t.Session.IsPdf);
        Bind(Cmd.ShowAttachments, t => t.ShowReviewPane(ReviewPane.Attachments), t => t.Session.IsPdf);
        Bind(Cmd.ShowLayers, t => t.ShowReviewPane(ReviewPane.Layers), t => t.LayerList.Count > 0);
        Bind(Cmd.ShowSignatures, t => t.ShowReviewPane(ReviewPane.Signatures), t => t.SignatureResults.Count > 0);
        // Comment's one click: highlights the selected text; with none, the highlighter (drag over what to mark).
        BindAtOnce(Cmd.Highlight, (t, now) =>
            {
                if (t.CanMarkup) _ = t.MarkupSelection(TextMarkupKind.Highlight);
                else if (now) Cmd.DrawTool(ViewerTool.Highlighter).Execute(null, this);
            },
            (t, now) => t.CanMarkup || now && Cmd.DrawTool(ViewerTool.Highlighter).CanExecute(null, this));
        Bind(Cmd.Underline, t => _ = t.MarkupSelection(TextMarkupKind.Underline), t => t.CanMarkup);
        Bind(Cmd.StrikeOut, t => _ = t.MarkupSelection(TextMarkupKind.StrikeOut), t => t.CanMarkup);
        Bind(Cmd.InsertText, t => _ = t.InsertText(), t => t.CanInsertText);
        Bind(Cmd.ReplaceText, t => _ = t.ReplaceSelection(), t => t.CanReplaceText);
        Bind(Cmd.AddNote, t => ToggleTool(t, ViewerTool.AddNote), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.ReplyToComment, t => { if (t.CommentToReplyTo is { } a) _ = t.ReplyToComment(a); }, t => !t.IsOrganizing && t.Session.IsPdf && t.CommentToReplyTo is not null);
        Bind(Cmd.AddImage, t =>
        {
            if (t.PageView.Tool == ViewerTool.AddImage) t.PageView.Tool = ViewerTool.Hand;
            else _ = t.BeginAddImage(null);
        }, t => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.AddImageFromClipboard, t => _ = t.BeginAddImage(null, fromClipboard: true), t => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.ToolLink, t => ToggleTool(t, ViewerTool.AddLink), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.PrepareForm, t => _ = t.SetFormDesign(!t.IsDesigningForm), t => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.EditContent, t => t.SetEditContent(!t.IsEditingContent), t => t.Session.IsPdf && t.PageView.PageCount > 0);
        Bind(Cmd.TurnContent, t => t.FocusTurnAngle(), t => t.CanTurnContent && !t.IsBusy);
        Bind(Cmd.DetectFields, t => _ = t.DetectFieldsCommand(), t => t.Session.IsPdf && t.PageView.PageCount > 0 && !t.IsBusy);
        foreach (var (command, how) in Cmd.ArrangeCommands)
        {
            var h = how;
            Bind(command, t => _ = t.ArrangeFields(h), t => t.CanArrangeFields(h) && !t.IsBusy);
        }
        Bind(Cmd.CalculationOrder, t => _ = t.EditCalculationOrder(), t => t.Session.IsPdf && t.PageView.PageCount > 0 && !t.IsBusy);
        Bind(Cmd.LinkSelection, t => _ = t.LinkSelection(), t => t.CanMarkup);
        Bind(Cmd.LinkAddresses, t => _ = t.LinkAddresses(), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.HighlightAllMatches, t => _ = t.MarkAllMatches(TextMarkupKind.Highlight), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.UnderlineAllMatches, t => _ = t.MarkAllMatches(TextMarkupKind.Underline), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.StrikeOutAllMatches, t => _ = t.MarkAllMatches(TextMarkupKind.StrikeOut), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.AddStamp, ShowStampMenu, t => t.Session.IsPdf && t.PageView.PageCount > 0);
        // From Protect's flyout: the selected text is marked at once; with nothing selected, the marking tool (drag a box).
        BindAtOnce(Cmd.Redact, (t, now) =>
            {
                if (now && t.PageView.HasSelection) OnRedactText(this, new RoutedEventArgs());
                else ToggleTool(t, ViewerTool.Redact);
            },
            (t, _) => !t.IsOrganizing && t.Session.IsPdf);
        foreach (var tool in DrawTools.All)
            Bind(Cmd.DrawTool(tool), t => ToggleTool(t, tool), t => !t.IsOrganizing && t.Session.IsPdf);
        Bind(Cmd.ApplyRedactions, t => _ = t.ApplyRedactions(), t => t.Session.IsPdf && !t.IsOrganizing && t.PageView.Redactions.Count > 0);
        BindAtOnce(Cmd.RecognizeText, (t, now) => _ = t.RecognizeText(atOnce: now), (t, _) => t.Session.IsPdf);
        Bind(Cmd.ReviewSuspectWords, t => _ = t.ShowSuspectWordsAsync(), t => t.Session.IsPdf);
        Bind(Cmd.MakeTextEditable, t => _ = t.MakeTextEditable(), t => t.Session.IsPdf && !t.IsBusy);
    }

    /// <summary>File › Printer Settings (Inkvolt Print): shown only when Inkvolt Print is installed (checked off the UI thread).</summary>
    private async Task ShowInkvoltPrintMenuAsync()
    {
        var installed = await Task.Run(() => Inkvolt.InkvoltPrintPath is not null);
        InkvoltPrintMenu.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>File › Create PDF › From Office File: shown only when Word, Excel or PowerPoint is installed (checked off the UI thread).</summary>
    private async Task ShowConvertMenuAsync()
    {
        var any = await Task.Run(() => OfficeConverter.InstalledApps.Count > 0);
        OfficeMenu.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        CreateOfficeMenu.Visibility = OfficeMenu.Visibility;
    }

    private void OnOpenInkvoltPrint(object sender, RoutedEventArgs e)
    {
        if (!Inkvolt.OpenInkvoltPrint())
        {
            InkvoltPrintMenu.Visibility = Visibility.Collapsed;
            ShowToast(new Toast(Strings.Main_InkvoltPrintFailed, IsError: true));
        }
    }

    private void OnAttachFile(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { IsBusy: false, Session.IsPdf: true } t) _ = t.AddAttachment();
    }

    private async void OnRedactText(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { IsBusy: false } t && await t.RedactSelection() == 0) ShowStatus(Strings.Main_RedactSelectFirst);
    }

    private void OnRedactHits(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { IsBusy: false } t && t.RedactSearchHits() == 0) ShowStatus(Strings.Main_RedactSearchFirst);
    }


    /// <summary>The drawing tools as menu items (the Review menu's Draw submenu, the Draw button's dropdown, the More menu).</summary>
    private void FillDrawMenu(ItemsControl menu)
    {
        menu.Items.Clear();
        var current = ActiveTab?.PageView.Tool;
        foreach (var tool in DrawTools.All)
        {
            var mi = new MenuItem
            {
                Command = Cmd.DrawTool(tool),
                InputGestureText = DrawTools.KeyOf(tool).ToString(),
                Icon = new TextBlock { Text = DrawTools.Glyph(tool), FontFamily = (FontFamily)FindResource("Icons"), FontSize = 14 },
                IsChecked = current == tool,
            };
            Describe(mi, Cmd.DrawTool(tool).Text, DrawTools.Description(tool));
            menu.Items.Add(mi);
            if (tool is ViewerTool.Highlighter or ViewerTool.PolyLine) menu.Items.Add(new Separator());
        }
    }

    /// <summary>Fill and Sign tools toggle: clicking the active one goes back to the hand tool.</summary>
    private void ToggleTool(DocumentTab t, ViewerTool tool)
    {
        t.PageView.Tool = t.PageView.Tool == tool ? ViewerTool.Hand : tool;
        if (t.PageView.Tool == tool) ShowStatus(tool switch
        {
            ViewerTool.AddText => Strings.Main_HintAddText,
            ViewerTool.AddCheck => Strings.Main_HintAddCheck,
            ViewerTool.AddNote => Strings.Main_HintAddNote,
            ViewerTool.AddLink => Strings.Main_HintAddLink,
            ViewerTool.Redact => Strings.Main_HintRedact,
            ViewerTool.Pen or ViewerTool.Highlighter => Strings.Main_HintPen,
            ViewerTool.Rectangle or ViewerTool.Ellipse => Strings.Main_HintRectangle,
            ViewerTool.Line or ViewerTool.Arrow => Strings.Main_HintLine,
            ViewerTool.TextBox => Strings.Main_HintTextBox,
            ViewerTool.Callout => Strings.Main_HintCallout,
            ViewerTool.Polygon => Strings.Main_HintPolygon,
            ViewerTool.PolyLine => Strings.Main_HintPolyline,
            ViewerTool.MeasureDistance => Strings.Main_HintMeasureDistance,
            ViewerTool.MeasurePerimeter or ViewerTool.MeasureArea => Strings.Main_HintMeasureArea,
            ViewerTool.MeasureCalibrate => Strings.Main_HintMeasureCalibrate,
            _ => Strings.Main_HintAddCross,
        });
        UpdateUi();
    }

    private void CopySelection(DocumentTab t)
    {
        if (Keyboard.FocusedElement is TextBox tb)
        {
            tb.Copy();
            return;
        }
        // Long selections are read in the background; the viewer reports the outcome (a toast via the tab).
        _ = t.ActiveView.CopySelectionAsync();
    }

    private void SetLayout(DocumentTab t, ViewLayout layout)
    {
        t.SetOrganizing(false);
        t.ActiveView.SetLayout(layout);
        AppSettings.Current.Layout = layout.ToString();
        AppSettings.Current.Save();
        UpdateUi();
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Palette.Visibility == Visibility.Visible)
        {
            ClosePalette();
            e.Handled = true;
            return;
        }
        // Tab switching wins over the focused control (the page view scrolls on Ctrl+PgDn, lists move on Ctrl+Tab).
        if (Palette.Visibility == Visibility.Visible) return;
        foreach (var cmd in new[] { Cmd.NextTab, Cmd.PrevTab })
        {
            if (!cmd.InputGestures.OfType<KeyGesture>().Any(g => g.Matches(this, e))) continue;
            if (cmd.CanExecute(null, this)) cmd.Execute(null, this);
            e.Handled = true;
            return;
        }
    }

    private void SelectTabBy(int step)
    {
        if (_tabs.Count < 2) return;
        TabStrip.SelectedIndex = (TabStrip.SelectedIndex + step + _tabs.Count) % _tabs.Count;
    }

    // ───────────────────────────── Reopen closed tabs ─────────────────────────────

    private const int MaxClosedTabs = 10;
    private readonly List<(string Path, int Page)> _closedTabs = [];

    /// <summary>Remembers a tab the user closed (file and page) for Reopen Closed Tab.</summary>
    private void RememberClosed(DocumentTab tab)
    {
        if (tab.Session.FilePath is not { } path) return;
        _closedTabs.RemoveAll(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
        _closedTabs.Add((path, tab.PageView.CurrentPage));
        if (_closedTabs.Count > MaxClosedTabs) _closedTabs.RemoveRange(0, _closedTabs.Count - MaxClosedTabs);
    }

    private async Task ReopenClosedAsync()
    {
        if (_closedTabs.Count == 0)
        {
            ShowStatus(Strings.Main_NoClosedTabs);
            return;
        }
        var (path, page) = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        await OpenFileAsync(path);
        if (_tabs.FirstOrDefault(t => string.Equals(t.Tab.Session.FilePath, path, StringComparison.OrdinalIgnoreCase))?.Tab is not { } tab) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!tab.IsDisposed && page < tab.PageView.PageCount) tab.PageView.GoToPage(page, record: false);
        });
    }

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        TitleBar.Visibility = CommandBar.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        ScaleTitleBar();
        if (_fullScreen)
        {
            _preFullScreenState = WindowState;
            WindowStyle = WindowStyle.None;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; // re-maximize so the taskbar is covered
            WindowState = WindowState.Maximized;
            ShowStatus(Strings.Main_FullScreenHint);
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _preFullScreenState;
        }
        FitToScreenWhenMaximized();
    }

    // ───────────────────────────── Command palette ─────────────────────────────

    private void OpenPalette()
    {
        _paletteAll = BuildPaletteItems();
        Palette.Visibility = Visibility.Visible;
        Motion.Enter(Palette, rise: -8); // drops in from the command bar
        PaletteBox.Text = "";
        FilterPalette();
        PaletteBox.Focus();
    }

    private void ClosePalette(bool focus = true)
    {
        Palette.Visibility = Visibility.Collapsed;
        if (focus) FocusDocument();
    }

    /// <summary>The palette category of recent files: shown, and how <see cref="FilterPalette"/> tells files from commands.</summary>
    private static string RecentCategory => Strings.Palette_OpenRecent;

    /// <summary>Every menu command (so the palette never drifts from the menus), plus recent files.</summary>
    private List<PaletteItem> BuildPaletteItems()
    {
        var items = new List<PaletteItem>();
        var glyphs = CommandGlyphs();
        void Walk(ItemsControl parent, string category)
        {
            foreach (var mi in parent.Items.OfType<MenuItem>())
            {
                if (mi == RecentMenu) continue;
                var name = (mi.Header as string ?? (mi.Command as RoutedUICommand)?.Text ?? "").Replace("_", "").TrimEnd('…', '.');
                if (mi.Items.Count > 0)
                {
                    Walk(mi, name);
                    continue;
                }
                if (name.Length == 0 || items.Exists(i => i.Name == name)) continue;
                if (mi.Command is RoutedUICommand cmd)
                {
                    if (!cmd.CanExecute(null, this)) continue; // only offer what can run right now
                    var gesture = cmd.InputGestures.OfType<KeyGesture>().FirstOrDefault()?.GetDisplayStringForCulture(System.Globalization.CultureInfo.CurrentCulture)
                                  ?? mi.InputGestureText ?? "";
                    // The command's toolbar or start-page icon, else the generic command glyph.
                    items.Add(new PaletteItem(name, category, gesture, glyphs.GetValueOrDefault(cmd, ""),
                        () => { if (cmd.CanExecute(null, this)) cmd.Execute(null, this); }));
                }
                else
                {
                    if (!mi.IsEnabled) continue;
                    var item = mi;
                    items.Add(new PaletteItem(name, category, "", "", () => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent))));
                }
            }
        }
        Walk(MainMenu, "");
        foreach (var path in AppSettings.Current.RecentFiles)
        {
            var p = path;
            items.Add(new PaletteItem(Path.GetFileName(p), RecentCategory, "", "", () => OpenFile(p)));
        }
        return items;
    }

    private void FilterPalette()
    {
        var q = PaletteBox.Text.Trim();
        // The same matching as Inkvolt Print's palette (PaletteSearch); recent files only when something is typed. In
        // Spanish a command is also found by its English name (as tutorials say it), ranked after a Spanish name's match.
        var result = InkvoltPrint.Core.Suite.PaletteSearch.Filter(_paletteAll, q, i => i.Name, i => i.English.Length > 0 ? $"{i.Category} {i.English}" : i.Category,
            isCommand: i => i.Category != RecentCategory, showWhenEmpty: i => i.Category != RecentCategory);
        if (ActiveTab is { } t && q.Length > 0)
        {
            // A page label ("iv", "A-3") or a page number; both when they point at different pages.
            var byLabel = t.HasPageLabels ? DocumentFeatures.FindPageByLabel(Enumerable.Range(0, t.PageView.PageCount).Select(t.PageLabel).ToList(), q) : null;
            if (int.TryParse(q, out var number) && number >= 1 && number <= t.PageView.PageCount && byLabel != number - 1)
            {
                var label = t.PageLabel(number - 1);
                result.Insert(0, new PaletteItem(label != number.ToString() ? Loc.Format(Strings.Palette_GoToPageLabel, number, label) : Loc.Format(Strings.Palette_GoToPage, number), "", "", "",
                    () => { t.SetOrganizing(false); t.ActiveView.GoToPage(number - 1); }));
            }
            if (byLabel is { } p)
                result.Insert(0, new PaletteItem(Loc.Format(Strings.Palette_GoToPageByLabel, t.PageLabel(p), p + 1, t.PageView.PageCount), "", "", "",
                    () => { t.SetOrganizing(false); t.ActiveView.GoToPage(p); }));
        }
        PaletteList.ItemsSource = result;
        PaletteList.SelectedIndex = result.Count > 0 ? 0 : -1;
        // An empty list says nothing: tell what happened and what to try (no document open: most commands aren't offered).
        PaletteEmpty.Visibility = result.Count == 0 && q.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (result.Count == 0 && q.Length > 0) PaletteEmpty.Text = PaletteText.NoMatch(q, ActiveTab is not null);
    }

    private void OnPaletteKey(object sender, KeyEventArgs e)
    {
        var count = PaletteList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                PaletteList.SelectedIndex = (PaletteList.SelectedIndex + 1) % count;
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                break;
            case Key.Up when count > 0:
                PaletteList.SelectedIndex = (PaletteList.SelectedIndex - 1 + count) % count;
                PaletteList.ScrollIntoView(PaletteList.SelectedItem);
                break;
            case Key.Enter:
                RunPaletteSelection();
                break;
            case Key.Escape:
                ClosePalette();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void RunPaletteSelection()
    {
        if (PaletteList.SelectedItem is not PaletteItem item) return;
        ClosePalette();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, item.Run);
    }

    // ───────────────────────────── Appearance ─────────────────────────────

    /// <summary>The moon/sun button: a small menu for the app theme and dark pages.</summary>
    private void OnAppearanceClick(object sender, RoutedEventArgs e)
    {
        var menu = IconButtonMenu(AppearanceButton);
        FillAppearanceMenu(menu);
        menu.IsOpen = true;
    }

    private void FillAppearanceMenu(ItemsControl menu)
    {
        var s = AppSettings.Current;
        MenuItem Item(string header, bool check, Action run)
        {
            var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = check };
            mi.Click += (_, _) => run();
            return mi;
        }
        menu.Items.Add(Item(Strings.Main_AppearanceDark, s.Theme == "Dark", () => SetTheme("Dark")));
        menu.Items.Add(Item(Strings.Main_AppearanceLight, s.Theme == "Light", () => SetTheme("Light")));
        menu.Items.Add(Item(Strings.Main_AppearanceSystem, s.Theme is not ("Light" or "Dark"), () => SetTheme("System")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Strings.Main_AppearanceDarkPages, s.DarkPages, () => Cmd.DarkPages.Execute(null, this)));
    }

    private void OnThemeMenu(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string theme }) SetTheme(theme);
    }

    private void SetTheme(string theme)
    {
        AppSettings.Current.Theme = theme;
        AppSettings.Current.Save();
        App.ApplyTheme();
        UpdateUi();
        // Dark and light show for themselves; following Windows may change nothing visible, so say it took effect.
        if (theme is not ("Dark" or "Light")) ShowStatus(Strings.Main_FollowingWindows);
    }

    // ───────────────────────────── Settings ─────────────────────────────

    /// <summary>
    /// Settings take effect as they are changed and are saved at once, as Windows 11's do: there is no Save, only Close.
    /// Undo changes puts back every setting changed since the window opened (Reset to defaults included), so turning off
    /// recovery copies or resetting everything is one click from undone.
    /// </summary>
    private void ShowSettings()
    {
        var s = AppSettings.Current;
        static string ThemeOf(string? t) => t is "Light" or "Dark" ? t : "System";
        // "" follows Windows' display language (saved as nothing), "en", "es".
        static string LanguageOf(string? l) => InkvoltPrint.Core.Suite.UiLanguage.Save(InkvoltPrint.Core.Suite.UiLanguage.Parse(l)) ?? "";
        var session = new SettingsSession(new Dictionary<string, object?>
        {
            ["Theme"] = ThemeOf(s.Theme), ["RestorePosition"] = s.RestorePosition, ["ReopenTabs"] = s.ReopenTabs,
            ["KeepRecoveryCopies"] = s.KeepRecoveryCopies, ["DarkPages"] = s.DarkPages, ["CheckForUpdates"] = s.CheckForUpdates,
            ["SpellCheck"] = s.SpellCheck,
            ["AuthorName"] = s.AuthorName ?? "",
            ["Language"] = LanguageOf(s.Language),
        });
        var dlg = new FormDialog(this, Strings.Common_Settings, Strings.Common_Close, 460);
        dlg.HideCancel();
        string[] themes = ["System", "Light", "Dark"];
        var theme = dlg.AddChoice(Strings.Settings_Theme, [Strings.Settings_ThemeSystem, Strings.Settings_ThemeLight, Strings.Settings_ThemeDark], Array.IndexOf(themes, ThemeOf(s.Theme)));
        // The interface's language, at the next start (AppLanguage reads it once, before the first window). Hidden until the
        // Spanish is complete (AppLanguage.SpanishReady).
        string[] languages = ["", "en", "es"];
        ComboBox? language = null;
        if (AppLanguage.SpanishReady)
        {
            language = dlg.AddChoice(Strings.Settings_Language,
                [Strings.Settings_LanguageWindows, Strings.Settings_LanguageEnglish, Strings.Settings_LanguageSpanish],
                Math.Max(0, Array.IndexOf(languages, LanguageOf(s.Language))));
            dlg.AddNote(Strings.Settings_LanguageRestart);
        }
        var restore = dlg.AddCheck(Strings.Settings_RestorePosition, s.RestorePosition);
        var reopen = dlg.AddCheck(Strings.Settings_ReopenTabs, s.ReopenTabs);
        var recovery = dlg.AddCheck(Strings.Settings_RecoveryCopies, s.KeepRecoveryCopies);
        recovery.ToolTip = Strings.Settings_RecoveryCopiesTip;
        var dark = dlg.AddCheck(Strings.Settings_DarkPages, s.DarkPages);
        var spelling = dlg.AddCheck(Strings.Settings_SpellCheck, s.SpellCheck);
        spelling.ToolTip = Strings.Settings_SpellCheckTip;
        // Store installs only: an unpackaged copy has nothing to ask the Store about.
        CheckBox? updates = null;
        if (AppEnvironment.IsPackaged)
        {
            updates = dlg.AddCheck(Strings.Settings_CheckForUpdates, s.CheckForUpdates);
            updates.ToolTip = Strings.Settings_CheckForUpdatesTip;
        }
        var author = dlg.AddText(Strings.Settings_AuthorName, s.AuthorName is { Length: > 0 } a ? a : Environment.UserName);
        dlg.AddNote(Strings.Settings_DefaultAppNote);
        var defaults = dlg.Add(null, new Button { Content = Strings.Settings_OpenDefaultApps, HorizontalAlignment = HorizontalAlignment.Left });
        defaults.Click += (_, _) => Shell.Open(AppEnvironment.DefaultAppsUri);
        var aiState = dlg.Add(Strings.Settings_AiAssistant, new TextBlock { Text = AiActions.Describe(), TextWrapping = TextWrapping.Wrap }, top: 18);
        var ai = dlg.Add(null, new Button { Content = Strings.Settings_AiSettings, HorizontalAlignment = HorizontalAlignment.Left });
        ai.Click += (_, _) =>
        {
            if (!AiActions.ShowSettings(dlg)) return;
            aiState.Text = AiActions.Describe();
            foreach (var t in Tabs) t.RefreshAiPane();
        };

        var reset = dlg.AddFooterButton(Strings.Settings_ResetDefaults);
        reset.ToolTip = Strings.Settings_ResetDefaultsTip;
        var undo = dlg.AddFooterButton(Strings.Settings_UndoChanges);

        // The controls show the settings; while they are set from them, their change events apply nothing.
        var syncing = false;
        void Show(string key, object? value)
        {
            syncing = true;
            switch (key)
            {
                case "Theme": theme.SelectedIndex = Array.IndexOf(themes, (string)value!); break;
                case "Language": if (language is not null) language.SelectedIndex = Math.Max(0, Array.IndexOf(languages, (string)value!)); break;
                case "RestorePosition": restore.IsChecked = (bool)value!; break;
                case "ReopenTabs": reopen.IsChecked = (bool)value!; break;
                case "KeepRecoveryCopies": recovery.IsChecked = (bool)value!; break;
                case "DarkPages": dark.IsChecked = (bool)value!; break;
                case "SpellCheck": spelling.IsChecked = (bool)value!; break;
                case "CheckForUpdates": if (updates is not null) updates.IsChecked = (bool)value!; break;
                case "AuthorName": author.Text = (string)value! is { Length: > 0 } n ? n : Environment.UserName; break;
            }
            syncing = false;
        }
        void Apply(string key, object? value)
        {
            switch (key)
            {
                case "Theme": s.Theme = (string)value!; break;
                case "Language": s.Language = (string)value! is { Length: > 0 } l ? l : null; break;
                case "RestorePosition": s.RestorePosition = (bool)value!; break;
                case "ReopenTabs": s.ReopenTabs = (bool)value!; break;
                case "KeepRecoveryCopies": s.KeepRecoveryCopies = (bool)value!; break;
                case "DarkPages": s.DarkPages = (bool)value!; break;
                case "SpellCheck": s.SpellCheck = (bool)value!; break;
                case "CheckForUpdates": s.CheckForUpdates = (bool)value!; break;
                case "AuthorName": s.AuthorName = (string)value!; break;
            }
            session.Set(key, value);
            if (key == "Theme") App.ApplyTheme();
            if (key == "DarkPages") foreach (var t in Tabs) t.SetDarkPages(s.DarkPages);
            if (key == "SpellCheck") foreach (var t in Tabs) t.PageView.RefreshSpelling(); // an open editor's underlines go (or come)
        }
        void Done()
        {
            s.Save();
            UpdateUi();
            undo.IsEnabled = session.HasChanges;
            undo.ToolTip = session.Summary is { } summary ? Loc.Format(Strings.Settings_UndoChangesTip, summary) : Strings.Settings_NothingChanged;
        }
        void Changed(string key, object? value)
        {
            if (syncing) return;
            Apply(key, value);
            Done();
        }
        theme.SelectionChanged += (_, _) => Changed("Theme", themes[Math.Max(0, theme.SelectedIndex)]);
        if (language is not null) language.SelectionChanged += (_, _) => Changed("Language", languages[Math.Max(0, language.SelectedIndex)]);
        void Toggles(CheckBox box, string key)
        {
            box.Checked += (_, _) => Changed(key, true);
            box.Unchecked += (_, _) => Changed(key, false);
        }
        Toggles(restore, "RestorePosition");
        Toggles(reopen, "ReopenTabs");
        Toggles(recovery, "KeepRecoveryCopies");
        Toggles(dark, "DarkPages");
        Toggles(spelling, "SpellCheck");
        if (updates is not null) Toggles(updates, "CheckForUpdates");
        // Empty = follow the Windows user name.
        author.TextChanged += (_, _) =>
        {
            var name = author.Text.Trim();
            Changed("AuthorName", name == Environment.UserName ? "" : name);
        };

        reset.Click += (_, _) =>
        {
            var d = new AppSettings();
            foreach (var (key, value) in new Dictionary<string, object?>
                     {
                         ["Theme"] = "System", ["RestorePosition"] = d.RestorePosition, ["ReopenTabs"] = d.ReopenTabs,
                         ["KeepRecoveryCopies"] = d.KeepRecoveryCopies, ["DarkPages"] = d.DarkPages, ["CheckForUpdates"] = d.CheckForUpdates,
                         ["SpellCheck"] = d.SpellCheck,
                         ["AuthorName"] = "",
                     })
            {
                Apply(key, value);
                Show(key, value);
            }
            Done();
            ShowStatus(Strings.Settings_ResetDone);
        };
        undo.Click += (_, _) =>
        {
            foreach (var (key, value) in session.Revert())
            {
                Apply(key, value);
                Show(key, value);
            }
            Done();
            ShowStatus(Strings.Settings_UndoDone);
        };
        Done();
        dlg.ShowModal();
    }

    // ───────────────────────────── UI state ─────────────────────────────

    private void UpdateUi()
    {
        UiCounters.FullUi++;
        var t = ActiveTab;
        var has = _tabs.Count > 0;
        DocsHost.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        StartPage.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        AppTitle.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        DocCommands.Visibility = DocCommandsSeparator.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        NoDocCombineButton.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        Title = t is null ? "Inkvolt PDF" : $"{(t.Session.IsDirty ? "● " : "")}{t.DisplayTitle} – Inkvolt PDF";

        var v = t?.PageView;
        var reading = t?.ActiveView; // split: the reading tools show the active pane's
        HandMenu.IsChecked = reading?.Tool == ViewerTool.Hand;
        SelectMenu.IsChecked = reading?.Tool == ViewerTool.SelectText;
        SnapshotMenu.IsChecked = reading?.Tool == ViewerTool.Snapshot;
        // The pointer group is named after the tool in use; checked, like the other tools, when it isn't the hand.
        var pointer = CommandBarLayout.Group(CommandBarLayout.Pointer).Commands.FirstOrDefault(c => IsToolOn(c.Name))
                      ?? CommandBarLayout.Group(CommandBarLayout.Pointer).Commands[0];
        PointerIcon.Text = pointer.Glyph;
        // Icons only: the tool in use is in its name and tooltip ("Pointer tools: Select").
        var pointerName = Loc.Format(Strings.Main_BarMainTip, Strings.Main_PointerTools,
            pointer.Name switch { "ToolSelect" => Strings.Main_PointerSelect, "ToolSnapshot" => Strings.Main_PointerSnapshot, _ => Strings.Main_PointerHand });
        AutomationProperties.SetName(PointerButton, pointerName);
        PointerButton.ToolTip = pointerName + "\n" + Strings.Main_PointerTip;
        PointerButton.IsChecked = pointer.Name != "ToolHand";
        SplitHorizontalMenu.IsChecked = t?.Split == SplitMode.TopAndBottom;
        SplitVerticalMenu.IsChecked = t?.Split == SplitMode.SideBySide;
        AddTextMenu.IsChecked = v?.Tool == ViewerTool.AddText;
        CheckMenu.IsChecked = v?.Tool == ViewerTool.AddCheck;
        CrossMenu.IsChecked = v?.Tool == ViewerTool.AddCross;
        NoteMenu.IsChecked = v?.Tool == ViewerTool.AddNote;
        LinkMenu.IsChecked = v?.Tool == ViewerTool.AddLink;
        PrepareFormMenu.IsChecked = v?.Tool == ViewerTool.PrepareForm;
        EditContentMenu.IsChecked = v?.Tool == ViewerTool.EditContent;
        RedactMenu.IsChecked = v?.Tool == ViewerTool.Redact;
        var drawTool = v is not null && DrawTools.IsDrawTool(v.Tool) ? v.Tool : (ViewerTool?)null;
        ShowGroupStates(drawTool);
        foreach (var mi in DrawMenu.Items.OfType<MenuItem>()) mi.IsChecked = drawTool is { } d && mi.Command == Cmd.DrawTool(d);
        var pdf = t is { IsBusy: false, IsOrganizing: false, Session.IsPdf: true };
        AttachMenu.IsEnabled = pdf;
        RedactTextMenu.IsEnabled = pdf && v!.HasSelection;
        RedactHitsMenu.IsEnabled = pdf && t!.HasSearchResults;
        HighlightFieldsMenu.IsChecked = v is { HasFormFields: true, HighlightFields: true };
        ShowViewChecks(t);
        NavPaneMenu.IsChecked = t?.NavPaneVisible ?? AppSettings.Current.NavPaneVisible;
        OrganizeMenu.IsChecked = t?.IsOrganizing == true;
        ReflowMenu.IsChecked = t?.IsReflowing == true;
        DarkPagesMenu.IsChecked = AppSettings.Current.DarkPages;
        RulersMenu.IsChecked = AppSettings.Current.ShowRulers;
        GridMenu.IsChecked = AppSettings.Current.ShowGrid;
        SnapGuidesMenu.IsChecked = AppSettings.Current.SnapToGuides;
        SnapGridMenu.IsChecked = AppSettings.Current.SnapToGrid;
        SnapObjectsMenu.IsChecked = AppSettings.Current.SnapToObjects;
        t?.ApplyLayoutAids(); // a split's second pane too
        ThemeSystemMenu.IsChecked = AppSettings.Current.Theme is not ("Light" or "Dark");
        ThemeLightMenu.IsChecked = AppSettings.Current.Theme == "Light";
        ThemeDarkMenu.IsChecked = AppSettings.Current.Theme == "Dark";
        AppearanceButton.Content = App.IsDark ? "\uE706" : "\uE708"; // sun in dark mode, moon in light mode

        UndoMenu.Header = t?.Session.UndoLabel is { } u ? Loc.Format(Strings.Main_UndoWhatMenu, u) : Strings.Main_UndoMenu;
        RedoMenu.Header = t?.Session.RedoLabel is { } r ? Loc.Format(Strings.Main_RedoWhatMenu, r) : Strings.Main_RedoMenu;
        UndoButton.ToolTip = Cmd.Tip(t?.Session.UndoLabel is { } u2 ? Loc.Format(Strings.Main_UndoWhat, u2) : Strings.Common_Undo, Cmd.Undo);
        RedoButton.ToolTip = Cmd.Tip(t?.Session.RedoLabel is { } r2 ? Loc.Format(Strings.Main_RedoWhat, r2) : Strings.Common_Redo, Cmd.Redo);
        UiCounters.Requery++;
        _pageEnds = PageEnds(t);
        CommandManager.InvalidateRequerySuggested();
    }

    private (bool First, bool Last)? _pageEnds; // the active view at its first or last page, as the last requery saw it

    private static (bool First, bool Last)? PageEnds(DocumentTab? t) =>
        t?.ActiveView is { PageCount: > 0 } view ? (view.CurrentPage <= 0, view.CurrentPage >= view.PageCount - 1) : null;

    /// <summary>
    /// The page or zoom changed (a scroll, Ctrl+wheel): the zoom and layout checks only. Of the commands, only First,
    /// Previous, Next and Last Page depend on the page, so they are asked again only when the view reaches or leaves an end.
    /// </summary>
    private void UpdateViewUi()
    {
        UiCounters.ViewUi++;
        var t = ActiveTab;
        ShowViewChecks(t);
        if (PageEnds(t) == _pageEnds) return;
        _pageEnds = PageEnds(t);
        UiCounters.Requery++;
        CommandManager.InvalidateRequerySuggested();
    }

    private void ShowViewChecks(DocumentTab? t)
    {
        var v = t?.PageView;
        FitWidthMenu.IsChecked = v?.ZoomMode == ZoomMode.FitWidth;
        FitPageMenu.IsChecked = v?.ZoomMode == ZoomMode.FitPage;
        SingleMenu.IsChecked = v?.Layout == ViewLayout.SinglePage;
        ContinuousMenu.IsChecked = v?.Layout == ViewLayout.Continuous;
        FacingMenu.IsChecked = v?.Layout == ViewLayout.Facing;
        CoverMenu.IsChecked = v?.Layout == ViewLayout.FacingCover;
    }

    private void RestorePlacement()
    {
        var s = AppSettings.Current;
        Width = Math.Max(MinWidth, s.WindowWidth);
        Height = Math.Max(MinHeight, s.WindowHeight);
        if (!double.IsNaN(s.WindowLeft) && !double.IsNaN(s.WindowTop) && FitToMonitor(new Rect(s.WindowLeft, s.WindowTop, Width, Height)) is { } fit)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = fit.Left;
            Top = fit.Top;
            Width = Math.Max(MinWidth, fit.Width);
            Height = Math.Max(MinHeight, fit.Height);
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>
    /// The saved window rectangle (DIPs) moved and shrunk to fit the working area of the monitor it mostly lies on, or
    /// null when its title bar wouldn't be reachable on any monitor (one was unplugged, or the layout changed): the gaps
    /// between monitors of different sizes count as off-screen, unlike a check against the bounding box of all of them.
    /// </summary>
    private static Rect? FitToMonitor(Rect saved)
    {
        Rect? best = null;
        var bestArea = 0.0;
        foreach (var work in MonitorWorkAreas())
        {
            // The top strip (title bar) must be on this monitor, enough to grab and drag.
            var caption = Rect.Intersect(new Rect(saved.Left, saved.Top, saved.Width, 40), work);
            if (caption.IsEmpty || caption.Width < 100 || caption.Height < 20) continue;
            var overlap = Rect.Intersect(saved, work);
            var area = overlap.IsEmpty ? 0 : overlap.Width * overlap.Height;
            if (best is not null && area <= bestArea) continue;
            bestArea = area;
            var w = Math.Min(saved.Width, work.Width);
            var h = Math.Min(saved.Height, work.Height);
            best = new Rect(Math.Clamp(saved.Left, work.Left, work.Right - w), Math.Clamp(saved.Top, work.Top, work.Bottom - h), w, h);
        }
        return best;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor, Work;
        public int Flags;
    }

    /// <summary>Each monitor's working area (without the taskbar) in DIPs at that monitor's own scale.</summary>
    private static List<Rect> MonitorWorkAreas()
    {
        var areas = new List<Rect>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;
            var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0; // MDT_EFFECTIVE_DPI
            var r = info.Work;
            areas.Add(new Rect(r.Left / scale, r.Top / scale, (r.Right - r.Left) / scale, (r.Bottom - r.Top) / scale));
            return true;
        }, IntPtr.Zero);
        return areas;
    }

    private void SavePlacement()
    {
        var s = AppSettings.Current;
        var bounds = _fullScreen ? RestoreBounds : WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
        {
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
        }
        s.WindowMaximized = _fullScreen ? _preFullScreenState == WindowState.Maximized : WindowState == WindowState.Maximized;
        s.Save();
    }

    // ───────────────────────────── Help ─────────────────────────────

    private void OnShowBookmarks(object sender, RoutedEventArgs e) => ActiveTab?.ShowBookmarks();

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        // The folder the log is really written to: a Store copy's is redirected into its package (Explorer sees only that path).
        var folder = Path.GetDirectoryName(InkvoltPrint.Windows.AppPackage.WrittenPath(Log.FilePath))!;
        Directory.CreateDirectory(folder);
        Shell.Open(folder);
    }

    /// <summary>Where this version's source is published (the AGPL requires offering it with every copy).</summary>
    private const string SourceUrl = "https://github.com/gabandres/inkvolt";

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        var dlg = new FormDialog(this, Strings.Main_AboutTitle, Strings.Common_Close, 420);
        dlg.Add(null, new Image { Source = new BitmapImage(new Uri("pack://application:,,,/InkvoltPdfLogo.png")), Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Left });
        dlg.Add(null, new TextBlock { Text = $"Inkvolt PDF {version?.ToString(3)}", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) }); // in every language: the product and its version
        dlg.AddNote(Loc.Format(Strings.Main_AboutWhat, RuntimeInformation.ProcessArchitecture));
        dlg.AddNote(Strings.Main_AboutLicense);
        if (AppEnvironment.IsPackaged)
            dlg.AddNote(Strings.Main_AboutPackaged);
        var notices = dlg.Add(null, new Button { Content = Strings.Main_ThirdPartyNoticesButton, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) });
        notices.Click += (_, _) => ShowThirdPartyNotices(dlg);
        var source = dlg.Add(null, new Button { Content = Strings.Main_SourceCode, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) });
        source.Click += (_, _) => Shell.Open(SourceUrl);
        dlg.ShowModal();
    }

    /// <summary>The licenses of the libraries Inkvolt PDF ships (THIRD-PARTY-NOTICES.md, embedded as a resource).</summary>
    private static void ShowThirdPartyNotices(Window owner)
    {
        string text;
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/THIRD-PARTY-NOTICES.md"));
            using var reader = new StreamReader(info.Stream);
            text = reader.ReadToEnd();
        }
        catch (IOException ex)
        {
            text = Loc.Format(Strings.Main_NoticesLoadFailed, ex.Message);
        }
        var dlg = new FormDialog(owner, Strings.Main_ThirdPartyNoticesTitle, Strings.Common_Close, 640);
        dlg.Add(null, new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        });
        dlg.ShowModal();
    }
}
