import AppKit
import PdfCore

/// The app's self-test, for checking a build over SSH where nobody sees the screen:
///   open -a "Inkvolt PDF" a.pdf b.pdf --args --self-test /tmp/report.txt [--quit] [--password pw]
/// For each document opened it runs the reader's paths in the real app (geometry; every page drawn at three zooms; text,
/// find, selection and copy; links and outline; the view drawn and sharpened at several zooms; a password-protected
/// copy; damaged copies) and appends pass/fail lines to the report. Only counts, sizes and timings are written, never a
/// document's text. A file that can't be opened is reported as such. With `--quit` the app quits once every document
/// is done.
///
/// Editing (`--edit`): after the reader's checks, `AccessibleTest` on the synthetic text document (`--only-accessible` runs it
/// alone), then each document goes through `EditTest` (every comment tool through the
/// page view's own mouse and key handling, the inspector, the comments list, undo and redo, Save As and Save into a
/// temporary folder, never over the file opened, the "changed on disk" bar, Revert, recovery copies), then `FeatureTest`
/// (forms, Fill & Sign, Edit Text & Images, Recognize Text, export, each with its file read back), `PdfATest` on the synthetic
/// text document (`--only-pdfa` runs it alone), then `PagesTest` (links,
/// selection across pages, organize pages, bookmarks, passwords (`--only-passwords` runs them alone), printing to PDF files, the close question), then
/// `RedactTest` (redaction marked and applied, the redaction check and its fix, What's in This PDF, Sanitize Document; `--only-redaction`
/// runs it alone), and on the synthetic text document `AiTest` (`--only-ai` runs it alone), `PrepareFormTest` (`--only-prepare-form` runs it alone), `FormFillTest` (`--only-form-fill` runs it alone), `ParagraphEditTest` (`--only-paragraph-edit` runs it alone), `TranslateTest` (`--only-translate` runs it alone), `MeasureTest` (`--only-measure` runs it alone), `PagesTest`'s printing (`--only-print` runs it alone), `AttachmentsLayersTest` (`--only-attachments-layers` runs it alone), `AccessibilityTest` (`--only-accessibility` runs it alone), `ReadAloudTest` (`--only-read-aloud` runs it alone), `SplitTest` (`--only-split` runs it alone), `WindowsTest` (`--only-windows` runs it alone), `ReflowTest` (`--only-reflow` runs it alone), `PaperTest` (`--only-paper` runs it alone), `ParityTest` (`--only-parity` runs it alone), `ViewTest` (`--only-view` runs it alone), `OcrTest` before `FeatureTest` (`--only-ocr` runs it alone), `ExportTest` after `FeatureTest` (`--only-export` runs it alone), `SignTest`,
/// `CompareTest` (`--only-compare` runs it alone), `FolderSearchTest` (`--only-folder-search` runs it alone) and
/// `FolderAskTest` (`--only-folder-ask` runs it alone), `MeaningTest` (`--only-meaning` runs it alone), `AskEditTest` (`--only-ask-edit` runs it alone), `SummaryAudioTest` (`--only-summary-audio` runs it alone); with
/// `--quit`, `AppTest` drives the app's own windows (start page, Settings, command palette, What's New, About, Scan,
/// Combine, new PDFs, opening from another app) on copies of the synthetic documents, then every document is closed
/// through AppKit's close-all with unsaved changes. `--synthetic` opens
/// two PDFs made here (two pages of text and a scan; a form, which gets only `FeatureTest`); `--snapshots <dir>` writes
/// PNGs of the window there (for the synthetic documents only: never a real file's pages). `--recovery-root <dir>` keeps
/// recovery copies away from the user's;
/// `--crash-after-recovery` kills the app once a copy is written, and `--restore-recovery` restores what it left without
/// asking. `--lang en|es` runs the app in that language; `--strings` (with `--quit`) checks the Spanish catalogs as the run
/// starts and lists, as it ends, every sentence asked for without Spanish (`ReportStrings`). Put the flags without a value last: AppKit reads "-name value" pairs from the arguments, and a path left
/// unpaired is opened as a document.
@MainActor
enum Report {
    private(set) static var path: String?
    private(set) static var password: String?
    private(set) static var edits = false
    /// A check `--only-<name>` runs alone (with `--edit`, for quicker runs while working on one feature), on the documents
    /// it is for: the synthetic text document, any but the synthetic form, or every document.
    struct Scenario {
        enum Documents { case synthetic, notForm, all }
        let flag: String
        let documents: Documents
        let run: @MainActor (DocumentWindowController, String) async -> Void
    }

    /// The checks that run alone, in the order a run with several flags picks the first of.
    static let scenarios: [Scenario] = [
        // Masked fields typed in the page view's editor, Tab after a fill, an encrypted form that allows filling.
        Scenario(flag: "--only-form-fill", documents: .synthetic) { _, _ in var t = FormFillTest(); await t.run() },
        Scenario(flag: "--only-prepare-form", documents: .notForm) { c, n in var t = PrepareFormTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-accessible", documents: .notForm) { c, n in var t = AccessibleTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-accessibility", documents: .notForm) { c, n in var t = AccessibilityTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-pdfa", documents: .notForm) { c, n in var t = PdfATest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-ai", documents: .notForm) { c, n in var t = AiTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-attachments-layers", documents: .notForm) { c, n in var t = AttachmentsLayersTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-export", documents: .notForm) { c, n in var t = ExportTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-ocr", documents: .notForm) { c, n in var t = OcrTest(controller: c, name: n); await t.run() },
        // Rotate view, dark pages, reading modes.
        Scenario(flag: "--only-view", documents: .notForm) { c, n in var t = ViewTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-split", documents: .notForm) { c, n in var t = SplitTest(controller: c, name: n); await t.run() },
        // Two documents side by side (roadmap 4.9): a file open once, the group of tabs in use, New Window, AppKit's moves.
        Scenario(flag: "--only-windows", documents: .synthetic) { c, n in var t = WindowsTest(controller: c, name: n); await t.run() },
        // The Reflow view (roadmap 4.16): the column, its page kept both ways, its look, links, what runs while it shows.
        Scenario(flag: "--only-reflow", documents: .synthetic) { c, n in var t = ReflowTest(controller: c, name: n); await t.run() },
        // Wave 4's paper commands (roadmap Batch A): page labels, interleave, blank pages, headings, resize, replace.
        Scenario(flag: "--only-paper", documents: .synthetic) { c, n in var t = PaperTest(controller: c, name: n); await t.run() },
        // Windows' features the Mac lacked (Export Pages as Images and the rest of the parity audit).
        Scenario(flag: "--only-parity", documents: .synthetic) { c, n in var t = ParityTest(controller: c, name: n); await t.run() },
        Scenario(flag: "--only-read-aloud", documents: .notForm) { c, n in var t = ReadAloudTest(controller: c, name: n); await t.run() },
        // The command bar: its groups, names, menus and colours; Convert › Word in one click (shots with --snapshots).
        Scenario(flag: "--only-command-bar", documents: .synthetic) { c, n in var t = CommandBarTest(controller: c, name: n); await t.run() },
        // Finder's Convert to Word: the notice for one file, the conversions window for several, Cancel.
        Scenario(flag: "--only-finder-convert", documents: .synthetic) { c, n in var t = FinderConvertTest(controller: c, name: n); await t.run() },
        // The menu bar and the palette listed, to diff a menu change by.
        Scenario(flag: "--only-menus", documents: .synthetic) { c, n in var t = MenuTest(controller: c, name: n); await t.run() },
        // Edit › Find › Search Folders… on a folder of synthetic PDFs, with an index folder of its own.
        Scenario(flag: "--only-folder-search", documents: .synthetic) { c, n in var t = FolderSearchTest(controller: c, name: n); await t.run() },
        // Edit › Find › Ask Across Folders… (roadmap 4.11): an index of its own, a stand-in model on loopback.
        Scenario(flag: "--only-folder-ask", documents: .synthetic) { _, _ in var t = FolderAskTest(); await t.run() },
        // Search by meaning (roadmap 4.21): Search Folders' By meaning and Ask Across Folders', a stand-in embedding model.
        Scenario(flag: "--only-meaning", documents: .synthetic) { _, _ in var t = MeaningTest(); await t.run() },
        // Edit by Asking (roadmap 4.23), on pages made here, a stand-in model with tools on loopback.
        Scenario(flag: "--only-ask-edit", documents: .synthetic) { _, _ in var t = AskEditTest(); await t.run() },
        // Summary to Audio (roadmap 4.24): a stand-in model's summary read by a macOS voice into an M4A and a WAV.
        Scenario(flag: "--only-summary-audio", documents: .synthetic) { c, n in var t = SummaryAudioTest(controller: c, name: n); await t.run() },
        // File › Compare Files on versions made here: text, formatting, a scanned page.
        Scenario(flag: "--only-compare", documents: .synthetic) { _, _ in var t = CompareTest(); await t.run() },
        Scenario(flag: "--only-measure", documents: .notForm) { c, n in var t = MeasureTest(controller: c, name: n); await t.run() },
        // Wave 4's text tools (roadmap 4.1, 4.2, 4.6, 4.15, 4.18) from the menu bar, on the synthetic text document.
        Scenario(flag: "--only-text-tools", documents: .synthetic) { c, n in var t = TextToolsTest(controller: c, name: n); await t.run() },
        // Rulers, guides, a grid and snapping (roadmap 4.19), on the synthetic text document.
        Scenario(flag: "--only-layout", documents: .synthetic) { c, n in var t = LayoutTest(controller: c, name: n); await t.run() },
        // Edit Text & Images' paragraphs (roadmap 2.1), on a page made here: rewrap, the editor's look bar, the overlap prompt.
        Scenario(flag: "--only-paragraph-edit", documents: .synthetic) { _, _ in var t = ParagraphEditTest(); await t.run() },
        // Speed measures only (roadmap 3.8 on the Mac): not part of a full --edit run.
        Scenario(flag: "--only-perf", documents: .synthetic) { _, _ in await PerfTest().run() },
        // Translate with AI (roadmap 3.1), on pages made here, a stand-in translator on loopback: the copy beside its original.
        Scenario(flag: "--only-translate", documents: .synthetic) { _, _ in var t = TranslateTest(); await t.run() },
        // Printing to PDF files: vectors, pictures, every layout.
        Scenario(flag: "--only-print", documents: .notForm) { c, n in
            var t = PagesTest(controller: c, name: n, openedFrom: c.pdf.fileURL?.path)
            await t.runPrinting()
        },
        // Password protection through its sheet: the saved file asks for its password and draws as before; then removed.
        Scenario(flag: "--only-passwords", documents: .synthetic) { c, n in
            var t = PagesTest(controller: c, name: n, openedFrom: c.pdf.fileURL?.path)
            await t.runPasswords()
        },
        Scenario(flag: "--only-redaction", documents: .all) { c, n in
            var t = RedactTest(controller: c, name: n, openedFrom: c.pdf.fileURL?.path)
            await t.run()
        },
    ]
    /// The check `--only-…` asked to run alone, if any.
    private(set) static var only: Scenario?
    private(set) static var snapshots: String?
    /// `--ux-shots` (with `--snapshots <dir>` and `--synthetic`): only `UxShots`, the UX review's screens and audit.
    private(set) static var uxShots = false
    /// `--ax-audit` (with `--synthetic`, optionally `--lang es`): `UxShots`' walk through the windows and every dialog in
    /// light only, each audited for VoiceOver (`AxWalk`) and nothing drawn unless `--snapshots` is given too.
    private(set) static var axAudit = false
    /// `--ux-main`: with `--ux-shots`, only the main windows, not every dialog.
    private(set) static var uxMainOnly = false
    /// `--ux-dialog <name>`: with `--ux-shots`, only the dialogs whose shot names start with it (a quick re-shoot).
    private(set) static var uxDialog: String?
    private(set) static var recoveryRoot: String?
    private(set) static var restoresRecovery = false
    private(set) static var crashAfterRecovery = false
    private(set) static var syntheticPath: String?
    private(set) static var syntheticFormPath: String?
    static let recoveryInterval = 0.5
    private static var quit = false
    /// `--strings`: the catalogs' sentences without Spanish, counted as the run starts (nil: not asked).
    private static var stringsMissing: Int?
    private static var started = 0
    private static var finished = 0

    static var isRunning: Bool { path != nil }
    /// The self-test answers its questions itself, unseen; `--ux-shots` shows them, so they can be drawn (then cancelled).
    static var skipsDialogs: Bool { isRunning && !uxShots }

    static func startIfAsked() {
        let args = CommandLine.arguments
        func value(_ name: String) -> String? { args.firstIndex(of: name).flatMap { $0 + 1 < args.count ? args[$0 + 1] : nil } }
        guard let p = value("--self-test") else { return }
        path = p
        password = value("--password")
        quit = args.contains("--quit")
        edits = args.contains("--edit")
        only = edits ? scenarios.first { args.contains($0.flag) } : nil
        snapshots = value("--snapshots")
        axAudit = args.contains("--ax-audit")
        uxShots = args.contains("--ux-shots") || axAudit
        uxMainOnly = args.contains("--ux-main")
        uxDialog = value("--ux-dialog")
        recoveryRoot = value("--recovery-root")
        restoresRecovery = args.contains("--restore-recovery")
        crashAfterRecovery = args.contains("--crash-after-recovery")
        write("# Inkvolt PDF self-test, \(Date())")
        if args.contains("--strings") {
            let catalogs = ReportStrings.catalogLines()
            stringsMissing = catalogs.missing
            for line in catalogs.lines { write(line) }
        }
        // The log in a folder of the self-test's own, never the user's.
        AppLog.folder = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("inkvolt-selftest-log-\(UUID().uuidString.prefix(8))")
        // Settings go to a suite of the self-test's own, never the user's.
        AppSettings.clearTestSuite(AppTest.settingsSuite)
        AppSettings.defaults = UserDefaults(suiteName: AppTest.settingsSuite) ?? .standard
        AppSettings.aiKeys = AiMemoryKeyStore() // never the user's keychain
        // Saved signatures in a folder of the self-test's own, never the user's.
        SignatureLibrary.shared.store = SavedSignatures(folder: (NSTemporaryDirectory() as NSString)
            .appendingPathComponent("inkvolt-selftest-signatures-\(UUID().uuidString.prefix(8))"))
        if let snapshots { try? FileManager.default.createDirectory(atPath: snapshots, withIntermediateDirectories: true) }
        if args.contains("--synthetic") {
            let folder = (NSTemporaryDirectory() as NSString).appendingPathComponent("inkvolt-selftest-\(UUID().uuidString.prefix(8))")
            try? FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
            let file = (folder as NSString).appendingPathComponent("Synthetic.pdf")
            FileManager.default.createFile(atPath: file, contents: Data(SyntheticPdf.make()))
            syntheticPath = file
            let formFile = (folder as NSString).appendingPathComponent("Synthetic Form.pdf")
            FileManager.default.createFile(atPath: formFile, contents: Data(SyntheticPdf.form()))
            syntheticFormPath = formFile
            NSDocumentController.shared.openDocument(withContentsOf: URL(fileURLWithPath: file), display: true) { _, _, _ in }
            NSDocumentController.shared.openDocument(withContentsOf: URL(fileURLWithPath: formFile), display: true) { _, _, _ in }
        }
        // Nothing opened at all, or a document that never finishes: say so rather than hang.
        DispatchQueue.main.asyncAfter(deadline: .now() + 1200) {
            MainActor.assumeIsolated {
                if finished < started || started == 0 { write("TIMEOUT: \(finished) of \(started) documents finished") }
                if quit { quitNow() }
            }
        }
    }

    static func documentOpened(_ controller: DocumentWindowController, name: String) {
        // The app, compare, attachments and page tests' own documents get only their checks.
        guard isRunning, !AppTest.isActive, !CompareTest.isActive, !AttachmentsLayersTest.isActive, !PagesTest.opensDocument,
              !FolderSearchTest.isActive, !FormFillTest.isActive, !ParagraphEditTest.isActive, !PerfTest.isActive, !TranslateTest.isActive,
              !WindowsTest.isActive, !FolderAskTest.isActive, !MeaningTest.isActive,
              !AskEditTest.isActive, !ParityTest.isActive else { return }
        if uxShots {
            // The synthetic text document only; the form opens, unseen, and is closed at the end.
            guard controller.pdf.fileURL?.path == syntheticPath else { return }
            started += 1
            Task { @MainActor in
                try? await Task.sleep(for: .seconds(2))
                var shots = UxShots(controller: controller)
                await shots.run()
                done()
            }
            return
        }
        started += 1
        Task { @MainActor in
            var test = SelfTest(controller: controller, name: name)
            await test.run()
            if restoresRecovery && controller.pdf.session?.isDirty == true {
                var check = EditTest(controller: controller, name: name)
                await check.checkRecovered()
            } else if let only {
                let openedFrom = controller.pdf.fileURL?.path
                switch only.documents {
                case .synthetic: if openedFrom != nil && openedFrom == syntheticPath { await only.run(controller, name) }
                case .notForm: if openedFrom != syntheticFormPath { await only.run(controller, name) }
                case .all: await only.run(controller, name)
                }
            } else if edits {
                let openedFrom = controller.pdf.fileURL?.path
                if openedFrom != nil && openedFrom == syntheticPath {
                    var menus = MenuTest(controller: controller, name: name)
                    await menus.run()
                    var bar = CommandBarTest(controller: controller, name: name)
                    await bar.run()
                    var accessible = AccessibleTest(controller: controller, name: name)
                    await accessible.run()
                    // Before FeatureTest recognizes the scan page; every step is undone.
                    var ocr = OcrTest(controller: controller, name: name)
                    await ocr.run()
                }
                if openedFrom != syntheticFormPath {
                    var edit = EditTest(controller: controller, name: name)
                    await edit.run()
                }
                var features = FeatureTest(controller: controller, name: name, openedFrom: openedFrom)
                await features.run()
                if openedFrom != nil && openedFrom == syntheticPath {
                    var export = ExportTest(controller: controller, name: name)
                    await export.run()
                }
                if openedFrom != nil && openedFrom == syntheticPath {
                    // After FeatureTest, so the copy has its Fill & Sign marks (ZapfDingbats) to embed.
                    var pdfa = PdfATest(controller: controller, name: name)
                    await pdfa.run()
                }
                if openedFrom != syntheticFormPath {
                    var pagesTest = PagesTest(controller: controller, name: name, openedFrom: openedFrom)
                    await pagesTest.run()
                }
                var redact = RedactTest(controller: controller, name: name, openedFrom: openedFrom)
                await redact.run()
                if openedFrom != nil && openedFrom == syntheticPath {
                    var assistant = AiTest(controller: controller, name: name)
                    await assistant.run()
                    var check = AccessibilityTest(controller: controller, name: name)
                    await check.run()
                    var reading = ReadAloudTest(controller: controller, name: name)
                    await reading.run()
                    var files = AttachmentsLayersTest(controller: controller, name: name)
                    await files.run()
                    var split = SplitTest(controller: controller, name: name)
                    await split.run()
                    var windows = WindowsTest(controller: controller, name: name)
                    await windows.run()
                    var reflowing = ReflowTest(controller: controller, name: name)
                    await reflowing.run()
                    var paper = PaperTest(controller: controller, name: name)
                    await paper.run()
                    var view = ViewTest(controller: controller, name: name)
                    await view.run()
                    var parity = ParityTest(controller: controller, name: name)
                    await parity.run()
                    var form = PrepareFormTest(controller: controller, name: name)
                    await form.run()
                    var filling = FormFillTest()
                    await filling.run()
                    var paragraphs = ParagraphEditTest()
                    await paragraphs.run()
                    var translating = TranslateTest()
                    await translating.run()
                    // Before signing: a signed document declines the scale's page edits.
                    var measure = MeasureTest(controller: controller, name: name)
                    await measure.run()
                    var sign = SignTest(controller: controller, name: name)
                    await sign.run()
                    var compare = CompareTest()
                    await compare.run()
                    var folders = FolderSearchTest(controller: controller, name: name)
                    await folders.run()
                    var asking = FolderAskTest()
                    await asking.run()
                    var meaning = MeaningTest()
                    await meaning.run()
                    var editing = AskEditTest()
                    await editing.run()
                    var audio = SummaryAudioTest(controller: controller, name: name)
                    await audio.run()
                }
            }
            done()
        }
    }

    static func failed(_ name: String, _ error: Error) {
        guard isRunning else { return }
        started += 1
        write("== \(name)\nOPEN FAILED (shown as an error, app still running): \(type(of: error))\nRESULT: OPEN-ERROR")
        done()
    }

    private static func done() {
        finished += 1
        guard quit else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) {
            MainActor.assumeIsolated {
                guard finished == started, !closing else { return }
                closing = true
                Task { @MainActor in
                    if edits && !uxShots && !restoresRecovery && only == nil {
                        var app = AppTest()
                        await app.run()
                        await closeAllTest()
                    }
                    quitNow()
                }
            }
        }
    }

    private static var closing = false

    /// Quitting with several documents changed: AppKit's close-all asks each one (here answered from the test): one
    /// answering Cancel stops it and stays open; then Don't Save for all closes every one.
    private static func closeAllTest() async {
        let docs = NSDocumentController.shared.documents.compactMap { $0 as? PdfDocument }
        guard docs.count >= 2 else { return }
        var lines = ["== closing \(docs.count) documents with unsaved changes"]
        for d in docs {
            if let c = d.windowControllers.first as? DocumentWindowController, !d.isDocumentEdited {
                await c.editor.addNote(page: 0, at: PointD(16, 48), text: "Unsaved at quit", color: nil)
            }
            d.testCloseAnswer = .dontSave
        }
        let edited = docs.filter(\.isDocumentEdited).count
        let keeper = docs[docs.count - 1]
        keeper.testCloseAnswer = .cancel
        let probe = CloseProbe()
        NSDocumentController.shared.closeAllDocuments(withDelegate: probe,
                                                      didCloseAllSelector: #selector(CloseProbe.documentController(_:didCloseAll:contextInfo:)),
                                                      contextInfo: nil)
        for _ in 0..<200 where probe.closedAll == nil { try? await Task.sleep(for: .milliseconds(50)) }
        let stopped = probe.closedAll == false && NSDocumentController.shared.documents.contains { $0 === keeper } && keeper.isDocumentEdited
        lines.append("\(stopped ? "PASS" : "FAIL") close all: \(edited) of \(docs.count) edited; the one answering Cancel stayed open and edited")
        keeper.testCloseAnswer = .dontSave
        probe.closedAll = nil
        NSDocumentController.shared.closeAllDocuments(withDelegate: probe,
                                                      didCloseAllSelector: #selector(CloseProbe.documentController(_:didCloseAll:contextInfo:)),
                                                      contextInfo: nil)
        for _ in 0..<200 where probe.closedAll == nil { try? await Task.sleep(for: .milliseconds(50)) }
        let all = probe.closedAll == true && NSDocumentController.shared.documents.isEmpty
        let asked = docs.reduce(0) { $0 + $1.closeQuestions }
        lines.append("\(all ? "PASS" : "FAIL") close all again with Don't Save: every document closed (\(asked) questions answered)")
        let passed: Int = (stopped ? 1 : 0) + (all ? 1 : 0)
        lines.append("RESULT: \(passed == 2 ? "PASS" : "FAIL") (\(passed) passed, \(2 - passed) failed)")
        write(lines.joined(separator: "\n"))
    }

    /// Quits without the save questions: the test's edits are let go (their recovery copies with them).
    private static func quitNow() {
        if let stringsMissing { for line in ReportStrings.endLines(catalogMissing: stringsMissing) { write(line) } }
        write("QUIT: \(finished) of \(started) documents finished")
        AppSettings.clearTestSuite(AppTest.settingsSuite)
        for document in NSDocumentController.shared.documents { document.close() }
        NSApp.terminate(nil)
    }

    /// A line from the app itself (an error shown, a document recovered).
    static func note(_ text: String) {
        guard isRunning else { return }
        write("NOTE \(text)")
    }

    /// Each check as it happens, beside the report (to find a step that never ends).
    static func progress(_ text: String) {
        guard let path, let data = (text + "\n").data(using: .utf8) else { return }
        let file = path + ".progress"
        if let handle = FileHandle(forWritingAtPath: file) {
            handle.seekToEndOfFile()
            handle.write(data)
            try? handle.close()
        } else {
            FileManager.default.createFile(atPath: file, contents: data)
        }
    }

    static func write(_ text: String) {
        guard let path, let data = (text + "\n").data(using: .utf8) else { return }
        if let handle = FileHandle(forWritingAtPath: path) {
            handle.seekToEndOfFile()
            handle.write(data)
            try? handle.close()
        } else {
            FileManager.default.createFile(atPath: path, contents: data)
        }
    }
}

/// The checks for one open document.
@MainActor
struct SelfTest {
    let controller: DocumentWindowController
    let name: String
    private var lines: [String] = []
    private var failures = 0

    init(controller: DocumentWindowController, name: String) {
        self.controller = controller
        self.name = name
    }

    private mutating func check(_ ok: Bool, _ what: String) {
        lines.append("\(ok ? "PASS" : "FAIL") \(what)")
        if !ok { failures += 1 }
    }

    mutating func run() async {
        let engine = controller.engine
        let bytes = (controller.document as? PdfDocument)?.fileBytes ?? []
        lines.append("== \(name) (\(bytes.count) bytes)")
        try? await Task.sleep(for: .milliseconds(600)) // the window shown and fitted

        // Geometry.
        let count = engine.pageCount
        let sizesOk = (0..<count).allSatisfy { i in let g = engine.page(i); return g.width > 0 && g.height > 0 && g.width.isFinite && g.height.isFinite }
        let first = count > 0 ? engine.page(0) : PageGeometry(0, 0, 0, 0)
        check(count > 0 && sizesOk, "geometry: \(count) pages, page 1 \(Int(exactly: first.width.rounded()) ?? 0) x \(Int(exactly: first.height.rounded()) ?? 0) pt")

        // Every page drawn at three zooms, page 1 at 4x and a region (off the main thread, as the view's renders run).
        let render = await Task.detached { () -> (failed: Int, drawn: Int, seconds: Double, inked: Int) in
            let start = Date()
            var failed = 0, drawn = 0, inked = 0
            for scale in [0.5, 1.0, 2.0] {
                for p in 0..<min(count, 300) {
                    do {
                        let img = try engine.render(p, scale: scale)
                        let g = engine.page(p)
                        let okSize = abs(Double(img.width) - g.width * scale) <= 2 && abs(Double(img.height) - g.height * scale) <= 2
                            && img.pixels.count == img.width * img.height * 3
                        if okSize { drawn += 1 } else { failed += 1 }
                        if scale == 1, img.pixels.contains(where: { $0 < 200 }) { inked += 1 }
                    } catch {
                        failed += 1
                    }
                }
            }
            if count > 0 {
                do {
                    _ = try engine.render(0, scale: 4)
                    _ = try engine.render(0, scale: 2, region: RectD(10, 10, first.width / 2, first.height / 3))
                    drawn += 2
                } catch {
                    failed += 1
                }
            }
            return (failed, drawn, Date().timeIntervalSince(start), inked)
        }.value
        check(render.failed == 0, "render: \(render.drawn) page images at 0.5x/1x/2x (+4x, region), \(render.failed) failed, "
              + "\(render.inked) pages with ink, \(String(format: "%.2f", render.seconds)) s")

        // Text.
        var chars = 0, withText = 0, textFailed = 0
        var word: String?
        var selectable: (page: Int, text: PageText)?
        for p in 0..<count {
            guard let t = try? engine.text(p) else {
                textFailed += 1
                continue
            }
            chars += t.length
            if !t.isEmpty {
                withText += 1
                if selectable == nil { selectable = (p, t) }
                if word == nil { word = Self.pickWord(t.text) }
            }
        }
        check(textFailed == 0, "text: \(chars) characters on \(withText) of \(count) pages, \(textFailed) failed")

        // Find, through the window's own find (all pages, off the main thread).
        if let word {
            let direct = (0..<count).reduce(0) { n, p in n + ((try? engine.text(p))?.find(word, matchCase: false, wholeWord: false).count ?? 0) }
            await withCheckedContinuation { (done: CheckedContinuation<Void, Never>) in
                controller.onFindFinished = { done.resume() }
                controller.find(word)
            }
            controller.onFindFinished = nil
            let hits = controller.found.count
            let shown = controller.pages.currentMatch != nil
            check(hits >= 1 && hits == direct && shown, "find (a \(word.count)-letter word from the text): \(hits) hits, current match shown: \(shown)")
            controller.step(1)
            controller.step(-1)
            controller.find("")
            check(controller.found.isEmpty && controller.pages.matches.isEmpty, "find cleared")
            let none = "zqxjv\(UUID().uuidString.prefix(6))"
            await withCheckedContinuation { (done: CheckedContinuation<Void, Never>) in
                controller.onFindFinished = { done.resume() }
                controller.find(none)
            }
            controller.onFindFinished = nil
            check(controller.found.isEmpty, "find of a word not there: 0 hits")
            controller.find("")
        } else {
            lines.append("SKIP find: no text to search (an image-only page?)")
        }

        // Selection and copy (onto a private pasteboard, not the user's).
        if let s = selectable {
            let pasteboard = NSPasteboard(name: NSPasteboard.Name("com.bermudezsystems.InkvoltPdf.selftest"))
            let box = s.text.boxAt(0)
            let caret = s.text.hitTest(box.x + box.width / 4, box.centerY)
            let w = s.text.wordAt(caret)
            controller.pages.select(s.page, w)
            let copied = controller.pages.copySelection(to: pasteboard)
            let back = pasteboard.string(forType: .string) ?? ""
            check(copied && !back.isEmpty && back == s.text.string(w.start, w.end), "select a word and copy: \(back.utf16.count) characters")
            controller.go(s.page)
            controller.pages.selectAll(nil)
            let all = controller.pages.selectedText ?? ""
            check(all.utf16.count == s.text.length, "select all on page \(s.page + 1): \(all.utf16.count) characters")
            controller.pages.clearSelection()
            check(!controller.pages.copySelection(to: pasteboard), "nothing selected: nothing copied")
            pasteboard.releaseGlobally()
        } else {
            lines.append("SKIP selection: no text")
        }

        // Links and outline.
        var links = 0, inside = 0, badLinks = 0
        for p in 0..<count {
            for l in (try? engine.links(p)) ?? [] {
                links += 1
                if l.uri == nil {
                    inside += 1
                    if l.pageIndex < 0 || l.pageIndex >= count { badLinks += 1 }
                }
            }
        }
        check(badLinks == 0, "links: \(links) (\(inside) inside the document), \(badLinks) pointing nowhere")
        let outline = controller.sidebar.outlineCount
        let outlinePages = ((try? engine.outline()) ?? []).allSatisfy { $0.pageIndex < count }
        check(outlinePages, "outline: \(outline) entries")

        // The view: zooms, pages coming in sharp, drawing.
        for (label, zoom) in [("fit", -1.0), ("100%", 1.0), ("200%", 2.0), ("400%", 4.0)] where count > 0 {
            if zoom < 0 { controller.fitWidth(nil) } else { controller.setZoom(zoom) }
            controller.go(count - 1)
            controller.go(count > 1 ? count / 2 : 0)
            let page = controller.pages.currentPage
            let sharp = await waitForSharp(page)
            let drawn = draw()
            check(sharp && drawn, "view at \(label): page \(page + 1) drawn sharp (\(String(format: "%.1f", controller.scrollView.magnification))x)")
        }
        // Very high zoom: tiles of the part shown instead of a giant picture of the whole page.
        if count > 0 {
            controller.setZoom(8)
            controller.go(count > 1 ? count / 2 : 0)
            var t = (wanted: 0, drawn: 0)
            for _ in 0..<150 {
                controller.pages.requestVisible()
                t = controller.pages.tilesReady
                if t.wanted == 0 || t.drawn == t.wanted { break }
                try? await Task.sleep(for: .milliseconds(100))
            }
            let page = controller.pages.currentPage
            let base = controller.pages.renderer.image(page).map { $0.image.width * $0.image.height } ?? 0
            let biggest = controller.pages.renderer.largestTilePixels
            let tiled = controller.pages.tileScale(for: page) != nil
            let limit = Int(PagesView.wholePagePixels * 1.02)
            let side = PageRenderer.tilePixels + 2
            let drawn = draw()
            check((t.wanted > 0 || !tiled) && t.drawn == t.wanted && biggest <= side * side && base <= limit && drawn,
                  "800%: \(t.drawn) of \(t.wanted) tiles drawn for page \(page + 1) (largest \(biggest) px, whole page \(base) px)")
        }
        controller.fitWidth(nil)
        controller.go(0)

        // A password-protected copy (made here, in memory) and damaged copies: errors, never a crash.
        if !engine.isEncrypted && !bytes.isEmpty {
            do {
                let locked = try PdfSecurity.protect(bytes, nil, userPassword: "self-test", ownerPassword: "self-test-owner")
                var asked = false, wrong = false, opened = 0
                do { _ = try PdfEngine.open(locked) } catch let e as PasswordRequired { asked = !e.wrongPassword }
                do { _ = try PdfEngine.open(locked, password: "nope") } catch let e as PasswordRequired { wrong = e.wrongPassword }
                if let e = try? PdfEngine.open(locked, password: "self-test") {
                    opened = e.pageCount
                    _ = try? e.render(0, scale: 0.5)
                    e.close()
                }
                check(asked && wrong && opened == count, "password copy: asks for it, refuses a wrong one, opens \(opened) pages with it")
            } catch is SignaturesWouldBreak {
                check(true, "password copy: refused for a signed file (protecting it would break its signatures)")
            } catch {
                check(false, "password copy: couldn't be made (\(type(of: error)))")
            }
        }
        if bytes.count > 100 {
            var outcomes: [String] = []
            for (label, damaged) in [("truncated to 60%", Array(bytes.prefix(bytes.count * 6 / 10))),
                                     ("first 1 KB", Array(bytes.prefix(1024))),
                                     ("garbage", Array("%PDF-1.7\nnot a pdf at all".utf8))] {
                do {
                    let e = try PdfEngine.open(damaged)
                    var drawnPages = 0
                    for p in 0..<e.pageCount where (try? e.render(p, scale: 0.3)) != nil { drawnPages += 1 }
                    if e.pageCount > 0 { _ = try? e.text(0) }
                    outcomes.append("\(label): repaired, \(drawnPages) of \(e.pageCount) pages drawn")
                    e.close()
                } catch {
                    outcomes.append("\(label): refused (\(type(of: error)))")
                }
            }
            check(true, "damaged copies (no crash): " + outcomes.joined(separator: "; "))
        }

        lines.append("RESULT: \(failures == 0 ? "PASS" : "FAIL") (\(lines.filter { $0.hasPrefix("PASS") }.count) passed, \(failures) failed)")
        Report.write(lines.joined(separator: "\n"))
    }

    /// Waits (up to 10 s) until the page has an image drawn at the scale the view wants.
    private func waitForSharp(_ page: Int) async -> Bool {
        for _ in 0..<100 {
            controller.pages.requestVisible()
            let want = controller.pages.renderScale(for: page)
            if let image = controller.pages.renderer.image(page), abs(image.scale - want) < 0.001 { return true }
            try? await Task.sleep(for: .milliseconds(100))
        }
        return false
    }

    /// Draws what the view shows into a bitmap (as the screen would).
    private func draw() -> Bool {
        let view = controller.pages
        let rect = view.visibleRect
        guard rect.width > 0, rect.height > 0, let rep = view.bitmapImageRepForCachingDisplay(in: rect) else { return false }
        view.cacheDisplay(in: rect, to: rep)
        return rep.pixelsWide > 0
    }

    /// A word of four or more letters from the page's text, to find (kept in memory only).
    static func pickWord(_ text: String) -> String? {
        var word = ""
        for ch in text {
            if ch.isLetter {
                word.append(ch)
            } else {
                if word.count >= 4 { return word }
                word = ""
            }
        }
        return word.count >= 4 ? word : nil
    }
}
