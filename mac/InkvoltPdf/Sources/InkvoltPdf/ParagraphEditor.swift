import AppKit
import PdfCore
import PrintCore
import UniformTypeIdentifiers

/// The paragraph editor of Edit Text & Images (roadmap 2.1; the Windows app's paragraph editor in PageViewer.EditContent
/// and PageViewer.ParagraphLooks): a popover over the paragraph with a rich text view of its text, a look bar above it
/// (font, A− and A+, bold, italic, the paragraph's own color and six others) that changes the selection's look, and a note
/// under it saying live what the new text would do (its lines, what it would run into, characters drawn from fonts on
/// this Mac, the faces a look is drawn in). Return applies, Shift-Return (or Option-Return) starts a new line, Esc
/// cancels. Picture… on the bar puts a picture where the cursor is: it goes in the text's flow and moves with its words
/// (`NewPicture`); the paragraph's own pictures in its flow show as picture icons, each one's mark (U+FFFC) in the text.
/// Mac differences: the text is shown at a readable size, not at the page's, in its family when this Mac has it (Windows
/// lays its editor over the paragraph at the page's zoom); a picture's mark shows as a picture icon (an attachment), where
/// Windows shows the character ￼.
@MainActor
final class ParagraphEditorController: NSViewController, NSTextViewDelegate {
    let paragraph: PdfCore.TextParagraph
    /// The text, looks and new pictures to write; nil when cancelled.
    var done: ((String, [TextSpan], [NewPicture]) -> Void)?
    /// For the self-test: the picture file Picture… takes (nil: an open panel asks).
    var testPictureFile: (bytes: [UInt8], name: String)?
    /// The angle typed in the Angle box (roadmap 4.22; degrees clockwise): the paragraph is turned to it.
    var turn: ((Double) -> Void)?
    /// The Angle box: the paragraph's direction; Return in it turns the paragraph to what it says.
    private(set) var angleField = NSTextField()
    weak var popover: NSPopover?

    private(set) var textView = NSTextView()
    private(set) var note = NSTextField(wrappingLabelWithString: "")
    private(set) var fonts = NSPopUpButton()
    private var finished = false
    private let width: CGFloat
    /// The text view's own undo (typing, looks): the document's undo manager takes only document edits.
    private let typingUndo = UndoManager()
    /// The note's layout after typing: a moment after the last key, off the main thread (a long paragraph takes time).
    private var noteTask: Task<Void, Never>?

    /// The size the paragraph's own text is shown at.
    private static let shownSize: CGFloat = 14

    /// The look each character was given, as an attribute (the look bar sets it; typing carries it, as a word processor does).
    private static let lookKey = NSAttributedString.Key("InkvoltLook")

    private final class LookBox: NSObject {
        let look: TextLook
        init(_ look: TextLook) { self.look = look }
    }

    /// A picture Picture… put in, on its mark (copied or moved with the mark, as Windows' run carries it).
    private static let pictureKey = NSAttributedString.Key("InkvoltNewPicture")

    private final class PictureBox: NSObject {
        let file: [UInt8], name: String
        init(_ file: [UInt8], _ name: String) {
            self.file = file
            self.name = name
        }
    }

    /// How a picture's mark shows in the text: a picture icon the size of the paragraph's text.
    private static func pictureIcon() -> NSTextAttachment {
        let a = NSTextAttachment()
        let config = NSImage.SymbolConfiguration(pointSize: shownSize, weight: .regular)
        a.image = NSImage(systemSymbolName: "photo", accessibilityDescription: loc("Picture"))?.withSymbolConfiguration(config)
        return a
    }

    /// Colors the bar offers, after the paragraph's own.
    static var colors: [(name: String, rgb: Int)] {
        [(loc("black"), 0x000000), (loc("dark gray"), 0x595959), (loc("red"), 0xC00000), (loc("blue"), 0x0070C0),
         (loc("green"), 0x00803C), (loc("orange"), 0xE36C09)]
    }

    init(_ paragraph: PdfCore.TextParagraph, width: CGFloat) {
        self.paragraph = paragraph
        self.width = min(max(width, 380), 640)
        super.init(nibName: nil, bundle: nil)
    }

    required init?(coder: NSCoder) { fatalError("not used") }

    private var lead: TextRun { paragraph.lead }

    override func loadView() {
        let bar = NSStackView()
        bar.orientation = .horizontal
        bar.spacing = 4
        bar.setAccessibilityLabel(loc("Look of the selected text"))
        fonts.addItem(withTitle: loc("The paragraph's own font"))
        fonts.menu?.addItem(.separator())
        for f in ContentEditor.lookFonts() { fonts.addItem(withTitle: f) }
        fonts.target = self
        fonts.action = #selector(chooseFont(_:))
        fonts.toolTip = loc("Font of the selected text")
        fonts.setAccessibilityLabel(loc("Font of the selected text"))
        fonts.widthAnchor.constraint(equalToConstant: 170).isActive = true
        bar.addArrangedSubview(fonts)
        bar.addArrangedSubview(button("A−", loc("Smaller (1 point)"), #selector(smaller(_:))))
        bar.addArrangedSubview(button("A+", loc("Larger (1 point)"), #selector(larger(_:))))
        let bold = button("B", loc("Bold"), #selector(toggleBold(_:)))
        bold.font = .boldSystemFont(ofSize: NSFont.systemFontSize)
        bar.addArrangedSubview(bold)
        let italic = button("I", loc("Italic"), #selector(toggleItalic(_:)))
        italic.font = NSFontManager.shared.convert(.systemFont(ofSize: NSFont.systemFontSize), toHaveTrait: .italicFontMask)
        bar.addArrangedSubview(italic)
        bar.addArrangedSubview(swatch(Self.nsColor(lead.color), loc("Color: {0}", loc("the paragraph's own")), tag: -1))
        for (i, c) in Self.colors.enumerated() { bar.addArrangedSubview(swatch(Self.nsColor(c.rgb), loc("Color: {0}", c.name), tag: i)) }
        // Roadmap 4.22: the paragraph's angle, typed to turn it (Windows' bar Angle box).
        let angleLabel = NSTextField(labelWithString: loc("Angle"))
        angleLabel.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        angleField.stringValue = ContentTurn.format(paragraph.angle)
        angleField.toolTip = loc("Turn this text to this angle (degrees, clockwise). Pictures turn with their round handle; Shift: 15° steps.")
        angleField.setAccessibilityLabel(loc("Angle of the selection, in degrees"))
        angleField.target = self
        angleField.action = #selector(angleEntered(_:))
        angleField.widthAnchor.constraint(equalToConstant: 64).isActive = true
        bar.addArrangedSubview(angleLabel)
        bar.addArrangedSubview(angleField)
        // Roadmap 2.1: a new picture into the text's flow (not for turned text or text in a drawing the page reuses).
        if paragraph.takesNewPictures {
            let picture = NSButton(title: loc("Picture…"), target: self, action: #selector(insertPicture(_:)))
            picture.bezelStyle = .smallSquare
            let tip = loc("Insert a picture where the cursor is: it goes in the text's flow and moves with its words")
            picture.toolTip = tip
            picture.setAccessibilityHelp(tip)
            bar.addArrangedSubview(picture)
        }

        let scroll = NSScrollView()
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        textView = NSTextView(frame: NSRect(x: 0, y: 0, width: width, height: 160))
        textView.isRichText = true
        textView.allowsUndo = true
        textView.isAutomaticQuoteSubstitutionEnabled = false
        textView.isAutomaticDashSubstitutionEnabled = false
        textView.isAutomaticTextReplacementEnabled = false
        textView.isAutomaticSpellingCorrectionEnabled = false
        textView.isContinuousSpellCheckingEnabled = false // `SpellCheck` underlines, by PdfCore's rules
        textView.isGrammarCheckingEnabled = false
        textView.isVerticallyResizable = true
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = true
        textView.delegate = self
        textView.setAccessibilityLabel(loc("Paragraph text"))
        textView.setAccessibilityHelp(loc("Edits this paragraph in its own font; the text rewraps in the paragraph's box. The bar above gives the selected text another font, size, color, bold or italic. Return applies, Shift-Return starts a new line, Escape cancels."))
        textView.textStorage?.setAttributedString(attributed(paragraph.text, paragraph.spans))
        textView.typingAttributes = attributes(.plain)
        scroll.documentView = textView
        scroll.translatesAutoresizingMaskIntoConstraints = false
        scroll.heightAnchor.constraint(equalToConstant: 170).isActive = true

        note.textColor = .secondaryLabelColor
        note.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        note.preferredMaxLayoutWidth = width
        note.setAccessibilityLabel(loc("What the new text would do"))

        let tip = NSTextField(wrappingLabelWithString: loc("Type, then press Return. Shift-Return starts a new line. Esc cancels. The bar above changes the selection's look."))
        tip.font = .systemFont(ofSize: NSFont.smallSystemFontSize)
        tip.textColor = .tertiaryLabelColor
        tip.preferredMaxLayoutWidth = width

        let cancel = NSButton(title: loc("Cancel"), target: self, action: #selector(cancelEdit(_:)))
        cancel.keyEquivalent = "\u{1b}"
        let apply = NSButton(title: loc("Apply"), target: self, action: #selector(applyEdit(_:)))
        apply.bezelColor = .controlAccentColor
        let buttons = NSStackView(views: [NSView(), cancel, apply])
        buttons.orientation = .horizontal

        let stack = NSStackView(views: [bar, scroll, note, tip, buttons])
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 8
        stack.edgeInsets = NSEdgeInsets(top: 10, left: 10, bottom: 10, right: 10)
        for v in [scroll, note, tip, buttons] { v.widthAnchor.constraint(equalToConstant: width).isActive = true }
        view = stack
        updateNote()
    }

    override func viewDidAppear() {
        super.viewDidAppear()
        view.window?.makeFirstResponder(textView)
        textView.setSelectedRange(NSRange(location: textView.string.utf16.count, length: 0))
        startSpelling()
    }

    // MARK: Spell check (roadmap 4.1)

    /// The document's language (its /Lang), for the dictionary `SpellCheck` picks.
    var spellingLanguage: String?

    /// The misspelled words underlined (`SpellCheck`; nothing when spell check is off).
    /// What is typed in the paragraph, spell checked (`TypedSpelling`; the paragraph's own words aren't).
    private(set) var spelling: TypedSpelling?

    func startSpelling() {
        spelling?.stop()
        spelling = SpellCheck.on ? TypedSpelling(textView, documentLanguage: spellingLanguage) : nil
    }

    /// The menu on a misspelled word: its suggestions, Ignore Spelling and Add to Dictionary first.
    func textView(_ view: NSTextView, menu: NSMenu, for event: NSEvent, at charIndex: Int) -> NSMenu? {
        SpellCheck.menu(menu, view, at: charIndex, spelling)
    }

    private func button(_ title: String, _ tip: String, _ action: Selector) -> NSButton {
        let b = NSButton(title: title, target: self, action: action)
        b.bezelStyle = .smallSquare
        b.toolTip = tip
        b.setAccessibilityLabel(tip)
        b.widthAnchor.constraint(equalToConstant: 30).isActive = true
        return b
    }

    private func swatch(_ color: NSColor, _ tip: String, tag: Int) -> NSButton {
        let b = NSButton(title: "", target: self, action: #selector(chooseColor(_:)))
        b.bezelStyle = .smallSquare
        b.tag = tag
        b.toolTip = tip
        b.setAccessibilityLabel(tip)
        b.wantsLayer = true
        b.layer?.backgroundColor = color.cgColor
        b.layer?.borderColor = NSColor.separatorColor.cgColor
        b.layer?.borderWidth = 1
        b.widthAnchor.constraint(equalToConstant: 18).isActive = true
        b.heightAnchor.constraint(equalToConstant: 18).isActive = true
        return b
    }

    private static func nsColor(_ rgb: Int) -> NSColor {
        NSColor(srgbRed: CGFloat(rgb >> 16 & 0xFF) / 255, green: CGFloat(rgb >> 8 & 0xFF) / 255, blue: CGFloat(rgb & 0xFF) / 255, alpha: 1)
    }

    // MARK: Looks as attributes

    /// What a look shows as: its family (when this Mac has it; else the paragraph's when it has that), bold and italic as
    /// they come out, its size against the paragraph's, its color.
    private func attributes(_ look: TextLook) -> [NSAttributedString.Key: Any] {
        let family = look.font ?? FontNames.family(lead.fontName)
        let scale = (look.size ?? paragraph.fontSize) / max(1, paragraph.fontSize)
        let size = max(6, min(72, Self.shownSize * scale))
        var font = NSFontManager.shared.font(withFamily: family, traits: [], weight: 5, size: size) ?? .systemFont(ofSize: size)
        if look.bold ?? lead.bold { font = NSFontManager.shared.convert(font, toHaveTrait: .boldFontMask) }
        if look.italic ?? lead.italic { font = NSFontManager.shared.convert(font, toHaveTrait: .italicFontMask) }
        let color = Self.nsColor(look.color ?? lead.color)
        return [.font: font, .foregroundColor: color, Self.lookKey: LookBox(look)]
    }

    private func attributed(_ text: String, _ spans: [TextSpan]) -> NSAttributedString {
        let s = NSMutableAttributedString(string: text, attributes: attributes(.plain))
        let length = text.utf16.count
        for span in spans {
            let lo = max(0, span.start), hi = min(length, span.end)
            if lo < hi { s.setAttributes(attributes(span.look), range: NSRange(location: lo, length: hi - lo)) }
        }
        // The paragraph's pictures in its flow: their marks show as picture icons.
        for pic in paragraph.pictures where pic.mark >= 0 && pic.mark < length {
            s.addAttribute(.attachment, value: Self.pictureIcon(), range: NSRange(location: pic.mark, length: 1))
        }
        return s
    }

    /// The text and its looks as typed.
    func content() -> (text: String, spans: [TextSpan]) {
        let storage = textView.textStorage ?? NSTextStorage()
        var spans: [TextSpan] = []
        storage.enumerateAttribute(Self.lookKey, in: NSRange(location: 0, length: storage.length)) { value, range, _ in
            guard let look = (value as? LookBox)?.look, !look.isPlain else { return }
            spans.append(TextSpan(range.location, range.length, look))
        }
        return (textView.string, spans)
    }

    /// The pictures Picture… put in, at their marks' places in the text (one per mark still there).
    func addedPictures() -> [NewPicture] {
        let storage = textView.textStorage ?? NSTextStorage()
        let units = Array(storage.string.utf16)
        var added: [NewPicture] = []
        storage.enumerateAttribute(Self.pictureKey, in: NSRange(location: 0, length: storage.length)) { value, range, _ in
            guard let box = value as? PictureBox else { return }
            for i in range.location..<min(range.location + range.length, units.count) where units[i] == PdfCore.TextParagraph.pictureMarkUnit {
                added.append(NewPicture(file: box.file, name: box.name, mark: i))
            }
        }
        return added
    }

    /// Gives the selection (or what is typed next, with nothing selected) a look changed by `change`.
    private func restyle(_ change: (TextLook) -> TextLook) {
        let range = textView.selectedRange()
        guard let storage = textView.textStorage else { return }
        if range.length == 0 {
            let look = (textView.typingAttributes[Self.lookKey] as? LookBox)?.look ?? .plain
            textView.typingAttributes = attributes(change(look))
            return
        }
        var runs: [(NSRange, TextLook)] = []
        storage.enumerateAttribute(Self.lookKey, in: range) { value, r, _ in runs.append((r, (value as? LookBox)?.look ?? .plain)) }
        guard textView.shouldChangeText(in: range, replacementString: nil) else { return }
        storage.beginEditing()
        for (r, look) in runs { storage.setAttributes(attributes(change(look)), range: r) }
        storage.endEditing()
        textView.didChangeText()
        updateNote()
    }

    /// The look at the start of the selection (or the typing look).
    private var currentLook: TextLook {
        let range = textView.selectedRange()
        if range.length == 0 { return (textView.typingAttributes[Self.lookKey] as? LookBox)?.look ?? .plain }
        return (textView.textStorage?.attribute(Self.lookKey, at: range.location, effectiveRange: nil) as? LookBox)?.look ?? .plain
    }

    @objc func chooseFont(_ sender: Any?) {
        let index = fonts.indexOfSelectedItem
        let family = index <= 0 ? nil : fonts.titleOfSelectedItem
        restyle { look in
            var l = look
            l.font = family.flatMap { $0.caseInsensitiveCompare(FontNames.family(self.lead.fontName)) == .orderedSame ? nil : $0 }
            return l
        }
    }

    private func resize(_ by: Double) {
        let own = paragraph.fontSize
        restyle { look in
            var l = look
            let size = ((look.size ?? own) + by).rounded()
            let clamped = min(max(size, 4), 144)
            l.size = abs(clamped - own) < 0.05 ? nil : clamped
            return l
        }
    }

    @objc func smaller(_ sender: Any?) { resize(-1) }
    @objc func larger(_ sender: Any?) { resize(+1) }

    @objc func toggleBold(_ sender: Any?) {
        let now = !(currentLook.bold ?? lead.bold)
        restyle { look in
            var l = look
            l.bold = now == self.lead.bold ? nil : now
            return l
        }
    }

    @objc func toggleItalic(_ sender: Any?) {
        let now = !(currentLook.italic ?? lead.italic)
        restyle { look in
            var l = look
            l.italic = now == self.lead.italic ? nil : now
            return l
        }
    }

    @objc func chooseColor(_ sender: NSButton) {
        let rgb: Int? = sender.tag < 0 ? nil : Self.colors[sender.tag].rgb
        restyle { look in
            var l = look
            l.color = rgb == self.lead.color ? nil : rgb
            return l
        }
    }

    // MARK: The note

    func undoManager(for view: NSTextView) -> UndoManager? { typingUndo }

    func textDidChange(_ notification: Notification) {
        scheduleNote()
        spelling?.changed()
    }

    /// Lays the text out again for the note once typing rests for a moment, off the main thread; a newer key wins.
    private func scheduleNote() {
        noteTask?.cancel()
        let (text, spans) = content()
        let added = addedPictures()
        let p = paragraph
        noteTask = Task { [weak self] in
            try? await Task.sleep(for: .milliseconds(150))
            if Task.isCancelled { return }
            let check = await Task.detached(priority: .userInitiated) { p.check(text, spans: spans, added: added) }.value
            if Task.isCancelled { return }
            self?.showNote(check, pictures: !added.isEmpty)
        }
    }

    func textViewDidChangeSelection(_ notification: Notification) {
        spelling?.selectionChanged()
        let family = currentLook.font
        if let family, let i = fonts.itemTitles.firstIndex(of: family) { fonts.selectItem(at: i) } else { fonts.selectItem(at: 0) }
    }

    /// Characters for a note: “@”, “#” (a space as "space"), at most ten.
    static func charList(_ chars: [String]) -> String {
        let shown = chars.prefix(10).map { c -> String in
            if c == " " { return loc("space") }
            if let u = c.unicodeScalars.first, [.control, .privateUse, .unassigned].contains(u.properties.generalCategory) {
                return String(format: "U+%04X", u.value)
            }
            return "“\(c)”"
        }
        return shown.joined(separator: ", ") + (chars.count > 10 ? " …" : "")
    }

    /// What the text as typed would do, said under it (now: the look bar's changes, the self-test).
    func updateNote() {
        noteTask?.cancel()
        let (text, spans) = content()
        let added = addedPictures()
        showNote(paragraph.check(text, spans: spans, added: added), pictures: !added.isEmpty)
    }

    /// `pictures`: Picture… put new pictures in.
    private func showNote(_ check: ParagraphCheck, pictures: Bool = false) {
        var color = NSColor.secondaryLabelColor
        var said: String
        if check.missing.contains(PdfCore.TextParagraph.pictureMark) {
            said = loc("A picture can't be typed or pasted in: the picture icons only mark the pictures already in the paragraph. Add one with Picture… on the bar.")
            color = .systemRed
        } else if !check.missing.isEmpty {
            said = loc("Neither the font “{0}” nor any font on this Mac has {1}, so those can't be typed here.", lead.fontName, Self.charList(check.missing))
            color = .systemRed
        } else {
            let lines: String
            if check.lineCount == paragraph.lines.count {
                lines = check.lineCount == 1 ? loc("{0} line (as before)", CoreLanguage.number(1)) : loc("{0} lines (as before)", CoreLanguage.number(check.lineCount))
            } else {
                let was = CoreLanguage.number(paragraph.lines.count)
                lines = check.lineCount == 1 ? loc("{0} line (was {1})", CoreLanguage.number(1), was) : loc("{0} lines (was {1})", CoreLanguage.number(check.lineCount), was)
            }
            if let problem = check.lookProblem {
                said = loc("{0}, but {1}.", lines, problem)
                color = .systemRed
            } else if check.overlaps != nil {
                said = loc("{0}: it would run into what follows below. You'll be asked before it is written.", lines)
                color = .systemOrange
            } else {
                said = loc("{0}, in the paragraph's box. Return applies, Shift-Return starts a new line.", lines)
            }
            // Characters the paragraph's font lacks: never drawn from another font silently.
            if !check.borrowed.isEmpty {
                said += "\n" + Self.borrowedNote(check.borrowed, lead.fontName, check.standIns)
            }
            if !check.faces.isEmpty {
                said += "\n" + loc("Drawn in {0} where the look asks for it (fonts on this Mac, embedded as used).", check.faces.joined(separator: ", "))
            }
            if !paragraph.pictures.isEmpty || pictures {
                said += "\n" + loc("A picture icon marks a picture in the text: it moves with its words. Delete the icon to take the picture off.")
            }
        }
        note.stringValue = said
        note.textColor = color
        note.setAccessibilityValue(said)
    }

    static func borrowedNote(_ borrowed: [String], _ font: String, _ standIns: [String]) -> String {
        let fonts = standIns.joined(separator: loc(" and "))
        return borrowed.count == 1
            ? loc("{0} isn't in this PDF's copy of “{1}”: drawn in {2}, the closest font on this Mac.", charList(borrowed), font, fonts)
            : loc("{0} aren't in this PDF's copy of “{1}”: drawn in {2}, the closest font on this Mac.", charList(borrowed), font, fonts)
    }

    // MARK: Keys and buttons

    func textView(_ textView: NSTextView, doCommandBy selector: Selector) -> Bool {
        switch selector {
        case #selector(NSResponder.insertNewline(_:)):
            if NSApp.currentEvent?.modifierFlags.contains(.shift) == true {
                textView.insertText("\n", replacementRange: textView.selectedRange())
            } else {
                applyEdit(nil)
            }
            return true
        case #selector(NSResponder.insertLineBreak(_:)), #selector(NSResponder.insertNewlineIgnoringFieldEditor(_:)):
            textView.insertText("\n", replacementRange: textView.selectedRange())
            return true
        case #selector(NSResponder.cancelOperation(_:)):
            cancelEdit(nil)
            return true
        default:
            return false
        }
    }

    @objc func applyEdit(_ sender: Any?) {
        guard !finished else { return }
        finished = true
        noteTask?.cancel()
        let (text, spans) = content()
        let added = addedPictures()
        popover?.close()
        done?(text, spans, added)
        done = nil
    }

    /// Picture… on the bar: an image file, put where the cursor is as a mark that stands for it (written into the
    /// paragraph's flow with the rest). The popover stays open while the open panel asks (Windows keeps its editor open
    /// while its file dialog has the focus).
    @objc func insertPicture(_ sender: Any?) {
        guard !finished else { return }
        let at = textView.selectedRange()
        var file = testPictureFile
        if file == nil {
            let panel = NSOpenPanel()
            panel.title = loc("Insert Picture")
            panel.allowedContentTypes = [.png, .jpeg, .bmp, .gif, .tiff]
            let behavior = popover?.behavior
            popover?.behavior = .applicationDefined
            let response = panel.runModal()
            if let behavior { popover?.behavior = behavior }
            view.window?.makeFirstResponder(textView)
            guard response == .OK, let url = panel.url else { return }
            do {
                file = ([UInt8](try Data(contentsOf: url)), url.lastPathComponent)
            } catch {
                note.stringValue = loc("Insert Picture didn't work") + ": " + error.localizedDescription
                note.textColor = .systemRed
                return
            }
        }
        guard let file, !finished else { return }
        insertPicture(file.bytes, file.name, at: at)
    }

    /// The mark for a new picture at `at` (the selection it replaces), the cursor after it.
    func insertPicture(_ bytes: [UInt8], _ name: String, at: NSRange) {
        guard let storage = textView.textStorage else { return }
        let range = NSRange(location: min(at.location, storage.length), length: max(0, min(at.length, storage.length - min(at.location, storage.length))))
        var attrs = textView.typingAttributes
        attrs[.attachment] = Self.pictureIcon()
        attrs[Self.pictureKey] = PictureBox(bytes, name)
        let mark = NSAttributedString(string: PdfCore.TextParagraph.pictureMark, attributes: attrs)
        guard textView.shouldChangeText(in: range, replacementString: mark.string) else { return }
        storage.replaceCharacters(in: range, with: mark)
        textView.didChangeText()
        textView.setSelectedRange(NSRange(location: range.location + 1, length: 0))
        updateNote()
    }

    /// Return in the Angle box: the paragraph turned to it (a change to its text is kept first, or said).
    @objc func angleEntered(_ sender: Any?) {
        guard !finished else { return }
        guard let wanted = ContentTurn.parse(angleField.stringValue) else {
            note.stringValue = loc("Type an angle in degrees, as 30 or -12.5.")
            return
        }
        if ContentTurn.turnBy(paragraph.angle, wanted) == nil { return }
        let (text, spans) = content()
        if text != paragraph.text || spans != paragraph.spans || !addedPictures().isEmpty {
            note.stringValue = loc("Press Return in the text to keep your change to it first, then turn it.")
            return
        }
        finished = true
        noteTask?.cancel()
        done = nil
        popover?.close()
        turn?(wanted)
        turn = nil
    }

    /// Edit › Turn to Angle… while the editor is open: the Angle box, ready to type.
    func focusAngle() {
        view.window?.makeFirstResponder(angleField)
        angleField.selectText(nil)
    }

    @objc func cancelEdit(_ sender: Any?) {
        finished = true
        noteTask?.cancel()
        done = nil
        popover?.close()
    }

    // MARK: For the self-test

    /// Selects `word` (its first time in the text); false when it isn't there.
    func select(_ word: String) -> Bool {
        let s = textView.string as NSString
        let r = s.range(of: word)
        if r.location == NSNotFound { return false }
        textView.setSelectedRange(r)
        return true
    }

    func type(_ text: String) {
        textView.insertText(text, replacementRange: textView.selectedRange())
    }
}
