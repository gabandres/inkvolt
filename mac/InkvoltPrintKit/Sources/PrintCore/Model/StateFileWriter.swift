import Dispatch
import Foundation

/// Writes the settings file off the caller's thread (the main thread, which saves on every choice): one write at a time, the
/// newest contents winning (Windows' `StateFileWriter`). A write asked for while another is on its way replaces any still
/// waiting, so a burst of saves is at most two writes and the file never goes back to older contents. `flush` waits for
/// everything asked for before it (quitting). A failed write is logged, never thrown: the file is a copy of what the app holds
/// in memory. `Contents` is what `write` turns into the file, so the encoding happens off the caller's thread too.
public final class StateFileWriter<Contents: Sendable>: @unchecked Sendable {
    private let gate = NSLock()
    private var waiting: Contents?
    private var writing = false
    /// Entered while a drain runs (at most one at a time): what `flush` waits on.
    private let running = DispatchGroup()
    private let put: @Sendable (Contents) throws -> Void
    private let log: @Sendable (String) -> Void

    /// `write` puts the contents on disk (on a worker thread, never two at once).
    public init(write: @escaping @Sendable (Contents) throws -> Void, log: @escaping @Sendable (String) -> Void) {
        put = write
        self.log = log
    }

    /// Asks for `contents` to be written; returns at once.
    public func write(_ contents: Contents) {
        let start: Bool = gate.withLock {
            waiting = contents
            if writing { return false } // the write on its way takes it next
            writing = true
            running.enter()
            return true
        }
        guard start else { return }
        // A thread of its own, never GCD's global pool: a busy pool (a scan's page work, the test runner) held the write back
        // for seconds, and quitting's flush gave up on it.
        let thread = Thread { self.drain() }
        thread.name = "inkvolt.state-file"
        thread.qualityOfService = .utility
        thread.start()
    }

    /// Waits until what was asked for so far is written (or failed), at most `timeout` seconds. False: still writing.
    @discardableResult
    public func flush(_ timeout: Double) -> Bool {
        running.wait(timeout: .now() + max(0, timeout)) == .success
    }

    private func drain() {
        while true {
            let next: Contents? = gate.withLock {
                guard let next = waiting else {
                    writing = false
                    running.leave()
                    return nil
                }
                waiting = nil
                return next
            }
            guard let next else { return }
            do {
                try put(next)
            } catch {
                log("State not saved: \(error.localizedDescription)")
            }
        }
    }
}
