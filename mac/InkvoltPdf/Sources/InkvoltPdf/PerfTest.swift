import AppKit
import PdfCore
import PrintCore

/// The self-test's speed measures (`--edit --only-perf`; Windows' `pdf/tools/latency`, roadmap 3.8), on files made here
/// like that tool's fixtures: a one-page form of orphan widgets with a multiline field holding ~120 Spanish words, a page
/// of paragraphs, 200 such pages, 50 pages of 10 notes each. Each step's wall time, the main thread's longest block
/// while it ran (`MainWatch`) and the app's memory (phys_footprint) after it are written as `PERF` lines; nothing is held
/// to a target here (the numbers go into PLAN's table) but that opening a filled field checks no spelling and that a
/// closed document is freed. The files it makes are also
/// written to /tmp/inkvolt-perf for a measure from outside (a fresh launch's memory). Not part of a full `--edit` run.
@MainActor
final class PerfTest {
    private(set) static var isActive = false
    private var lines: [String] = []
    private var failures = 0
    private let watch = MainWatch()

    /// About 120 words of Spanish (Windows' latency fixture's paragraph).
    static let spanish =
        "Por medio de la presente se certifica que el solicitante ha cumplido con todos los requisitos establecidos en el " +
        "reglamento vigente para la obtención del permiso de construcción. La documentación presentada incluye los planos " +
        "aprobados por el ingeniero responsable, el estudio de suelos realizado durante el mes anterior y la certificación " +
        "ambiental emitida por la agencia correspondiente. Se recomienda que la inspección final se lleve a cabo antes de la " +
        "ocupación del edificio, con el propósito de verificar que las instalaciones eléctricas y sanitarias cumplen con las " +
        "normas de seguridad vigentes. Cualquier modificación posterior al diseño original deberá ser notificada por escrito " +
        "a esta oficina dentro de un plazo no mayor de treinta días laborables, acompañada de los documentos que justifiquen " +
        "el cambio y de la firma del profesional autorizado."

    private static let paragraph = "The quick brown fox jumps over the lazy dog while five boxing wizards jump quickly and a sphinx of black "
        + "quartz judges my vow of silence on a calm and quiet evening by the river near the old mill"

    private func line(_ s: String) {
        lines.append(s)
        Report.progress("[perf] \(s)")
    }

    /// One measured step: `body`'s wall time, the main thread's longest block meanwhile, memory after.
    private func measure(_ name: String, _ body: () async -> Void) async -> Double {
        watch.begin()
        let t0 = Date()
        await body()
        let ms = Date().timeIntervalSince(t0) * 1000
        let b = watch.end()
        line(String(format: "PERF %@: %.1f ms, main longest %.0f ms (%d over 50, %d over 100), memory %.0f MB",
                    name, ms, b.longest, b.over50, b.over100, Self.footprintMB()))
        return ms
    }

    /// Several runs of a step: median, worst, the longest main block over all.
    private func repeated(_ name: String, _ times: Int, _ body: (Int) async -> Void) async {
        var all: [Double] = []
        var longest = 0.0, over100 = 0
        let before = Self.footprintMB()
        for i in 0..<times {
            watch.begin()
            let t0 = Date()
            await body(i)
            all.append(Date().timeIntervalSince(t0) * 1000)
            let b = watch.end()
            longest = max(longest, b.longest)
            over100 += b.over100
        }
        all.sort()
        line(String(format: "PERF %@ x%d: median %.1f ms, worst %.1f ms, main longest %.0f ms (%d over 100), memory %.0f -> %.0f MB",
                    name, times, all[all.count / 2], all.last ?? 0, longest, over100, before, Self.footprintMB()))
    }

    func run() async {
        Self.isActive = true
        defer { Self.isActive = false }
        watch.start()
        defer { watch.stop() }
        line("== Speed (roadmap 3.8 on the Mac)")
        line(String(format: "PERF launch to this run: %.0f ms; memory %.0f MB", Self.sinceLaunchMs(), Self.footprintMB()))
        // For an external idle measure (a fresh launch with one page): the files made here, in /tmp.
        let folder = "/tmp/inkvolt-perf"
        try? FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: true)
        FileManager.default.createFile(atPath: folder + "/page1.pdf", contents: Data(Self.textPdf(pages: 1)))
        FileManager.default.createFile(atPath: folder + "/form.pdf", contents: Data(Self.formPdf()))
        await form() // first: the dictionary is cold, as for a person's first field
        let plain = SpellCheck.checker(nil)
        let typed = SpellCheck.checker(nil, text: Self.spanish)
        line("PERF spell check, the interface \(CoreLanguage.language), no /Lang: \(plain?.language ?? "none"); for the Spanish text typed: \(typed?.language ?? "none")")
        if let typed {
            var found = 0
            _ = await measure("spell check of all the Spanish paragraph") { found = typed.check(Self.spanish).count }
            line("PERF   \(found) of its words underlined")
        }
        await paragraphEditor()
        await zoom()
        await comments()
        await closing()
        let idle = Self.footprintMB()
        try? await Task.sleep(for: .seconds(3))
        line(String(format: "PERF memory at the end %.0f MB, 3 s later %.0f MB", idle, Self.footprintMB()))
        let before = Self.footprintMB()
        _ = malloc_zone_pressure_relief(nil, 0)
        line(String(format: "PERF   the allocator asked to give memory back: %.0f -> %.0f MB", before, Self.footprintMB()))
        for l in Self.regions() { line("PERF   " + l) }
        line("RESULT: \(failures == 0 ? "PASS" : "FAIL") (measures; the checks: opening a filled field checks no spelling, a closed document is freed)")
        Report.write(lines.joined(separator: "\n"))
    }

    // MARK: The form

    private func open(_ bytes: [UInt8], _ name: String) async -> (PdfDocument, DocumentWindowController)? {
        guard let document = NewDocuments.open(bytes, name: name),
              let controller = document.windowControllers.first as? DocumentWindowController else { return nil }
        for _ in 0..<250 where controller.pages.pageRects.isEmpty || controller.window?.firstResponder !== controller.pages {
            try? await Task.sleep(for: .milliseconds(20))
        }
        return (document, controller)
    }

    private func settle(_ c: DocumentWindowController) async {
        for _ in 0..<3 {
            await c.pages.pendingEdit?.value
            await c.form.settle()
            await c.content.settle()
        }
    }

    /// Lets the main thread run what an action queued (the next turns' work, as a person would wait).
    private func turns(_ ms: Int = 120) async { try? await Task.sleep(for: .milliseconds(ms)) }

    private func form() async {
        var opened: (PdfDocument, DocumentWindowController)?
        _ = await measure("form: open (1 page, 8 orphan widgets)") { opened = await open(Self.formPdf(), "perf-form.pdf") }
        guard let (document, c) = opened else { return line("PERF form: not opened") }
        defer { document.close() }
        c.form.reload()
        await turns(500)
        let form = c.form!
        line("PERF form: \(form.fillable.count) fields to fill")
        guard let long = form.fillable.first(where: { $0.multiline }), let short = form.fillable.first(where: { !$0.multiline }) else {
            return line("PERF form: the fields weren't read")
        }
        // Enter the long field and leave it unchanged (Windows' long-field: the trigger, 8-15 s a time there).
        await repeated("long field enter (Spanish, 120 words)", 10) { _ in
            form.focus(long, open: true)
            await turns()
        }
        // Opening the filled field checked nothing (Windows 1.21: the open walked every word).
        let spelling = (form.editorView as? SpellingField)?.spelling
        let quiet = spelling != nil && spelling?.passes == 0 && spelling?.found.isEmpty == true
        if !quiet { failures += 1 }
        line("\(quiet ? "PERF" : "FAIL") long field opened: spell check passes \(spelling?.passes ?? -1), words underlined \(spelling?.found.count ?? -1)")
        form.commitEditor()
        await repeated("long field leave unchanged", 10) { _ in
            form.focus(long, open: true)
            await turns(30)
            watch.reset()
            form.commitEditor()
            await settle(c)
            await turns()
        }
        // Typing in the long field: each key through the field editor (spell check, keystroke rules).
        form.focus(long, open: true)
        await turns()
        if let editor = form.editorView?.currentEditor() as? NSTextView {
            editor.setSelectedRange(NSRange(location: (editor.string as NSString).length, length: 0))
            await repeated("long field keystroke", 20) { i in
                editor.insertText(i % 5 == 4 ? " " : "a", replacementRange: editor.selectedRange())
            }
        } else {
            line("PERF long field: no field editor to type into")
        }
        _ = await measure("long field leave changed (written, page redrawn)") {
            form.commitEditor()
            await settle(c)
            await turns()
        }
        // The short field: enter, type ten keys, leave (written each time).
        await repeated("short field enter, type, leave", 10) { i in
            form.focus(short, open: true)
            await turns(30)
            if let editor = form.editorView?.currentEditor() as? NSTextView {
                editor.selectAll(nil)
                for ch in "Ana Ruiz \(i)" { editor.insertText(String(ch), replacementRange: editor.selectedRange()) }
            }
            form.commitEditor()
            await settle(c)
            await turns(30)
        }
        _ = await measure("undo then redo a fill") {
            document.undo()
            await turns(60)
            document.redo()
            await settle(c)
            await turns()
        }
    }

    // MARK: Paragraph editor

    private func paragraphEditor() async {
        guard let (document, c) = await open(Self.textPdf(pages: 1), "perf-page.pdf") else { return line("PERF page: not opened") }
        defer { document.close() }
        c.setZoom(1)
        let item = NSMenuItem()
        item.tag = Tool.editContent.rawValue
        c.chooseTool(item)
        _ = await c.content.ensure(0)
        guard let s = c.pdf.session, let p = ((try? ContentEditor.read(s.data, s.password, 0)) ?? .empty).paragraphs.first(where: { $0.lines.count > 1 }) else {
            return line("PERF paragraph: none read")
        }
        _ = await measure("paragraph editor open") {
            c.content.editParagraph(p)
            for _ in 0..<100 where c.content.paragraphEditor?.isViewLoaded != true { try? await Task.sleep(for: .milliseconds(10)) }
            await turns()
        }
        guard let editor = c.content.paragraphEditor, editor.isViewLoaded else { return line("PERF paragraph: no editor") }
        editor.textView.setSelectedRange(NSRange(location: editor.textView.string.utf16.count, length: 0))
        await repeated("paragraph editor keystroke", 20) { i in editor.type(i % 5 == 4 ? " " : "e") }
        let edits = c.editor.finishedEdits
        _ = await measure("paragraph applied (written, page redrawn)") {
            editor.applyEdit(nil)
            for _ in 0..<300 where c.editor.finishedEdits == edits { try? await Task.sleep(for: .milliseconds(10)) }
            await settle(c)
            await turns()
        }
    }

    // MARK: Zoom and scroll

    private func zoom() async {
        var opened: (PdfDocument, DocumentWindowController)?
        _ = await measure("200 pages: open") { opened = await open(Self.textPdf(pages: 200), "perf-long.pdf") }
        guard let (document, c) = opened, let scroll = c.pages.enclosingScrollView else { return line("PERF long: not opened") }
        defer { document.close() }
        await turns(500)
        _ = await measure("zoom in 8 steps, out 8 (16 ms apart)") {
            for i in 0..<16 {
                scroll.magnification = i < 8 ? scroll.magnification * 1.12 : scroll.magnification / 1.12
                try? await Task.sleep(for: .milliseconds(16))
            }
            await turns(500)
        }
        _ = await measure("page down x10") {
            let key = String(Character(UnicodeScalar(UInt16(NSPageDownFunctionKey))!))
            for _ in 0..<10 {
                if let e = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                                            windowNumber: c.window?.windowNumber ?? 0, context: nil, characters: key,
                                            charactersIgnoringModifiers: key, isARepeat: false, keyCode: 121) {
                    c.pages.keyDown(with: e)
                }
                try? await Task.sleep(for: .milliseconds(60))
            }
            await turns(300)
        }
        await repeated("200 pages: add a note (written, views read again)", 3) { i in
            _ = await c.editor.addNote(page: 0, at: PointD(300, 300 + Double(i) * 10), text: "nota \(i)", color: nil)
            await settle(c)
            await turns()
        }
    }

    // MARK: Closing

    /// A closed document's window, document and engine are freed, and with them its memory.
    private func closing() async {
        let before = Self.footprintMB()
        weak var controller: DocumentWindowController?
        weak var document: PdfDocument?
        weak var engine: PdfEngine?
        do {
            guard let (d, c) = await open(Self.textPdf(pages: 200), "perf-close.pdf") else { return line("PERF close: not opened") }
            (controller, document, engine) = (c, d, c.engine)
            for _ in 0..<5 {
                c.pages.enclosingScrollView?.contentView.scroll(to: NSPoint(x: 0, y: c.pages.frame.height * 0.5))
                await turns(200)
            }
            d.close()
        }
        await turns(3000)
        let freed = controller == nil && document == nil && engine == nil
        if !freed { failures += 1 }
        line(String(format: "%@ close: the window, document and engine freed: %@ %@ %@; memory %.0f MB before opening, %.0f MB after closing",
                    freed ? "PERF" : "FAIL", controller == nil ? "yes" : "NO", document == nil ? "yes" : "NO", engine == nil ? "yes" : "NO",
                    before, Self.footprintMB()))
    }

    /// A tool's output lines (vmmap).
    static func tool(_ path: String, _ args: [String]) -> [String] {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: path)
        p.arguments = args
        let out = Pipe()
        p.standardOutput = out
        p.standardError = out
        guard (try? p.run()) != nil else { return ["\(path) didn't run"] }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return String(decoding: data, as: UTF8.self).split(separator: "\n").map(String.init)
    }

    // MARK: Comments

    private func comments() async {
        var opened: (PdfDocument, DocumentWindowController)?
        _ = await measure("500 notes: open") { opened = await open(Self.notesPdf(), "perf-notes.pdf") }
        guard let (document, c) = opened else { return line("PERF notes: not opened") }
        defer { document.close() }
        await turns(500)
        await repeated("500 notes: add a note (written, lists read again)", 5) { i in
            _ = await c.editor.addNote(page: 0, at: PointD(300, 300 + Double(i) * 10), text: "nota \(i)", color: nil)
            await settle(c)
            await turns()
        }
        _ = await measure("500 notes: filter the list by kind") {
            c.sidebar.comments.filter(kind: c.editor.comments.first.map { DocumentEditor.kindName($0) }, author: nil)
            await turns()
            c.sidebar.comments.filter(kind: nil, author: nil)
            await turns()
        }
    }

    // MARK: Files made here

    /// A PDF from its objects (1-based), the catalog first.
    /// `streams`: object number to (the stream's own dictionary entries, its data).
    private static func pdf(_ objects: [String], streams: [Int: (dict: String, data: String)] = [:]) -> [UInt8] {
        var out: [UInt8] = Array("%PDF-1.7\n%\u{e2}\u{e3}\u{cf}\u{d3}\n".unicodeScalars.map { UInt8(truncatingIfNeeded: $0.value) })
        var offsets: [Int] = []
        for (i, o) in objects.enumerated() {
            offsets.append(out.count)
            var body = "\(i + 1) 0 obj\n\(o)\n"
            if let s = streams[i + 1] { body = "\(i + 1) 0 obj\n<< \(s.dict) /Length \(latin1(s.data).count) >>\nstream\n\(s.data)\nendstream\n" }
            out += latin1(body + "endobj\n")
        }
        let xref = out.count
        var tail = "xref\n0 \(objects.count + 1)\n0000000000 65535 f \n"
        for o in offsets { tail += String(format: "%010d 00000 n \n", o) }
        tail += "trailer\n<< /Size \(objects.count + 1) /Root 1 0 R >>\nstartxref\n\(xref)\n%%EOF\n"
        return out + latin1(tail)
    }

    private static func latin1(_ s: String) -> [UInt8] { Array(s.data(using: .isoLatin1, allowLossyConversion: true) ?? Data()) }

    private static func escaped(_ s: String) -> String {
        s.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "(", with: "\\(").replacingOccurrences(of: ")", with: "\\)")
    }

    private static func wrap(_ text: String, _ width: Int) -> [String] {
        var result: [String] = [], current = ""
        for word in text.split(separator: " ") {
            if !current.isEmpty && current.count + word.count + 1 > width {
                result.append(current)
                current = ""
            }
            current += (current.isEmpty ? "" : " ") + word
        }
        if !current.isEmpty { result.append(current) }
        return result
    }

    private static func textLines(_ lines: [String], x: Double, top: Double, size: Double, leading: Double) -> String {
        var s = "BT /F1 \(size) Tf \(leading) TL \(x) \(top) Td\n"
        for l in lines { s += "(\(escaped(l))) Tj T*\n" }
        return s + "ET\n"
    }

    /// Windows' latency form.pdf: 7 one-line fields and a multiline one with the Spanish paragraph, each a widget with its
    /// own appearance, none listed in /Fields.
    static func formPdf() -> [UInt8] {
        // 1 catalog, 2 pages, 3 page, 4 font, 5 page content, then per field: widget, appearance.
        var objects = ["", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "",
                       "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>", ""]
        var streams: [Int: (dict: String, data: String)] = [:]
        var widgets: [String] = []
        let labels = ["Nombre", "Apellidos", "Dirección", "Municipio", "Código postal", "Teléfono", "Correo electrónico"]
        var body = textLines(["SOLICITUD DE PERMISO (formulario de prueba)"], x: 72, top: 720, size: 16, leading: 18)
        for i in 0..<8 {
            let multiline = i == 7
            let (x, top, w, h): (Double, Double, Double, Double) = multiline ? (72, 400, 468, 200) : (200, 120 + Double(i) * 36, 300, 20)
            let value = multiline ? spanish : i % 2 == 1 ? "Valor \(i)" : ""
            let shown = multiline ? wrap(value, 92) : value.isEmpty ? [] : [value]
            let widget = objects.count + 1, ap = widget + 1
            let rect = "[\(x) \(792 - top - h) \(x + w) \(792 - top)]"
            objects.append("<< /Type /Annot /Subtype /Widget /FT /Tx /T (\(multiline ? "observaciones" : "campo\(i + 1)")) /V (\(escaped(value))) "
                           + "/DA (/Helv 10 Tf 0 g) /F 4 /P 3 0 R /Rect \(rect) \(multiline ? "/Ff 4096 " : "")"
                           + "/MK << /BC [0 0 0] >> /AP << /N \(ap) 0 R >> >>")
            objects.append("")
            streams[ap] = ("/Type /XObject /Subtype /Form /BBox [0 0 \(w) \(h)] /Resources << /Font << /F1 4 0 R >> >>",
                           "/Tx BMC q 1 1 \(w - 2) \(h - 2) re W n\n" + textLines(shown, x: 2, top: multiline ? h - 12 : h - 14, size: 10, leading: 12) + "Q EMC")
            widgets.append("\(widget) 0 R")
            if !multiline { body += textLines([labels[i] + ":"], x: 72, top: 792 - 120 - Double(i) * 36 - 14, size: 11, leading: 13) }
        }
        body += textLines(["Observaciones:"], x: 72, top: 792 - 400 + 6, size: 11, leading: 13)
        streams[5] = ("", body)
        objects[0] = "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 4 0 R >> >> >> >>"
        objects[2] = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R "
            + "/Annots [\(widgets.joined(separator: " "))] >>"
        return pdf(objects, streams: streams)
    }

    /// Pages of six paragraphs each.
    static func textPdf(pages: Int) -> [UInt8] {
        let n = max(1, min(pages, 1000))
        var objects = ["<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"]
        var streams: [Int: (dict: String, data: String)] = [:]
        var kids: [String] = []
        for i in 0..<n {
            let page = objects.count + 1
            objects.append("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents \(page + 1) 0 R >>")
            objects.append("")
            var s = textLines(["Page \(i + 1)"], x: 72, top: 740, size: 16, leading: 18)
            for k in 0..<6 { s += textLines(wrap(paragraph, 80), x: 72, top: 700 - Double(k) * 105, size: 11, leading: 14) }
            streams[page + 1] = ("", s)
            kids.append("\(page) 0 R")
        }
        objects[1] = "<< /Type /Pages /Kids [\(kids.joined(separator: " "))] /Count \(n) >>"
        return pdf(objects, streams: streams)
    }

    /// 50 pages with 10 sticky notes each.
    static func notesPdf() -> [UInt8] {
        var objects = ["<< /Type /Catalog /Pages 2 0 R >>", "", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"]
        var streams: [Int: (dict: String, data: String)] = [:]
        var kids: [String] = []
        for i in 0..<50 {
            let page = objects.count + 1
            let first = page + 2
            let notes = (0..<10).map { "\(first + $0) 0 R" }.joined(separator: " ")
            objects.append("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents \(page + 1) 0 R /Annots [\(notes)] >>")
            objects.append("")
            streams[page + 1] = ("", textLines(wrap(paragraph, 80), x: 72, top: 700, size: 11, leading: 14))
            for k in 0..<10 {
                objects.append("<< /Type /Annot /Subtype /Text /Rect [\(40 + k * 50) 740 \(60 + k * 50) 760] /Contents (Nota \(i * 10 + k)) /T (Revisor \(k % 3)) /P \(page) 0 R /C [1 1 0] >>")
            }
            kids.append("\(page) 0 R")
        }
        objects[1] = "<< /Type /Pages /Kids [\(kids.joined(separator: " "))] /Count 50 >>"
        return pdf(objects, streams: streams)
    }

    // MARK: Process facts

    /// The app's memory as Activity Monitor shows it (phys_footprint), in MB.
    static func footprintMB() -> Double {
        var info = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<natural_t>.size)
        let kr = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) { task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count) }
        }
        return kr == KERN_SUCCESS ? Double(info.phys_footprint) / 1_048_576 : 0
    }

    /// The biggest kinds of memory (vmmap's summary, by resident and dirty size), when vmmap can read this process.
    static func regions() -> [String] {
        let wanted = ["Physical footprint", "Malloc Large", "Malloc Small", "CoreAnimation", "IOSurface", "CG Image", "VM_ALLOCATE"]
        return tool("/usr/bin/vmmap", ["--summary", String(getpid())]).filter { l in wanted.contains { l.contains($0) } }
            .prefix(16).map { $0.trimmingCharacters(in: .whitespaces) }
    }

    /// Milliseconds since the process started.
    static func sinceLaunchMs() -> Double {
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.size
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()]
        guard sysctl(&mib, 4, &info, &size, nil, 0) == 0 else { return 0 }
        let start = info.kp_proc.p_un.__p_starttime
        let started = Double(start.tv_sec) + Double(start.tv_usec) / 1_000_000
        return (Date().timeIntervalSince1970 - started) * 1000
    }
}

/// The main thread's blocks, seen from another thread (Windows' `stallmon`): every 4 ms it asks the main queue for a turn
/// and times how long the turn took to come; the longest wait and the waits over 50 and 100 ms since `begin`.
final class MainWatch: @unchecked Sendable {
    private let gate = NSLock()
    private var running = false
    private var longest = 0.0, over50 = 0, over100 = 0

    func start() {
        gate.withLock { running = true }
        Thread.detachNewThread { [self] in
            while gate.withLock({ running }) {
                let posted = DispatchTime.now().uptimeNanoseconds
                let served = DispatchSemaphore(value: 0)
                DispatchQueue.main.async { served.signal() }
                if served.wait(timeout: .now() + 30) == .timedOut { continue }
                let ms = Double(DispatchTime.now().uptimeNanoseconds - posted) / 1e6
                gate.withLock {
                    longest = max(longest, ms)
                    if ms > 50 { over50 += 1 }
                    if ms > 100 { over100 += 1 }
                }
                usleep(4000)
            }
        }
    }

    func stop() { gate.withLock { running = false } }

    func begin() { reset() }

    func reset() { gate.withLock { (longest, over50, over100) = (0, 0, 0) } }

    func end() -> (longest: Double, over50: Int, over100: Int) { gate.withLock { (longest, over50, over100) } }
}
