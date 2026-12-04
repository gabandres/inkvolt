import AppKit
import Observation
import PrintCore
import PrintMac
import Synchronization
import SystemConfiguration

/// The app: the printer list (network printers, and queue printers from macOS's CUPS queues), discovery, Local Network
/// access, and the menu bar's alerts. One per process, made at launch
/// (`shared`) whether or not a window ever shows. Its environment (this Mac's, or demo mode's made-up one) is chosen once.
@MainActor @Observable
final class AppModel {
    static let shared = AppModel(demo: CommandLine.arguments.contains("--demo"))

    /// "Try the Demo": the made-up printers in a window of their own, in this process (a sandboxed app can't pass
    /// arguments to a second copy of itself). The app itself when it was started with `--demo`.
    static let demo: AppModel = shared.isDemo ? shared : AppModel(demo: true)

    /// How long the first Bonjour sweep counts as "searching" (the empty list says so rather than "no printers").
    static let firstSweep: Duration = .seconds(30)

    /// How often macOS's queues are read (cupsd answers over its socket in a moment).
    static let queueRefresh: Duration = .seconds(10)

    /// `--demo`: made-up printers from the bundled fixtures; nothing reaches the network, nothing is saved.
    let isDemo: Bool
    @ObservationIgnored let store: StateStore
    /// The supply history (roadmap 1.1): one file per printer in `history` beside the state file; in memory in demo mode,
    /// where each printer's first reading makes up its year.
    @ObservationIgnored let history: SupplyHistoryStore
    @ObservationIgnored let signal: LocalNetworkSignal
    @ObservationIgnored private let transport: HttpTransportFactory
    @ObservationIgnored private let snmp: any SnmpTransport
    /// Each printer's SNMP login (roadmap 3.2): the Keychain, or (demo mode) memory. Never in the state file.
    @ObservationIgnored let snmpLogins: any SnmpLogins
    /// The network a recording goes through (roadmap 1.2): this Mac's, each reply bounded as every read is (32 MB, a scanned
    /// page 1 GB) and no certificate pin (it only reads); demo mode's made-up printers.
    @ObservationIgnored let recordingTransport: @Sendable () -> any HttpTransport
    @ObservationIgnored private var tracker: AlertTracker
    /// The menu bar item and its alerts, as the user set them.
    private(set) var settings: AlertSettings
    /// The main window is on screen: printers are watched live; closed, they're checked now and then.
    @ObservationIgnored private(set) var windowOpen = true
    @ObservationIgnored private let conditions = PollingConditions()
    /// `windowOpen` for the queue notices' thread, which reads it at each pull.
    @ObservationIgnored private let windowShown = WindowShown()
    @ObservationIgnored let queues: any PrintQueues
    /// The offline fixer's network checks and its queue repairs (this Mac's, or demo mode's made-up ones).
    @ObservationIgnored let offlineProbes: any OfflineProbes
    @ObservationIgnored let queueControl: any QueueControl
    /// "Set up in macOS": creates a CUPS queue (this Mac's cupsd, or demo mode's made-up one).
    @ObservationIgnored let queueSetup: any QueueSetupControl
    @ObservationIgnored private var readingQueues: Task<Void, Never>?
    /// Queue change notices (Windows' spooler notices): CUPS's printer-added, -deleted and -modified events, or macOS's
    /// queue list polled only while the window shows (`QueueNoticePolling`), a burst read as one (`QueueChangeNotices`, as
    /// Windows waits: 750 ms quiet, 3 s at most). Nil in demo mode.
    @ObservationIgnored private var queueNotices: (cups: CupsQueueNotices, burst: QueueChangeNotices)?
    /// What the report says of them: CUPS's subscription taken, refused (the 10 s read alone), or nil in demo mode.
    var queueNoticesState: CupsQueueNotices.Subscription? { queueNotices?.cups.subscription }
    /// Polling: the queues the last read of the list found (the report).
    var queueNoticesListed: Int? { queueNotices?.cups.listedQueues }
    /// How many times the notices asked cupsd (the report's `--window-closed`).
    var queueNoticesAsked: Int? { queueNotices?.cups.asked }
    /// Discovery's first sweep is over: network queues may be listed (a printer it finds would take their place).
    @ObservationIgnored private var sweepDone = false
    /// A queue printer selected last time, selected again once it's listed.
    @ObservationIgnored private var wantedQueue: String?
    /// Scanned pages not saved yet, kept for after a crash (none in demo mode).
    @ObservationIgnored private(set) lazy var scanStore: ScanRecoveryStore? = isDemo ? nil : try? ScanRecoveryStore.start(Self.scansFolder.path)
    /// The scan presets (one-click scans), the built-in ones until the user changes them.
    private(set) var presets: [ScanPreset] = []
    /// Scans a run that didn't end cleanly left behind, offered on their printer's Scan tab.
    var leftOverScans: [LeftOverScan] = []
    /// A screen the selected printer's pane is asked to show (the Debug build's App Store snapshots).
    var paneRequest: PaneRequest?
    /// macOS's USB scanners (ImageCaptureCore); made up in demo mode.
    @ObservationIgnored private var systemScanners: SystemScanners?
    @ObservationIgnored private var madeButtons: (any ScannerButtons)?

    /// The USB scanners' buttons (roadmap 2.2): ImageCaptureCore's presses, or demo mode's made-up scanners'.
    var scannerButtons: any ScannerButtons {
        if let madeButtons { return madeButtons }
        if isDemo { madeButtons = Demo.scannerButtons } else if let systemScanners { madeButtons = IcaScannerButtons(systemScanners) }
        return madeButtons ?? FakeScannerButtons([])
    }

    /// The name this Mac goes on a printer's panel by (Scan to Computer, roadmap 2.2): its computer name (Sharing's), the
    /// demo's made up.
    var panelName: String {
        if let madePanelName { return madePanelName }
        let name = isDemo ? "DEMO-MAC" : SCDynamicStoreCopyComputerName(nil, nil).map { $0 as String } ?? ProcessInfo.processInfo.hostName
        madePanelName = LedmWalkupScan.panelName(name)
        return madePanelName ?? "Mac"
    }

    @ObservationIgnored private var madePanelName: String?

    /// Takes this Mac off every printer's panel before quitting (Scan to Computer), within `limit`; nothing to wait for when
    /// no printer's scan button is on.
    func closeScanButtons(limit: Duration = .seconds(3)) async {
        let closing = printers.compactMap { $0.closeButton() }
        guard !closing.isEmpty else { return }
        await withTaskGroup(of: Void.self) { group in
            group.addTask { for task in closing { await task.value } }
            group.addTask { try? await Task.sleep(for: limit) }
            await group.next()
            group.cancelAll()
        }
        for task in closing { task.cancel() } // past the limit: given up (the next run finds its destination by its marker)
    }
    /// The scanners as last listed; nil before the first list.
    @ObservationIgnored private var scannerList: [SystemScanner]?
    /// The queues as last read; nil before the first read, or when cupsd couldn't be asked.
    private(set) var destinations: [CupsDestination]?
    @ObservationIgnored private var discovery: BonjourDiscovery?
    @ObservationIgnored private var searching: Task<Void, Never>?
    @ObservationIgnored private var ticking: Task<Void, Never>?
    @ObservationIgnored private var started = false
    /// Open the main window or the demo window, or bring it forward; set by the menu bar item, which SwiftUI shows at
    /// launch.
    @ObservationIgnored var openMainWindow: (() -> Void)?
    @ObservationIgnored var openDemoWindow: (() -> Void)?

    private(set) var printers: [PrinterModel] = []
    var selectedID: String? {
        didSet { if oldValue != selectedID { store.change { $0.selectedUuid = selectedID } } }
    }
    private(set) var localNetwork: LocalNetworkAccess = .unknown
    private(set) var isSearching = true
    /// Add a printer is open (the menu command and the empty list open it).
    var isAddingPrinter = false
    /// The Fleet page shows instead of the selected printer (the sidebar's Fleet, View › Fleet).
    var showFleet = false
    /// The Fleet page's rows, Export… and Fix All (roadmap 2.6).
    @ObservationIgnored private(set) lazy var fleet = FleetPageModel(app: self)
    /// What Bonjour sees now, listed or not (Add a printer offers the removed ones).
    @ObservationIgnored private var nearby: [DiscoveredPrinter] = []
    /// Bumped whenever what the menu bar shows of the alert tracker changes (it isn't observable itself).
    private var alertRevision = 0
    /// What the menu bar showed of the alerts when `alertRevision` last moved: each printer's level and problem, then the icon's.
    @ObservationIgnored private var alertsShown: [String] = []
    /// What the printers' hand-off to Inkvolt PDF last wrote.
    @ObservationIgnored private var handedOff: SuitePrinters?
    @ObservationIgnored private var handOffLater: Task<Void, Never>?
    /// The print log (roadmap 4.9): CUPS's own history of finished jobs, read now and then, into `print-log.jsonl` beside the
    /// state file; demo mode's made-up months in memory (nothing read from cupsd).
    @ObservationIgnored let printLog: PrintLogKeeper
    @ObservationIgnored private let jobHistory: (any FinishedJobHistory)?
    @ObservationIgnored private var readingLog: Task<Void, Never>?
    /// This Mac's cameras for a camera scan (roadmap 4.12): AVFoundation's, or demo mode's made-up document camera.
    var cameras: any Cameras { isDemo ? DemoCameras() : AVCameras() }
    /// The print log's switch (on by default).
    private(set) var printLogOn = true
    /// Finished jobs read each minute; a read that finds them all new reads CUPS's whole history next.
    static let logReadLimit = 100

    init(demo: Bool) {
        Perf.mark("model")
        isDemo = demo
        let signal = LocalNetworkSignal()
        self.signal = signal
        if isDemo, let fixtures = Bundle.main.resourceURL?.appendingPathComponent("Demo") {
            let network = Demo.network(fixtures: fixtures) { DemoScanPage.jpeg($0, width: $1, height: $2) }
            transport = { _, _ in network.http }
            recordingTransport = { network.http }
            snmp = network.snmp
            store = StateStore(memory: Demo.state())
            snmpLogins = MemorySnmpLogins()
            history = SupplyHistoryStore(nil, firstReading: DemoSupplyHistory.seed)
            let offline = DemoOffline()
            queues = offline
            offlineProbes = offline
            queueControl = offline
            queueSetup = offline
        } else {
            transport = URLSessionTransport.factory(localNetwork: signal)
            recordingTransport = {
                URLSessionTransport(check: CertificateCheck(pin: nil), localNetwork: signal)
            }
            snmp = UdpSnmpTransport(localNetwork: signal)
            store = StateStore(file: Self.stateFile)
            snmpLogins = SnmpLoginKeychain()
            history = SupplyHistoryStore(Self.historyFolder.path)
            queues = LibCups()
            offlineProbes = NetworkOfflineProbes(localNetwork: signal)
            queueControl = LibCups()
            queueSetup = LibCups()
        }
        if isDemo {
            let file = PrintLogFile(nil)
            file.add(PrintLog.demo(Date()), Date())
            printLog = PrintLogKeeper(file, since: Date())
            jobHistory = nil
        } else {
            // On by default: the first launch that keeps a log logs the jobs finished from then.
            let off = store.current.printLogOff
            let since = off ? nil : store.current.printLogSince ?? Date()
            if !off && store.current.printLogSince == nil { store.change { $0.printLogSince = since } }
            printLog = PrintLogKeeper(PrintLogFile(Self.dataFolder.appendingPathComponent("print-log.jsonl").path), since: since)
            jobHistory = LibCups()
        }
        settings = store.current.alertSettings
        presets = ScanPresets.normalize(store.current.scanPresets)
        tracker = AlertTracker(rules: store.current.alertSettings.rules, shown: store.current.shownAlerts)
        tracker.pausedUntil = settings.pausedUntil
        printers = store.current.printers.map { PrinterModel(known: $0, app: self) }
        let selected = store.current.selectedUuid
        if CupsQueues.isQueueId(selected) { wantedQueue = selected }
        selectedID = printers.first { $0.id.caseInsensitiveCompare(selected ?? "") == .orderedSame }?.id ?? printers.first?.id
        printLogOn = printLog.on
        Perf.mark("model made")
    }

    /// `~/Library/Containers/<bundle id>/Data/Library/Application Support/InkvoltPrint/state.json` in the sandbox.
    static var stateFile: URL { dataFolder.appendingPathComponent("state.json") }

    /// The supply history's files, beside the state file (Windows' `history` under its data folder).
    static var historyFolder: URL { dataFolder.appendingPathComponent("history", isDirectory: true) }

    static var scansFolder: URL { dataFolder.appendingPathComponent("Scans") }

    /// SNMP as the printers are read (UDP, or demo mode's made-up agents), for a recording.
    var snmpTransport: any SnmpTransport { snmp }

    /// Where recordings go (Windows' `RecordingsFolder`): `Recordings` beside the state file in the container (the sandbox
    /// writes nowhere else without a save panel); demo mode's, of the made-up printers, in a temporary folder (Windows' too).
    var recordingsFolder: URL {
        isDemo ? FileManager.default.temporaryDirectory.appendingPathComponent("Inkvolt Print demo recordings", isDirectory: true)
            : Self.dataFolder.appendingPathComponent("Recordings", isDirectory: true)
    }

    static var dataFolder: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("InkvoltPrint")
    }

    /// The connection recipe for one printer: this Mac's network (or the made-up one) and the printer's certificate pins.
    func recipe(_ id: String) -> PrinterRecipe {
        let logins = snmpLogins
        return PrinterRecipe(transport: transport, snmp: snmp, pin: store.pins(id), snmpLogin: { logins.usable(id) })
    }

    /// Every printer read once, for `status --all` (`FleetReader`): the state file's printers through this Mac's network (or the
    /// made-up one), macOS's queues and USB scanners. Read only: no pin, history or state is written.
    var fleetMac: any FleetMac {
        let transport = transport, snmp = snmp, store = store, logins = snmpLogins
        let scanners: @Sendable () async -> [SystemScanner]?
        if isDemo {
            scanners = { Demo.scanners }
        } else {
            scanners = { @Sendable () async -> [SystemScanner]? in await SystemScanners.listOnce() }
        }
        let recipe: @Sendable (String) -> PrinterRecipe = { id in
            PrinterRecipe(transport: transport, snmp: snmp, pin: ReadOnlyPin(store.pins(id)), snmpLogin: { logins.usable(id) })
        }
        return AppFleetMac(store: store, makeRecipe: recipe,
                           queues: queues, listScanners: scanners, history: history)
    }

    /// Starts every printer's monitor, discovery and the alerts' clock. Once, at launch.
    func start() {
        guard !started else { return }
        started = true
        for p in printers { p.start() }
        if !isDemo {
            // Scans a run left, looked for on a worker (folders listed, lists read): offered on their Scan tab once found.
            let folder = Self.scansFolder.path
            Task { [weak self] in
                let found = await offPool { () -> [LeftOverScan] in
                    ScanRecoveryStore.discardEmpty(folder)
                    return ScanRecoveryStore.findLeftOver(folder)
                }
                self?.leftOverScans += found
            }
            _ = scanStore
        }
        ticking = Task { [weak self] in
            while (try? await Task.sleep(for: .seconds(60))) != nil {
                guard let self else { return }
                if let until = self.settings.pausedUntil, until <= Date() { self.resumeAlerts() } // the pause is over
                self.show(self.tracker.release(now: Date())) // held alerts due, quiet hours over
            }
        }
        readingLog = Task { [weak self] in
            var full = true
            repeat {
                guard let self else { return }
                full = await self.readPrintLog(full: full)
            } while (try? await Task.sleep(for: .seconds(60))) != nil
        }
        readingQueues = Task { [weak self] in
            repeat {
                guard let self else { return }
                await self.readQueues()
            } while (try? await Task.sleep(for: self?.windowOpen == false ? .seconds(60) : Self.queueRefresh)) != nil
        }
        if !isDemo {
            // A queue added, deleted or renamed in macOS shows within a second or two instead of at the next read.
            let burst = QueueChangeNotices(quiet: .milliseconds(750), longest: .seconds(3)) { [weak self] in
                Task { @MainActor in await self?.readQueues() }
            }
            let conditions = conditions, shown = windowShown
            let interval: @Sendable () -> Duration? = { () -> Duration? in
                QueueNoticePolling.interval(windowOpen: shown.value, onBattery: conditions.onBattery, lowPower: conditions.lowPower)
            }
            queueNotices = (CupsQueueNotices(interval: interval) { burst.notice() }, burst)
        }
        if isDemo {
            isSearching = false
            sweepDone = true
            scannerList = DemoScanDevice.all
            reconcile()
            return
        }
        let scanners = SystemScanners { [weak self] list in
            self?.scannerList = list
            self?.reconcile()
        }
        systemScanners = scanners
        scanners.start()
        watchUsb()
        signal.onChange { [weak self] access in Task { @MainActor in self?.localNetworkChanged(access) } }
        let discovery = BonjourDiscovery(localNetwork: signal) { [weak self] services in
            let found = DiscoveredPrinters.join(services)
            Task { @MainActor in self?.merge(found) }
        }
        self.discovery = discovery
        discovery.start()
        searchFor(Self.firstSweep)
    }

    /// Search again: what Bonjour has seen is dropped and browsed afresh.
    func searchAgain() {
        guard let discovery else { return }
        discovery.restart()
        searchFor(Self.firstSweep)
    }

    private func searchFor(_ time: Duration) {
        isSearching = true
        searching?.cancel()
        searching = Task { [weak self] in
            guard (try? await Task.sleep(for: time)) != nil, let self else { return }
            self.isSearching = false
            if !self.sweepDone {
                self.sweepDone = true
                self.reconcile()
            }
        }
    }

    private func localNetworkChanged(_ access: LocalNetworkAccess) {
        let was = localNetwork
        localNetwork = access
        // Allowed after all (the user answered the alert, or turned it on in Settings): look and connect again now.
        if access == .allowed && was == .denied {
            discovery?.restart()
            for p in printers where !p.view.isOnline { p.start() }
        }
    }

    // MARK: The print log

    /// One read of CUPS's history into the log: the newest `logReadLimit` jobs, or (`full`: at launch, after cupsd couldn't be
    /// asked, or when every job read was new) all it keeps. Whether the next read should be full.
    @discardableResult
    func readPrintLog(full: Bool) async -> Bool {
        guard printLog.on, let jobHistory else { return full }
        let limit = full ? PrintLogRecorder.maxOpen : Self.logReadLimit
        guard let history = await jobHistory.finishedJobs(limit: limit) else { return true }
        let names = Dictionary((destinations ?? []).map { ($0.name, $0.displayName) }, uniquingKeysWith: { a, _ in a })
        let keeper = printLog
        // Fewer than asked for: that's all CUPS keeps (and a full read is the most the recorder remembers).
        let whole = full || history.count < limit
        let added = await Task.detached {
            keeper.read(history, whole: whole) { names[$0] ?? $0.replacingOccurrences(of: "_", with: " ") }
        }.value
        if added > 0 { PrintLogWindow.model?.load() }
        return !full && history.count >= limit && added >= history.count
    }

    /// The window's switch: on from now (jobs finished while it was off aren't logged), or off.
    func setPrintLog(on: Bool) {
        let since = printLog.turn(on)
        printLogOn = on
        guard !isDemo else { return }
        store.change {
            $0.printLogOff = !on
            $0.printLogSince = since
        }
        if on { Task { await readPrintLog(full: true) } }
    }

    /// Clear the Log: every job forgotten, and only jobs finished from now logged. False when the file couldn't be deleted.
    func clearPrintLog() -> Bool {
        let (cleared, since) = printLog.clear()
        if cleared && !isDemo { store.change { $0.printLogSince = since } }
        return cleared
    }

    // MARK: The list

    var selected: PrinterModel? { printers.first { $0.id == selectedID } }

    var isEmpty: Bool { printers.isEmpty }

    /// Printers found on the network join the list (only real UUIDs: mDNS TXT is untrusted text); a printer already listed
    /// takes what the announcement says, and follows it to a new address once its session says it's the same printer.
    private func merge(_ found: [DiscoveredPrinter]) {
        nearby = found
        for d in found where PrinterId.isValid(d.uuid) {
            if let p = printers.first(where: { $0.isKnown(as: d.uuid) }) {
                p.apply(d)
                continue
            }
            guard let host = d.host, !store.isForgotten(d.uuid) else { continue }
            let p = PrinterModel(known: KnownPrinter(uuid: d.uuid, name: d.name, model: d.model, host: host, esclRoot: d.esclRoot?.absoluteString,
                                                     ippUri: d.ippUri?.absoluteString), app: self)
            printers.append(p)
            p.start()
            if !windowOpen { p.suspend(conditions) }
            if selectedID == nil { selectedID = p.id }
        }
        reconcile() // a queue a printer just found stands for gives way to it
    }

    // MARK: Queue printers

    /// The paper sizes Print Photos offers for a printer: its macOS queue's (libcups), demo mode's made-up inkjet's, or
    /// none (the fixed list then).
    /// Who asks a queue printer's printer what its queue doesn't say (roadmap 3.6): route 1 over this Mac's network (a local
    /// relay or the printer's IPP), demo mode's made-up USB laser; none for a queue with nothing to ask.
    func queueReaders(for d: CupsDestination) -> [any QueueDeviceReader] {
        isDemo ? DemoQueueDevice.readers(for: d) : QueueDeviceReaders.readers(for: d, transport: transport)
    }

    func photoMedia(for p: PrinterModel) async -> [QueueMedia] {
        if isDemo { return p.id == Demo.inkjetUuid ? Demo.photoMedia : [] }
        guard let queue = p.queueName else { return [] }
        return await LibCups().media(queue)
    }

    /// The paper types, qualities and colors the printer's macOS queue offers for photos.
    func photoJobOptions(for p: PrinterModel) async -> QueueJobOptions {
        if isDemo { return p.id == Demo.inkjetUuid ? Demo.photoJobOptions : .none }
        guard let queue = p.queueName else { return .none }
        return await LibCups().jobOptions(queue)
    }

    /// "Set up in macOS" for a network printer macOS has no queue for: a driverless queue on its IPP URL, then the queues
    /// read again (the printer takes its new queue). Returns what to tell the user.
    func setUpQueue(for p: PrinterModel) async -> String {
        // The session's IPP URL, else Bonjour's, else IPP Everywhere's own (a printer read over LEDM or CDM may print over IPP too).
        let ipp = await p.connection()?.ipp?.endpoint ?? p.ippHint ?? QueueSetup.fallbackIpp(host: p.host)
        guard let plan = QueueSetup.plan(name: p.name, ippUri: ipp, hostName: p.hostName, destinations: destinations ?? []) else {
            return String(localized: "This printer doesn't offer driverless printing (IPP), so macOS needs its maker's driver for it. Add it in Printers & Scanners.")
        }
        var failure: QueueControlError?
        do {
            try await queueSetup.addQueue(plan)
        } catch let e as QueueControlError {
            failure = e
        } catch {
            failure = .failed(String(localized: "It stopped before it was done."))
        }
        await readQueues()
        return QueueSetup.outcome(failure, info: plan.info)
    }

    /// Reads macOS's queues: each queue printer takes its queue's state, and the list follows the queues.
    private func readQueues() async {
        let read = await queues.destinations()
        guard let read else { return } // cupsd can't be asked now: the queue printers stay as they are
        destinations = read
        for p in printers where p.isQueue {
            if let d = read.first(where: { CupsQueues.id(for: $0.name) == p.id }) { p.update(d) }
        }
        reconcile()
        if settings.rules.enabled && settings.jobAlerts, jobsReadAt.map({ Date().timeIntervalSince($0) >= Self.jobsRefresh }) ?? true {
            let now = Date()
            jobsReadAt = now
            show(await readJobs(now: now))
        }
    }

    /// How often job alerts read the queues (the menu bar's read, roadmap 3.4).
    static let jobsRefresh: TimeInterval = 60
    @ObservationIgnored private var jobsReadAt: Date?

    /// Who this Mac's user is to CUPS, for job alerts.
    var jobOwner: JobOwner { JobOwner(userName: queues.user, machine: ProcessInfo.processInfo.hostName) }

    /// Job alerts' read (roadmap 3.4), the app's and `--report --jobs`'s: each printer's macOS queue (a queue printer's own, a
    /// network printer's) as last listed, its jobs through `PrintQueues.alertJobs`, into `tracker` at `now` once the printer's
    /// own snapshot from the same read is there (`PrinterModel.observed`: a queue printer's may wait on its printer); the
    /// notices due now. `tracker`: the report's own; nil, the app's as it is then. A queue cupsd can't list now is skipped,
    /// never read as empty; `heard` gets each queue's jobs as read (nil: not listed) and the state followed.
    /// A network printer whose jobs go straight (roadmap 2.1) is read from its own job list instead (`PrinterModel.jobQueue`:
    /// the last route decided, never both lists); one the printer won't list now is skipped too.
    func readJobs(into own: AlertTracker? = nil, now: Date,
                  heard: (PrinterModel, String, [QueueJob]?, JobQueueState?) -> Void = { _, _, _, _ in }) async -> [AlertNotice] {
        let me = jobOwner
        var told: [AlertNotice] = []
        for p in printers {
            let read = QueueRead()
            let macOS: @Sendable () async throws -> JobQueueState? = { @MainActor [weak self] in
                guard let self, let queue = p.queueName else { return nil }
                guard let d = destinations?.first(where: { $0.name.caseInsensitiveCompare(queue) == .orderedSame }) else { return nil }
                let jobs = await queues.alertJobs(queue)
                let state = jobs.map { JobQueueState.of(d, jobs: $0, now: now) }
                read.heard = (queue, jobs, state)
                guard jobs != nil else { throw QueueRead.NotListed() }
                return state
            }
            var state: JobQueueState?
            do {
                if let routed = p.jobQueue(macOS) {
                    let choice = try? await p.routing?.router.forWatching()
                    guard p.queueName != nil || choice?.route == .direct && choice?.ipp != nil else { continue } // nowhere to print: as before
                    state = try await routed.read()
                } else {
                    guard p.queueName != nil else { continue }
                    state = try await macOS()
                }
            } catch {
                // A queue cupsd can't list now, or a printer that won't list its jobs: skipped, never read as empty.
                if let h = read.heard { heard(p, h.queue, h.jobs, h.state) }
                continue
            }
            if let h = read.heard { heard(p, h.queue, h.jobs, h.state) }
            await p.observed()
            guard printers.contains(where: { $0 === p }) else { continue } // removed meanwhile
            told += (own ?? tracker).observeJobs(p.id, printerName: p.name, state, me: me, now: now)
        }
        return told
    }

    /// What one job alerts' read of a macOS queue heard, for `readJobs`' `heard`.
    @MainActor
    final class QueueRead {
        struct NotListed: Error {}
        var heard: (queue: String, jobs: [QueueJob]?, state: JobQueueState?)?
    }

    /// The printer list module's change, made: queue printers added and removed, the selection moved.
    private func reconcile() {
        guard let destinations else { return }
        let listed = printers.map { p -> ListedPrinter in
            if p.isScannerOnly, let s = p.systemScanner {
                var l = ListedPrinter.forScanner(s)
                l.hasUnsavedScans = p.unsavedPages > 0
                l.isShared = scannerShare.isShared(s.id)
                return l
            }
            if p.isQueue, let d = p.destination { return .forQueue(d) }
            return ListedPrinter(id: p.id, kind: .network, name: p.name, model: p.model, hosts: [p.host] + (p.hostName.map { [$0] } ?? []),
                                 acceptedUuids: store.accepted(p.id))
        }
        var input = PrinterListInput(listed: listed, selected: selectedID, destinations: destinations, sweepDone: sweepDone,
                                     forgotten: store.current.forgottenUuids, wantedQueue: wantedQueue)
        input.scanners = scannerList
        let change = PrinterList.reconcile(input)
        wantedQueue = change.wantedQueue
        for id in change.unforget { store.unforget(id) }
        if change.changes {
            // A queue macOS no longer has, or one a network printer here now stands for: its supply history goes with it.
            for p in printers where change.removed.contains(p.id) {
                p.stop()
                p.forgetHistory()
            }
            printers.removeAll { change.removed.contains($0.id) }
            for id in change.removed { tracker.forget(id) }
            printers += change.addedQueues.map { PrinterModel(queue: $0, app: self) }
            printers += change.addedScanners.map { PrinterModel(scanner: $0, app: self) }
            alertRevision += 1
        }
        if change.selected != selectedID { selectedID = change.selected }
        if let given = change.systemScanners {
            for p in printers where p.isQueue {
                let scanner = given[p.id] ?? nil
                p.systemScanner = scanner
                if let scanner { p.knownScanner = scanner }
            }
        }
        offerToShare()
        // Each network printer's own queue, for its print queue card.
        let claims = PrinterList.claims(listed)
        let real = destinations.filter(CupsQueues.isRealQueue)
        for p in printers where p.isNetwork {
            let own = real.first { CupsQueues.claim($0, claims)?.id == p.id }?.name
            p.claimed(queue: own)
        }
        handOffPrinters()
        refreshNeedsDriver()
    }

    // MARK: USB printers and scanners that need their driver

    /// The USB printers and scanners plugged in that nothing on this Mac can use yet (`NeedsDriver`), listed under the
    /// printers; demo mode's made-up two.
    private(set) var needingDriver: [NeedsDriverPrinter] = []
    @ObservationIgnored private var usbWatch: UsbDeviceWatch?
    @ObservationIgnored private var driverPages: [String: NeedsDriverModel] = [:]

    /// Get the driver: the makers' catalogs over the internet (the system's trust, never a printer's pin), for this Mac's
    /// processor and macOS; demo mode's made-up find.
    @ObservationIgnored private(set) lazy var drivers: any DriverGetter = isDemo
        ? DemoDriverGetter(withLicence: CommandLine.arguments.contains("--driver-licence"))
        : DriverFlow(catalog: MakerCatalogs.all(MakerWeb(URLSessionTransport(check: .system))), arch: Self.arch,
                     macOS: ProcessInfo.processInfo.operatingSystemVersion.majorVersion)

    static var arch: MacArch {
        #if arch(arm64)
        .appleSilicon
        #else
        .intel
        #endif
    }

    var selectedNeedsDriver: NeedsDriverPrinter? { needingDriver.first { $0.id == selectedID } }

    /// The page of a device that needs its driver, kept while the app runs.
    func driverPage(_ device: NeedsDriverPrinter) -> NeedsDriverModel {
        if let page = driverPages[device.id] {
            page.update(device)
            return page
        }
        let page = NeedsDriverModel(device, app: self)
        driverPages[device.id] = page
        return page
    }

    /// The needs-driver scanner that is this printer's scanner part (an all-in-one whose printer part prints), if any.
    func scannerNeedingDriver(for p: PrinterModel) -> NeedsDriverPrinter? {
        needingDriver.first { d in
            d.isScanner && (PrinterNames.sameModel(d.name, p.name) || p.model.map { m in PrinterNames.sameModel(d.name, m) } == true)
        }
    }

    /// Watches the Mac's USB devices: one plugged in or unplugged is looked at at once.
    private func watchUsb() {
        guard !isDemo, usbWatch == nil else { return }
        let watch = UsbDeviceWatch { [weak self] in self?.refreshNeedsDriver() }
        watch.start()
        usbWatch = watch
    }

    /// One look at the USB devices against the queues and ImageCaptureCore's scanners just read (both needed: before
    /// ImageCaptureCore's first list every scanner would read as needing its driver).
    func refreshNeedsDriver() {
        let found: [NeedsDriverPrinter]
        if isDemo {
            found = DemoNeedsDriver.all
        } else {
            guard let destinations, let scannerList else { return }
            found = NeedsDriver.find(IOKitUsbDevices().devices(), queues: destinations, scanners: scannerList)
        }
        if found != needingDriver {
            for d in found where !needingDriver.contains(where: { $0.id == d.id }) { NSLog("%@", "USB \(d.isScanner ? "scanner" : "printer"): \(NeedsDriverText.line(d))") }
            let wasSelected = selectedNeedsDriver
            needingDriver = found
            if let wasSelected, !found.contains(where: { $0.id == wasSelected.id }), driverPages[wasSelected.id]?.isFound != true {
                selectedID = printers.first?.id ?? found.first?.id // unplugged: the list's first instead
            }
        }
        for (id, page) in driverPages {
            page.present = found.contains { $0.id == id }
            page.check()
        }
    }

    /// Where a device that needed its driver is now: plugged in, usable or not (demo mode's never change).
    func deviceNow(_ device: NeedsDriverPrinter) -> DeviceNow {
        guard !isDemo, !device.isMadeUp else { return .needsDriver }
        return DeviceState.of(device, IOKitUsbDevices().devices(), queues: destinations ?? [], scanners: scannerList ?? [])
    }

    /// Get the driver found the device working: its printer (or scanner) selected, a scanner on its Scan tab.
    func driverFound(_ device: NeedsDriverPrinter) {
        refreshNeedsDriver()
        let mine = printers.first { p in
            device.isScanner ? p.systemScanner.map { s in s.usbId == device.usbId || UsbScanners.sameModel(device.name, s.name) } == true
                : p.isQueue && (PrinterNames.sameModel(device.name, p.name) || p.model.map { PrinterNames.sameModel(device.name, $0) } == true)
        }
        if let mine {
            selectedID = mine.id
            if device.isScanner { paneRequest = .scan }
        }
    }

    /// The hand-off once things settle (half a second after the last call): a printer added, a UUID accepted for one, the
    /// host name Bonjour gives it. A run of Bonjour updates writes the file once.
    func handOffSoon() {
        guard !isDemo else { return }
        handOffLater?.cancel()
        handOffLater = Task { [weak self] in
            guard (try? await Task.sleep(for: .milliseconds(500))) != nil else { return }
            self?.handOffPrinters()
        }
    }

    /// Inkvolt PDF's view of the printers (`SuitePrinters`, in the app group both apps claim): written when what it
    /// says changes, never in demo mode or without the container.
    private func handOffPrinters() {
        guard !isDemo, let root = ProKeyRoot.url?.path else { return }
        var hostNames: [String: String] = [:], queues: [String: String] = [:]
        for p in printers where p.isNetwork {
            if let h = p.hostName { hostNames[p.id] = h }
            if let q = p.queueName { queues[p.id] = q }
        }
        let now = SuitePrinters.from(store.current, hostNames: hostNames, queues: queues)
        guard now != handedOff else { return }
        if now.save(root: root) { handedOff = now }
    }

    // MARK: Scan presets

    /// The passwords presets put on their PDFs, by preset id: the login keychain, or memory in demo mode (roadmap 4.18).
    @ObservationIgnored private(set) lazy var presetPasswords = PresetPasswords(inMemory: isDemo)

    /// Saves the presets (a list from a newer version of the app is used as it is, never written over).
    func savePresets(_ list: [ScanPreset]) {
        // A preset deleted, or whose PDF password was turned off, forgets the password kept for it (roadmap 4.18).
        for id in ScanPresets.passwordsToForget(presets, list) { presetPasswords.remove(for: id) }
        presets = list
        guard store.current.scanPresets?.isNewer != true else { return }
        store.change { s in
            var stored = s.scanPresets ?? ScanPresetSettings()
            stored.items = list
            s.scanPresets = stored
            let ids = Set(list.map(\.id))
            s.presetFolders = s.presetFolders.filter { ids.contains($0.key) }
        }
    }

    /// The preset's next `{n}`, taken (and saved) at once, so two scans never share it.
    func reserveNumber(_ presetId: String) -> Int {
        var list = presets
        let n = ScanPresets.reserve(&list, presetId) ?? 1
        savePresets(list)
        return n
    }

    /// The folder the preset saves to, when the user chose one and it's still there.
    func presetFolder(_ id: String) -> URL? {
        guard let bookmark = store.current.presetFolders[id], let (url, renewed) = FolderBookmarks.resolve(bookmark) else { return nil }
        if let renewed { store.change { $0.presetFolders[id] = renewed } }
        return url
    }

    func setPresetFolder(_ id: String, _ url: URL) {
        guard let bookmark = FolderBookmarks.make(url) else { return }
        store.change { $0.presetFolders[id] = bookmark }
    }

    /// The scanner to scan with: ImageCaptureCore's device, or demo mode's made-up one, held as one `ConnectedScanner` per
    /// scanner while it's listed, so the Scan tab and the shared scanner (roadmap 3.1) take turns on it.
    func scanDevice(for s: SystemScanner) -> ConnectedScanner? {
        guard isListed(s) else { return nil }
        if let held = connectedScanners[s.id] { return held }
        guard let device: any ScanDevice = isDemo ? DemoScanDevice(s) : systemScanners?.device(s.id) else { return nil }
        let held = ConnectedScanner(s, device: device)
        connectedScanners[s.id] = held
        return held
    }

    /// macOS lists the scanner now (connected and on).
    func isListed(_ s: SystemScanner) -> Bool { scannerList?.contains { $0.id == s.id } == true }

    /// Every ImageCaptureCore session still open is closed (the app quits).
    func closeScannerSessions() { systemScanners?.closeSessions() }

    // MARK: Scanner sharing (roadmap 3.1)

    /// The scanner shared on the network: off until the person turns it on; its choice kept in the state file (in demo mode,
    /// on 127.0.0.1 for this Mac only, with a keychain of the run's own).
    @ObservationIgnored private(set) lazy var scannerShare: ScannerShare = {
        let log = shareLog
        let env: ShareEnvironment
        if isDemo, let keychain = try? KeychainFile() {
            shareKeychain = keychain
            env = .thisMacOnly(NetworkShareHost(), certificates: PhoneCertificateKeychain(keychain: keychain.keychain))
        } else {
            env = ShareEnvironment(host: NetworkShareHost(), networks: SystemShareNetworks(), advertiser: BonjourShareAdvertiser(),
                                   certificates: PhoneCertificateKeychain())
        }
        let store = self.store
        let share = ScannerShare(env, computerName: Host.current().localizedName ?? "Mac", choice: store.current.scannerShare,
                                 save: { choice in store.change { $0.scannerShare = choice } }, log: { log.add($0) })
        share.onChange { [weak self] in Task { @MainActor in self?.shareChanged() } }
        return share
    }()
    @ObservationIgnored private var shareKeychain: KeychainFile?
    @ObservationIgnored private var connectedScanners: [String: ConnectedScanner] = [:]
    /// What the share did, in plain words (no device's address): the report's.
    @ObservationIgnored let shareLog = ShareLog()
    /// Bumped whenever the share's state changes (the Scan tab's card reads it).
    private(set) var shareRevision = 0

    @ObservationIgnored private var sharedSeen: String?

    private func shareChanged() {
        shareRevision += 1
        // A scanner of its own that's shared stays listed while it's unplugged (and goes once sharing is off): the list is
        // read again when which scanner is shared changes (not on every word from the share, which a list change sends).
        let shared = scannerShare.choice.deviceId
        guard shared != sharedSeen else { return }
        sharedSeen = shared
        reconcile()
    }

    /// The shared scanner gets its connected scanner whenever the list changes (nil: it's gone); scanners no longer listed
    /// are let go.
    private func offerToShare() {
        let listed = Set(scannerList?.map(\.id) ?? [])
        connectedScanners = connectedScanners.filter { listed.contains($0.key) }
        guard let shared = scannerShare.choice.deviceId else { return }
        let scanner = scannerList?.first { $0.id.caseInsensitiveCompare(shared) == .orderedSame }.flatMap { scanDevice(for: $0) }
        let share = scannerShare
        Task { await share.offer(shared, scanner) }
    }

    /// The card's switch: on shares the entry's connected scanner (one at a time), off stops sharing.
    func setSharing(_ on: Bool, _ scanner: SystemScanner) {
        let share = scannerShare
        let connected = scanDevice(for: scanner)
        Task {
            if on { _ = await share.turnOn(connected) } else { await share.stop() }
            shareChanged()
        }
    }

    /// What closes sharing when the app quits (off the main thread, which waits for it): the port closes and the
    /// announcement ends, the choice kept for the next start; nil when nothing was ever shared this run.
    func sharingCloser() -> (@Sendable () async -> Void)? {
        guard scannerShare.isOn || scannerShare.state != .off else { return nil }
        let share = scannerShare, keychain = shareKeychain
        return {
            await share.close()
            keychain?.delete()
        }
    }

    /// The queue's printer can't be reached, as macOS says.
    func queueOffline(_ name: String) -> Bool {
        destinations?.first { $0.name == name }.map { CupsStatus.describe($0).offline } ?? false
    }

    // MARK: Add a printer

    /// Printers Bonjour sees now that were removed from the list: they can be put back.
    func removedNearby() -> [DiscoveredPrinter] {
        nearby.filter { $0.host != nil && PrinterId.isValid($0.uuid) && store.isForgotten($0.uuid) }
    }

    /// Puts a printer removed earlier back on the list (discovery lists it again at once) and selects it.
    func addBack(_ d: DiscoveredPrinter) -> PrinterModel? {
        store.unforget(d.uuid)
        merge(nearby)
        let p = printers.first { $0.isKnown(as: d.uuid) }
        if let p { selectedID = p.id }
        return p
    }

    /// Searches the networks this Mac is on (the made-up one in demo mode); `found` for each address that may be a printer
    /// (any thread). Bonjour looks again too: a printer that just woke up shows by itself.
    func searchNetwork(found: @escaping @Sendable (String) -> Void, progress: @escaping @Sendable (SearchProgress) -> Void) async throws {
        if isDemo {
            try await Demo.searchNetwork(found: found, progress: progress)
            return
        }
        searchAgain()
        try await NetworkSearch.search(SocketNetworkScanner(localNetwork: signal), found: found, progress: progress)
    }

    /// Asks a device the search found what it is (over SNMP with public), and makes Add a printer's entry for it (nil: not a
    /// printer). An address typed in, with its SNMP access, goes through `probe`.
    func identify(_ host: String) async -> FoundPrinter? {
        await AddPrinter.identify(host, transport: transport, snmp: snmp) { [weak self] probe, host in
            await self?.listedEntry(probe, host)
        }
    }

    /// What answers at `host` (Add a Printer's address), over SNMP with `snmpLogin`: nil when the probe couldn't run.
    /// `web`: its web server when typed with a port of its own (`PrinterAddress.web`), where LEDM and CDM are asked.
    func probe(_ host: String, ipp: URL?, snmpLogin: SnmpLogin, web: URL? = nil) async -> ProbeResult? {
        try? await PrinterConnection.probe(DeviceHttp(host: host, transport: transport, web: web), ippHint: ipp, snmp: snmp, snmpLogin: snmpLogin)
    }

    /// Keeps a printer's SNMP login (public: nothing kept). False when the Keychain refused; nothing is logged of it.
    @discardableResult
    func keepSnmpLogin(_ id: String, _ login: SnmpLogin) -> Bool { snmpLogins.save(login, for: id) }

    private func listedEntry(_ probe: ProbeResult, _ host: String) -> (id: String, name: String)? {
        listed(probe, host).map { (id: $0.id, name: $0.name) }
    }

    /// The listed printer this is (same UUID, or the same address for one without), or nil.
    func listed(_ probe: ProbeResult, _ host: String) -> PrinterModel? {
        let id = PrinterId.normalize(probe.uuid, host: host)
        return printers.first { $0.isKnown(as: id) || $0.host.caseInsensitiveCompare(host) == .orderedSame }
    }

    /// Lists, remembers and selects the printer that answered at `host`. A printer read over SNMP keeps the login it answered
    /// to (`SnmpIdentity.login`) in the Keychain, never in the state file; one that answered HTTP has no use for it. Nil when
    /// the Keychain refused that login: nothing is added or changed, since the printer would be read with public.
    func add(_ probe: ProbeResult, host: String, web: URL? = nil) -> PrinterModel? {
        let known = AddPrinter.knownPrinter(probe, host: host, web: web)
        if let answered = probe.snmp, !keepSnmpLogin(known.uuid, answered.loginOrPublic) { return nil }
        store.unforget(known.uuid)
        if let p = printers.first(where: { $0.id.caseInsensitiveCompare(known.uuid) == .orderedSame }) {
            selectedID = p.id
            return p
        }
        let p = PrinterModel(known: known, app: self)
        printers.append(p)
        store.remember(known)
        handOffSoon()
        p.start()
        selectedID = p.id
        return p
    }

    /// A printer connected: remembered with where it answered, so it's listed and connected at once next time.
    func remember(_ p: PrinterModel, at target: PrinterWhere, model: String?) {
        guard printers.contains(where: { $0 === p }) else { return }
        store.remember(KnownPrinter(uuid: p.id, name: p.name, model: model ?? p.model, host: target.host, esclRoot: target.esclHint?.absoluteString,
                                    ippUri: target.ippHint?.absoluteString, snmp: target.snmp, webRoot: target.webHint?.absoluteString))
        handOffPrinters()
    }

    /// Removed from Inkvolt Print (not from macOS): discovery won't list it again.
    func remove(_ p: PrinterModel) {
        _ = p.closeButton() // sealed first: its choice never comes back; this Mac then comes off its panel
        p.stop()
        // Its scanner, if shared, stops being shared: added again, it isn't shared again by itself.
        let share = scannerShare, scanners = [p.systemScanner?.id, p.knownScanner?.id]
        Task { await share.forget(scanners) }
        let listed = !p.isNetwork ? nil : ListedPrinter(id: p.id, kind: .network, name: p.name, model: p.model,
                                                      hosts: [p.host] + (p.hostName.map { [$0] } ?? []), acceptedUuids: store.accepted(p.id))
        // A network printer's own queues go with it, so none shows up as a printer of its own.
        let gone = listed.map { PrinterList.hiddenWith($0, destinations ?? []) } ?? [p.id]
        for id in gone { store.remove(id) }
        snmpLogins.delete(p.id) // its SNMP login goes with it: Add a Printer asks for it again
        tracker.forget(p.id)
        // Its supply history goes with it (a reading in flight keeps nothing), and so does any its own queues kept while
        // they were listed on their own: no file is left behind to count toward the store's printers.
        p.forgetHistory()
        for id in gone where id.caseInsensitiveCompare(p.id) != .orderedSame { history.forget(id) }
        printers.removeAll { $0 === p }
        if selectedID == p.id { selectedID = printers.first?.id }
        alertRevision += 1
        handOffPrinters()
    }

    /// The made-up printers in a window beside this one.
    func openDemo() {
        AppModel.demo.start()
        NSApp.activate()
        AppModel.shared.openDemoWindow?()
    }

    // MARK: Alerts and the menu bar

    /// Changes the settings, saves them and applies them to the alerts.
    func changeSettings(_ body: (inout AlertSettings) -> Void) {
        let wasOn = settings.rules.enabled
        let jobsWereOn = wasOn && settings.jobAlerts
        var s = settings
        body(&s)
        s.repair()
        guard s != settings else { return }
        // Job alerts on again (their switch, or alerts as a whole): the queues are read at the next queue read, not a minute later.
        if s.rules.enabled && s.jobAlerts && !jobsWereOn { jobsReadAt = nil }
        settings = s
        store.change { $0.alertSettings = s }
        if s.rules.enabled && !wasOn {
            // Alerts just turned on: start afresh, so a problem already there (noticed silently while they were off) is told.
            tracker = AlertTracker(rules: s.rules)
            store.change { $0.shownAlerts = [:] }
        } else {
            tracker.rules = s.rules
        }
        tracker.pausedUntil = s.pausedUntil
        alertRevision += 1
    }

    /// Pauses alerts for a while, or (nil) until tomorrow morning.
    func pauseAlerts(for span: TimeInterval?) {
        let until = span.map { Date().addingTimeInterval($0) } ?? AlertSettings.tomorrowMorning(after: Date())
        changeSettings { $0.pausedUntil = until }
    }

    func resumeAlerts() { changeSettings { $0.pausedUntil = nil } }

    var isPaused: Bool { settings.isPaused(now: Date()) }

    /// The main window opened or closed (the demo window's printers stay live: it's only a demo).
    func windowChanged(open: Bool) {
        guard open != windowOpen, !isDemo || self !== AppModel.demo else { return }
        windowOpen = open
        windowShown.value = open
        if open { queueNotices?.cups.wake() } // the queue list polled again now; closed, its thread waits for this
        for p in printers where p.isNetwork {
            if open { p.resume() } else { p.suspend(conditions) }
        }
    }

    func observe(_ snapshot: PrinterSnapshot) { show(tracker.observe(snapshot, now: Date())) }

    private func show(_ notices: [AlertNotice]) {
        if !notices.isEmpty && !(isDemo && self !== AppModel.shared) { // the demo window's made-up printers don't notify
            // Each printer's problems in a notification of its own, with Open Printer and Pause Alerts, replacing the one
            // before for that printer (Windows' toasts); each job its own, with Open the Queue (roadmap 3.4).
            let split = JobNotices.split(notices)
            for alerts in AlertToasts.perPrinter(split.printers) {
                let (title, text) = AlertToasts.text(alerts)
                Notifier.post(title: title, body: text, printer: alerts[0].uuid, replacing: "printer-" + AlertToasts.tag(alerts[0].uuid))
            }
            for jobs in split.jobs {
                let (title, text) = JobNotices.text(jobs)
                Notifier.post(title: title, body: text, printer: jobs[0].uuid, job: true)
            }
        }
        // Every reading of every printer comes through here: the menu bar's icon and menu are worked out again only when what
        // they show of the alerts changed.
        let now = printers.map { "\($0.id) \(tracker.level($0.id)) \(tracker.problem($0.id) ?? "")" } + ["\(tracker.overall)"]
        if now != alertsShown {
            alertsShown = now
            alertRevision += 1
        }
        let shown = tracker.shown()
        if shown != store.current.shownAlerts { store.change { $0.shownAlerts = shown } }
    }

    /// The menu bar icon: the worst printer.
    var overall: AlertLevel {
        _ = alertRevision
        return tracker.overall
    }

    /// The requests made while a report runs, for its checks (the pane takes some at once and clears them).
    @ObservationIgnored private(set) var requested: [PaneRequest] = []

    /// `paneRequest` set anew, so the same request twice (a second notification, the palette) is seen twice.
    func request(_ request: PaneRequest) {
        if Report.isRunning { requested.append(request) }
        paneRequest = nil
        Task { @MainActor in
            await Task.yield()
            paneRequest = request
        }
    }

    /// A line per printer for the menu.
    var menuLines: [(id: String, line: PrinterLine)] {
        _ = alertRevision
        return printers.map { p in
            (p.id, TrayText.line(name: p.name, tracked: tracker.level(p.id), problem: tracker.problem(p.id), view: p.view))
        }
    }
}

/// What `AppModel.paneRequest` asks the printer pane for: a tab, the Photos sheet over its first page of glass photos, or
/// Print Photos with these pictures in it.
enum PaneRequest: Equatable {
    case status
    case scan
    case photosSheet
    /// The review's Clean up view on the first page (`--snapshot …:clean`).
    case cleanSheet
    case printPhotos([URL])
    /// The status tab scrolled to the print queue card (a job's notification, roadmap 3.4).
    case printQueue
    /// The printer's Settings tab (the command palette's Go to Printer settings).
    case settings
    /// The status card's Fix It… (the command palette's Fix printing problems…).
    case fix
    /// The Scan tab's Recent Scans list (the command palette's Recent scans…).
    case recentScans
    /// The sidebar's SNMP Access… (the command palette's).
    case snmpAccess
}

/// The app's Mac as `FleetReader` reads it: the state file, cupsd (libcups, or demo mode's made-up queues), ImageCaptureCore's
/// USB scanners and the supply history, all only read.
struct AppFleetMac: FleetMac {
    let store: StateStore
    let makeRecipe: @Sendable (String) -> PrinterRecipe
    let queues: any PrintQueues
    let listScanners: @Sendable () async -> [SystemScanner]?
    let history: SupplyHistoryStore?

    var remembered: [KnownPrinter] { store.current.printers }
    var forgotten: [String] { store.current.forgottenUuids }
    func accepted(_ id: String) -> [String] { store.accepted(id) }
    func firmware(_ id: String) -> String? { store.firmware(id)?.version }
    func recipe(_ printer: KnownPrinter) -> PrinterRecipe { makeRecipe(printer.uuid) }
    func destinations() async throws -> [CupsDestination]? { await queues.destinations() }
    func scanners() async throws -> [SystemScanner]? { await listScanners() }
}

/// The window shows, for a thread that isn't the main one (the queue notices' pace).
private final class WindowShown: Sendable {
    private let shown = Atomic<Bool>(true)

    var value: Bool {
        get { shown.load(ordering: .relaxed) }
        set { shown.store(newValue, ordering: .relaxed) }
    }
}
