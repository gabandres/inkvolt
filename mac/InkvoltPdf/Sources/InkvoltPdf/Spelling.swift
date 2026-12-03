import AppKit
import PdfCore
import PrintCore

/// Spell check where people type (roadmap 4.1; Windows' `Spelling`): the Mac's own dictionaries (NSSpellChecker, with the
/// words a person taught it), in the document's language, else the interface's (`SpellChecker.languages`), behind
/// PdfCore's `SpellChecker` rules (no digits, acronyms, single letters or addresses). Every editor people type into draws
/// the same red underline from `SpellChecker.check`: the paragraph editor of Edit Text & Images (an NSTextView), and the
/// text fields of notes, text boxes, callouts, replies, a run of page text and form fields (`SpellingField`). Each offers
/// the same menu on a misspelled word: suggestions, Ignore (for the session, everywhere), Add to Dictionary. Settings ›
/// "Check spelling as I type" turns it all off.
@MainActor
enum SpellCheck {
    /// NSSpellChecker in one of its languages, as PdfCore's `SpellingDictionary`; Add to Dictionary teaches it the word
    /// (macOS's Learn Spelling list), except in the self-test, which keeps the word for its run only.
    struct MacDictionary: SpellingDictionary {
        let spelling: MacSpelling
        let added: AddedWords
        /// The self-test's run: Add to Dictionary never writes the user's dictionary.
        let forRunOnly: Bool

        var language: String { spelling.language }
        func isKnown(_ word: String) -> Bool { added.contains(word) || spelling.isKnown(word) }
        func suggest(_ word: String) -> [String] { spelling.suggest(word) }

        func add(_ word: String) -> Bool {
            if forRunOnly {
                added.insert(word)
                return true
            }
            return Self.onMain {
                NSSpellChecker.shared.learnWord(word)
                return NSSpellChecker.shared.hasLearnedWord(word)
            }
        }

        private static func onMain<T: Sendable>(_ body: @MainActor () -> T) -> T {
            if Thread.isMainThread { return MainActor.assumeIsolated(body) }
            return DispatchQueue.main.sync { MainActor.assumeIsolated(body) }
        }
    }

    /// The words the self-test added (never the user's dictionary).
    final class AddedWords: @unchecked Sendable {
        private var words: Set<String> = []
        private let gate = NSLock()
        func insert(_ word: String) { gate.withLock { _ = words.insert(word) } }
        func contains(_ word: String) -> Bool { gate.withLock { words.contains(word) } }
    }

    private static var byDocument: [String: SpellChecker?] = [:]
    private static var byLanguage: [String: SpellChecker] = [:]
    private static let added = AddedWords()

    /// Settings › "Check spelling as I type".
    static var on: Bool { AppSettings.spellCheck }

    /// The languages the Mac has a dictionary for, as language tags ("es-MX"), read once.
    private static var available: [String]?

    private static var availableLanguages: [String] {
        if let known = available { return known }
        let tags = NSSpellChecker.shared.availableLanguages.map { $0.replacingOccurrences(of: "_", with: "-") }
        available = tags
        return tags
    }

    /// The spell checker for `text` typed into a document whose text is in `documentLanguage` (nil: it doesn't say): the
    /// text's own language when it tells (`TextLanguage`: Spanish typed in an English interface is checked in Spanish),
    /// else the document's, the interface's or the Mac's. One per language for the app's session (so Ignore holds
    /// everywhere); nil when spell check is off or the Mac has a dictionary for none of the languages tried.
    static func checker(_ documentLanguage: String?, text: String? = nil) -> SpellChecker? {
        guard on else { return nil }
        let ui = CoreLanguage.language
        let preferred = SpellChecker.languages(documentLanguage, ui, Locale.current.identifier)
        if let text, !text.isEmpty, let guessed = TextLanguage.tag(text, availableLanguages, preferred), let own = make("text|" + guessed, [guessed]) {
            return own
        }
        return make(ui + "|" + (documentLanguage ?? ""), preferred)
    }

    /// The checker of the first of `tags` the Mac has a dictionary for, remembered by `key`.
    private static func make(_ key: String, _ tags: [String]) -> SpellChecker? {
        if let known = byDocument[key] { return known }
        var found: SpellChecker?
        for tag in tags {
            guard let spelling = MacSpelling(language: tag) else { continue }
            if let had = byLanguage[spelling.language] {
                found = had
            } else {
                let made = SpellChecker(MacDictionary(spelling: spelling, added: added, forRunOnly: Report.isRunning))
                byLanguage[spelling.language] = made
                found = made
            }
            break
        }
        if found == nil { Report.progress("Spell check: the Mac has no dictionary for \(tags.joined(separator: ", ")).") }
        byDocument[key] = found
        return found
    }

    /// The editor's menu with the misspelled word at `index` first: its suggestions (or No Suggestions), Ignore and Add to
    /// Dictionary; macOS's own spelling items are left out. Only a word `spelling` underlines has them.
    static func menu(_ menu: NSMenu, _ view: NSTextView, at index: Int, _ spelling: TypedSpelling?) -> NSMenu {
        for item in menu.items where item.action.map({ NSStringFromSelector($0).hasSuffix("SpellingFromMenu:") }) == true {
            menu.removeItem(item)
        }
        while menu.items.first?.isSeparatorItem == true { menu.removeItem(at: 0) }
        guard let spelling, let checker = spelling.checker, let m = SpellChecker.at(spelling.found, index) else { return menu }
        let changed = { [weak spelling] in spelling?.recheck() }
        var items: [NSMenuItem] = []
        let suggestions = checker.suggestions(m.word)
        for s in suggestions {
            let item = SpellingAction.item(s) {
                // Only where the word still is (typed over since the menu opened: nothing changes).
                guard SpellChecker.correct(view.string, m, s) != nil else { return NSSound.beep() }
                let range = NSRange(location: m.start, length: m.end - m.start)
                if view.shouldChangeText(in: range, replacementString: s) {
                    view.replaceCharacters(in: range, with: s)
                    view.didChangeText()
                }
                changed()
            }
            item.attributedTitle = NSAttributedString(string: s, attributes: [.font: NSFont.boldSystemFont(ofSize: NSFont.systemFontSize)])
            items.append(item)
        }
        if suggestions.isEmpty {
            let none = NSMenuItem(title: loc("No Suggestions"), action: nil, keyEquivalent: "")
            none.isEnabled = false
            items.append(none)
        }
        items.append(.separator())
        items.append(SpellingAction.item(loc("Ignore Spelling")) {
            checker.ignore(m.word)
            changed()
        })
        items.append(SpellingAction.item(loc("Add to Dictionary")) {
            if checker.add(m.word) {
                changed()
            } else if let window = view.window {
                let alert = NSAlert()
                alert.messageText = loc("Couldn't add the word")
                alert.informativeText = loc("macOS didn't add “{0}” to your dictionary. Try again later.", m.word)
                alert.beginSheetModal(for: window)
            }
        })
        items.append(.separator())
        for (i, item) in items.enumerated() { menu.insertItem(item, at: i) }
        return menu
    }
}

extension DocumentWindowController {
    /// The language the document says its text is in (its /Lang), as last read for this version of its bytes; nil when
    /// it says none, while it is being read, or with spell check off (then it isn't read at all).
    var documentLanguage: String? {
        guard SpellCheck.on, let session = pdf.session else { return nil }
        if let known = spellingLanguage, known.engine == ObjectIdentifier(session.engine) { return known.language }
        readDocumentLanguage()
        return nil
    }

    /// Reads the document's /Lang off the main thread (opening a large file takes a while), once for each version of its
    /// bytes, when spell check is on (Windows reads it in a Task.Run).
    func readDocumentLanguage() {
        guard SpellCheck.on, let session = pdf.session else { return }
        let engine = ObjectIdentifier(session.engine)
        if spellingLanguage?.engine == engine || spellingLanguageReading == engine { return }
        spellingLanguageReading = engine
        let (data, password) = (session.data, session.password)
        Task { @MainActor [weak self] in
            let language = await Task.detached(priority: .utility) { SpellChecker.documentLanguage(data, password) }.value
            guard let self, self.spellingLanguageReading == engine else { return }
            self.spellingLanguageReading = nil
            self.spellingLanguage = (engine, language)
        }
    }
}

/// A menu item that runs a closure.
final class SpellingAction: NSObject {
    private let action: () -> Void
    private init(_ action: @escaping () -> Void) { self.action = action }

    @MainActor
    static func item(_ title: String, _ action: @escaping () -> Void) -> NSMenuItem {
        let target = SpellingAction(action)
        let item = NSMenuItem(title: title, action: #selector(run), keyEquivalent: "")
        item.target = target
        item.representedObject = target // the item keeps its target
        return item
    }

    @objc private func run() { action() }
}

/// One editor's spell check (Windows' `BoxSpelling`): what was typed in it since it opened (`EditedRanges`), the words of
/// that its checker doesn't know, underlined as macOS underlines its own (a temporary spelling attribute). Opening a filled
/// field checks nothing. A pass runs on the next turn of the main thread after a change, one at a time, and looks up at
/// most `lookupsPerPass` new words (another pass goes on), so typing never waits on a dictionary. The checker follows the
/// typed text's language (`SpellCheck.checker`).
@MainActor
final class TypedSpelling {
    /// New words a pass looks up at most.
    static let lookupsPerPass = 40
    /// A longer text isn't checked (a pasted book).
    static let maxChars = 20_000

    private weak var view: NSTextView?
    private let documentLanguage: String?
    private var edited = EditedRanges()
    private var text: String
    private var pending = false
    private var stopped = false
    /// The checker of the last pass, and what it found (the menu reads both).
    private(set) var checker: SpellChecker?
    private(set) var found: [Misspelling] = []
    /// Passes run (the self-test reads it).
    private(set) var passes = 0

    init(_ view: NSTextView, documentLanguage: String?) {
        self.view = view
        self.documentLanguage = documentLanguage
        text = view.string
    }

    /// The text changed (typed, pasted, a suggestion taken).
    func changed() {
        guard let view, !stopped else { return }
        let now = view.string
        if now.utf16.count > Self.maxChars || text.utf16.count > Self.maxChars { edited = EditedRanges() } else { edited.change(text, now) }
        text = now
        schedule()
    }

    /// Looks again (a word ignored or added).
    func recheck() { schedule() }

    /// The caret moved: the word it left is underlined now.
    func selectionChanged() { if !found.isEmpty { draw() } }

    private func schedule() {
        guard !pending, !stopped else { return }
        if edited.isEmpty { return show([]) }
        pending = true
        DispatchQueue.main.async { [weak self] in MainActor.assumeIsolated { _ = self?.pass() } }
    }

    /// Every pass at once (the self-test).
    func checkNow() {
        while pass() {}
    }

    /// One pass; true when another is needed (one is then scheduled).
    private func pass() -> Bool {
        pending = false
        guard !stopped, view != nil else { return false }
        passes += 1
        guard text.utf16.count <= Self.maxChars, let checker = SpellCheck.checker(documentLanguage, text: text) else {
            checker = nil
            show([])
            return false
        }
        self.checker = checker
        let (now, complete) = checker.check(text, edited.ranges, maxLookups: Self.lookupsPerPass)
        show(now)
        if !complete { schedule() }
        return !complete
    }

    private func show(_ now: [Misspelling]) {
        found = now
        draw()
    }

    /// The underlines: the word being typed waits for the caret to leave it; a word no longer where it was found isn't drawn.
    private func draw() {
        guard let view, let layout = view.layoutManager else { return }
        let s = view.string as NSString
        layout.removeTemporaryAttribute(.spellingState, forCharacterRange: NSRange(location: 0, length: s.length))
        let selected = view.selectedRange()
        for m in edited.underlined(found, caret: selected.length > 0 ? -1 : selected.location) where m.end <= s.length {
            let range = NSRange(location: m.start, length: m.end - m.start)
            guard s.substring(with: range) == m.word else { continue }
            layout.addTemporaryAttribute(.spellingState, value: 1, forCharacterRange: range) // NSSpellingStateSpellingFlag
        }
    }

    /// The editor closed (or the field editor goes to another field): nothing more is checked, its underlines go.
    func stop() {
        stopped = true
        found = []
        if let view, let layout = view.layoutManager {
            layout.removeTemporaryAttribute(.spellingState, forCharacterRange: NSRange(location: 0, length: (view.string as NSString).length))
        }
    }
}

/// A text field people type into with spell check as they type (`TypedSpelling` over its field editor): what is typed is
/// underlined, the menu on a misspelled word. `documentLanguage` picks the dictionary when the text doesn't tell; spell
/// check off, it's a plain field.
final class SpellingField: NSTextField {
    var documentLanguage: String?
    /// While the field is being edited.
    private(set) var spelling: TypedSpelling?

    private var editor: NSTextView? { currentEditor() as? NSTextView }

    override func becomeFirstResponder() -> Bool {
        let ok = super.becomeFirstResponder()
        if ok, let editor { start(editor) }
        return ok
    }

    private func start(_ editor: NSTextView) {
        spelling?.stop()
        spelling = SpellCheck.on ? TypedSpelling(editor, documentLanguage: documentLanguage) : nil
    }

    override func textDidChange(_ notification: Notification) {
        super.textDidChange(notification)
        if spelling == nil, let editor { start(editor) }
        spelling?.changed()
    }

    /// The field editor's caret moved (it tells its delegate, this field).
    @objc func textViewDidChangeSelection(_ notification: Notification) { spelling?.selectionChanged() }

    override func textDidEndEditing(_ notification: Notification) {
        // The field editor is shared: its underlines go with this field's text.
        spelling?.stop()
        spelling = nil
        super.textDidEndEditing(notification)
    }

    /// The field editor's menu (it asks its delegate, this field).
    @objc func textView(_ view: NSTextView, menu: NSMenu, for event: NSEvent, at charIndex: Int) -> NSMenu? {
        SpellCheck.menu(menu, view, at: charIndex, spelling)
    }
}
