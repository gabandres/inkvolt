import Dispatch
import Foundation
import Testing
@testable import PrintCore

/// The settings file written off the main thread (`StateFileWriter`, Windows' `StateFileWriterTests`): one write at a time, the
/// newest contents winning, everything asked for on disk after a flush, a failure logged and never thrown.
struct StateFileWriterTests {
    static let limit = 10.0

    /// What a test's writer saw, from its worker thread.
    final class Seen: @unchecked Sendable {
        private let gate = NSLock()
        private var items: [String] = []
        private var running = 0
        private(set) var overlapped = false
        func add(_ s: String) { gate.withLock { items.append(s) } }
        var all: [String] { gate.withLock { items } }
        func begin() { gate.withLock { running += 1; if running > 1 { overlapped = true } } }
        func end() { gate.withLock { running -= 1 } }
    }

    struct DiskFull: LocalizedError { var errorDescription: String? { "disk full" } }

    @Test func A_write_returns_before_the_file_is_written_and_a_flush_waits_for_it() {
        let gate = DispatchSemaphore(value: 0)
        let written = Seen()
        let writer = StateFileWriter<String>(write: { text in
            _ = gate.wait(timeout: .now() + Self.limit)
            written.add(text)
        }, log: { _ in })

        writer.write("a") // the disk is slow: the caller (the main thread) doesn't wait for it
        #expect(written.all.isEmpty)
        gate.signal()

        #expect(writer.flush(Self.limit))
        #expect(written.all == ["a"])
    }

    @Test func Writes_asked_for_while_one_is_on_its_way_are_one_write_of_the_newest() {
        let first = DispatchSemaphore(value: 0), release = DispatchSemaphore(value: 0)
        let written = Seen()
        let writer = StateFileWriter<String>(write: { text in
            written.begin()
            first.signal()
            _ = release.wait(timeout: .now() + Self.limit)
            written.add(text)
            written.end()
        }, log: { _ in })

        writer.write("1")
        #expect(first.wait(timeout: .now() + Self.limit) == .success) // "1" is being written
        writer.write("2")
        writer.write("3")
        writer.write("4")
        release.signal()
        release.signal()

        #expect(writer.flush(Self.limit))
        #expect(written.all == ["1", "4"]) // "2" and "3" were never the newest by the time the file was free
        #expect(!written.overlapped)
    }

    @Test func A_failed_write_is_logged_and_the_next_still_goes() {
        let logged = Seen(), written = Seen()
        let writer = StateFileWriter<String>(write: { text in
            if text == "bad" { throw DiskFull() }
            written.add(text)
        }, log: { logged.add($0) })

        writer.write("bad")
        #expect(writer.flush(Self.limit))
        writer.write("good")
        #expect(writer.flush(Self.limit))

        #expect(written.all == ["good"])
        #expect(logged.all.contains { $0.contains("disk full") })
    }

    @Test func A_flush_with_nothing_asked_for_returns_at_once_and_one_too_slow_says_so() {
        #expect(StateFileWriter<String>(write: { _ in }, log: { _ in }).flush(0))

        let never = DispatchSemaphore(value: 0)
        let stuck = StateFileWriter<String>(write: { _ in _ = never.wait(timeout: .now() + Self.limit) }, log: { _ in })
        stuck.write("x")
        #expect(!stuck.flush(0.05)) // quitting goes on: the file is a copy of what's in memory
        never.signal()
        #expect(stuck.flush(Self.limit))
    }

    /// The Mac's own: a state changed is on disk after a flush, never before the change returns' caller needs it.
    @Test func A_state_store_change_is_on_disk_after_a_flush() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("state-writer-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let file = folder.appendingPathComponent("state.json")
        let store = StateStore(file: file)
        for i in 0..<50 { store.change { $0.selectedUuid = "p\(i)" } }
        #expect(store.flush(Self.limit))
        #expect(StateStore(file: file).current.selectedUuid == "p49")
    }
}
