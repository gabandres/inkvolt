using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InkvoltPrint.App.Presets;
using InkvoltPrint.Core.Alerts;
using InkvoltPrint.Core.Escl;
using InkvoltPrint.Core.History;
using InkvoltPrint.Core.Model;
using InkvoltPrint.Core.Net;
using InkvoltPrint.Core.Offline;
using InkvoltPrint.Core.Presets;
using InkvoltPrint.Core.Probe;
using InkvoltPrint.Core.Queues;
using InkvoltPrint.Core.Snmp;
using InkvoltPrint.Core.Wia;
using InkvoltPrint.Windows.Discovery;
using InkvoltPrint.Windows.Queues;

namespace InkvoltPrint.App.ViewModels;

/// <summary>
/// One printer. A network printer's state comes from its printer monitor (<see cref="PrinterMonitor"/>: connect, read, wait on
/// the device's events, retry), run on the dispatcher, which this shows and binds the scanner, settings and the rest to; a queue
/// printer's from Windows every few seconds; a scanner on its own's from WIA.
/// </summary>
public sealed partial class PrinterViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan RetryDelay = PrinterMonitor.RetryDelay;

    public const int OverviewSection = 0, PrintSection = 1, ScanSection = 2, CopySection = 3, PhotosSection = 4, SettingsSection = 5;

    private readonly AppState _state;
    private readonly ScanPresetLibrary _presets;
    private readonly Action<PrinterViewModel> _remember;
    private readonly PcEnvironment _pc;
    private CancellationTokenSource? _loop;
    private CancellationTokenSource? _watch;

    /// <summary>A network printer's monitor (the one with an address); null for a queue printer or a scanner on its own.</summary>
    private readonly PrinterMonitor? _monitor;
    private readonly List<string> _previousHosts = [];
    private readonly IQueueStatusSource? _queueSource;
    private readonly IWiaSystem? _wiaSystem;
    private WiaDeviceInfo? _wiaDevice;
    private WiaScanner? _wia;
    private bool _wiaConnecting;

    /// <param name="pc">This PC, or the demo's made-up one: the network, Windows' queues, the fixer's checks and repairs (<see cref="PcEnvironment"/>).</param>
    public PrinterViewModel(string uuid, string name, string? model, string? host, Uri? esclRoot, AppState state, ScanPresetLibrary presets,
        Action<PrinterViewModel> remember, PcEnvironment pc)
    {
        _presets = presets;
        Uuid = uuid;
        Name = name;
        Model = model;
        _state = state;
        _remember = remember;
        _pc = pc;
        Routing = new Core.Printing.Direct.PrintRouting(FindQueueAsync, () => DirectIpp, hasAddress: host is not null, state.GetPrintDirect(uuid),
            direct => state.SetPrintDirect(uuid, direct), line => Log.Write(line), Printing.QueuePrinter.DriverWorksAsync);
        Routing.Changed += RoutingChanged;
        if (host is not null)
            _monitor = new PrinterMonitor(uuid, () => Name, new PrinterWhere(host, esclRoot),
                new PrinterRecipe(pc.DeviceTransport, pc.Snmp, new PinStore(state, uuid), SnmpLogin: () => pc.SnmpLogins.Usable(uuid)),
                () => state.GetAcceptedUuids(uuid), uuids => state.AcceptUuids(uuid, uuids), OnMonitor,
                new FirmwareMemory(() => state.GetFirmware(uuid), record => state.SetFirmware(uuid, record)),
                line => Log.Write($"[{Name}] {line}"));
        var byHand = new Printing.HandDuplexPrinter(DeliveryFace, face => state.SetOutputFace(uuid, face));
        Print = new PrintViewModel(PrintTargetAsync, state)
        {
            OpenPictures = OpenPhotosAsync,
            ByHand = byHand,
            Batch = new BatchPrintViewModel(pc.IsDemo ? pc.BatchQueue(uuid, FindQueueAsync)
                : new Core.Printing.Direct.RoutedBatchQueue(pc.BatchQueue(uuid, FindQueueAsync), Routing.Router,
                    ipp => Printing.DirectBatchJobs.For(Name, new Printing.PrintTarget.Direct(ipp, _pc.UserName, CapsFor(ipp)))),
                Printing.WindowsBatchDocuments.Instance, state)
            {
                Routing = Routing,
                ByHand = byHand,
            },
            Routing = Routing,
        };
        Jobs = new PrintJobsViewModel(pc.IsDemo ? pc.PrintJobs(FindQueueAsync) : new Printing.RoutedPrintJobs(pc.PrintJobs(FindQueueAsync), PrintTargetAsync))
        {
            Routing = Routing,
        };
        _jobQueue = pc.IsDemo ? pc.JobQueue(uuid, () => WindowsQueue, FindQueueAsync)
            : new Printing.RoutedJobQueueReader(pc.JobQueue(uuid, () => WindowsQueue, FindQueueAsync), Routing.Router, pc.UserName);
        Copy = new CopyViewModel(PrintTargetAsync, state, pc.MadeUpPrint) { Routing = Routing, ByHand = byHand };
        Photos = new PhotosViewModel(PrintTargetAsync, state, pc.PhotoQueue(uuid)) { Routing = Routing };
        Fixer = new OfflineFixerViewModel(FixerDevice, pc.OfflineProbes, pc.OfflineRepairs(ReinstallQueueAsync), AdoptAddress,
            canElevate: Features.ElevatedRepairs);
        Maintenance = new MaintenanceViewModel(uuid, name, state, OpenWebPage, pc);
        ScanButton = new ScanButtonViewModel(
            new ScanButton(Core.Ledm.LedmWalkupScan.PanelName(pc.ComputerName), state.GetScanButton(uuid), choice => state.SetScanButton(uuid, choice),
                () => System.Windows.Application.Current?.Dispatcher.InvokeAsync(ButtonPressed), line => Log.Write($"[{Name}] {line}")),
            presets, line => Log.Write($"[{Name}] {line}"));
        Copy.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CopyViewModel.HasScanner)) OnPropertyChanged(nameof(ShowCopy));
        };
    }

    /// <summary>
    /// A printer known only by its Windows queue (USB, WSD, an older network printer, one shared from another PC): status from
    /// <paramref name="source"/> (the spooler and driver), the print queue card, Print a PDF and Print photos through the queue, and
    /// the offline fixer on that queue. No device connection, so no scanning, settings or maintenance. On the demo's made-up PC the
    /// queue is made up and nothing is printed.
    /// </summary>
    public PrinterViewModel(SpoolerQueue queue, IQueueStatusSource source, AppState state, ScanPresetLibrary presets,
        Action<PrinterViewModel> remember, PcEnvironment pc)
        : this(QueueKinds.IdFor(queue.Name), QueueKinds.DisplayName(queue), queue.DriverName, null, null, state, presets, remember, pc)
    {
        _queueSource = source;
        WindowsQueue = queue;
        Sync(About, new InfoRow?[]
        {
            new(Strings.Printer_AboutWindowsPrinter, queue.Name),
            queue.DriverName is { Length: > 0 } driver ? new(Strings.Printer_AboutDriver, driver) : null,
            new(Strings.Printer_AboutConnectedVia, QueueKinds.ConnectionDetail(queue)),
            queue.Location is { Length: > 0 } where ? new(Strings.Printer_AboutLocation, where) : null,
            queue.Comment is { Length: > 0 } comment ? new(Strings.Printer_AboutComment, comment) : null,
        }.OfType<InfoRow>().ToList());
        _ = RefreshReadinessAsync();
    }

    /// <summary>
    /// A scanner Windows has a driver for (WIA) that belongs to no printer on the list: a USB flatbed, a sheet-fed scanner, an
    /// all-in-one whose printer part isn't here. Overview and Scan only (no queue: no Print, Copy or Photos). It's connected in the
    /// background, and again every 30 s while it doesn't answer.
    /// </summary>
    public PrinterViewModel(WiaDeviceInfo scanner, IWiaSystem wia, AppState state, ScanPresetLibrary presets,
        Action<PrinterViewModel> remember, PcEnvironment pc)
        : this(PrinterList.ScannerIdFor(scanner.Id), scanner.Name, scanner.Description, null, null, state, presets, remember, pc)
    {
        _wiaSystem = wia;
        ScannerDevice = scanner;
        _ = Routing.QueueLookedUpAsync(found: false); // a scanner on its own has no queue to print to
        Jobs.CanFix = false;
        Sync(About, new InfoRow?[]
        {
            new(Strings.Printer_AboutWindowsScanner, scanner.Name),
            scanner.Manufacturer is { Length: > 0 } maker ? new(Strings.Printer_AboutDriverFrom, maker) : null,
            scanner.IsTwain32Only ? new(Strings.Printer_AboutScannerDriver, Strings.Printer_AboutTwain32Bit)
                : scanner.IsTwain ? new(Strings.Printer_AboutScannerDriver, "TWAIN") : null,
            scanner.ConnectionText is { } via ? new(Strings.Printer_AboutConnectedVia, scanner.IsEscl ? string.Format(Strings.Printer_AboutViaWindowsEscl, via) : via) : null,
        }.OfType<InfoRow>().ToList());
    }

    /// <summary>A scanner listed on its own (<see cref="ScannerDevice"/>), not a printer.</summary>
    public bool IsScannerOnly => ScannerDevice is not null;

    /// <summary>A scanner whose only driver is a 32-bit TWAIN one: listed, never connected (trying again changes nothing).</summary>
    public bool IsDeclinedScanner => ScannerDevice?.IsTwain32Only == true;

    /// <summary>The WIA scanner this entry is (<see cref="IsScannerOnly"/>); null for printers.</summary>
    public WiaDeviceInfo? ScannerDevice { get; }

    /// <summary>A printer found on the network or added by address (not a Windows queue or a scanner on its own).</summary>
    public bool IsNetworkPrinter => !IsQueuePrinter && !IsScannerOnly;

    /// <summary>The icon when there's no product photo: a printer, or a scanner for a scanner on its own (Segoe Fluent Icons).</summary>
    public string Glyph => IsScannerOnly ? "" : "";

    public string AboutTitle => IsScannerOnly ? Strings.Printer_AboutThisScanner : Strings.Printer_AboutThisPrinter;

    /// <summary>Print a PDF, Print photos and the print queue: every printer, not a scanner on its own.</summary>
    public bool CanPrint => !IsScannerOnly;

    /// <summary>The WIA scanner in use for this entry (its id), when there is one.</summary>
    public string? WiaDeviceId => _wiaDevice?.Id;

    /// <summary>
    /// Scanning through Windows would help: a queue printer, a scanner on its own, or a network printer that answered without
    /// eSCL. A network printer not connected yet isn't (it may well have eSCL).
    /// </summary>
    public bool WantsWindowsScanner => IsQueuePrinter || IsScannerOnly || (_monitor?.Connection is { } c && c.Scanner is null);

    /// <summary>The Windows queue this printer is known by (<see cref="IsQueuePrinter"/>); null for a network printer.</summary>
    public SpoolerQueue? WindowsQueue { get; }

    /// <summary>Listed from its Windows queue, not found on the network: status comes from Windows and the driver.</summary>
    public bool IsQueuePrinter => _queueSource is not null;

    /// <summary>For the status card of a queue printer: where its status comes from and what that leaves out.</summary>
    public string? StatusSourceNote => IsScannerOnly
        ? ScannerDevice!.IsTwain32Only ? Strings.Printer_SourceTwain32Scanner
        : ScannerDevice.IsTwain ? Strings.Printer_SourceTwainScanner : Strings.Printer_SourceWiaScanner
        : _queueSource is not { } source ? null
        : source.HasSupplyLevels
        ? string.Format(_wia is null ? Strings.Printer_SourceSuppliesNoScan : Strings.Printer_SourceSuppliesScansViaWindows, source.Origin)
        : string.Format(_wia is null ? Strings.Printer_SourceStatusOnly : Strings.Printer_SourceStatusOnlyScansViaWindows, source.Origin);

    /// <summary>
    /// For a queue printer's supplies: where its levels came from ("From the printer over USB", "From its driver"); null for a
    /// network printer or when the levels are Windows' own (SNMP shows its origin in the status note).
    /// </summary>
    public string? SuppliesSource => QueueSources.SuppliesFrom(_queueSource) is { From: { } from } && Supplies.Count > 0 ? QueueDeviceText.Source(from) : null;

    /// <summary>A queue printer that answers and reports no supply levels by any route: the page says so instead of showing nothing.</summary>
    public bool SuppliesNotReported => IsQueuePrinter && IsOnline && Supplies.Count == 0;

    /// <summary>The address on the header: the network address, or for a queue printer how the PC reaches it ("USB").</summary>
    public string? Where => Host ?? (WindowsQueue is { } q ? QueueKinds.ConnectionText(q) : ScannerDevice?.ConnectionText);

    /// <summary>The offline fixer: network printers (found by their ID on the network) and queue printers (their queue only); not a scanner on its own.</summary>
    public bool CanFix => !IsScannerOnly;

    /// <summary>A queue printer that answers but is paused or in trouble: the status card offers the fixer, which it otherwise does only offline.</summary>
    public bool ShowQueueFix => IsQueuePrinter && IsOnline && StatusSeverity != Severity.Info;

    // ---------------------------------------------------------------- what the Fleet page shows

    private DateTimeOffset? _lastReading;
    private int? _pages;

    /// <summary>This printer as the Fleet page lists it, from what's on screen: nothing is read from it here. <paramref name="known"/>: the supply history's last word, for one that hasn't answered.</summary>
    public Core.Fleet.FleetFacts FleetFacts(Core.Fleet.FleetLastKnown? known)
    {
        var live = Supplies.Select(s => s.Supply).ToList();
        var waiting = !IsOnline && IsConnecting;
        return new Core.Fleet.FleetFacts(Uuid, Name, IsScannerOnly ? Core.Fleet.FleetKind.Scanner : IsQueuePrinter ? Core.Fleet.FleetKind.Queue : Core.Fleet.FleetKind.Network)
        {
            Model = Model,
            Connection = IsScannerOnly ? "Windows scanner" : WindowsQueue is { } q ? Core.Fleet.FleetReader.ConnectionWord(QueueKinds.Connection(q))
                : _monitor?.Connection is { } c ? string.Join(", ", c.Probe.Interfaces) : null,
            Reachable = IsOnline || waiting || IsRefused, // a refused login answers: an error of its own, not offline
            Status = waiting ? PrinterStatus.Unavailable(StatusMessage) : IsRefused ? Core.Fleet.FleetReader.RefusedStatus
                : new PrinterStatus("", StatusMessage, StatusSeverity, Alerts.ToList()),
            Supplies = live.Count > 0 ? live : known?.Supplies ?? [],
            Pages = _pages ?? known?.Pages,
            Firmware = _state.GetFirmware(Uuid)?.Version,
            LastReading = _lastReading,
            LastReadingDay = _lastReading is null ? known?.Day : null,
            LastKnown = !IsOnline && !waiting && (live.Count > 0 || known is not null || _pages is not null),
            OldSupplies = live.Count == 0 || IsRefused, // refused: the levels on screen are from before
        };
    }

    /// <summary>A printer's fixer view for Fix all: a queue printer's queue, a network printer's own (null: a scanner on its own has none).</summary>
    public OfflineDevice? FleetFixDevice => IsScannerOnly ? null : FixerDevice();

    /// <summary>The Copy tab: always for network printers (it says when there's no scanner); for a queue printer once it has a scanner.</summary>
    public bool ShowCopy => IsNetworkPrinter || (IsQueuePrinter && Copy.HasScanner);

    /// <summary>The Overview's Maintenance card: configuration page, cleaning, alignment, Identify, where the printer offers them.</summary>
    public MaintenanceViewModel Maintenance { get; }

    /// <summary>"Printer maintenance…" in the printer's menu: the view showing this printer's card scrolls to it and focuses it.</summary>
    public static event Action<PrinterViewModel>? MaintenanceRequested;

    [RelayCommand]
    private void ShowMaintenance()
    {
        SelectedSection = OverviewSection;
        Maintenance.FocusRequested = true; // the card takes it when it's (re)loaded, or right away below
        MaintenanceRequested?.Invoke(this);
    }

    /// <summary>Scan from the printer's button (roadmap 2.2): the Scan tab's card, HP's Scan to Computer or the scanner's button through Windows.</summary>
    public ScanButtonViewModel ScanButton { get; }

    /// <summary>The printer's button was pressed for this PC: show this printer and run the preset (App: the window comes up, from the notification area too).</summary>
    public static event Action<PrinterViewModel, ScanPreset>? ScanButtonPressed;

    private void ButtonPressed()
    {
        if (ScanButton.Preset is not { } preset)
        {
            Log.Write($"[{Name}] The printer's button was pressed, but there's no scan preset to run.");
            return;
        }
        Log.Write($"[{Name}] The printer's button was pressed: running a preset.");
        ScanButtonPressed?.Invoke(this, preset);
    }

    /// <summary>Taking this PC off the printer's panel when it closes (<see cref="Dispose"/>); done at once when there's nothing to take off.</summary>
    public Task Closing { get; private set; } = Task.CompletedTask;

    /// <summary>The longest closing waits for the printer to take this PC off its panel.</summary>
    public static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(3);

    /// <summary>"Printer offline? Fix it": the troubleshooter panel on the Overview.</summary>
    public OfflineFixerViewModel Fixer { get; }

    /// <summary>The printer as the fixer sees it: addresses it had, the queue Inkvolt Print knows, whether Windows can pair it.</summary>
    private OfflineDevice FixerDevice() => WindowsQueue is { } queue ? OfflineDevice.ForQueue(queue.Name, Name, Model) : new(Uuid, Name, Model, Host)
    {
        PreviousHosts = _previousHosts.ToList(),
        StoredQueueName = _state.GetQueueName(Uuid), // never set on the made-up PC: its queue lookup finds none
        CanPair = PrintEndpointId is not null || _pc.PairsAnyPrinter,
    };

    /// <summary>The fixer found the printer at a new address (mDNS by UUID): reconnect there and remember it.</summary>
    private void AdoptAddress(string host)
    {
        if (_monitor is null || string.Equals(host, Host, StringComparison.OrdinalIgnoreCase)) return;
        _monitor.Move(host); // Moved: the old address joins the previous ones
        Restart();
        _remember(this);
    }

    [RelayCommand(CanExecute = nameof(CanFix))]
    private async Task OpenFixerAsync()
    {
        SelectedSection = OverviewSection;
        await Fixer.OpenAsync();
    }

    /// <summary>Copy and ID card copy: scan here, print through the Windows queue.</summary>
    public CopyViewModel Copy { get; }

    /// <summary>Print photos and other pictures with layouts, through the Windows queue.</summary>
    public PhotosViewModel Photos { get; }

    /// <summary>
    /// Which way up this printer's sheets land, for two-sided by hand (roadmap 4.2): the person's last answer for it, else what its
    /// IPP answer says (<see cref="Core.Printing.HandDuplex.FaceOf(Core.Ipp.IppResponse?)"/>), else face down (most printers).
    /// </summary>
    private Core.Printing.OutputFace DeliveryFace() =>
        _state.GetOutputFace(Uuid) ?? Core.Printing.HandDuplex.FaceOf(_monitor?.Connection?.Probe.Ipp) ?? Core.Printing.OutputFace.Down;

    /// <summary>The printer's IPP client when it takes PWG raster, Apple raster or PCLm (roadmap 2.1), else null.</summary>
    private Core.Ipp.IppClient? DirectIpp =>
        _monitor?.Connection is { Ipp: { } ipp, Probe.Ipp: { } attributes }
        && Core.Printing.Direct.IppPrintCaps.FormatsIn(attributes.Strs("document-format-supported")).Count > 0 ? ipp : null;

    /// <summary>
    /// Where Print a PDF, Copy and Print photos send a job: the Windows queue where there is one, straight to the printer over
    /// IPP where there isn't or the person chose it (<see cref="Core.Printing.Direct.PrintRoutes"/>), else nowhere.
    /// </summary>
    public async Task<Printing.PrintTarget?> PrintTargetAsync()
    {
        var choice = await Routing.Router.ChooseAsync();
        return choice switch
        {
            { Route: Core.Printing.Direct.PrintRoute.Direct, Ipp: { } ipp } => new Printing.PrintTarget.Direct(ipp, _pc.UserName, CapsFor(ipp), _pc.MadeUpPrint),
            { Route: Core.Printing.Direct.PrintRoute.Queue, Queue: { } queue } => new Printing.PrintTarget.Queue(queue),
            _ => null,
        };
    }

    /// <summary>
    /// Where this printer's jobs go, decided in one place for prints, batches and job alerts (its <see cref="Core.Printing.Direct.PrintRouter"/>),
    /// and what the tabs that print know of it: each hears its one change event itself.
    /// </summary>
    public Core.Printing.Direct.PrintRouting Routing { get; }

    /// <summary>The setup banner and its command follow the routing.</summary>
    private void RoutingChanged()
    {
        if (About.Count > 0) _ = RefreshReadinessAsync(); // a queue found or made: its driver
        OnPropertyChanged(nameof(QueueInstalled));
        OnPropertyChanged(nameof(NeedsSetup));
        OnPropertyChanged(nameof(SetupResult));
        SetUpCommand.NotifyCanExecuteChanged();
    }

    private (Core.Ipp.IppClient Client, Core.Printing.Direct.IppCapsCache Caps)? _directCaps;

    /// <summary>One attributes cache per connection's IPP client: a reconnect (a new client) reads them again.</summary>
    private Core.Printing.Direct.IppCapsCache CapsFor(Core.Ipp.IppClient ipp)
    {
        if (_directCaps is { } known && ReferenceEquals(known.Client, ipp)) return known.Caps;
        var caps = Printing.PrintTarget.Direct.CapsOf(ipp);
        _directCaps = (ipp, caps);
        return caps;
    }

    /// <summary>This printer's Windows print queue (a card on the Overview).</summary>
    public PrintJobsViewModel Jobs { get; }

    /// <summary>This is the printer on screen (set by the main view model); the queue card refreshes only then.</summary>
    [ObservableProperty] public partial bool IsShown { get; set; }

    partial void OnIsShownChanged(bool value) => UpdateJobsVisibility();

    private void UpdateJobsVisibility() => Jobs.SetVisible(IsShown && SelectedSection == OverviewSection && CanPrint);

    /// <summary>Print a PDF. Works through the Windows queue, so it doesn't need the device connection.</summary>
    public PrintViewModel Print { get; }

    public string Uuid { get; }

    /// <summary>The PC this printer is reached from: the real one, or the demo's made-up one.</summary>
    public PcEnvironment Pc => _pc;

    /// <summary>The network address the printer is reached at (its monitor's); null for a queue printer or a scanner on its own.</summary>
    public string? Host => _monitor?.Target.Host;

    public Uri? EsclRoot => _monitor?.Target.EsclHint;

    /// <summary>IPP URL from DNS-SD or the last connection (tried first when connecting); null: the IPP Everywhere default. Network printers only.</summary>
    public Uri? IppUri
    {
        get => _monitor?.Target.IppHint;
        set
        {
            if (_monitor is { } m) m.Target = m.Target with { IppHint = value };
        }
    }

    /// <summary>
    /// Its web server's root when that isn't on port 80 or 443 (typed in Add a printer, or its DNS-SD <c>adminurl</c>): LEDM, CDM and
    /// its pages are asked there from the next connection. Network printers only.
    /// </summary>
    public Uri? WebRoot
    {
        get => _monitor?.Target.WebHint;
        set
        {
            if (_monitor is { } m) m.Target = m.Target with { WebHint = value };
        }
    }

    /// <summary>Who made it (HP when its LEDM interface answers); Other until connected.</summary>
    [ObservableProperty] public partial PrinterBrand Brand { get; set; }

    /// <summary>
    /// Connected, and not over HP's LEDM interface: a Canon, Epson, Brother or other IPP / eSCL printer. Status, supplies,
    /// scanning, copying and printing work; printer settings, firmware updates and page counts are HP only.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HpOnlyNote))]
    public partial bool IsNonHp { get; set; }

    /// <summary>A newer HP printer read over HP's CDM interface (no LEDM): status, supplies and details only.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HpOnlyNote))]
    public partial bool IsCdm { get; set; }

    /// <summary>
    /// The printer answered only SNMP when it was added (remembered with what it said about itself, since SNMP has no UUID).
    /// Only such a printer is read over SNMP; any other printer that doesn't answer HTTP for a moment is offline, as before.
    /// Null for every other printer, and once an SNMP-only printer answers LEDM, CDM or IPP (it then is a printer like the rest).
    /// </summary>
    public SnmpDevice? SnmpDevice
    {
        get => _monitor?.Target.Snmp;
        set
        {
            if (_monitor is not { } m || Equals(m.Target.Snmp, value)) return;
            m.Target = m.Target with { Snmp = value };
            SnmpDeviceChanged();
        }
    }

    private void SnmpDeviceChanged()
    {
        OnPropertyChanged(nameof(SnmpDevice));
        OnPropertyChanged(nameof(CanSetSnmpLogin));
    }

    /// <summary>The printer's menu offers SNMP access…: a network printer read over SNMP (its community may change).</summary>
    public bool CanSetSnmpLogin => IsNetworkPrinter && SnmpDevice is not null;

    /// <summary>The printer's SNMP login as it's used now (an SNMPv3 user only with Inkvolt Pro).</summary>
    private SnmpLogin? SnmpLoginNow() => _pc.SnmpLogins.Usable(Uuid);

    /// <summary>
    /// Asks for a printer's SNMP login (its name, and the Save rule over the login kept now: <see cref="SnmpLoginSave"/>); null:
    /// cancelled. Set by the app (a dialog).
    /// </summary>
    public static Func<string, SnmpLoginSave, SnmpLogin, SnmpLogin?>? AskSnmpLogin { get; set; }

    /// <summary>
    /// The printer's menu › SNMP access…: the community or SNMPv3 user it's read with. Save asks the printer with it first
    /// (<see cref="SnmpLoginCheck"/>, at its address, as itself); once it answers (or Save anyway after no answer) it's kept in
    /// Credential Manager (public: nothing kept), then a new connection with it.
    /// </summary>
    [RelayCommand]
    private void SetSnmpLogin()
    {
        if (!CanSetSnmpLogin || AskSnmpLogin is not { } ask || _monitor is not { } monitor) return;
        var current = _pc.SnmpLogins.Get(Uuid) ?? SnmpLogin.Public;
        var save = new SnmpLoginSave(current, (login, ct) => SnmpLoginCheck.CheckAsync(login, monitor.Target.Host, monitor.Target.Snmp, _pc.Snmp, ct));
        if (ask(Name, save, current) is not { } chosen || chosen == current) return;
        try
        {
            _pc.SnmpLogins.Save(Uuid, chosen);
        }
        catch (Exception ex)
        {
            Log.Write($"[{Name}] the SNMP community couldn't be kept in Credential Manager: {ex.GetType().Name}");
            Prompt.Tell(Strings.Printer_SnmpCommunityNotKept);
            return;
        }
        Log.Write($"[{Name}] SNMP access changed ({chosen}); connecting again");
        Restart();
    }

    /// <summary>Read over SNMP only (no LEDM, CDM or IPP answered): status, alerts and supply levels; no scanning or settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HpOnlyNote))]
    public partial bool IsSnmp { get; set; }

    public string? HpOnlyNote => IsSnmp
        ? Strings.Printer_NoteSnmpOnly
        : IsCdm
        ? Strings.Printer_NoteCdm
        : IsNonHp
        ? Strings.Printer_NoteNonHp
        : null;

    /// <summary>"Toner", "Ink", or "Supplies" when the printer reports a mix (drums, waste boxes…).</summary>
    public string SuppliesTitle
    {
        get
        {
            if (Supplies.Count == 0 || Supplies.Any(s => s.Supply.IsWaste && s.Supply.Kind.Contains("toner", StringComparison.OrdinalIgnoreCase)))
                return Strings.Printer_Supplies;
            var kinds = Supplies.Where(s => !s.Supply.IsWaste).Select(s => s.Supply.Kind).ToList();
            if (kinds.Count > 0 && kinds.All(k => k.Contains("toner", StringComparison.OrdinalIgnoreCase)) && kinds.Count == Supplies.Count)
                return Strings.Printer_Toner;
            if (kinds.Count > 0 && kinds.All(k => k.Contains("ink", StringComparison.OrdinalIgnoreCase))) return Strings.Printer_Ink;
            return Strings.Printer_Supplies;
        }
    }

    private Uri? _webPage;

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string? Model { get; set; }
    [ObservableProperty] public partial BitmapSource? Image { get; set; }
    [ObservableProperty] public partial string? StatusDetail { get; set; }

    /// <summary>"On the printer's panel: …" when the panel says more than the status (<see cref="PrinterStatus.PanelNote"/>); null otherwise.</summary>
    [ObservableProperty] public partial string? StatusPanel { get; set; }

    private static string? PanelLine(string? note) => note is null ? null : string.Format(Strings.Printer_PanelSays, note);

    /// <summary>"About this printer" rows: model, address, serial, firmware…</summary>
    public ObservableCollection<InfoRow> About { get; } = [];

    /// <summary>Lifetime counters as big-number tiles.</summary>
    public ObservableCollection<InfoRow> Stats { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKind))]
    public partial bool IsConnecting { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKind), nameof(IsStale), nameof(StaleSuffix), nameof(ListStatus), nameof(ShowQueueFix))]
    public partial bool IsOnline { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListStatus))]
    public partial string StatusMessage { get; set; } = Core.CoreStrings.Monitor_Connecting;

    /// <summary>The printer list's line: the state and, for a warning or error, its reason ("Ready · Yellow ink is low").</summary>
    public string ListStatus => IsOnline ? PrinterStatus.ListLine(StatusMessage, StatusSeverity, Alerts) : StatusMessage;

    /// <summary>
    /// Another device answers at this printer's address (it reports other UUIDs): nothing of it is shown, the scanner, copy
    /// and settings are unbound, and "This is my printer" lets the user accept it (a repair or reset gave the printer a new UUID).
    /// </summary>
    [ObservableProperty] public partial bool IsElsewhere { get; set; }

    /// <summary>
    /// The printer's SNMPv3 agent refused its login (<see cref="PrinterView.IsRefused"/>): it answers, so it isn't offline. The
    /// card offers SNMP access… instead of Fix it…, and the dot is an error's.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKind), nameof(ShowOfflineFix))]
    public partial bool IsRefused { get; set; }

    /// <summary>The status card's Fix it… while the printer isn't online: not for a refused login (SNMP access… is its fix, not another address).</summary>
    public bool ShowOfflineFix => CanFix && !IsRefused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusKind), nameof(ListStatus), nameof(ShowQueueFix))]
    public partial Severity StatusSeverity { get; set; } = Severity.Info;

    /// <summary>For the status dot: connecting, offline, ok, warning, error (also a refused SNMP login).</summary>
    public string StatusKind => !IsOnline ? (IsConnecting ? "connecting" : IsRefused ? "error" : "offline")
        : StatusSeverity switch { Severity.Error => "error", Severity.Warning => "warning", _ => "ok" };

    /// <summary>Toner and usage figures on screen are from before the printer went offline.</summary>
    public bool IsStale => !IsOnline && (Supplies.Count > 0 || Stats.Count > 0);

    public string StaleSuffix => IsStale ? Strings.Printer_StaleSuffix : "";

    public ObservableCollection<PrinterAlert> Alerts { get; } = [];
    public ObservableCollection<SupplyViewModel> Supplies { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SetupNeedsAdmin), nameof(SetupInSettings))]
    public partial string? PrintEndpointId { get; set; }

    /// <summary>A Windows print queue exists for this printer (seen by discovery or found among installed queues): <see cref="Routing"/>'s word.</summary>
    public bool QueueInstalled => Routing.HasQueue;

    [ObservableProperty] public partial string? ScanEndpointId { get; set; }
    [ObservableProperty] public partial bool ScannerInstalled { get; set; } = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SetUpCommand))]
    public partial bool IsInstalling { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SetupResult))]
    public partial string? SetupMessage { get; set; }

    /// <summary>Outcome line shown after the setup banner has gone away.</summary>
    public string? SetupResult => NeedsSetup ? null : SetupMessage;

    /// <summary>No Windows queue yet. Discovered printers pair; printers added by address get an IPP queue (one UAC prompt).</summary>
    public bool NeedsSetup => Routing.NeedsSetup;

    /// <summary>True when setup will need administrator permission (printer added by address).</summary>
    public bool SetupNeedsAdmin => PrintEndpointId is null && Features.ElevatedQueueSetup;

    /// <summary>Printer added by address in a packaged copy: Windows Settings adds the queue (<see cref="Features.ElevatedQueueSetup"/>).</summary>
    public bool SetupInSettings => PrintEndpointId is null && !Features.ElevatedQueueSetup;

    /// <summary>The address Windows' "Add a printer using an IP address or hostname" needs for this printer.</summary>
    private Uri IppUrl => Core.Discovery.PrinterAddress.SetupUrl(IppUri, Host!);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScanShortcut))]
    public partial ScanViewModel? Scan { get; set; }

    [ObservableProperty] public partial SettingsViewModel? Settings { get; set; }

    /// <summary>Index of the visible section tab (see the *Section constants).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowScanShortcut), nameof(ShowPrintShortcut))]
    public partial int SelectedSection { get; set; }

    public bool ShowScanShortcut => Scan is not null && SelectedSection != ScanSection;
    public bool ShowPrintShortcut => SelectedSection != PrintSection && CanPrint;

    partial void OnSelectedSectionChanged(int value)
    {
        EnsureSectionLoaded();
        UpdateJobsVisibility();
    }

    partial void OnSettingsChanged(SettingsViewModel? value) => EnsureSectionLoaded();

    /// <summary>Settings are read from the printer only when their section is shown (also after switching printers).</summary>
    public void EnsureSectionLoaded()
    {
        if (SelectedSection == SettingsSection && Settings is { IsLoaded: false } s && s.LoadCommand.CanExecute(null))
            s.LoadCommand.Execute(null);
        if (SelectedSection == CopySection) Copy.Shown();
        if (SelectedSection == PhotosSection) Photos.Shown();
    }

    /// <summary>
    /// The live connection loop starts, unless the window is in the notification area (<see cref="Resume"/> starts it then). Its
    /// Windows queue is looked up either way: a printer started hidden (with Windows) would otherwise be taken as having one, never
    /// offering Set up nor routing straight to the printer, until the app started again.
    /// </summary>
    public void Start()
    {
        if (_loop is not null) return;
        if (_pc.HasWindowsQueues && IsNetworkPrinter) _ = RefreshQueueAsync();
        if (_suspended) return;
        _loop = new CancellationTokenSource();
        _ = Run(_loop.Token, reuse: false);
    }

    /// <summary>Each status read (or failure to reach the printer): the tray's alerts (Tray/TrayController) follow these.</summary>
    public event Action<PrinterSnapshot>? Observed;

    private readonly Printing.IJobQueueReader _jobQueue;

    /// <summary>This printer's Windows queue as job alerts read it (Tray/TrayController); null when it has none. Throws when it can't be read.</summary>
    public Task<JobQueueState?> ReadJobQueueAsync() => IsScannerOnly ? Task.FromResult<JobQueueState?>(null) : _jobQueue.ReadAsync();

    /// <summary>The address Report a problem can record this printer at; null: it has none (a scanner, a queue only Windows can read).</summary>
    public string? RecordHost => IsScannerOnly ? null : Host ?? (WindowsQueue is { } q ? QueueKinds.SnmpAddress(q) : null);

    /// <summary>Report a problem's recording of this printer: as <c>inkvoltprint record</c>, through this PC's environment (the demo's: made-up printers).</summary>
    public Task<Core.Recording.ReportRecordingDone> RecordForReportAsync(CancellationToken ct)
    {
        var options = new Core.Recording.RecordOptions
        {
            Transport = _pc.DeviceTransport(), Snmp = _pc.Snmp, EsclHint = EsclRoot, IppHint = IppUri, WebHint = WebRoot,
            Login = SnmpLoginNow(),
        };
        return Core.Recording.ReportRecording.RunAsync(RecordHost ?? throw new InvalidOperationException("This printer has no address to record."), _pc.RecordingsFolder, options, DateTime.Now, ct);
    }

    /// <summary>Another app may be opened for the user (the folder a recording went to); not on the made-up PC.</summary>
    public bool OpensOtherApps => _pc.OpensOtherApps;

    /// <summary>The last of those reads, for a listener that comes later.</summary>
    public PrinterSnapshot? LastSnapshot { get; private set; }

    private void Observe(PrinterSnapshot snap)
    {
        LastSnapshot = snap;
        Observed?.Invoke(snap);
    }

    private bool _suspended, _reprobe;

    /// <summary>
    /// The window went to the notification area: stop the live connection loop (LEDM event feed, IPP refresh every 30 s,
    /// retries every 20 s). The tray then reads this printer now and then with <see cref="CheckOnceAsync"/>. The connection
    /// object stays (no request is made on it while idle), so unsaved scans and a scan in progress keep theirs.
    /// </summary>
    public void Suspend()
    {
        _suspended = true;
        _loop?.Cancel();
        _loop = null;
        _monitor?.AskIdentityFirst(); // between two checks (minutes apart) another device may take the address
        Jobs.SetVisible(false);
    }

    /// <summary>The window is back: the live loop again, on the same connection unless it was lost or the address changed.</summary>
    public void Resume()
    {
        if (!_suspended) return;
        _suspended = false;
        if (_loop is not null) return;
        _loop = new CancellationTokenSource();
        _ = Run(_loop.Token, reuse: !_reprobe); // the monitor asks a reused connection who it is first: time passed
        _reprobe = false;
        UpdateJobsVisibility();
    }

    /// <summary>One read while suspended (the tray's low-frequency check): connects first when needed. True when it answered.</summary>
    public async Task<bool> CheckOnceAsync(CancellationToken ct)
    {
        try
        {
            if (IsScannerOnly) return IsOnline; // nothing to read: a scanner has no status over WIA
            if (IsQueuePrinter)
            {
                await ReadQueueAsync(ct);
                return IsOnline;
            }
            if (_monitor is null) return false;
            var reconnect = _reprobe;
            _reprobe = false;
            // The session asks who answers before reading (another device may have taken the address since the last check).
            return await _monitor.CheckAsync(reconnect, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Write($"[{Name}] check failed: {ex.Message}");
            SetOffline();
            return false;
        }
    }

    public void ApplyDiscovery(DiscoveredPrinter d)
    {
        PrintEndpointId = d.PrintEndpointId;
        _ = Routing.DiscoveredAsync(d.QueueInstalled, pairs: d.PrintEndpointId is not null);
        ScanEndpointId = d.ScanEndpointId;
        ScannerInstalled = d.ScannerInstalled;
        Model ??= d.Model;
        _ = AnnouncedAsync(d);
    }

    /// <summary>
    /// mDNS announces the printer: at its address its hints are taken (and it's asked at once when offline); at another address
    /// it reconnects there when its monitor finds that's this printer (<see cref="PrinterMonitor.AnnouncedAsync"/>; the old address
    /// still identifies its Windows queue's port). Done at once, without waiting, when it's at its own address.
    /// </summary>
    private async Task AnnouncedAsync(DiscoveredPrinter d)
    {
        if (_monitor is not null && await _monitor.AnnouncedAsync(d.Host, d.EsclRoot, d.IppUri, d.Model, web: d.WebRoot)) Restart();
    }

    /// <summary>
    /// This printer's Windows queue: the one whose device container is the printer (discovered/paired queues), or
    /// the queue Inkvolt Print created by address (Windows doesn't promise those share the printer's container id).
    /// </summary>
    public Task<string?> FindQueueAsync() => _pc.FindQueueAsync(Uuid, Host, WindowsQueue, _state); // none on the demo's made-up PC

    /// <summary>Looks for an installed Windows queue for this printer.</summary>
    public async Task RefreshQueueAsync()
    {
        bool found;
        try
        {
            found = await FindQueueAsync() is not null;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[{Name}] queue lookup failed: {ex.Message}");
            return;
        }
        _ = Routing.QueueLookedUpAsync(found); // told at once; the route is decided after (its failures are its own)
        OnPropertyChanged(nameof(SetupNeedsAdmin));
        OnPropertyChanged(nameof(SetupInSettings));
    }

    /// <summary>After sending the user to Settings: notice the new queue when it appears (checks for ten minutes).</summary>
    private async Task WatchForQueueAsync(CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < 120 && !Routing.HasQueue; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                await RefreshQueueAsync();
            }
            if (Routing.HasQueue) SetupMessage = Strings.Printer_ReadyToPrint; // the tabs heard the routing change
        }
        catch (OperationCanceledException) { }
    }

    private void Restart()
    {
        if (_suspended)
        {
            _reprobe = true; // the next check (or Resume) connects again, at the new address
            return;
        }
        _loop?.Cancel();
        _loop = null;
        Start();
    }

    /// <param name="reuse">The connection is still good (the window came back): a network printer online is watched again without probing.</param>
    private Task Run(CancellationToken ct, bool reuse) =>
        IsScannerOnly ? RunScannerAsync(ct) : IsQueuePrinter ? RunQueueAsync(ct) : _monitor?.RunAsync(ct, reuse) ?? Task.CompletedTask;

    private static readonly TimeSpan QueueRefresh = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The window minimized: nobody sees the card, and a network printer's own loop reads every 30 s anyway; the alerts and the
    /// notification area's icon still follow at this pace. Read again within <see cref="QueueRefresh"/> of the window coming back.
    /// </summary>
    private static readonly TimeSpan MinimizedQueueRefresh = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A queue printer's loop: the spooler is local and cheap to ask, so its status is read every few seconds (its supplies too,
    /// over SNMP when the queue's port has an address), less often while the window is minimized.
    /// </summary>
    private async Task RunQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ReadQueueAsync(ct);
                var read = DateTime.UtcNow;
                do await Task.Delay(QueueRefresh, ct);
                while (System.Windows.Application.Current?.MainWindow?.WindowState == System.Windows.WindowState.Minimized
                       && DateTime.UtcNow - read < MinimizedQueueRefresh);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Write($"[{Name}] queue status: {ex.Message}");
                try { await Task.Delay(RetryDelay, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Windows no longer has this printer's queue (removed, or renamed): the queues are read again at once.</summary>
    public event Action? QueueMissing;

    private async Task ReadQueueAsync(CancellationToken ct)
    {
        var read = await _queueSource!.ReadAsync(ct);
        if (read is null)
        {
            SetOffline(Strings.Printer_NotFoundInWindows, Strings.Printer_NotFoundInWindowsDetail);
            QueueMissing?.Invoke();
            return;
        }
        ShowSupplies(read.Supplies, null);
        OnPropertyChanged(nameof(StatusSourceNote)); // SNMP may have started or stopped answering
        if (read.Offline)
        {
            SetOffline(read.Status.Message, read.Status.Detail ?? "");
            return;
        }
        IsConnecting = false;
        IsOnline = true;
        _lastReading = DateTimeOffset.Now;
        StatusMessage = read.Status.Message;
        StatusDetail = read.Status.Detail;
        StatusPanel = PanelLine(read.Status.PanelNote);
        StatusSeverity = read.Status.Severity;
        Sync(Alerts, read.Status.Alerts);
        OnPropertyChanged(nameof(SuppliesNotReported));
        OnPropertyChanged(nameof(ListStatus));
        OnPropertyChanged(nameof(IsStale));
        OnPropertyChanged(nameof(StaleSuffix));
        Observe(new PrinterSnapshot(Uuid, Name, true, read.Status, read.Supplies) { DaysLeft = _history?.DaysLeft, FirmwareChange = FirmwareNotice });
    }

    /// <summary>What the printer monitor tells, on the dispatcher (it runs there): shown, and bound to.</summary>
    private void OnMonitor(MonitorEvent e)
    {
        switch (e)
        {
            case MonitorEvent.Changed changed:
                Show(changed.View);
                break;
            case MonitorEvent.Connected connected:
                if (connected.Upgraded) SnmpDeviceChanged(); // not an SNMP-only printer any more
                Attach(connected.Connection);
                break;
            case MonitorEvent.Read read:
                ShowReading(read.Reading);
                break;
            case MonitorEvent.Elsewhere:
                LetGo();
                break;
            case MonitorEvent.Observed observed:
                // Days left come from the supply history, which the read before this just went into.
                Observe(observed.Snapshot.Reachable ? observed.Snapshot with { DaysLeft = _history?.DaysLeft } : observed.Snapshot);
                break;
            case MonitorEvent.Moved moved:
                if (!_previousHosts.Contains(moved.From, StringComparer.OrdinalIgnoreCase)) _previousHosts.Add(moved.From);
                OnPropertyChanged(nameof(Host));
                OnPropertyChanged(nameof(Where));
                break;
        }
    }

    /// <summary>The monitor's view of the printer on the status card.</summary>
    private void Show(PrinterView v)
    {
        IsElsewhere = v.IsElsewhere;
        IsRefused = v.IsRefused;
        IsConnecting = v.IsConnecting;
        IsOnline = v.IsOnline;
        StatusMessage = v.StatusMessage;
        StatusDetail = v.StatusDetail;
        StatusPanel = PanelLine(v.StatusPanel);
        StatusSeverity = v.Severity;
        Sync(Alerts, v.Alerts);
        FirmwareNotice = v.FirmwareNotice;
        OnPropertyChanged(nameof(ListStatus));
        OnPropertyChanged(nameof(IsStale));
        OnPropertyChanged(nameof(StaleSuffix));
        if (!v.IsOnline) Maintenance.Update(false, null);
    }

    /// <summary>The device a printer may answer to: its id, or a UUID the user accepted for it ("This is my printer").</summary>
    public bool IsKnownAs(string uuid) =>
        string.Equals(uuid, Uuid, StringComparison.OrdinalIgnoreCase) || _state.GetAcceptedUuids(Uuid).Contains(uuid, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Another device answers at the printer's address. The session has closed its connection and the printer's own, and the
    /// scanner, copy, settings and maintenance let go of them, so nothing (a jump-list preset scan included) reaches that
    /// device; scanned pages stay. The card says so (the monitor's view) and offers Fix it… and "This is my printer".
    /// </summary>
    private void LetGo()
    {
        var blocked = Strings.Printer_ElsewhereBlocked;
        Scan?.Detach(blocked);
        Copy.Detach(blocked);
        Settings = null;
        _ = UseButtonPrinterAsync(null); // nothing goes to that device: not even taking this PC off a panel
    }

    /// <summary>The scan button looks for HP's Scan to Computer on this connection (reads only; it adds this PC only when turned on).</summary>
    private async Task UseButtonPrinterAsync(PrinterConnection? conn)
    {
        try
        {
            await ScanButton.Button.UsePrinterAsync(conn);
        }
        catch (Exception ex) // fire and forget: never unobserved
        {
            Log.Write($"[{Name}] Scan button not bound: {ex.Message}");
        }
    }

    /// <summary>The scan button hears this Windows scanner's buttons (null: none).</summary>
    private async Task UseButtonDriverAsync(IWiaSystem? system, WiaScanner? scanner)
    {
        try
        {
            await ScanButton.Button.UseDriverAsync(scanner is null ? null : system, scanner?.Device.Id, scanner?.Info.Buttons);
        }
        catch (Exception ex) // fire and forget: never unobserved
        {
            Log.Write($"[{Name}] Scanner's button not bound: {ex.Message}");
        }
    }

    /// <summary>
    /// Scanner sharing (roadmap 3.1): the Scan tab's card for this entry's Windows scanner; null until the app hands over the share
    /// (<see cref="UseShare"/>, when the entry is listed).
    /// </summary>
    public ScannerShareViewModel? Sharing { get; private set; }

    private Core.Sharing.ScannerShare? _share;

    /// <summary>"Share with phones" (roadmap 4.10): the Print tab's card for this entry's Windows queue; null until the app hands over the share.</summary>
    public PrinterShareViewModel? PrinterSharing { get; private set; }

    /// <summary>The app's printer sharing: this entry's card shows it for its Windows queue.</summary>
    public void UsePrinterShare(Core.Sharing.PrinterShare share)
    {
        if (PrinterSharing is not null) return;
        PrinterSharing = new PrinterShareViewModel(share, () => WindowsQueue, line => Log.Write($"[{Name}] {line}"));
        OnPropertyChanged(nameof(PrinterSharing));
    }

    /// <summary>The app's one scanner share: this entry's card shows it, and the share gets this entry's scanner when it connects.</summary>
    public void UseShare(Core.Sharing.ScannerShare share)
    {
        if (_share is not null) return;
        _share = share;
        Sharing = new ScannerShareViewModel(share, () => _wia, () => _wiaDevice ?? ScannerDevice, line => Log.Write($"[{Name}] {line}"));
        OnPropertyChanged(nameof(Sharing));
        if (_wia is { } connected) _ = OfferToShareAsync(connected.Device.Id, connected);
    }

    /// <summary>Every Windows scanner this entry is known by (connected or not): a share of one stops when the entry is forgotten.</summary>
    public IEnumerable<string?> WindowsScannerIds => [_wia?.Device.Id, _wiaDevice?.Id, ScannerDevice?.Id];

    /// <summary>The share gets this entry's Windows scanner (null: it's gone); only the shared one starts or stops anything.</summary>
    private async Task OfferToShareAsync(string deviceId, WiaScanner? scanner)
    {
        Sharing?.Refresh();
        if (_share is not { } share) return;
        try
        {
            await share.OfferAsync(deviceId, scanner);
        }
        catch (Exception ex) // fire and forget: never unobserved
        {
            Log.Write($"[{Name}] Scanner sharing not updated: {ex.Message}");
        }
    }

    /// <summary>"This is my printer": the device at the address is accepted as this printer from now on (its UUIDs remembered).</summary>
    [RelayCommand]
    private void AcceptDevice()
    {
        if (_monitor is not { CanAcceptDevice: true } monitor) return;
        if (!Prompt.Ask(string.Format(Strings.Printer_AcceptDeviceQuestion, Host, Name), Strings.Printer_ThisIsMyPrinter))
            return;
        var snmp = SnmpDevice;
        monitor.AcceptDevice();
        if (!Equals(snmp, SnmpDevice)) SnmpDeviceChanged();
        Restart();
    }

    /// <summary>Binds the overview, scanner, settings and maintenance to the session's new connection (it closed the one before).</summary>
    private void Attach(PrinterConnection conn)
    {
        var p = conn.Probe;
        if (p.Product?.MakeAndModel is { } mm) Name = mm;
        Model = p.Model ?? Model;
        Brand = p.Brand;
        IsNonHp = !p.HasHpInterfaces;
        IsCdm = !p.HasHpInterfaces && p.Cdm is not null;
        IsSnmp = p.Snmp is not null;
        _webPage = p.WebPage;
        Sync(About, new InfoRow?[]
        {
            new(Strings.Printer_AboutModel, p.Model ?? Model ?? Name),
            new(Strings.Printer_AboutIpAddress, Host ?? "—"),
            p.Location is { } where ? new(Strings.Printer_AboutLocation, where) : null,
            p.SerialNumber is { } sn ? new(Strings.Printer_AboutSerialNumber, sn) : null,
            p.Product?.ProductNumber is { } pn ? new(Strings.Printer_AboutProductNumber, pn) : null,
            p.Firmware is { } fw ? new(Strings.Printer_AboutFirmware, fw.Display) : null,
            new(Strings.Printer_AboutConnectedVia, string.Join(", ", p.Interfaces)),
        }.OfType<InfoRow>().ToList());
        _ = RefreshReadinessAsync(); // Windows' new driver (roadmap 4.5): what this connection answers
        if (Image is null && _pc.ImageCache is { } cache) _ = LoadImageAsync(conn, cache);
        _ = Routing.DecideAsync(); // the connection may take jobs straight now, or no longer
        _ = Maintenance.AttachAsync(conn); // reads only: what the printer offers

        BindScanner();
        _ = FindPrinterCopyAsync(conn);
        _ = UseButtonPrinterAsync(conn);
        if (conn.Probe.HasHpInterfaces) // settings are LEDM's
        {
            if (Settings is null) Settings = new SettingsViewModel(conn, Uuid, Name, _state, _pc.Passwords, _pc.Browser is null ? null : OpenWebPage);
            else Settings.Rebind(conn);
        }
        // A saved password is only attached once this printer's certificate is pinned. Without a pin (older
        // version, reset state) the first save asks for it instead, and that handshake pins the certificate.
        if (_pc.Passwords.Get(Uuid) is { } pw && _state.GetCertificatePin(Uuid) is not null)
            conn.Http.SetCredentials("admin", pw);

        _remember(this);
    }

    /// <summary>
    /// The Copy tab learns whether the printer copies by itself (HP LEDM copy settings; reads only), for this connection. A
    /// check that fails lets go of the copier found on an earlier connection, so a copy never goes through a closed one.
    /// </summary>
    private async Task FindPrinterCopyAsync(PrinterConnection conn)
    {
        Core.Ledm.PrinterCopier? copier = null;
        try
        {
            copier = await Core.Ledm.PrinterCopier.DetectAsync(conn);
        }
        catch (Exception ex) // fire and forget: never unobserved
        {
            Log.Write($"[{Name}] Printer copy not checked: {ex.Message}");
        }
        if (_monitor?.Connection == conn) Copy.AttachPrinterCopy(copier);
    }

    /// <summary>
    /// The Scan and Copy tabs get this printer's scanner: eSCL when the connection has it, else the Windows (WIA) scanner that
    /// belongs to it. A scanner offering neither glass nor feeder (only a camera, say) has nothing Inkvolt Print can scan from.
    /// The Scan tab is rebound rather than replaced, so scanned-but-unsaved pages survive a reconnect; it's made anew only when
    /// the kind of scanner changes and nothing is left unsaved.
    /// </summary>
    private void BindScanner()
    {
        IScanner? scanner = null;
        ScannerCapabilities? caps = null;
        if (_monitor?.Connection is { Scanner: { } escl, Probe.Scanner: { } offered } && offered.Sources.Any()) (scanner, caps) = (escl, offered);
        else if (_wia is { } wia && wia.Capabilities.Sources.Any()) (scanner, caps) = (wia, wia.Capabilities);
        if (IsNetworkPrinter || scanner is not null) Copy.Attach(scanner, caps);
        else Copy.HasScanner = false;
        OnPropertyChanged(nameof(StatusSourceNote));
        if (scanner is null || caps is null)
        {
            Scan?.Detach(Strings.Printer_ScannerNotConnected);
            return;
        }
        if (Scan is null || (Scan.ViaWindows != (scanner is WiaScanner) && !Scan.HasUnsavedPages))
            Scan = new ScanViewModel(scanner, caps, _state, _presets, Name, PrintTargetAsync, _pc) { ShowRecent = () => Prompt.ShowRecentScans?.Invoke(RecentScans()) };
        else Scan.Rebind(scanner);
    }

    /// <summary>The recent scans (roadmap 4.15), whose Print goes to this printer's Print a PDF, Batch or Print photos.</summary>
    public RecentScansViewModel RecentScans() => new(_state, _pc.OpensOtherApps, CanPrint ? PrintRecentAsync : null);

    /// <summary>A recent scan printed here: one PDF in Print a PDF, several in Batch, pictures in Print photos.</summary>
    private Task PrintRecentAsync(Core.History.RecentScan scan) =>
        scan.IsPdf ? scan.Files.Count == 1 ? OpenPdfAsync(scan.Files[0]) : OpenBatchAsync(scan.Files) : OpenPhotosAsync(scan.Files);

    /// <summary>
    /// The WIA scanner that belongs to this entry now (null: none). Connecting reads what it offers, in the background; one that
    /// doesn't answer (off, unplugged) is tried again the next time this is called. A scanner on its own gets its status from it.
    /// </summary>
    public async Task UseWiaScannerAsync(WiaDeviceInfo? device, IWiaSystem system)
    {
        if (device is null)
        {
            if (_wiaDevice is not { } gone) return;
            _wiaDevice = null;
            _wia = null;
            BindScanner();
            _ = UseButtonDriverAsync(null, null);
            _ = OfferToShareAsync(gone.Id, null);
            return;
        }
        if (device.IsTwain32Only)
        {
            // Named, never opened: a 32-bit TWAIN driver can't load in this 64-bit app (roadmap 2.5). A printer handed one (WiaMatch
            // keeps them on their own) lets go of any scanner it had and scans as it would without one.
            if (!IsScannerOnly)
            {
                await UseWiaScannerAsync(null, system);
                return;
            }
            IsConnecting = false;
            IsOnline = false;
            StatusSeverity = Severity.Info;
            StatusMessage = Strings.Printer_ScannerDriver32Bit;
            StatusDetail = WiaErrors.Message(WiaErrors.Only32Bit, false);
            return;
        }
        if (_wiaConnecting || (_wia is not null && string.Equals(_wia.Device.Id, device.Id, StringComparison.OrdinalIgnoreCase))) return;
        // Another scanner than before (A, now B): the share is told A is gone, so it never serves A's scanner object again.
        if (_wiaDevice is { } before && !string.Equals(before.Id, device.Id, StringComparison.OrdinalIgnoreCase)) _ = OfferToShareAsync(before.Id, null);
        _wiaDevice = device;
        if (About.Count > 0) _ = RefreshReadinessAsync(); // a scanner only its Windows driver reaches
        _wiaConnecting = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var scanner = await WiaScanner.OpenAsync(system, device, timeout.Token);
            if (!string.Equals(_wiaDevice?.Id, device.Id, StringComparison.OrdinalIgnoreCase)) return; // let go meanwhile
            _wia = scanner;
            BindScanner();
            _ = UseButtonDriverAsync(system, scanner);
            _ = OfferToShareAsync(device.Id, scanner);
            if (IsScannerOnly)
            {
                IsConnecting = false;
                IsOnline = true;
                StatusSeverity = Severity.Info;
                StatusMessage = Strings.Printer_ReadyToScan;
                StatusDetail = null;
                _lastReading = DateTimeOffset.Now;
            }
        }
        catch (Exception ex) // any failure: this runs unobserved (fire and forget), and must not leave the scanner "connecting"
        {
            Log.Write($"[{Name}] Windows scanner not connected: {ex.Message}");
            if (IsScannerOnly)
            {
                // Not SetOffline: a scanner that's off isn't a printer problem to alert about from the notification area.
                IsConnecting = false;
                IsOnline = false;
                StatusSeverity = Severity.Info;
                StatusMessage = Strings.Printer_ScannerNotAnswering;
                StatusDetail = string.Format(Strings.Printer_ScannerRetries,
                    ex is OperationCanceledException ? Strings.Printer_ScannerNoAnswerInTime : WiaErrors.Message(WiaErrors.From(ex).Code, false));
            }
        }
        finally
        {
            _wiaConnecting = false;
        }
    }

    private static readonly TimeSpan ScannerRetry = TimeSpan.FromSeconds(30);

    /// <summary>A scanner on its own: connect, and again every 30 s while it doesn't answer.</summary>
    private async Task RunScannerAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_wia is null) await UseWiaScannerAsync(ScannerDevice, _wiaSystem!);
                await Task.Delay(ScannerRetry, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>A read the monitor showed: its supplies (into the supply history first), counters and what maintenance may do.</summary>
    private void ShowReading(PrinterReading reading)
    {
        _lastReading = DateTimeOffset.Now;
        _pages = reading.Usage?.TotalImpressions ?? _pages;
        Maintenance.Update(true, reading.Status);

        // Supplies not read this time (null) stay as they were; they refresh on the next event.
        if (reading.Supplies is { } supplies) ShowSupplies(supplies, reading.Usage?.TotalImpressions);
        if (reading.Usage is { } u)
            Sync(Stats, new InfoRow?[]
            {
                u.TotalImpressions is { } t ? new($"{t:N0}", Strings.Printer_StatPagesPrinted) : null,
                u.DuplexSheets is { } d ? new($"{d:N0}", Strings.Printer_StatTwoSidedSheets) : null,
                u.ScanImages is { } sc ? new($"{sc:N0}", Strings.Printer_StatPagesScanned) : null,
                u.JamEvents is { } j ? new($"{j:N0}", Strings.Printer_StatPaperJams) : null,
            }.OfType<InfoRow>().ToList());
        OnPropertyChanged(nameof(IsStale));
        OnPropertyChanged(nameof(StaleSuffix));
    }

    /// <summary>The last firmware change while its notice shows on the status card (roadmap 1.5); the tray alerts it once.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FirmwareNoticeHint), nameof(FirmwareNoticeAction))]
    public partial FirmwareChange? FirmwareNotice { get; set; }

    /// <summary>Under the notice: why it matters, and where to act on it.</summary>
    public string? FirmwareNoticeHint => FirmwareNotice is null ? null
        : Settings is not null
            ? Strings.Printer_FirmwareHintHp
            : Strings.Printer_FirmwareHintOther;

    /// <summary>The notice's button: the Firmware card for an HP printer whose settings Inkvolt Print writes, else the web page.</summary>
    public string? FirmwareNoticeAction => FirmwareNotice is null ? null
        : Settings is not null ? Strings.Printer_FirmwareSettings
        : _pc.Browser is not null && Host is not null ? Strings.Printer_WebPage
        : null;

    partial void OnSettingsChanged(SettingsViewModel? oldValue, SettingsViewModel? newValue)
    {
        OnPropertyChanged(nameof(FirmwareNoticeHint));
        OnPropertyChanged(nameof(FirmwareNoticeAction));
    }

    [RelayCommand]
    private void DismissFirmwareNotice()
    {
        if (_monitor is { } monitor) monitor.DismissFirmwareNotice(); // kept as dismissed; the view says so
        else FirmwareNotice = null;
    }

    [RelayCommand]
    private void ActOnFirmwareNotice()
    {
        if (Settings is not null) SelectedSection = SettingsSection;
        else OpenWebPage();
    }

    private SupplyHistoryView? _history;
    private DateOnly _historyDay;

    /// <summary>The supply history's level chart on the supplies card (roadmap 1.1); nothing to draw until two days are kept.</summary>
    [ObservableProperty] public partial SupplyChartData? SupplyChart { get; set; }

    /// <summary>Why the chart isn't there yet ("fills in as days pass"); null when it draws or never will (no levels).</summary>
    [ObservableProperty] public partial string? SupplyChartNote { get; set; }

    /// <summary>
    /// A reading's supplies on the card, kept in the supply history first (one row a day per supply, under the data folder) so each
    /// supply's line and the chart include it. <paramref name="pages"/>: the printer's lifetime page count, when it gives one.
    /// </summary>
    private void ShowSupplies(IReadOnlyList<Consumable> supplies, int? pages)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var changed = _pc.History.Record(Uuid, supplies, pages, today);
        if (changed || _history is null || _historyDay != today)
        {
            _history = SupplyHistoryView.Of(_pc.History.Rows(Uuid), today);
            _historyDay = today;
            SupplyChart = _history.Chart.HasEnoughToDraw ? _history.Chart : null;
        }
        SupplyChartNote = _history.ChartNote(supplies);
        Sync(Supplies, supplies.Select(s => new SupplyViewModel(s) { HistoryLine = _history.LineFor(s) }).ToList());
        OnPropertyChanged(nameof(SuppliesTitle));
        OnPropertyChanged(nameof(SuppliesSource));
        OnPropertyChanged(nameof(SuppliesNotReported));
    }

    /// <summary>A queue printer (or a scanner) that couldn't be read: a network printer's monitor says so itself.</summary>
    private void SetOffline() => SetOffline(Core.CoreStrings.Monitor_CantReach,
        Host is null ? Core.CoreStrings.Monitor_CantReachDetail : string.Format(Core.CoreStrings.Monitor_CantReachDetailHost, Host));

    private void SetOffline(string message, string detail)
    {
        IsConnecting = false;
        IsOnline = false;
        IsRefused = false; // can't reach it: Fix it…, not SNMP access…
        StatusMessage = message;
        StatusDetail = detail;
        StatusPanel = null;
        StatusSeverity = Severity.Error;
        Alerts.Clear();
        OnPropertyChanged(nameof(ListStatus));
        Maintenance.Update(false, null);
        OnPropertyChanged(nameof(IsStale));
        OnPropertyChanged(nameof(StaleSuffix));
        Observe(new PrinterSnapshot(Uuid, Name, false, null, null));
    }

    /// <summary>The printer's own product photo (served by its web server), cached so it shows instantly next time.</summary>
    private async Task LoadImageAsync(PrinterConnection conn, string folder)
    {
        var cache = Path.Combine(folder, $"{PrinterId.FileName(Uuid)}.png");
        try
        {
            byte[]? bytes = File.Exists(cache) ? await File.ReadAllBytesAsync(cache) : null;
            if (bytes is null)
            {
                // IPP printer-icons first (any IPP Everywhere printer), then the paths HP printers serve.
                var urls = conn.Probe.Icons.Concat(new[] { "/ipp/images/printer-large.png", "/ipp/images/printer.png" }.Select(conn.Http.Http));
                foreach (var url in urls)
                    if ((bytes = await conn.Http.GetBytesOrNullAsync(url)) is not null) break;
                if (bytes is null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                await File.WriteAllBytesAsync(cache, bytes);
            }
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 256;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            Image = img;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[{Name}] no printer image: {ex.Message}"); // cosmetic only
        }
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        if (target.SequenceEqual(source)) return;
        target.Clear();
        foreach (var s in source) target.Add(s);
    }

    private bool CanSetUp() => !IsInstalling && Routing.CanSetUp;

    /// <summary>
    /// One click. Discovered printers: pairs the IPP endpoint (no prompt), then adds the Windows scanner in the
    /// background (only other apps need it; Inkvolt Print scans over eSCL). Printers added by address: creates an
    /// IPP Class Driver queue from the printer's IPP URL, which Windows only allows with one UAC prompt.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSetUp))]
    private async Task SetUpAsync()
    {
        if (SetupInSettings)
        {
            var url = Core.Discovery.PrinterAddress.UrlText(IppUrl); // an IPv6 zone written "%25" (AbsoluteUri drops it)
            try { System.Windows.Clipboard.SetText(url); }
            catch (Exception ex) { Trace.WriteLine($"[{Name}] clipboard: {ex.Message}"); } // the message shows the address too
            Shell.Open("ms-settings:printers");
            SetupMessage = string.Format(Strings.Printer_SetupInSettings, url);
            _watch?.Cancel();
            _watch = new CancellationTokenSource();
            _ = WatchForQueueAsync(_watch.Token);
            return;
        }
        IsInstalling = true;
        SetupMessage = SetupNeedsAdmin
            ? Strings.Printer_SettingUpAdmin
            : Strings.Printer_SettingUp;
        try
        {
            InstallResult print;
            if (PrintEndpointId is { } endpoint)
            {
                print = await QueueInstaller.InstallAsync(endpoint);
            }
            else
            {
                var queueName = IppQueueInstaller.SafeQueueName($"{Name} ({Host})");
                print = await IppQueueInstaller.InstallAsync(queueName, IppUrl);
                if (print.Outcome is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled)
                    _state.SetQueueName(Uuid, IppQueueInstaller.SafeQueueName(queueName));
            }

            if (print.Outcome is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled)
            {
                SetupMessage = Strings.Printer_ReadyToPrint;
                if (ScanEndpointId is { } scan && !ScannerInstalled)
                    _ = QueueInstaller.InstallAsync(scan, timeout: TimeSpan.FromSeconds(90)); // best effort
                _ = Routing.QueueSetUpAsync(made: true); // the banner goes at once; the route is decided after
            }
            else
            {
                SetupMessage = print.Message;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[{Name}] setup failed: {ex}");
            SetupMessage = Strings.Printer_SetupFailed; // the details are in the log
        }
        finally
        {
            IsInstalling = false;
        }
    }

    /// <summary>Removes and re-creates this printer's Windows queue (pairing). Returns null on success.</summary>
    public async Task<string?> ReinstallQueueAsync()
    {
        if (PrintEndpointId is not { } endpoint) return Strings.Printer_ReinstallNotDiscovered;
        // Removing the queue only to fail re-adding it would leave every app unable to print: only start when the
        // printer is awake and answering, and nothing is printing through Inkvolt Print.
        if (!IsOnline) return Strings.Printer_ReinstallNotReachable;
        if (Print.IsBusy) return Strings.Printer_ReinstallBusy;
        IsInstalling = true;
        Print.QueueBusy = Photos.QueueBusy = true; // no new jobs while the queue is being re-created
        try
        {
            if (!await QueueInstaller.UninstallAsync(endpoint)) return Strings.Printer_ReinstallNotRemoved;
            InstallResult result = new(InstallOutcome.Failed, "not attempted");
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3 + attempt * 5)); // let the spooler finish; give a sleeping printer time
                result = await QueueInstaller.InstallAsync(endpoint);
                if (result.Outcome is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled) break;
            }
            var made = result.Outcome is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled;
            _ = Routing.QueueSetUpAsync(made); // told at once, without holding the queue busy for the decision
            return made ? null : string.Format(Strings.Printer_ReinstallFailed, result.Message);
        }
        catch (Exception ex)
        {
            Log.Write($"[{Name}] reinstall failed: {ex}");
            return ex.Message;
        }
        finally
        {
            IsInstalling = false;
            Print.QueueBusy = Photos.QueueBusy = false;
        }
    }

    [RelayCommand]
    private void OpenWebPage()
    {
        if (Host is not null)
            _pc.Browser?.Invoke(_webPage?.AbsoluteUri ?? (WebRoot is { } web ? new UriBuilder(web) { Host = Host }.Uri.AbsoluteUri : $"https://{Host}/"));
    }

    [RelayCommand]
    private void OpenPrintQueue() => Shell.Open("ms-settings:printers");

    [RelayCommand]
    private void Reconnect() => Restart();

    [RelayCommand]
    private void GoToScan() => SelectedSection = ScanSection;

    /// <summary>A preset button on the Overview's scan card (or Ctrl+1…9, or the jump list): run it on the Scan tab.</summary>
    [RelayCommand]
    public async Task RunPresetAsync(ScanPreset? preset)
    {
        if (Scan is not { } scan || preset is null) return;
        if (IsElsewhere)
        {
            Prompt.Tell(string.Format(Strings.Printer_PresetElsewhere, Name, preset.Name));
            return;
        }
        SelectedSection = ScanSection;
        if (scan.RunPresetCommand.CanExecute(preset)) await scan.RunPresetCommand.ExecuteAsync(preset);
    }

    [RelayCommand]
    private void GoToPrint() => SelectedSection = PrintSection;

    /// <summary>Print › Batch (the command palette).</summary>
    public void GoToBatch()
    {
        SelectedSection = PrintSection;
        Print.ShowBatch = true;
    }

    /// <summary>Drag-and-drop / "Open with": jump to Print and load the file.</summary>
    public Task OpenPdfAsync(string path)
    {
        SelectedSection = PrintSection;
        Print.ShowBatch = false;
        return Print.OpenAsync(path);
    }

    /// <summary>Print › Batch, with what was dropped on it (a folder, several PDFs).</summary>
    public Task OpenBatchAsync(IReadOnlyList<string> paths)
    {
        SelectedSection = PrintSection;
        Print.ShowBatch = true;
        return Print.Batch!.AddAsync(paths);
    }

    /// <summary>Drag-and-drop / "Open with" for pictures: jump to Photos and add them.</summary>
    public Task OpenPhotosAsync(IReadOnlyList<string> paths)
    {
        SelectedSection = PhotosSection;
        return Photos.AddAsync(paths);
    }

    [RelayCommand]
    private void GoToPhotos() => SelectedSection = PhotosSection;

    /// <summary>Print the clipboard (roadmap 4.13; the palette): to the Print tab, which sends it where it prints.</summary>
    public async Task PrintClipboardAsync()
    {
        SelectedSection = PrintSection;
        if (Print.PrintClipboardCommand.CanExecute(null)) await Print.PrintClipboardCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Stops everything. This PC comes off the printer's panel first (<see cref="Closing"/>, within <see cref="CloseLimit"/>), so the
    /// printer's connection is let go only after that.
    /// </summary>
    public void Dispose()
    {
        Print.Batch?.Stopped();
        Jobs.SetVisible(false);
        _loop?.Cancel();
        _loop = null;
        _watch?.Cancel();
        _watch = null;
        Fixer.CloseCommand.Execute(null);
        ScanButton.Dispose();
        Sharing?.Dispose();
        PrinterSharing?.Dispose();
        // The entry goes (its scanner unplugged, or forgotten): a share of its scanner stops listening until it's back. At exit the
        // share has closed first, and this does nothing.
        if (_wia is { } scanner) _ = OfferToShareAsync(scanner.Device.Id, null);
        var limit = new CancellationTokenSource(CloseLimit);
        Closing = ScanButton.Button.CloseAsync(limit.Token); // at once when there's nothing to take off (its awaits don't need this thread)
        var monitor = _monitor;
        if (Closing.IsCompleted)
        {
            limit.Dispose();
            monitor?.Dispose();
            return;
        }
        var ui = System.Windows.Application.Current?.Dispatcher;
        _ = Closing.ContinueWith(_ =>
        {
            limit.Dispose();
            if (ui is null) monitor?.Dispose();
            else ui.InvokeAsync(() => monitor?.Dispose()); // the monitor is used from the dispatcher only
        }, TaskScheduler.Default);
    }

    /// <summary>Certificate fingerprint remembered per printer UUID in the app state.</summary>
    private sealed class PinStore(AppState state, string uuid) : ICertificatePin
    {
        public string? Get(int port) => state.GetCertificatePin(uuid, port);
        public string SetIfAbsent(int port, string sha256Hex) => state.SetCertificatePinIfAbsent(uuid, port, sha256Hex);
    }
}

public sealed record InfoRow(string Label, string Value);

public sealed record SupplyViewModel(Consumable Supply)
{
    /// <summary>"About 100 pages left", or the state when no estimate is available; null for a waste box with room left.</summary>
    public string? Headline => Supply.State switch
    {
        "missing" => Strings.Printer_SupplyMissingInstall,
        "full" => Strings.Printer_SupplyReplaceNow,
        "almostFull" => Strings.Printer_SupplyReplaceSoon,
        "out" => Strings.Printer_SupplyEmptyReplace,
        _ when Supply.IsWaste => null,
        _ when Supply.EstimatedPagesRemaining is { } pages => string.Format(Strings.Printer_SupplyPagesLeft, pages),
        _ when Supply.IsLow => Strings.Printer_SupplyRunningLow,
        _ => Strings.Printer_SupplyOk,
    };

    /// <summary>From the supply history: days left and pages on this cartridge, or why there's no estimate yet; null: nothing to say.</summary>
    public string? HistoryLine { get; init; }

    /// <summary>"Replacement: HP 136A  ·  W1360A  ·  Rated for about 1,150 pages": what to buy and what a full one gives, as known.</summary>
    public string? Cartridge => string.Join("  ·  ", new[]
    {
        string.Join("  ·  ", new[]
        {
            Supply.SelectibilityNumber is { } sel ? $"HP {sel}" : null, // LEDM (HP) only
            Supply.ProductNumber,
        }.Where(s => s is not null)) is { Length: > 0 } c ? string.Format(Strings.Printer_SupplyReplacement, c) : null,
        Supply.PageYield is { } pages && !Supply.IsWaste ? string.Format(Strings.Printer_SupplyYield, pages) : null,
    }.Where(s => s is not null)) is { Length: > 0 } line ? line : null;

    public string Level => Supply.State is "out" or "full" or "missing" ? "empty" : IsLow ? "low" : "ok";

    public string Name => Supply.Name;
    public double Percent => Supply.PercentRemaining ?? 0;

    /// <summary>A percentage to show (and a bar). Waste boxes and unknown levels have none.</summary>
    public bool HasPercent => Supply.PercentRemaining is not null;

    /// <summary>The big figure: "45%", or for supplies without a level their state ("OK", "Almost full", "Full", "—").</summary>
    public string PercentText => Supply.PercentRemaining is { } p ? $"{p}%" : Supply.State switch
    {
        "full" => Strings.Printer_SupplyFull,
        "almostFull" => Strings.Printer_SupplyAlmostFull,
        "out" => Strings.Printer_SupplyEmpty,
        "missing" => Strings.Printer_SupplyMissing,
        "ok" => Strings.Printer_SupplyOk,
        _ => "—",
    };

    public bool IsLow => Supply.IsLow;

    /// <summary>K, C, M, Y or #RRGGBB for the color swatch; null when the supply has no color (a waste box).</summary>
    public string? ColorCode => Supply.ColorCode;

    /// <summary>For screen readers: "Cyan ink, 55%, OK" or "Maintenance box, OK".</summary>
    public string AccessibleText => string.Join(", ", new[] { Name, PercentText, Headline is { } h && h != PercentText ? h : null, HistoryLine }.OfType<string>());
}
