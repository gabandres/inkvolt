import AppKit
import PrintCore
import SwiftUI

/// The menu bar item's menu (the Windows tray's): a line per printer, problems first; pausing alerts; settings; opening the
/// app; quitting.
struct MenuBarMenu: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        let _ = Perf.drawn("menu")
        let lines = model.menuLines.enumerated()
            .sorted { $0.element.line.level != $1.element.line.level ? $0.element.line.level > $1.element.line.level : $0.offset < $1.offset }
            .map(\.element)
        if lines.isEmpty {
            Text(model.localNetwork == .denied ? String(localized: "No Local Network access") : String(localized: "No printers yet"))
        }
        ForEach(lines, id: \.id) { entry in
            Button("\(MenuBarIcon.mark(entry.line.level)) \(entry.line.name): \(entry.line.text)") {
                model.selectedID = entry.id
                open()
            }
        }
        Divider()
        ScanWithMenu(model: model, shortcuts: false) // Windows' tray Scan with
        if model.isPaused, let until = model.settings.pausedUntil {
            Button("Resume Alerts (paused until \(until.formatted(date: .omitted, time: .shortened)))") { model.resumeAlerts() }
        } else if model.settings.alerts {
            Menu("Pause Alerts") {
                Button("For 1 Hour") { model.pauseAlerts(for: 3600) }
                Button("For 8 Hours") { model.pauseAlerts(for: 8 * 3600) }
                Button("Until Tomorrow Morning") { model.pauseAlerts(for: nil) }
            }
        }
        SettingsLink { Text("Settings…") }.keyboardShortcut(",")
        Divider()
        Button("Open Inkvolt Print") { open() }.keyboardShortcut("o")
        Divider()
        Button("Quit Inkvolt Print") { NSApp.terminate(nil) }.keyboardShortcut("q")
    }

    private func open() {
        openWindow(id: MainWindow.id)
        NSApp.activate()
    }
}

/// Scan With: the first nine scan presets while some printer can scan (the menu bar item's, Windows' tray Scan with; the
/// File menu's, with ⌘1…⌘9 as Windows' Ctrl+1…9 anywhere in the window). Each runs on the selected printer's Scan tab.
struct ScanWithMenu: View {
    let model: AppModel
    let shortcuts: Bool

    var body: some View {
        let presets = AppCommands.presetsToOffer(model)
        if !presets.isEmpty {
            Menu("Scan With") {
                ForEach(Array(presets.enumerated()), id: \.element.id) { (i: Int, p: ScanPreset) in item(i, p) }
            }
        }
    }

    private func item(_ i: Int, _ p: ScanPreset) -> some View {
        let button = Button(p.name) { AppCommands.runPreset(p.id, app: model) }
        let key: KeyboardShortcut? = shortcuts ? KeyboardShortcut(KeyEquivalent(Character(String(i + 1))), modifiers: .command) : nil
        return button.keyboardShortcut(key)
    }
}

/// The menu bar icon: a printer, with a badge for the worst printer's state. A template image, so it follows the menu bar.
struct MenuBarLabel: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        let _ = Perf.drawn("menu bar icon")
        Image(nsImage: MenuBarIcon.image(model.overall))
            .onAppear {
                let open = openWindow
                model.openMainWindow = { open(id: MainWindow.id) }
                model.openDemoWindow = { open(id: MainWindow.demoID) }
            }
    }
}

enum MenuBarIcon {
    /// A mark before each printer's line in the menu (menus show no colours).
    static func mark(_ level: AlertLevel) -> String {
        switch level {
        case .ok: "●"
        case .offline: "○"
        case .warning: "▲"
        case .error: "■"
        }
    }

    /// Each level's icon, made once: the same image each time the label is worked out, so the status item isn't redrawn.
    @MainActor private static var made: [AlertLevel: NSImage] = [:]

    @MainActor static func image(_ level: AlertLevel) -> NSImage {
        if let image = made[level] { return image }
        let image = draw(level)
        made[level] = image
        return image
    }

    private static func draw(_ level: AlertLevel) -> NSImage {
        let config = NSImage.SymbolConfiguration(pointSize: 15, weight: .regular)
        let description: String
        let badgeName: String?
        switch level {
        case .ok: (description, badgeName) = ("Inkvolt Print", nil)
        case .offline: (description, badgeName) = (String(localized: "Inkvolt Print: a printer is offline"), "minus.circle.fill")
        case .warning: (description, badgeName) = (String(localized: "Inkvolt Print: a printer needs attention"), "exclamationmark.circle.fill")
        case .error: (description, badgeName) = (String(localized: "Inkvolt Print: a printer has a problem"), "xmark.circle.fill")
        }
        // The Inkvolt mark as a template (assets/make-icon.py), the printer symbol where the asset catalog is missing.
        guard let base = NSImage(named: "MenuBarIcon")?.copy() as? NSImage
            ?? NSImage(systemSymbolName: "printer", accessibilityDescription: description)?.withSymbolConfiguration(config) else {
            return NSImage()
        }
        base.accessibilityDescription = description
        guard let badgeName, let badge = NSImage(systemSymbolName: badgeName, accessibilityDescription: nil)?
            .withSymbolConfiguration(NSImage.SymbolConfiguration(pointSize: 8, weight: .bold)) else {
            base.isTemplate = true
            return base
        }
        let size = NSSize(width: base.size.width + 3, height: base.size.height)
        let image = NSImage(size: size, flipped: false) { _ in
            base.draw(in: NSRect(origin: .zero, size: base.size))
            let spot = NSRect(x: size.width - badge.size.width, y: 0, width: badge.size.width, height: badge.size.height)
            NSGraphicsContext.current?.compositingOperation = .clear
            NSBezierPath(ovalIn: spot.insetBy(dx: -1.5, dy: -1.5)).fill()
            NSGraphicsContext.current?.compositingOperation = .sourceOver
            badge.draw(in: spot)
            return true
        }
        image.isTemplate = true
        image.accessibilityDescription = description
        return image
    }
}
