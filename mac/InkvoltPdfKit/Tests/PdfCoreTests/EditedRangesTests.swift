import Foundation
import Testing
@testable import PdfCore

/// Ported from EditedRangesTests.cs: what a person typed or changed in an editor (roadmap 4.1): only those words are spell
/// checked, never the text the field held when it opened.
struct EditedRangesTests {
    private final class WordList: SpellingDictionary, @unchecked Sendable {
        private var words: Set<String>
        private(set) var asked: [String] = []
        let language = "es-ES"

        init(_ words: String...) { self.words = Set(words.map { $0.lowercased() }) }

        func isKnown(_ word: String) -> Bool {
            asked.append(word)
            return words.contains(word.lowercased())
        }

        func suggest(_ word: String) -> [String] { [] }

        func add(_ word: String) -> Bool { words.insert(word.lowercased()).inserted }
    }

    /// Each step's text in turn, as an editor tells its changes.
    private static func typed(_ texts: String...) -> EditedRanges {
        var r = EditedRanges()
        for i in 1..<texts.count { r.change(texts[i - 1], texts[i]) }
        return r
    }

    private static func pairs(_ r: EditedRanges) -> [[Int]] { r.ranges.map { [$0.start, $0.end] } }

    @Test func NothingIsEditedWhenTheFieldOpens() {
        var r = EditedRanges()
        #expect(r.isEmpty)
        r.change("hola mundo", "hola mundo")
        #expect(r.isEmpty)
    }

    @Test func TypingAtTheEndMarksWhatWasTyped() {
        let r = Self.typed("Hola", "Hola ", "Hola m", "Hola mu")
        #expect(Self.pairs(r) == [[4, 7]])
        #expect(r.typingAt == 7)
    }

    @Test func TypingInTheMiddleMovesTheStretchesAfterIt() {
        var r = Self.typed("aaa bbb ccc", "aaa bbb ccc x") // [11,13)
        r.change("aaa bbb ccc x", "aaa yy bbb ccc x") // "yy " at 4
        #expect(Self.pairs(r) == [[4, 7], [14, 16]])
    }

    @Test func ADeletionLeavesItsPlaceEdited() {
        let r = Self.typed("hola mundo", "holamundo")
        #expect(Self.pairs(r) == [[4, 4]])
        #expect(r.typingAt == nil)
    }

    @Test func TouchingStretchesBecomeOne() {
        var r = Self.typed("ab", "abc", "abcd", "xabcd")
        #expect(Self.pairs(r) == [[0, 1], [3, 5]])
        r.change("xabcd", "xabYcd") // at the second's start: joins it
        #expect(Self.pairs(r) == [[0, 1], [3, 6]])
        r.change("xabYcd", "xbYcd") // "a" deleted, next to the first
        #expect(Self.pairs(r) == [[0, 1], [2, 5]])
        r.change("xbYcd", "xYcd") // "b" deleted: both meet there
        #expect(Self.pairs(r) == [[0, 4]])
    }

    @Test func ManyStretchesStayFew() {
        var text = String(repeating: "palabra ", count: 500)
        var r = EditedRanges()
        for i in 0..<300 {
            let at = i * 13 % text.utf16.count
            var next = Array(text.utf16)
            next.insert(UInt16(UInt8(ascii: "z")), at: at)
            let after = String(decoding: next, as: UTF16.self)
            r.change(text, after)
            text = after
        }
        #expect(r.ranges.count <= EditedRanges.maxRanges)
        #expect(r.ranges.allSatisfy { $0.start <= $0.end && $0.end <= text.utf16.count })
    }

    @Test func OnlyTheEditedWordsAreChecked() {
        let words = WordList("hola", "mundo", "esto", "es")
        let check = SpellChecker(words)
        let before = "Ezto ez un tezto con herores"
        let after = before + " hola mundoo"
        let r = Self.typed(before, after)
        let (found, complete) = check.check(after, r.ranges)
        #expect(complete)
        #expect(found == [Misspelling(after.utf16.count - 6, "mundoo")])
        #expect(words.asked == ["hola", "mundoo"]) // the field's old words never reach the dictionary
    }

    @Test func AWordChangedInsideIsCheckedWhole() {
        let check = SpellChecker(WordList("casa", "grande"))
        var r = Self.typed("una caza grande", "una casza grande")
        #expect(check.check("una casza grande", r.ranges).found == [Misspelling(4, "casza")])
        r.change("una casza grande", "una casa grande") // corrected
        #expect(check.check("una casa grande", r.ranges).found.isEmpty)
    }

    @Test func JoiningTwoWordsChecksTheJoinedWord() {
        let check = SpellChecker(WordList("hola", "mundo"))
        let r = Self.typed("hola mundo", "holamundo")
        #expect(check.check("holamundo", r.ranges).found == [Misspelling(0, "holamundo")])
    }

    @Test func LookupsStopAtTheLimitAndGoOnNextTime() {
        let words = WordList("uno")
        let check = SpellChecker(words)
        let text = "aa bb cc dd ee"
        let r = Self.typed("", text)
        let (first, complete) = check.check(text, r.ranges, maxLookups: 2)
        #expect(!complete)
        #expect(first.map(\.word) == ["aa", "bb"])
        let (all, done) = check.check(text, r.ranges, maxLookups: 2)
        #expect(!done)
        #expect(all.count == 4)
        #expect(check.check(text, r.ranges, maxLookups: 2).complete)
        #expect(words.asked.count == 5) // each word asked once, its answer remembered
    }

    @Test func TheWordBeingTypedIsUnderlinedOnceTheCaretLeavesIt() {
        let check = SpellChecker(WordList("hola"))
        var r = Self.typed("", "h", "ho", "hol", "holx")
        let found = check.check("holx", r.ranges).found
        #expect(found.count == 1)
        #expect(r.underlined(found, caret: 4).isEmpty) // still typing it
        #expect(r.underlined(found, caret: 0).count == 1) // the caret went elsewhere
        r.change("holx", "holx ")
        #expect(r.underlined(check.check("holx ", r.ranges).found, caret: 5).count == 1) // a space ends it
    }

    @Test func RangesPastTheTextAreSafe() {
        let check = SpellChecker(WordList("hola"))
        #expect(check.check("hola", [(10, 20), (-5, -1), (3, 2)]).found.isEmpty)
        #expect(check.check("", [(0, 0)]).found.isEmpty)
    }
}
