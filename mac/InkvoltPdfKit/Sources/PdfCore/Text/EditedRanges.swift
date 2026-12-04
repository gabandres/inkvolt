import Foundation

/// The stretches of a text a person typed or changed since its editor opened (roadmap 4.1; the Windows app's
/// `EditedRanges`): spell check underlines only the words in these, never the text the field already held, so opening a
/// filled field costs no spell check. Each change is told as the text before and after (`change`): the part that differs
/// becomes edited, the edited stretches after it move with the text, and a deletion leaves the place it was at edited
/// (the words joined there are checked). Positions are UTF-16 units, as `NSRange` and `Misspelling`.
public struct EditedRanges: Sendable {
    /// Stretches kept at most: past that the closest two become one (a long session stays small).
    public static let maxRanges = 64

    /// The edited stretches, [start, end) in the current text, in order, apart from one another.
    public private(set) var ranges: [(start: Int, end: Int)] = []

    /// Where the last change ended when it put text in (the caret, as someone types), else nil: the word there is being
    /// typed and isn't underlined yet (`underlined`).
    public private(set) var typingAt: Int?

    public init() {}

    /// Nothing edited yet.
    public var isEmpty: Bool { ranges.isEmpty }

    /// The text changed from `before` to `after`: the stretch between their common start and common end is edited (two
    /// changes told as one cover everything between them, never less).
    public mutating func change(_ before: String, _ after: String) {
        if before == after { return }
        let b = Array(before.utf16), a = Array(after.utf16)
        var prefix = 0
        let most = min(b.count, a.count)
        while prefix < most && b[prefix] == a[prefix] { prefix += 1 }
        var suffix = 0
        while suffix < most - prefix && b[b.count - 1 - suffix] == a[a.count - 1 - suffix] { suffix += 1 }
        let removedEnd = b.count - suffix // in the old text
        let insertedEnd = a.count - suffix // in the new text
        replace(prefix, removedEnd, insertedEnd)
        typingAt = insertedEnd > prefix ? insertedEnd : nil
    }

    /// Old [start, removedEnd) became new [start, insertedEnd): stretches after it move; the new stretch is edited.
    private mutating func replace(_ start: Int, _ removedEnd: Int, _ insertedEnd: Int) {
        let delta = insertedEnd - removedEnd
        var merged = (start: start, end: insertedEnd)
        var result: [(start: Int, end: Int)] = []
        for (s, e) in ranges {
            if e < start {
                result.append((s, e))
            } else if s > removedEnd {
                result.append((s + delta, e + delta))
            } else {
                merged = (min(merged.start, s), max(merged.end, max(start, e + delta)))
            }
        }
        result.append(merged)
        result.sort { $0.start != $1.start ? $0.start < $1.start : $0.end < $1.end }
        ranges = result
        while ranges.count > Self.maxRanges { joinClosest() }
    }

    private mutating func joinClosest() {
        var at = 0
        for i in 1..<(ranges.count - 1) where ranges[i + 1].start - ranges[i].end < ranges[at + 1].start - ranges[at].end { at = i }
        ranges[at] = (ranges[at].start, ranges[at + 1].end)
        ranges.remove(at: at + 1)
    }

    /// The misspellings to underline with the caret at `caret`: all of `found` but the word being typed (the caret at its
    /// end or inside it, right where text was just put in), which is underlined once the caret leaves it.
    public func underlined(_ found: [Misspelling], caret: Int) -> [Misspelling] {
        guard let t = typingAt, t == caret, found.contains(where: { $0.start <= caret && caret <= $0.end }) else { return found }
        return found.filter { !($0.start <= caret && caret <= $0.end) }
    }
}
