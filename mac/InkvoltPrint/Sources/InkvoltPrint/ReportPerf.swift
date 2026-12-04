import AppKit
import Darwin
import PrintCore
import PrintMac

/// Speed (dev aid, Windows' `DevPerf`): `--report <name> --wait 0 --perf [--perf-pages n] [--perf-idle s] [--perf-quiet]`
/// writes the time from the process's start to the end of launching and to the first window on screen, processor time and
/// memory (the footprint Activity Monitor shows) at 5, 30 and 60 s, the main thread's blocks over 16, 50 and 100 ms (a
/// heartbeat thread asks it for a turn every 4 ms); with `--demo` and `--perf-pages n`, the same while the demo USB laser's
/// feeder scans `n` pages into the review and in the 3 s after, and the memory once the review is cleared; then, the window
/// closed and the heartbeat stopped, processor time, wake-ups and memory over `s` seconds in the menu bar (120 by default).
/// `--perf-quiet` leaves the heartbeat out. Run the build before and after a change in turn and compare medians.
@MainActor
enum Perf {
    static var isAsked: Bool { CommandLine.arguments.contains("--perf") }
    static let beat = Heartbeat()
    /// Seconds from the process's start to the app delegate's launch, and to the first titled window on screen.
    private static var launched: Double?
    private static var firstWindow: Double?
    private static var watching: [NSObjectProtocol] = []
    /// `--perf`, read once: what `drawn` checks.
    private static let counting = CommandLine.arguments.contains("--perf")
    /// How many times each view's body was worked out (`drawn`), by name.
    private static var bodies: [String: Int] = [:]

    /// A view's body was worked out (SwiftUI calls it again whenever what it reads changes); counted only under `--perf`.
    static func drawn(_ view: String) {
        if counting { bodies[view, default: 0] += 1 }
    }

    /// Moments of the launch (`mark`), in seconds since the process started.
    private static var marks: [(name: String, at: Double)] = []

    /// A moment of the launch, under `--perf`.
    static func mark(_ name: String) {
        if counting { marks.append((name, Measure.sinceStart())) }
    }

    private static func drawnLine(_ since: [String: Int]) -> String {
        bodies.keys.sorted().map { "\($0) \(bodies[$0, default: 0] - since[$0, default: 0])" }.joined(separator: ", ")
    }

    /// From the app delegate, before the app model starts: the heartbeat and the first window's watch.
    static func startIfAsked() {
        guard isAsked else { return }
        launched = Measure.sinceStart()
        mark("launched")
        if !CommandLine.arguments.contains("--perf-quiet") { beat.start() }
        let shown: @Sendable (Notification) -> Void = { _ in
            MainActor.assumeIsolated {
                guard firstWindow == nil, NSApp.windows.contains(where: { w in
                    w.styleMask.contains(.titled) && w.isVisible && w.occlusionState.contains(.visible)
                }) else { return }
                firstWindow = Measure.sinceStart()
            }
        }
        for name in [NSWindow.didChangeOcclusionStateNotification, NSWindow.didBecomeKeyNotification] {
            watching.append(NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main, using: shown))
        }
    }

    /// The report's lines (`Report.runIfAsked`, first of its checks, so the 60 s are counted from launch).
    static func check(_ model: AppModel, _ args: [String]) async -> [String] {
        func value(_ name: String, _ fallback: Int) -> Int {
            guard let i = args.firstIndex(of: name), i + 1 < args.count, let n = Int(args[i + 1]) else { return fallback }
            return min(max(n, 0), 3600)
        }
        var lines: [String] = []
        for at in [5.0, 30, 60] {
            let wait = at - Measure.sinceStart()
            if wait > 0 { try? await Task.sleep(for: .seconds(wait)) }
            lines.append(String(format: "Perf at %2.0f s: cpu %.2f s, footprint %.0f MB", at, Measure.cpu(), Measure.footprintMB()))
        }
        lines.append("Perf first 60 s, main thread: " + beat.blocks(from: 0, to: 60))
        lines.append("Perf first 60 s, bodies worked out: " + drawnLine([:]))
        lines.insert("Perf: launch \(ms(launched)) ms, first window \(firstWindow == nil ? "never on screen (a locked screen shows none)" : "\(ms(firstWindow)) ms")"
                     + (CommandLine.arguments.contains("--perf-quiet") ? " (quiet: no heartbeat)" : ""), at: 0)
        lines.insert("Perf launch: " + marks.map { "\($0.name) \(ms($0.at)) ms" }.joined(separator: ", "), at: 1)
        let pages = value("--perf-pages", 0)
        if pages > 0 && model.isDemo { lines += await scan(model, pages: pages) }
        lines += await idle(model, seconds: value("--perf-idle", 120))
        return lines
    }

    private static func scan(_ model: AppModel, pages: Int) async -> [String] {
        guard let scan = await Report.demoLaserScanner(model) else { return ["Perf scan: no demo USB laser scanner"] }
        let kept = (scan.source, scan.splitAt, scan.turnStack)
        defer {
            (scan.source, scan.splitAt, scan.turnStack) = kept
            Demo.scanSetup.feed(nil)
        }
        scan.source = .adf
        scan.splitAt = .none
        scan.turnStack = false
        model.selectedID = scan.owner.id // its Scan tab on screen, as a person scanning sees it
        model.request(.scan)
        try? await Task.sleep(for: .seconds(1))
        Demo.scanSetup.feed(pages)
        let cpu0 = Measure.cpu(), start = Measure.sinceStart(), drawn0 = bodies
        scan.scan()
        while scan.isScanning { try? await Task.sleep(for: .milliseconds(50)) }
        let end = Measure.sinceStart(), cpu1 = Measure.cpu(), after = Measure.footprintMB()
        try? await Task.sleep(for: .seconds(3))
        let settled = Measure.footprintMB()
        let thumbs = scan.thumbnails.count
        var lines = [String(format: "Perf scan %d pages: %.1f s, cpu %.2f s, footprint %.0f MB at the end, %.0f MB 3 s later, %d pages, %d thumbnails",
                            pages, end - start, cpu1 - cpu0, after, settled, scan.pages.pages.count, thumbs),
                     "Perf scan, main thread: " + beat.blocks(from: start, to: end),
                     "Perf after the scan (3 s), main thread: " + beat.blocks(from: end, to: end + 3),
                     "Perf scan, bodies worked out: " + drawnLine(drawn0)]
        scan.clear()
        try? await Task.sleep(for: .seconds(4))
        lines.append(String(format: "Perf review cleared: footprint %.0f MB 4 s later", Measure.footprintMB()))
        return lines
    }

    /// The window closed (as a click on its close button with the menu bar item on) and the heartbeat stopped.
    private static func idle(_ model: AppModel, seconds: Int) async -> [String] {
        guard seconds > 0 else { return [] }
        beat.stop()
        for w in NSApp.windows where w.styleMask.contains(.titled) && w.isVisible { w.orderOut(nil) }
        model.windowChanged(open: false)
        try? await Task.sleep(for: .seconds(2)) // what closing started settles first
        let cpu0 = Measure.cpu(), wakes0 = Measure.wakeups(), t0 = Measure.sinceStart(), drawn0 = bodies
        try? await Task.sleep(for: .seconds(Double(seconds)))
        let drawnIdle = drawnLine(drawn0)
        let span = Measure.sinceStart() - t0
        let cpu = Measure.cpu() - cpu0, wakes = Double(Measure.wakeups() - wakes0)
        model.windowChanged(open: true)
        return [String(format: "Perf idle in the menu bar %.0f s: cpu %.3f s (%.2f%%), %.1f wake-ups/s, footprint %.0f MB",
                       span, cpu, cpu / max(span, 1) * 100, wakes / max(span, 1), Measure.footprintMB()),
                "Perf idle, bodies worked out: " + drawnIdle]
    }

    private static func ms(_ s: Double?) -> String { s.map { String(Int(($0 * 1000).rounded())) } ?? "-" }
}

/// The process's clocks: seconds since it started, its processor time, footprint and wake-ups.
enum Measure {
    /// The process's start (the kernel's), on the wall clock.
    static let started: Double = {
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        var name: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()]
        guard sysctl(&name, 4, &info, &size, nil, 0) == 0 else { return Date().timeIntervalSince1970 }
        let t = info.kp_proc.p_starttime
        return Double(t.tv_sec) + Double(t.tv_usec) / 1_000_000
    }()

    static func sinceStart() -> Double { Date().timeIntervalSince1970 - started }

    /// User and system processor time, in seconds.
    static func cpu() -> Double {
        var usage = rusage()
        getrusage(RUSAGE_SELF, &usage)
        func s(_ t: timeval) -> Double { Double(t.tv_sec) + Double(t.tv_usec) / 1_000_000 }
        return s(usage.ru_utime) + s(usage.ru_stime)
    }

    /// The physical footprint (Activity Monitor's Memory), in MB.
    static func footprintMB() -> Double {
        var info = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<natural_t>.size)
        let kr = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) { task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count) }
        }
        return kr == KERN_SUCCESS ? Double(info.phys_footprint) / 1_048_576 : -1
    }

    /// The times the process's threads were woken (interrupts and from idle), Activity Monitor's Idle Wake Ups and more.
    static func wakeups() -> UInt64 {
        var info = task_power_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_power_info_data_t>.size / MemoryLayout<natural_t>.size)
        let kr = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) { task_info(mach_task_self_, task_flavor_t(TASK_POWER_INFO), $0, &count) }
        }
        return kr == KERN_SUCCESS ? info.task_interrupt_wakeups + info.task_platform_idle_wakeups : 0
    }
}

/// A thread that asks the main thread for a turn every 4 ms and keeps each wait over 16 ms, by when it started.
final class Heartbeat: @unchecked Sendable {
    private let lock = NSLock()
    private var running = false
    private var thread: Thread?
    private var waits: [(at: Double, ms: Double)] = []
    private var ran = 0.0

    func start() {
        lock.withLock {
            running = true
            guard thread == nil else { return }
            let t = Thread { [weak self] in self?.loop() }
            t.name = "inkvolt.perf-heartbeat"
            t.qualityOfService = .userInteractive
            thread = t
            t.start()
        }
    }

    func stop() { lock.withLock { running = false } }

    private func loop() {
        while lock.withLock({ running }) {
            let sent = Measure.sinceStart()
            let done = DispatchSemaphore(value: 0)
            DispatchQueue.main.async { [self] in
                lock.withLock { ran = Measure.sinceStart() }
                done.signal()
            }
            done.wait()
            let waited = (lock.withLock { ran } - sent) * 1000
            if waited > 16 { lock.withLock { waits.append((sent, waited)) } }
            usleep(4000)
        }
        lock.withLock { thread = nil }
    }

    /// The blocks that started between `from` and `to` (seconds since the process started), in words.
    func blocks(from: Double, to: Double) -> String {
        let picked = lock.withLock { waits.filter { $0.at >= from && $0.at < to } }
        let all = picked.map(\.ms), total = all.reduce(0, +)
        let longest = picked.max { $0.ms < $1.ms }
        return String(format: "%d over 16 ms, %d over 50 ms, %d over 100 ms, longest %.0f ms (at %.1f s), %.2f s blocked in all",
                      all.count, all.filter { $0 > 50 }.count, all.filter { $0 > 100 }.count, longest?.ms ?? 0, longest?.at ?? 0, total / 1000)
    }
}
