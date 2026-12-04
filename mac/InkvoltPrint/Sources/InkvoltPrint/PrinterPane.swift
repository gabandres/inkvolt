import AppKit
import PrintCore
import PrintMac
import SwiftUI

/// The selected printer: its status and alerts, its supplies, and what it is.
struct PrinterPane: View {
    let printer: PrinterModel
    @Environment(AppModel.self) private var app
    @State private var tab = Tab.status
    @State private var printingPhotos = false
    @State private var copyingCard = false
    @State private var copyingOnPrinter = false
    @State private var copying = false
    /// Whether the printer's queue prints both sides (nil: not known yet), for two-sided by hand (roadmap 4.2).
    @State private var twoSided: Bool?

    enum Tab { case status, scan, settings }

    /// Scans of this printer's left from before (not saved when the app quit).
    private var leftOverScans: [LeftOverScan] {
        let id: String = printer.id
        return app.leftOverScans.filter { (left: LeftOverScan) -> Bool in left.scan.printerId.caseInsensitiveCompare(id) == .orderedSame }
    }

    var body: some View {
        let _ = Perf.drawn("pane")
        let leftOver: [LeftOverScan] = leftOverScans
        Group {
            if tab == .scan && (printer.canScan || !leftOver.isEmpty) {
                ScanView(scan: printer.scan, leftOver: leftOver)
            } else if tab == .settings && printer.hasDeviceSettings {
                DeviceSettingsView(printer: printer).id(printer.id)
            } else {
                status
            }
        }
        .navigationTitle(printer.name)
        .sheet(isPresented: $printingPhotos) { PhotosView(printer: printer, app: app) }
        .onChange(of: app.paneRequest, initial: true) { _, request in
            switch request {
            case .status, .printQueue, .fix:
                tab = .status
                printingPhotos = false
            case .scan, .photosSheet, .cleanSheet, .recentScans: tab = .scan
            case .settings: if printer.hasDeviceSettings { tab = .settings }
            case .printPhotos: printingPhotos = true
            case .snmpAccess, nil: break
            }
        }
        .sheet(isPresented: $copyingCard) { IdCardCopySheet(printer: printer, app: app) }
        .sheet(isPresented: $copyingOnPrinter) { PrinterCopySheet(printer: printer) }
        .sheet(isPresented: $copying) { CopySheet(printer: printer, app: app) }
        .task(id: "\(printer.queueName ?? "")|\(printer.route == .direct)") { twoSided = await HandDuplexPrinting.queueTwoSided(printer, app: app) }
        .toolbar {
            if !printer.isScannerOnly { ToolbarItem {
                Menu {
                    // Where the pages go (roadmap 2.1): the route's note, and the choice where the printer has a queue too.
                    if let note = printer.routeNote.text { Text(note) }
                    if printer.canChooseDirect {
                        Toggle(PrintRouteNote.chooseText, isOn: Binding(get: { printer.choseDirect }, set: { printer.chooseDirect($0) }))
                            .help(PrintRouteNote.chooseTip)
                    }
                    if printer.routeNote.text != nil || printer.canChooseDirect { Divider() }
                    Button("Print a PDF…") { Task { await Printing.printPdf(on: printer, app: app) } }
                    if HandDuplex.offered(twoSided) {
                        Button("Print a PDF on Both Sides by Hand…") { HandDuplexPrinting.printPdf(on: printer, app: app) }
                            .help("This printer prints one side: the fronts print, you put the stack back as shown, then the backs print")
                    }
                    Button("Print Photos…") { printingPhotos = true }
                    Button("Print the Clipboard") { ClipboardPrinting.print(on: printer, app: app) }
                        .keyboardShortcut("v", modifiers: [.command, .shift])
                        .help("Print what you copied: text laid out on pages, a picture in Print Photos, PDFs and pictures copied in Finder as they are")
                    Divider()
                    // Copy says why it can't copy (no scanner, connecting, nowhere to print), as Windows' Copy tab.
                    Button("Copy…") { copying = true }
                        .help("Scan and print in one step: copies, 2 or 4 pages per sheet, preview")
                    if printer.canScan { Button("Copy an ID Card…") { copyingCard = true } }
                    if printer.printerCopier != nil {
                        Button("Copy on the Printer…") { copyingOnPrinter = true }
                            .help("With its control panel's settings; no macOS queue needed")
                    }
                } label: {
                    Label("Print", systemImage: "printer")
                }
                .help(printer.route == .direct ? printer.routeNote.text ?? String(localized: "Print on \(printer.name)")
                      : printer.queueName == nil ? String(localized: "Print (choose the printer in the print panel: macOS has no printer set up for this one yet)")
                      : String(localized: "Print on \(printer.name)"))
            } }
            if printer.canScan || !leftOver.isEmpty || printer.hasDeviceSettings {
                ToolbarItem(placement: .principal) {
                    Picker("View", selection: $tab) {
                        Text("Status").tag(Tab.status)
                        if printer.canScan || !leftOver.isEmpty { Text("Scan").tag(Tab.scan) }
                        if printer.hasDeviceSettings { Text("Settings").tag(Tab.settings) }
                    }
                    .pickerStyle(.segmented)
                    .help("Show the printer's status, or scan")
                }
            }
        }
    }

    private var status: some View {
        ScrollViewReader { proxy in
            statusCards
                .onChange(of: app.paneRequest, initial: true) { _, request in
                    guard request == .printQueue else { return }
                    let queue = printer.queueName
                    Task { @MainActor in // after the tab shows; then handled, so the next job's notification asks again
                        if let queue { withAnimation { proxy.scrollTo(queue, anchor: .top) } }
                        if app.paneRequest == .printQueue { app.paneRequest = nil }
                    }
                }
        }
    }

    private var statusCards: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                header
                StatusCard(printer: printer) { tab = .settings }
                if let scanner = app.scannerNeedingDriver(for: printer) { NeedsDriverLine(device: scanner) }
                if printer.isNetwork { SetUpCard(printer: printer).id(printer.id) }
                if !printer.view.supplies.isEmpty {
                    SuppliesSection(printer: printer)
                } else if let source = printer.view.suppliesSource { // a queue printer that reports no levels (roadmap 3.6)
                    VStack(alignment: .leading, spacing: 6) {
                        Text("Supplies").font(.headline)
                        Text(source).foregroundStyle(.secondary)
                    }
                    .accessibilityElement(children: .combine)
                }
                if printer.queueName != nil || printer.route == .direct {
                    // Straight to the printer (roadmap 2.1): the printer's own job list, with the route's note.
                    PrintQueueCard(queue: printer.queueName, printer: printer.isNetwork ? printer : nil, app: app)
                        .id("\(printer.queueName ?? "")|\(printer.route == .direct)|\(printer.routeNote)")
                }
                PrinterSharingCard(printer: printer)
                if printer.isNetwork && printer.view.isOnline { MaintenanceCard(printer: printer).id(printer.id) }
                details
            }
            .padding(24)
            .frame(maxWidth: 820, alignment: .leading)
        }
    }

    private var header: some View {
        HStack(spacing: 14) {
            Image(systemName: "printer.fill")
                .font(.system(size: 34))
                .foregroundStyle(.secondary)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(printer.name).font(.title2.bold()).textSelection(.enabled)
                if let model = printer.view.model ?? printer.model, model != printer.name {
                    Text(model).foregroundStyle(.secondary).textSelection(.enabled)
                }
            }
        }
    }

    private var details: some View {
        let v = printer.view
        return VStack(alignment: .leading, spacing: 10) {
            Text("Details").font(.headline)
            Grid(alignment: .leadingFirstTextBaseline, horizontalSpacing: 16, verticalSpacing: 6) {
                if let d = printer.destination {
                    if let address = CupsQueues.address(d) { row(String(localized: "Address"), address) }
                    row(String(localized: "macOS queue"), d.name)
                } else {
                    row(String(localized: "Address"), printer.host)
                }
                if !v.interfaces.isEmpty { row(String(localized: "Connected over"), v.interfaces.joined(separator: ", ")) }
                if let firmware = v.firmware, !firmware.display.isEmpty { row(String(localized: "Firmware"), firmware.display) }
                if let location = v.location { row(String(localized: "Location"), location) }
                if let u = v.usage {
                    if let n = u.totalImpressions { row(String(localized: "Pages printed"), n.formatted()) }
                    if let n = u.duplexSheets { row(String(localized: "Two-sided sheets"), n.formatted()) }
                    if let n = u.scanImages { row(String(localized: "Pages scanned"), n.formatted()) }
                    if let n = u.jamEvents { row(String(localized: "Paper jams"), n.formatted()) }
                }
                ForEach(PrinterReadiness.rows(printer), id: \.label) { r in row(r.label, r.value) }
            }
            if let warning = PrinterReadiness.scanWarning(printer) {
                Label(warning, systemImage: "exclamationmark.triangle")
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private func row(_ label: String, _ value: String) -> some View {
        GridRow {
            Text(label).foregroundStyle(.secondary).gridColumnAlignment(.trailing)
            Text(value).textSelection(.enabled)
        }
    }
}

/// The printer's state in words, its alerts, and "This is my printer" when another device has its address.
/// "Set up in macOS" (the Windows app's Set up in Windows): offered while macOS has no queue for a network printer that's
/// connected, so other apps can print to it too.
struct SetUpCard: View {
    let printer: PrinterModel
    @Environment(AppModel.self) private var app
    @State private var working = false
    @State private var message: String?
    @State private var done = false

    var body: some View {
        if (printer.queueName == nil && app.destinations != nil && printer.view.isOnline) || message != nil {
            VStack(alignment: .leading, spacing: 8) {
                if printer.queueName == nil {
                    Text("macOS has no printer set up for this one, so other apps can't print to it.")
                        .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                if let message { Text(message).fixedSize(horizontal: false, vertical: true) }
                HStack {
                    if printer.queueName == nil {
                        Button("Set Up in macOS") { Task { await setUp() } }.disabled(working)
                        if message != nil && !done { Button("Open Printers & Scanners") { NSWorkspace.shared.open(SystemSettings.printers) } }
                    }
                    if working {
                        ProgressView().controlSize(.small)
                        Text("macOS is reading what the printer can do…").foregroundStyle(.secondary)
                    }
                }
            }
        }
    }

    private func setUp() async {
        working = true
        message = nil
        message = await app.setUpQueue(for: printer)
        done = printer.queueName != nil
        working = false
    }
}

struct StatusCard: View {
    let printer: PrinterModel
    /// The firmware notice's Firmware Settings: the pane shows the Settings tab.
    var openSettings: () -> Void = {}
    @Environment(AppModel.self) private var app
    @State private var confirmAccept = false
    @State private var fixing = false

    var body: some View {
        let v = printer.view
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Image(systemName: symbol).foregroundStyle(printer.tone == .unknown ? .secondary : printer.tone.color).font(.title3)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 4) {
                    Text(v.statusMessage).font(.title3.weight(.semibold))
                    if let detail = v.statusDetail { Text(detail).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true) }
                    if let panel = v.statusPanel {
                        Text("On the printer's panel: \(panel)").font(.callout).foregroundStyle(.secondary).textSelection(.enabled)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
                if v.phase == .connecting { ProgressView().controlSize(.small) }
            }
            ForEach(Array(v.alerts.enumerated()), id: \.offset) { _, alert in
                Label {
                    Text(alert.message)
                } icon: {
                    Image(systemName: alert.severity == .error ? "xmark.octagon.fill" : alert.severity == .warning ? "exclamationmark.triangle.fill" : "info.circle")
                        .foregroundStyle(alert.severity == .error ? .red : alert.severity == .warning ? .orange : .secondary)
                }
            }
            if let origin = v.statusOrigin { // a queue printer: macOS's queue, or the printer itself (roadmap 3.6)
                Text("Status and supply levels from \(origin)").font(.caption).foregroundStyle(.secondary)
            }
            HStack {
                if printer.needsFixing { Button("Fix It…") { fixing = true } }
                if v.offersAcceptDevice { Button("This Is My Printer…") { confirmAccept = true } }
            }
            if let notice = v.firmwareNotice { FirmwareNoticeView(printer: printer, notice: notice, openSettings: openSettings) }
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(.background.secondary, in: .rect(cornerRadius: 10))
        .accessibilityElement(children: .contain)
        .sheet(isPresented: $fixing) { OfflineFixerSheet(printer: printer, app: app) }
        .onChange(of: app.paneRequest, initial: true) { _, request in
            guard request == .fix else { return }
            app.paneRequest = nil
            if printer.needsFixing { fixing = true }
        }
        .confirmationDialog("Use the device that now answers at \(printer.host) as \(printer.name)?", isPresented: $confirmAccept) {
            Button("This Is My Printer") { printer.acceptDevice() }
        } message: {
            Text("Only do this if it really is this printer, for example after a repair, a reset or a new network board gave it a new ID. Otherwise it's another device that took the printer's address.")
        }
    }

    private var symbol: String {
        switch printer.tone {
        case .unknown: "circle.dotted"
        case .ok: "checkmark.circle.fill"
        case .warning: "exclamationmark.triangle.fill"
        case .error: "xmark.octagon.fill"
        case .off: "powersleep"
        }
    }
}

/// The firmware watch's notice on the status card (roadmap 1.5; the Windows app's): the change, why it matters, and where to
/// act on it: the Settings tab's Firmware section for an HP printer whose settings Inkvolt Print writes, else its web page.
struct FirmwareNoticeView: View {
    let printer: PrinterModel
    let notice: FirmwareChange
    let openSettings: () -> Void

    var body: some View {
        let hp = printer.hasDeviceSettings
        VStack(alignment: .leading, spacing: 4) {
            Label {
                Text(notice.text).fontWeight(.semibold).fixedSize(horizontal: false, vertical: true)
            } icon: {
                Image(systemName: "cpu").foregroundStyle(.secondary)
            }
            Text(hp ? Self.hintHp : Self.hintOther).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 16) {
                if hp {
                    Button("Firmware Settings") { openSettings() }
                } else if let page = printer.webPage {
                    Button("Printer Web Page") { NSWorkspace.shared.open(page) }
                }
                Button("Dismiss") { printer.dismissFirmwareNotice() }
            }
            .buttonStyle(.link)
        }
        .padding(.top, 4)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(notice.text)
    }

    static let hintHp = String(localized: "If it came from HP, cartridges with non-HP chips may stop working. Keep My Cartridges Working, under Firmware on the Settings tab, turns automatic updates off.")
    static let hintOther = String(localized: "Firmware updates can change which cartridges a printer accepts. The printer's web page has its update settings.")
}

/// One supply: its colour, level, how long it lasts, and what replaces it.
struct SupplyCard: View {
    let supply: SupplyText
    /// From the supply history: days left and pages on this cartridge, or why not yet (roadmap 1.1).
    var historyLine: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 8) {
                Swatch(code: supply.colorCode)
                Text(supply.name).font(.callout.weight(.medium)).lineLimit(2)
                Spacer(minLength: 4)
                Text(supply.percentText).font(.title3.monospacedDigit().weight(.semibold))
            }
            if let fraction = supply.fraction {
                ProgressView(value: fraction).tint(tint)
            }
            if let headline = supply.headline {
                Text(headline).font(.callout).foregroundStyle(supply.level == .ok ? .secondary : tint)
            }
            if let cartridge = supply.cartridge {
                Text(cartridge).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            }
            if let historyLine {
                Text(historyLine).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(12)
        .background(.background.secondary, in: .rect(cornerRadius: 8))
        .accessibilityElement(children: .ignore)
        .accessibilityLabel([supply.accessibleText, historyLine].compactMap { $0 }.joined(separator: ", "))
    }

    private var tint: Color {
        switch supply.level {
        case .ok: .accentColor
        case .low: .orange
        case .empty: .red
        }
    }
}

/// K, C, M, Y or #RRGGBB as a dot; none for a supply without a colour.
struct Swatch: View {
    let code: String?

    var body: some View {
        if let color = Self.color(code) {
            Circle().fill(color).overlay(Circle().strokeBorder(.primary.opacity(0.2))).frame(width: 12, height: 12).accessibilityHidden(true)
        }
    }

    static func color(_ code: String?) -> Color? {
        guard let code = code?.trimmingCharacters(in: .whitespaces).uppercased(), !code.isEmpty else { return nil }
        switch code {
        case "K": return .black
        case "C": return .cyan
        case "M": return Color(red: 0.85, green: 0.1, blue: 0.55)
        case "Y": return .yellow
        default:
            guard code.hasPrefix("#"), code.count == 7, let rgb = Int(code.dropFirst(), radix: 16) else { return nil }
            return Color(red: Double(rgb >> 16 & 0xFF) / 255, green: Double(rgb >> 8 & 0xFF) / 255, blue: Double(rgb & 0xFF) / 255)
        }
    }
}
