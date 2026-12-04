import AppKit
import PrintCore
import PrintMac
import SwiftUI
import UserNotifications

/// The app (started by `Launch`, which runs `status --all` without it).
struct InkvoltPrintApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @State private var model = AppModel.shared

    var body: some Scene {
        Window(model.isDemo ? String(localized: "Inkvolt Print — Demo") : "Inkvolt Print", id: MainWindow.id) { // English: the app's name
            MainWindow().environment(model)
        }
        .defaultSize(width: 920, height: 620)
        .commands {
            CommandGroup(replacing: .appInfo) {
                Button("About Inkvolt Print") { About.show() }
            }
            CommandGroup(replacing: .newItem) {
                Button("Add a Printer…") {
                    MainWindow.bringForward()
                    AppModel.shared.isAddingPrinter = true
                }
                .keyboardShortcut("n")
                Button("Batch Print…") { BatchPrintWindow.show(AppModel.shared) }
                    .keyboardShortcut("p", modifiers: [.command, .shift])
                ScanWithMenu(model: model, shortcuts: true)
                Divider()
                Button("Share a Printer with Phones…") { PhoneSharing.show(AppModel.shared) }
                Button("Set Up a New Printer's Wi-Fi…") { PrinterSetupWindow.show(AppModel.shared) }
            }
            CommandGroup(after: .sidebar) {
                Button("Fleet") {
                    MainWindow.bringForward()
                    AppModel.shared.showFleet = true
                }
                .keyboardShortcut("f", modifiers: [.command, .shift])
                Button("Command Palette…") { PrintCommandPalette.show(AppModel.shared) }
                    .keyboardShortcut("k")
            }
            CommandGroup(before: .windowList) {
                Button("Print Log") { PrintLogWindow.show(AppModel.shared) }
                    .keyboardShortcut("l", modifiers: [.command, .option])
                Divider()
            }
            CommandGroup(replacing: .help) {
                Button("Inkvolt Print Help") { HelpWindow.show(AppModel.shared) }
                    .keyboardShortcut("?")
                Button("Report a Problem…") { ReportProblemWindowController.show(AppModel.shared) }
                Button("Inkvolt Pro…") { ProWindow.show() }
            }
        }

        // "Try the Demo" (the app's own window is the demo when it was started with --demo).
        Window("Inkvolt Print — Demo", id: MainWindow.demoID) {
            MainWindow().environment(AppModel.demo)
        }
        .defaultSize(width: 920, height: 620)
        .defaultLaunchBehavior(.suppressed)

        Settings {
            SettingsView().environment(model)
        }

        MenuBarExtra(isInserted: Binding(get: { model.settings.menuBar }, set: { on in model.changeSettings { $0.menuBar = on } })) {
            MenuBarMenu().environment(model)
        } label: {
            MenuBarLabel().environment(model)
        }
    }
}

/// Starts the app's work at launch, whether or not a window ever shows (a locked screen shows none), keeps it running in
/// the menu bar when the window closes, and opens the printer an alert was about.
final class AppDelegate: NSObject, NSApplicationDelegate, UNUserNotificationCenterDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        UNUserNotificationCenter.current().delegate = self
        Notifier.registerCategories()
        MainActor.assumeIsolated {
            Perf.startIfAsked() // `--perf`: the main thread's heartbeat from here
            ProSetup.configure(AppModel.shared) // before anything asks the Pro check
            ScannerPdf.renderer = ScannedPdfPages() // scanners that send only PDF (roadmap 1.3): pages that are not one JPEG
            AppModel.shared.start()
            Perf.mark("started")
            let args = Array(CommandLine.arguments.dropFirst())
            AppCommands.listen(args) // presets from later launches, and this one's --preset
            AppCommands.openFromCommandLine(args)
            Report.runIfAsked(AppModel.shared)
            #if DEBUG
            Snapshot.runIfAsked(AppModel.shared)
            #endif
        }
    }

    /// With the menu bar item, the app keeps running when the window closes; without it, it quits.
    /// A clean exit: scanned pages not saved go (the app asks first while some wait, below).
    func applicationWillTerminate(_ notification: Notification) {
        MainActor.assumeIsolated {
            AppModel.shared.store.flush() // the last changes, written off the main thread, on disk before the process ends
            AppModel.shared.scanStore?.close()
            AppModel.shared.closeScannerSessions() // ImageCaptureCore sessions left open hold a network scanner for minutes
        }
        // A shared scanner's port closes and its announcement ends (macOS says goodbye on the network), within 2 seconds.
        let closing: (@Sendable () async -> Void)? = MainActor.assumeIsolated { AppModel.shared.sharingCloser() }
        guard let closing else { return }
        let done = DispatchSemaphore(value: 0)
        Task.detached {
            await closing()
            done.signal()
        }
        _ = done.wait(timeout: .now() + 2)
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        MainActor.assumeIsolated {
            let waiting = AppModel.shared.printers.reduce(0) { $0 + $1.unsavedPages }
            if waiting > 0 {
                let alert = NSAlert()
                alert.messageText = waiting == 1 ? String(localized: "Quit with \(waiting) scanned page not saved?")
                    : String(localized: "Quit with \(waiting) scanned pages not saved?")
                alert.informativeText = String(localized: "They'll be offered again the next time Inkvolt Print opens.")
                alert.addButton(withTitle: String(localized: "Quit"))
                alert.addButton(withTitle: String(localized: "Cancel"))
                guard alert.runModal() == .alertFirstButtonReturn else { return .terminateCancel }
                AppModel.shared.scanStore?.keepForNextStart()
            }
            // Scan from the printer's button (roadmap 2.2): this Mac comes off the printers' panels first, within 3 s.
            guard AppModel.shared.printers.contains(where: { $0.scanButton.on }) else { return .terminateNow }
            Task { @MainActor in
                await AppModel.shared.closeScanButtons()
                NSApp.reply(toApplicationShouldTerminate: true)
            }
            return .terminateLater
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        MainActor.assumeIsolated { !AppModel.shared.settings.menuBar }
    }

    /// Files opened from Finder (Open With, or dropped on the Dock icon): a PDF to Print a PDF, pictures to Print Photos.
    func application(_ application: NSApplication, open urls: [URL]) {
        MainActor.assumeIsolated { AppCommands.open(urls) }
    }

    /// The Dock menu: Scan: <preset> for the first five (Windows' jump list).
    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? {
        nonisolated(unsafe) var menu: NSMenu?
        MainActor.assumeIsolated { menu = AppCommands.dockMenu(AppModel.shared) }
        return menu
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification)
        async -> UNNotificationPresentationOptions { [.banner, .list, .sound] }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse) async {
        let printer = response.notification.request.content.userInfo[Notifier.printerKey] as? String
        let action = response.actionIdentifier
        let job = response.notification.request.content.categoryIdentifier == Notifier.jobCategory
        await MainActor.run {
            let model = AppModel.shared
            if action == Notifier.pauseAction { return model.pauseAlerts(for: Notifier.pauseFor) }
            // A printer's alert, clicked or Open Printer: that printer (its status); a job's, clicked or Open the Queue: its queue card.
            if let printer, model.printers.contains(where: { $0.id == printer }) {
                model.selectedID = printer
                model.showFleet = false
                model.request(job ? .printQueue : .status)
            }
            MainWindow.bringForward()
        }
    }
}

/// The standard About panel (it shows the app icon, name, version and copyright), with what the app is and where its
/// source is, as the Windows app's About dialog says.
@MainActor
enum About {
    static func show() {
        let text = """
            Printer status, ink and toner for your network printers. No account, no cloud, no telemetry.

            Free and open source (MIT License): github.com/gabandres/inkvolt

            Inkvolt Print is an independent project, not affiliated with or endorsed by HP Inc. or any printer maker.
            """
        let credits = NSMutableAttributedString(string: text, attributes: [
            .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize),
            .foregroundColor: NSColor.secondaryLabelColor,
        ])
        if let range = text.range(of: "github.com/gabandres/inkvolt") {
            credits.addAttribute(.link, value: URL(string: "https://github.com/gabandres/inkvolt")!, range: NSRange(range, in: text))
        }
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        credits.addAttribute(.paragraphStyle, value: paragraph, range: NSRange(location: 0, length: credits.length))
        NSApp.activate()
        NSApp.orderFrontStandardAboutPanel(options: [.credits: credits])
    }
}
