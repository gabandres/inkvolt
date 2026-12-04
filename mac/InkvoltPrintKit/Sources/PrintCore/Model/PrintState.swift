import Foundation
import Synchronization

/// A remembered network printer: found on the network or added by address, so the app connects at once on the next start
/// instead of waiting for discovery.
public struct KnownPrinter: Equatable, Sendable, Codable {
    public var uuid: String
    public var name: String
    public var model: String?
    public var host: String
    public var esclRoot: String?
    /// The IPP URL the printer answered on last time (DNS-SD `rp`, IPPS), tried first on the next start.
    public var ippUri: String?
    /// Set for a printer that answered only SNMP when it was added: what it said about itself. Only these are read over SNMP.
    public var snmp: SnmpDevice?
    /// Its web server's root when that isn't on port 80 or 443 (`PrinterAddress.webRoot`; the Windows app's
    /// `KnownPrinter.WebRoot`): typed with its port, or from its `adminurl`, kept only while LEDM or CDM answers there.
    public var webRoot: String?

    public init(uuid: String, name: String, model: String? = nil, host: String, esclRoot: String? = nil, ippUri: String? = nil,
                snmp: SnmpDevice? = nil, webRoot: String? = nil) {
        self.uuid = uuid
        self.name = name
        self.model = model
        self.host = host
        self.esclRoot = esclRoot
        self.ippUri = ippUri
        self.snmp = snmp
        self.webRoot = webRoot
    }

    /// Where the printer session reaches it. The web root is read back as a scheme and port on its address only.
    public var target: PrinterWhere {
        PrinterWhere(host, esclHint: esclRoot.flatMap { URL(string: $0) }, ippHint: ippUri.flatMap { URL(string: $0) }, snmp: snmp,
                     webHint: PrinterAddress.webRoot(webRoot.flatMap { URL(string: $0) }, host: host))
    }
}

/// What the app remembers between runs (the Windows app's `AppState`, the parts the Mac app has so far). Ids compare
/// without regard to case.
public struct PrintState: Equatable, Sendable, Codable {
    public var printers: [KnownPrinter] = []
    public var selectedUuid: String?
    /// `CertificatePinKey` → SHA-256 of the printer's TLS certificate (trust on first use).
    public var certificatePins: [String: String] = [:]
    /// Printer id → other UUIDs the user confirmed are that printer ("This is my printer").
    public var acceptedUuids: [String: [String]] = [:]
    /// Printers the user removed; discovery doesn't add them back.
    public var forgottenUuids: [String] = []
    /// The menu bar's alerts already shown, per printer (`AlertTracker.shown`).
    public var shownAlerts: [String: [String]] = [:]
    /// The menu bar item and its alerts, as the user set them.
    public var alertSettings = AlertSettings()
    /// The scan presets, as the Windows app stores them (its JSON field names, so the apps read each other's).
    public var scanPresets: ScanPresetSettings?
    /// Preset id → the folder its scans go to, as an app-scoped security bookmark (the sandbox writes only where the user
    /// pointed).
    public var presetFolders: [String: Data] = [:]
    /// Printers seen turning on automatic installs when only the update check was asked for: Notify isn't offered again.
    public var noFirmwareNotify: [String] = []
    /// The Inkvolt Pro licence key, only while it couldn't be kept in the file both Inkvolt apps share (`ProKeyFile`; the
    /// Windows app's `AppState.ProKey`), read and written through `SharedProStore`.
    public var proKey: String?
    /// Printer id → its firmware version, the day first seen and the last change (roadmap 1.5, `FirmwareWatch`; the Windows
    /// app's `AppState.Firmware`).
    public var firmware: [String: FirmwareRecord] = [:]
    /// The files and folders the Batch Print window was given (added, saved a list to, watched), each by its path with its
    /// app-scoped security bookmark, newest last (`BatchPlaceList`): the sandbox lets the command line's `print` and a list
    /// opened later reach them again (roadmap 2.4; no Windows equivalent, Windows has no sandbox). At most `maxBatchPlaces`.
    public var batchPlaces: [BatchPlace] = []
    /// The print log (roadmap 4.9): off when true (on by default, as Windows' `PrintLog` setting).
    public var printLogOff = false
    /// When the print log was turned on (`PrintLogKeeper.since`): CUPS's history is logged from then. Nil before the first
    /// launch that keeps one, and while it's off.
    public var printLogSince: Date?
    /// The last saved scans, newest first (roadmap 4.15, `RecentScans`; the Windows app's `AppState.RecentScans`): kept in
    /// this file, on this Mac only, each with a bookmark of where it was saved.
    public var recentScans: [RecentScan] = []
    /// The printers the person set to print straight to the printer over their macOS queue (roadmap 2.1, `PrintRouting`; the
    /// Windows app's `AppState.DirectPrinters`), by id.
    public var directPrinters: [String] = []
    /// Printer id → its scan button (roadmap 2.2; the Windows app's `AppState.ScanButtons`): on or off, the preset a press
    /// runs, this Mac's place on the printer's panel.
    public var scanButtons: [String: ScanButtonChoice] = [:]
    /// The App Store rating request's progress (`RatingProgress`; the Windows app's `AppState.Rating`).
    public var rating: RatingProgress?
    /// The scanner shared on the network (roadmap 3.1, `ScannerShare`; the Windows app's `AppState.ScannerShare`): none by
    /// default; its UUID kept after sharing is turned off, for the next time.
    public var scannerShare: ScannerShareChoice?

    public static let maxBatchPlaces = 200

    public init() {}

    public init(from decoder: any Decoder) throws {
        // Every field optional, so a file from an older or newer version still loads.
        let c = try decoder.container(keyedBy: CodingKeys.self)
        printers = try c.decodeIfPresent([KnownPrinter].self, forKey: .printers) ?? []
        selectedUuid = try c.decodeIfPresent(String.self, forKey: .selectedUuid)
        certificatePins = try c.decodeIfPresent([String: String].self, forKey: .certificatePins) ?? [:]
        acceptedUuids = try c.decodeIfPresent([String: [String]].self, forKey: .acceptedUuids) ?? [:]
        forgottenUuids = try c.decodeIfPresent([String].self, forKey: .forgottenUuids) ?? []
        shownAlerts = try c.decodeIfPresent([String: [String]].self, forKey: .shownAlerts) ?? [:]
        alertSettings = try c.decodeIfPresent(AlertSettings.self, forKey: .alertSettings) ?? AlertSettings()
        scanPresets = try? c.decodeIfPresent(ScanPresetSettings.self, forKey: .scanPresets)
        presetFolders = (try? c.decodeIfPresent([String: Data].self, forKey: .presetFolders)) ?? [:]
        noFirmwareNotify = try c.decodeIfPresent([String].self, forKey: .noFirmwareNotify) ?? []
        proKey = try? c.decodeIfPresent(String.self, forKey: .proKey)
        firmware = (try? c.decodeIfPresent([String: FirmwareRecord].self, forKey: .firmware)) ?? [:]
        batchPlaces = (try? c.decodeIfPresent([BatchPlace].self, forKey: .batchPlaces)) ?? []
        printLogOff = (try? c.decodeIfPresent(Bool.self, forKey: .printLogOff)) ?? false
        printLogSince = try? c.decodeIfPresent(Date.self, forKey: .printLogSince)
        recentScans = RecentScans.clean((try? c.decodeIfPresent([RecentScan?].self, forKey: .recentScans)) ?? [])
        // A hand edit may leave anything there: only the ids that are text count.
        directPrinters = ((try? c.decodeIfPresent([TextOnly].self, forKey: .directPrinters)) ?? []).compactMap(\.text)
        scanButtons = (try? c.decodeIfPresent([String: ScanButtonChoice].self, forKey: .scanButtons)) ?? [:]
        rating = try? c.decodeIfPresent(RatingProgress.self, forKey: .rating)
        scannerShare = try? c.decodeIfPresent(ScannerShareChoice.self, forKey: .scannerShare)
    }
}

/// One value of a list a person may have edited: its text, or nil when it's anything else (a number, null).
private struct TextOnly: Decodable {
    var text: String?

    init(from decoder: any Decoder) throws { text = try? decoder.singleValueContainer().decode(String.self) }
}

/// The state, shared by the app and the TLS handshakes that store certificate pins (from any thread), and its file: saved
/// whole, atomically, after each change, encoded and written off the caller's thread (`StateFileWriter`; `flush` before
/// quitting). In memory only when there's no file (demo mode).
public final class StateStore: Sendable {
    private let state: Mutex<PrintState>
    private let file: URL?
    private let writer: StateFileWriter<PrintState>?

    /// Loads `file`; a missing or unreadable file starts empty (an unreadable one is kept aside as `.bad`).
    public init(file: URL?) {
        self.file = file
        var loaded = PrintState()
        if let file, let data = try? Data(contentsOf: file) {
            if let state = try? JSONDecoder().decode(PrintState.self, from: data) {
                loaded = state
            } else {
                try? FileManager.default.removeItem(at: file.appendingPathExtension("bad"))
                try? FileManager.default.moveItem(at: file, to: file.appendingPathExtension("bad"))
            }
        }
        state = Mutex(loaded)
        writer = file.map { file in StateFileWriter(write: { try Self.save($0, to: file) }, log: { _ in }) }
    }

    /// In memory only, starting from `state`.
    public init(memory state: PrintState) {
        file = nil
        writer = nil
        self.state = Mutex(state)
    }

    /// Waits, at most `timeout` seconds, until every change so far is in the file. False: still writing.
    @discardableResult
    public func flush(_ timeout: Double = 2) -> Bool { writer?.flush(timeout) ?? true }

    public var isInMemory: Bool { file == nil }

    public var current: PrintState { state.withLock { $0 } }

    public func read<T: Sendable>(_ body: (PrintState) -> T) -> T { state.withLock { body($0) } }

    /// Changes the state and saves it when it changed.
    @discardableResult
    public func change<T: Sendable>(_ body: (inout PrintState) -> T) -> T {
        state.withLock { s in
            let before = s
            let result = body(&s)
            // Handed over under the lock, so the writer always holds the newest of two changes made at once.
            if s != before { writer?.write(s) }
            return result
        }
    }

    private static func save(_ s: PrintState, to file: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(s)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: file, options: .atomic)
    }

    // MARK: Printers

    /// Remembers a printer, replacing what was remembered under its id.
    public func remember(_ printer: KnownPrinter) {
        change { s in
            if let i = s.printers.firstIndex(where: { same($0.uuid, printer.uuid) }) {
                s.printers[i] = printer
            } else {
                s.printers.append(printer)
            }
        }
    }

    /// Forgets the printer and hides it from discovery.
    public func remove(_ id: String) {
        change { s in
            s.printers.removeAll { same($0.uuid, id) }
            for key in s.firmware.keys where same(key, id) { s.firmware[key] = nil }
            for key in s.scanButtons.keys where same(key, id) { s.scanButtons[key] = nil }
            if !s.forgottenUuids.contains(where: { same($0, id) }) { s.forgottenUuids.append(id) }
            s.directPrinters.removeAll { same($0, id) }
            if s.selectedUuid.map({ same($0, id) }) == true { s.selectedUuid = nil }
        }
    }

    /// The person chose straight to the printer for it (`PrintRouting.choseDirect`).
    public func printsDirect(_ id: String) -> Bool { read { $0.directPrinters.contains { same($0, id) } } }

    public func setPrintsDirect(_ id: String, _ direct: Bool) {
        change { s in
            s.directPrinters.removeAll { same($0, id) }
            if direct { s.directPrinters.append(id) }
        }
    }

    public func isForgotten(_ id: String) -> Bool { read { $0.forgottenUuids.contains { same($0, id) } } }

    /// Added again by address: discovery may list it again.
    public func unforget(_ id: String) { change { $0.forgottenUuids.removeAll { same($0, id) } } }

    public func accepted(_ id: String) -> [String] { read { s in s.acceptedUuids.first { same($0.key, id) }?.value ?? [] } }

    public func accept(_ id: String, _ uuids: [String]) {
        change { s in
            let key = s.acceptedUuids.keys.first { same($0, id) } ?? id
            var list = s.acceptedUuids[key] ?? []
            for u in uuids where !list.contains(where: { same($0, u) }) { list.append(u) }
            s.acceptedUuids[key] = list
        }
    }

    /// Moves everything kept under a printer's old id to its new one (the Windows app's `RenamePrinterId`): its pins,
    /// accepted UUIDs, place among the forgotten, firmware record and Notify flag, and the selection. What the new id has
    /// already stays.
    public func rename(_ oldId: String, _ newId: String) {
        guard !same(oldId, newId) else { return }
        change { s in
            for key in s.certificatePins.keys where CertificatePinKey.belongs(key, to: oldId) {
                let pin = s.certificatePins.removeValue(forKey: key)
                let moved = newId + key.dropFirst(oldId.count)
                if s.certificatePins[moved] == nil { s.certificatePins[moved] = pin }
            }
            if let key = s.acceptedUuids.keys.first(where: { same($0, oldId) }), let accepted = s.acceptedUuids.removeValue(forKey: key),
               !s.acceptedUuids.keys.contains(where: { same($0, newId) }) {
                s.acceptedUuids[newId] = accepted
            }
            s.forgottenUuids = s.forgottenUuids.map { same($0, oldId) ? newId : $0 }
            if let key = s.firmware.keys.first(where: { same($0, oldId) }), let record = s.firmware.removeValue(forKey: key),
               !s.firmware.keys.contains(where: { same($0, newId) }) {
                s.firmware[newId] = record
            }
            s.noFirmwareNotify = s.noFirmwareNotify.map { same($0, oldId) ? newId : $0 }
            if s.directPrinters.contains(where: { same($0, oldId) }) {
                s.directPrinters.removeAll { same($0, oldId) || same($0, newId) }
                s.directPrinters.append(newId)
            }
            if let key = s.scanButtons.keys.first(where: { same($0, oldId) }), let button = s.scanButtons.removeValue(forKey: key),
               !s.scanButtons.keys.contains(where: { same($0, newId) }) {
                s.scanButtons[newId] = button
            }
            if s.selectedUuid.map({ same($0, oldId) }) == true { s.selectedUuid = newId }
        }
    }

    // MARK: Scan button

    /// The printer's scan button as last chosen (nil: never turned on or changed).
    public func scanButton(_ id: String) -> ScanButtonChoice? { read { s in s.scanButtons.first { same($0.key, id) }?.value } }

    /// Keeps the choice and saves (when it changed).
    public func setScanButton(_ id: String, _ choice: ScanButtonChoice) {
        change { s in s.scanButtons[s.scanButtons.keys.first { same($0, id) } ?? id] = choice }
    }

    // MARK: Firmware

    /// The printer's firmware record (`FirmwareWatch`), if one is kept.
    public func firmware(_ id: String) -> FirmwareRecord? { read { s in s.firmware.first { same($0.key, id) }?.value } }

    /// Keeps the record (and saves, when it differs from the one kept).
    public func setFirmware(_ id: String, _ record: FirmwareRecord) {
        change { s in s.firmware[s.firmware.keys.first { same($0, id) } ?? id] = record }
    }

    /// The printer's record as its printer monitor keeps it, the day from this Mac's clock.
    public func firmwareMemory(_ id: String) -> FirmwareMemory {
        FirmwareMemory(get: { self.firmware(id) }, set: { self.setFirmware(id, $0) })
    }

    /// False once the printer read back automatic installs after Notify was written.
    public func keepsFirmwareNotify(_ id: String) -> Bool { read { !$0.noFirmwareNotify.contains { same($0, id) } } }

    public func setNoFirmwareNotify(_ id: String) {
        change { s in if !s.noFirmwareNotify.contains(where: { same($0, id) }) { s.noFirmwareNotify.append(id) } }
    }

    // MARK: Certificate pins

    /// The printer's pins, for its connections (`PrinterRecipe.pin`).
    public func pins(_ id: String) -> any CertificatePin { Pins(store: self, id: id) }

    public func pin(_ id: String, port: Int) -> String? {
        let key = CertificatePinKey.key(id, port: port)
        return read { s in s.certificatePins.first { same($0.key, key) }?.value }
    }

    /// Never overwrites a pin; returns the one stored.
    public func setPinIfAbsent(_ id: String, port: Int, _ sha256Hex: String) -> String {
        let key = CertificatePinKey.key(id, port: port)
        return change { s in
            if let stored = s.certificatePins.first(where: { same($0.key, key) })?.value { return stored }
            s.certificatePins[key] = sha256Hex
            return sha256Hex
        }
    }

    /// Forgets every pin of the printer (all ports): the user chose to trust its new certificate.
    public func clearPins(_ id: String) {
        change { s in
            for key in s.certificatePins.keys where CertificatePinKey.belongs(key, to: id) { s.certificatePins[key] = nil }
        }
    }

    private struct Pins: CertificatePin {
        let store: StateStore
        let id: String
        func get(_ port: Int) -> String? { store.pin(id, port: port) }
        func setIfAbsent(_ port: Int, _ sha256Hex: String) -> String { store.setPinIfAbsent(id, port: port, sha256Hex) }
    }
}

private func same(_ a: String, _ b: String) -> Bool { PrinterId.same(a, b) }
