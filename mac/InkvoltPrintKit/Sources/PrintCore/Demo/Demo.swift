import Foundation
import Synchronization

/// Demo mode's made-up network (the Windows app's `Demo`): printers that answer from the scrubbed test fixtures and never
/// reach the network, so the app can be tried (and reviewed) without a printer.
/// - The HP laser at `FixtureTransport.demoHost`: LEDM and eSCL (`m234dw`, with `hp-demo`'s additions: its hand-written copy
///   and Scan to Computer documents, and `panel`'s made-up list of computers).
/// - An inkjet that isn't HP's, at `inkjetHost`: IPP and eSCL (`inkjet-demo`), its feeder sending PDF only (`feederPdfOnly`).
/// - An office laser remembered at `officeOldHost`, where nothing answers; it answers at `officeNewHost` (the offline fixer's
///   case).
/// - A newer HP colour laser at `cdmHost` that answers CDM only (`cdm-laser`).
/// - A laser at `snmpHost` that answers SNMP only (`snmp-demo/workgroup-laser.txt`), and an unlisted one at `unlistedHost`.
public enum Demo {
    /// The fixtures' (fake) UUID.
    public static let uuid = "12345678-1234-4abc-8def-123456789abc"
    public static let inkjetUuid = "2f1e6c3a-5b7d-4e8f-9a0b-1c2d3e4f5a6b"
    public static let officeUuid = "3c9a7e51-8d2b-4f60-a1e4-5b7c9d0e2f13"
    public static let cdmUuid = "4d1e2c3b-0a9f-4e8d-b7c6-5a4b3c2d1e0f"

    public static let inkjetHost = "192.0.2.11"
    public static let officeOldHost = "192.0.2.12", officeNewHost = "192.0.2.23"
    public static let cdmHost = "192.0.2.13"
    public static let snmpHost = "192.0.2.14", snmpQueueHost = "192.0.2.15"
    public static let unlistedHost = "192.0.2.16"

    /// The made-up network's HTTP and SNMP. `fixtures`: the folder holding `m234dw`, `hp-demo`, `inkjet-demo`, `cdm-laser` and
    /// `snmp-demo` (the app bundle's `Demo` folder; the tests' Fixtures folder). `scanPage`: the made-up scanners' pages, a JPEG
    /// for (page, width, height in 1/300 inch), one of `DemoScan`'s. The glass gives a letter at the area asked for (photos
    /// when `scanSetup` says so); the feeder holds three pages, letter size, or a batch with a separator sheet. Nil: the demo
    /// printers can't scan.
    public static func network(fixtures: URL, scanPage: (@Sendable (Int, Int, Int) -> [UInt8])? = nil)
        -> (http: any HttpTransport, snmp: any SnmpTransport) {
        @Sendable func read(_ folder: String, _ name: String) -> [UInt8]? {
            (try? Data(contentsOf: fixtures.appendingPathComponent(folder).appendingPathComponent(name))).map(Array.init)
        }
        @Sendable func laser(_ name: String) -> [UInt8]? { read("m234dw", name) ?? read("hp-demo", name) }
        var area: (@Sendable (Int, Int) -> [UInt8])?
        var feeder: (@Sendable () -> [[UInt8]]?)?
        if let scanPage {
            area = { w, h in
                scanPage(scanSetup.glassPage, w, h)
            }
            feeder = { scanSetup.feederPages.map { scanPage($0, 2550, 3300) } }
        }
        let panel = FakeScanToComputer(FixtureTransport(document: laser, scanArea: area, feederBatch: feeder))
        madePanel.withLock { if $0 == nil { $0 = panel } } // the app's, made first; a Fleet read's network has its own
        let http = HostRouter([
            FixtureTransport.demoHost: panel,
            inkjetHost: FixtureTransport(document: { name in
                guard let bytes = read("inkjet-demo", name) else { return nil }
                return name.hasSuffix("ScannerCapabilities.xml") ? feederPdfOnly(bytes) : bytes
            }, scanArea: area, feederBatch: feeder),
            // The office laser answers only at its new address: the HP fixtures under its own name and UUID.
            officeNewHost: FixtureTransport(document: { name in
                guard let bytes = laser(name) else { return nil }
                guard name.hasSuffix("ProductConfigDyn.xml") || name.hasSuffix("ScannerCapabilities.xml") else { return bytes }
                return Array(String(decoding: bytes, as: UTF8.self).replacingOccurrences(of: "HP LaserJet MFP M234dw", with: "Demo office laser")
                    .replacingOccurrences(of: uuid, with: officeUuid).utf8)
            }),
            cdmHost: FixtureTransport(document: { read("cdm-laser", $0) }),
        ])
        func agent(_ name: String, _ change: (String) -> String = { $0 }) -> any SnmpTransport {
            let text = change(String(decoding: read("snmp-demo", name) ?? [], as: UTF8.self))
            return SnmpAgent((try? SnmpAgent.parseWalk(text)) ?? [])
        }
        let snmp = SnmpRouter([
            snmpHost: agent("workgroup-laser.txt"),
            snmpQueueHost: agent("color-mfp.txt"),
            unlistedHost: agent("workgroup-laser.txt") {
                $0.replacingOccurrences(of: "Demo Laser 5200 Series", with: "Demo Laser 3100").replacingOccurrences(of: "Demo Laser 5200", with: "Demo Laser 3100")
                    .replacingOccurrences(of: "DEMO0005200", with: "DEMO0003100").replacingOccurrences(of: "demo-laser", with: "basement-laser")
                    .replacingOccurrences(of: "Office, 2nd floor", with: "Basement")
            },
        ])
        return (http, snmp)
    }

    private static let madePanel = Mutex<FakeScanToComputer?>(nil)

    /// The HP laser's panel (Scan to Computer, roadmap 2.2): the made-up list this Mac goes on, one for the whole run so it
    /// outlives each connection, in front of the laser's documents (the first `network`'s). `--report … --scan-button press`
    /// presses it.
    public static var panel: FakeScanToComputer? { madePanel.withLock { $0 } }

    /// The made-up USB scanners' buttons (roadmap 2.2): the USB laser's scanner has a Scan button, the photo flatbed none.
    public static let scannerButtons = FakeScannerButtons([
        FakeScannerButtons.Scanner(id: laserScanner.id, buttons: ["scan"]),
        FakeScannerButtons.Scanner(id: flatbed.id, buttons: nil),
    ])

    /// The capabilities with JPEG taken out of the named "feeder" profile (the part before the glass's): the demo inkjet's
    /// feeder sends PDF only (roadmap 1.3: some feeders offer nothing else), so the review shows the pictures taken out of each
    /// PDF, and a PDF saved without changes is the scanner's own (the Windows demo's `FeederPdfOnly`).
    public static func feederPdfOnly(_ capabilities: [UInt8]) -> [UInt8] {
        let text = String(decoding: capabilities, as: UTF8.self)
        guard let glass = text.range(of: "<scan:Platen>") else { return capabilities }
        let feeder = String(text[..<glass.lowerBound])
            .replacingOccurrences(of: #"\s*<(pwg:DocumentFormat|scan:DocumentFormatExt)>image/jpeg</\1>"#, with: "", options: .regularExpression)
        return Array((feeder + text[glass.lowerBound...]).utf8)
    }

    /// Search my network on the made-up network: 253 addresses over about three seconds, finding the HP laser and the
    /// SNMP-only laser (both listed already) and `unlistedHost`. Nothing reaches the network.
    public static func searchNetwork(found: @escaping @Sendable (String) -> Void, progress: @escaping @Sendable (SearchProgress) -> Void) async throws {
        let total = 253
        let printers = [10: FixtureTransport.demoHost, 14: snmpHost, 16: unlistedHost]
        for i in 1...total {
            if i % 16 == 0 { try await Task.sleep(for: .milliseconds(180)) }
            if let host = printers[i] { found(host) }
            progress(SearchProgress(checked: i, total: total))
        }
    }

    /// The made-up Mac's print queues: a USB laser discovery can't see (toner low as its queue says), a printer shared from
    /// another Mac that is off, a colour MFP on a raw socket at `snmpQueueHost` with a job waiting, and two that stay out of
    /// the list: a PDF writer (virtual) and the demo HP laser's own queue (its device URI carries the printer's UUID).
    public static let destinations: [CupsDestination] = [
        CupsDestination(name: "Demo_USB_laser", options: [
            "printer-info": "Demo USB laser", "device-uri": "ippusb://Demo%20Laser%202100._ipp._tcp.local./", "printer-make-and-model": "Demo Laser 2100",
            "printer-type": "4", "printer-state": "3", "printer-state-reasons": "toner-low-warning", "printer-is-accepting-jobs": "true",
            "printer-is-shared": "false",
            "marker-names": "Black Toner", "marker-levels": "12", "marker-low-levels": "15", "marker-types": "toner", "marker-colors": "#000000",
        ], jobs: 0),
        CupsDestination(name: "Front_desk_demo_mac", options: [
            "printer-info": "Front desk @ demo-mac", "device-uri": "dnssd://Front%20desk%20%40%20demo-mac._ipp._tcp.local./cups?uuid=5e6f7a8b-9c0d-4e1f-a2b3-c4d5e6f7a8b9",
            "printer-make-and-model": "Demo Inkjet 3700 Series", "printer-type": "\(4 | CupsDestination.TypeBit.remote)", "printer-state": "3",
            "printer-state-reasons": "offline-report", "printer-is-accepting-jobs": "true",
        ], jobs: 0),
        CupsDestination(name: "Office_color_MFP", options: [
            "printer-info": "Office color MFP", "device-uri": "socket://\(snmpQueueHost)", "printer-make-and-model": "Demo Color MFP 4400",
            "printer-location": "Copy room", "printer-type": "8", "printer-state": "4", "printer-state-reasons": "none", "printer-is-accepting-jobs": "true",
            "printer-is-shared": "false",
        ], jobs: 1),
        CupsDestination(name: "PDFwriter", options: ["printer-info": "PDFwriter", "device-uri": "pdfwriter:/", "printer-type": "4", "printer-state": "3"]),
        CupsDestination(name: "HP_LaserJet_MFP_M234dw_demo", options: [
            "printer-info": "HP LaserJet MFP M234dw (demo)", "device-uri": "dnssd://Demo%20printer._ipp._tcp.local./?uuid=\(uuid)",
            "printer-make-and-model": "HP LaserJet MFP M234dw - IPP Everywhere", "printer-type": "4", "printer-state": "3",
        ]),
    ]

    /// Demo mode's print queues: `destinations`, with made-up jobs (yours, and one from someone else) in the office MFP's
    /// queue and the demo HP laser's own, which can be cancelled; nothing prints.
    public static func queues(now: Date = Date()) -> FixedQueues {
        FixedQueues(destinations, jobs: [
            "Office_color_MFP": [
                QueueJob(id: 41, name: "Quarterly report.pdf", pages: 12, pagesPrinted: 3, state: .processing, submitted: now.addingTimeInterval(-240), owner: "you"),
                QueueJob(id: 42, name: "Team photo.jpg", pages: 1, state: .pending, submitted: now.addingTimeInterval(-60), owner: "alex"),
            ],
            "HP_LaserJet_MFP_M234dw_demo": [
                QueueJob(id: 17, name: "Boarding pass.pdf", pages: 2, state: .pending, submitted: now.addingTimeInterval(-30), owner: "you"),
            ],
        ], user: "you")
    }

    /// The made-up state: the demo printers remembered, the HP laser selected. Kept in memory only.
    public static func state() -> PrintState {
        var s = PrintState()
        let demo = FixtureTransport.demoHost
        s.printers = [
            KnownPrinter(uuid: uuid, name: "Demo printer", host: demo, esclRoot: "http://\(demo)/eSCL/"),
            KnownPrinter(uuid: inkjetUuid, name: "Demo inkjet", host: inkjetHost, esclRoot: "http://\(inkjetHost)/eSCL/",
                         ippUri: "http://\(inkjetHost):631/ipp/print"),
            KnownPrinter(uuid: officeUuid, name: "Demo office laser", host: officeOldHost, esclRoot: "http://\(officeOldHost)/eSCL/"),
            KnownPrinter(uuid: cdmUuid, name: "Demo color laser (CDM)", host: cdmHost),
            // Added by address, as an SNMP-only printer is (no UUID: its id comes from the address).
            KnownPrinter(uuid: PrinterId.normalize(nil, host: snmpHost), name: "Demo Laser 5200 Series", host: snmpHost,
                         snmp: SnmpDevice(serialNumber: "DEMO0005200", model: "Demo Laser 5200 Series", systemName: "demo-laser")),
        ]
        s.selectedUuid = uuid
        // The firmware watch's notice (roadmap 1.5): the demo printer had an older version until today's connection.
        s.firmware = [uuid: FirmwareRecord("2023-11-02", Day(2025, 11, 20))]
        return s
    }
}

/// The demo scanners' pages, by number (`Demo.network`'s `scanPage`).
public enum DemoScan {
    public static let letter = 0, crooked = 1, blank = 2, separatorSheet = 3, crookedLeft = 4, photos = 5
    /// The letter on yellowed paper lying on the lid, a line in Russian on it: the glass's page when the scan crops to the
    /// paper (roadmap 2.3's clean up, and a searchable PDF's text in another script).
    public static let onLid = 6
    /// The feeder's three pages.
    public static let feeder = [letter, crooked, blank]
    /// A sheet with nothing on it but a 1.5 in QR code saying PATCHT, a little crooked (as Paperless-ngx prints them).
    public static let qrSheet = 21
    /// The feeder's batch (the Windows demo's): three documents: a straight page and a crooked one, a Patch T sheet, a page, a
    /// blank sheet, the QR sheet, a crooked page. Split at patch or QR codes, that's three files (the blank page skipped); at
    /// those or blank pages, three too (the blank and the QR sheet are one split).
    public static let batch = [letter, crooked, separatorSheet, letter, blank, qrSheet, crookedLeft]

    /// Page `n` (1 to 6) of a short report of made-up prose (roadmap 4.1 and 4.3); pages 3 and 4 are one sheet fed upside
    /// down. Real letters, so the review can tell which way is up.
    public static func reportPage(_ n: Int) -> Int { 10 + n }
    public static let reportPages = 11...16
    public static func isUpsideDown(_ page: Int) -> Bool { page == reportPage(3) || page == reportPage(4) }

    /// The Windows demo's stack of three two-sided sheets, pages 1 to 6, as a one-sided feeder sends it: the fronts (1, 3, 5),
    /// then turned over, the backs last sheet first (6, 4, 2).
    public static let stackFronts = [reportPage(1), reportPage(3), reportPage(5)]
    public static let stackBacks = [reportPage(6), reportPage(4), reportPage(2)]

    /// An order form on the glass (roadmap 4.7, the Windows demo's punched form): red rules with black print over them, a blue
    /// pen's line, and three punch holes down its left edge.
    public static let punchedForm = 7

    /// The two halves of a 14-inch-wide plan scanned on a letter glass (roadmap 4.8): its left 8.5 inches, then its right 8.5
    /// inches, three inches of it on both.
    public static let leftHalf = 8, rightHalf = 9

    /// A made-up hardware store's invoice (roadmap 4.11 and 4.14): its name as the heading, an invoice number, a date, its items
    /// and a paragraph of terms, so a name can be read from the page and the page saved as Word or text.
    public static let invoice = 20
}

/// Which pass of a turned stack (`TurnedStack`) the demo feeder's next scan is (the Windows demo's `StackSide`).
public enum DemoStackSide: Sendable { case fronts, backs }

/// What the demo scanners hold next, set by the Scan tab (the Windows demo's `FeederBatch`, `PhotosOnGlass`, `StackSide`): a
/// batch in the feeder when the scan splits into files, photos on the glass when it looks for them, a sheet on the lid
/// (`DemoScan.onLid`) when it crops to the paper, a turned stack's fronts or backs.
public final class DemoScanSetup: Sendable {
    private let state = Shared((batch: false, photos: false, lid: false, stack: DemoStackSide?.none, form: false))
    private let held = Shared(Int?.none)
    private let fed = Shared(Int?.none)

    /// The glass's page now: one laid there by `hold` (`--report`), photos, the punched form (a scan that drops a color or
    /// removes holes), the sheet on the lid, or the letter.
    public var glassPage: Int {
        if let page = held.withLock({ $0 }) { return page }
        return state.withLock { $0.photos ? DemoScan.photos : $0.form ? DemoScan.punchedForm : $0.lid ? DemoScan.onLid : DemoScan.letter }
    }

    /// Lays `page` on the glass whatever the scan asks for (nil: as it asks): a plan's halves for Join with the Next Page….
    public func hold(_ page: Int?) { held.withLock { $0 = page } }

    public init() {}

    public var feederBatch: Bool { state.withLock { $0.batch } }
    public var photosOnGlass: Bool { state.withLock { $0.photos } }
    public var paperOnLid: Bool { state.withLock { $0.lid } }
    public var stackSide: DemoStackSide? { state.withLock { $0.stack } }

    /// Puts `count` pages in the feeder whatever the scan asks for, its three pages over and over (`--perf-pages`); nil: as it asks.
    public func feed(_ count: Int?) { fed.withLock { $0 = count.map { min(max($0, 1), 1000) } } }

    /// The feeder's pages now: `feed`'s, a turned stack's pass, a batch, or its three pages.
    public var feederPages: [Int] {
        if let count = fed.withLock({ $0 }) { return (0..<count).map { DemoScan.feeder[$0 % DemoScan.feeder.count] } }
        return switch stackSide {
        case .fronts: DemoScan.stackFronts
        case .backs: DemoScan.stackBacks
        case nil: feederBatch ? DemoScan.batch : DemoScan.feeder
        }
    }

    public func prepare(feederBatch: Bool, photosOnGlass: Bool, paperOnLid: Bool = false, turnedStack: DemoStackSide? = nil, markedForm: Bool = false) {
        state.withLock { $0 = (feederBatch && turnedStack == nil, photosOnGlass, paperOnLid, turnedStack, markedForm) }
    }
}

extension Demo {
    public static let scanSetup = DemoScanSetup()

    /// The demo inkjet's paper sizes for Print Photos (the Windows demo's): photo paper, borderless except on Legal.
    public static let photoMedia: [QueueMedia] = {
        func m(_ name: String, _ w: Double, _ h: Double, _ margin: Double) -> QueueMedia {
            QueueMedia(name: name, width: w, height: h, left: margin, top: margin, right: margin, bottom: margin)
        }
        return [
            m("na_letter_8.5x11in", 8.5, 11, 0.12), m("na_letter_8.5x11in.borderless", 8.5, 11, 0),
            m("na_index-4x6_4x6in", 4, 6, 0.12), m("na_index-4x6_4x6in.borderless", 4, 6, 0),
            m("na_5x7_5x7in", 5, 7, 0.12), m("na_5x7_5x7in.borderless", 5, 7, 0),
            m("iso_a4_210x297mm", 210 / 25.4, 297 / 25.4, 0.12), m("iso_a4_210x297mm.borderless", 210 / 25.4, 297 / 25.4, 0),
            m("na_legal_8.5x14in", 8.5, 14, 0.12),
        ]
    }()

    /// The demo inkjet's paper types, qualities and colors (the Windows demo's, as IPP keywords).
    public static let photoJobOptions = QueueJobOptions(
        mediaTypes: ["stationery", "photographic", "photographic-glossy", "photographic-semi-gloss", "photographic-matte"],
        defaultMediaType: "stationery", qualities: [3, 4, 5], defaultQuality: 4, colorModes: ["color", "monochrome"],
        defaultColorMode: "color")
}
