import AppKit
import PrintCore
import PrintMac
import SwiftUI
import UniformTypeIdentifiers

/// A printer's Scan tab: the settings beside the scanned pages, then Save.
struct ScanView: View {
    let scan: ScanModel
    let leftOver: [LeftOverScan]
    @Environment(AppModel.self) private var app
    @State private var cropping: String?
    @State private var photos: String?
    @State private var cleaning: String?
    /// The page whose Join with the Next Page… is open (roadmap 4.8).
    @State private var joining: String?
    /// Recent Scans (roadmap 4.15).
    @State private var showingRecent = false
    @Environment(\.undoManager) private var undoManager

    // One statement a modifier or two: as one expression it took Xcode's type checker past the 150 ms limit.
    var body: some View {
        let _ = Perf.drawn("scan tab")
        let loading = content.task { await scan.load() }
        let withCrop = loading.sheet(item: croppingTarget) { (target: CropTarget) in cropSheet(target) }
        let withPhotos = withCrop.sheet(item: photosTarget) { (target: CropTarget) in photosSheet(target) }
        let cleaned = withPhotos.sheet(item: cleaningTarget) { (target: CropTarget) in CleanSheet(scan: scan, id: target.id) }
        let sheets = cleaned.sheet(item: joiningTarget) { (target: CropTarget) in JoinSheet(scan: scan, id: target.id) }
        let undoState = UndoState(changes: scan.undoChanges, can: scan.canUndo)
        let undo = sheets.onChange(of: undoState, initial: true) { (_: UndoState, _: UndoState) in registerUndo() }
        return undo.onChange(of: app.paneRequest, initial: true) { (old: PaneRequest?, new: PaneRequest?) in requested(old, new) }
    }

    /// What Edit › Undo is registered again on: every change to the steps (two may share a name), and a scan or save
    /// starting or ending (no Undo meanwhile).
    private struct UndoState: Equatable {
        var changes: Int
        var can: Bool
    }

    /// Edit › Undo (⌘Z) undoes the review's last clean up, named in the menu ("Undo Clean up page 2"), as the save bar's Undo does.
    private func registerUndo() {
        guard let undoManager else { return }
        undoManager.removeAllActions(withTarget: scan)
        guard scan.canUndo, let name = scan.undoName else { return }
        undoManager.registerUndo(withTarget: scan) { (model: ScanModel) in model.undo() }
        undoManager.setActionName(name)
    }

    private var content: some View {
        HStack(alignment: .top, spacing: 0) {
            ScanSettings(scan: scan).frame(width: 270)
            Divider()
            pages
        }
    }

    private func cropSheet(_ target: CropTarget) -> CropSheet { CropSheet(scan: scan, id: target.id) }

    private func photosSheet(_ target: CropTarget) -> PhotosSheet { PhotosSheet(scan: scan, id: target.id) }

    private func requested(_ old: PaneRequest?, _ request: PaneRequest?) {
        if request == .photosSheet {
            photos = scan.pages.pages.first(where: \.hasPhotos)?.id
        } else if request == .cleanSheet {
            cleaning = scan.pages.pages.first?.id
        } else if request != nil {
            photos = nil
            cleaning = nil
        }
    }

    // Kept apart from `body`: as one expression it took Xcode's type checker past the 150 ms limit.
    private var pages: some View {
        VStack(spacing: 0) {
            ForEach(leftOver, id: \.listPath) { left in
                RestoreBanner(left: left, canRestore: scan.canRestore) {
                    Task { await scan.restore(left) }
                    app.leftOverScans.removeAll { $0.listPath == left.listPath }
                } discard: {
                    ScanRecoveryStore.remove(left)
                    app.leftOverScans.removeAll { $0.listPath == left.listPath }
                }
            }
            if scan.pages.isEmpty {
                ContentUnavailableView("No pages yet", systemImage: "doc.viewfinder",
                                       description: Text(scan.isScanning ? String(localized: "The first page is on its way.") : String(localized: "Put a page on the glass or pages in the feeder, then click Scan.")))
            } else {
                PageGrid(scan: scan, cropping: $cropping, photos: $photos, cleaning: $cleaning, joining: $joining)
            }
            Divider()
            SaveBar(scan: scan) { showingRecent = true }
                .sheet(isPresented: $showingRecent) { RecentScansSheet(app: app, printer: scan.owner) }
                .onChange(of: app.paneRequest, initial: true) { _, request in
                    guard request == .recentScans else { return }
                    app.paneRequest = nil
                    showingRecent = true
                }
        }
    }

    private var croppingTarget: Binding<CropTarget?> { Binding(get: { cropping.map(CropTarget.init) }, set: { cropping = $0?.id }) }
    private var photosTarget: Binding<CropTarget?> { Binding(get: { photos.map(CropTarget.init) }, set: { photos = $0?.id }) }
    private var cleaningTarget: Binding<CropTarget?> { Binding(get: { cleaning.map(CropTarget.init) }, set: { cleaning = $0?.id }) }
    private var joiningTarget: Binding<CropTarget?> { Binding(get: { joining.map(CropTarget.init) }, set: { joining = $0?.id }) }
}

private struct CropTarget: Identifiable { let id: String }

private struct ScanSettings: View {
    @Bindable var scan: ScanModel

    var body: some View {
        Form {
            PresetStrip(scan: scan)
            ScanButtonSection(printer: scan.printer)
            if let error = scan.loadError {
                Text(error).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                Button("Try Again") { Task { await scan.load() } }
            }
            Picker("Source", selection: $scan.source) {
                ForEach(scan.sources, id: \.self) { Text(ScanChoices.sourceLabel($0)).tag($0) }
            }
            Picker("Color", selection: $scan.color) {
                ForEach(scan.colors, id: \.self) { Text(ScanChoices.colorLabel($0)).tag($0) }
            }
            Picker("Resolution", selection: $scan.dpi) {
                ForEach(scan.resolutions, id: \.self) { Text("\($0) dpi").tag($0) }
            }
            Picker("Size", selection: $scan.sizeKey) {
                ForEach(scan.sizes, id: \.key) { Text($0.label).tag($0.key) }
            }
            Picker("Save as", selection: $scan.format) {
                ForEach(ScanFormat.allCases) { Text($0.label).tag($0) }
            }
            if scan.format == .searchablePdf { TextLanguagePicker(language: $scan.ocrLanguage) }
            Toggle("Skip blank pages", isOn: $scan.skipBlank)
            Toggle("Straighten pages", isOn: $scan.straighten)
            Toggle("Turn pages upright", isOn: $scan.upright)
                .help("Pages lying sideways or upside down, when their text shows which way is up")
            if scan.source == .platen {
                Toggle("Several photos on the glass", isOn: $scan.findPhotos)
                    .help("Each photo laid on the glass is found and saved as its own picture, cut out straight")
            } else {
                if scan.offersTurnStack {
                    Toggle("Both sides: turn the stack over", isOn: $scan.turnStack)
                        .help("This feeder scans one side: the fronts, then the backs")
                }
                Picker("Split into files at", selection: $scan.splitAt) {
                    ForEach(SplitAt.known, id: \.self) { Text(Separators.label($0)).tag($0) }
                }
                .help("One feeder run saved as several files: a new file starts at each separator sheet")
                if scan.splitAt != .none {
                    Toggle("Keep separator sheets", isOn: $scan.keepSeparators)
                        .help("Keep each separator sheet as the first page of the file it starts")
                    if scan.splitAt != .blankPage {
                        Button("Print a Separator Sheet…") { scan.printSeparatorSheet() }
                            .help("A Patch T sheet to put in front of each document in the feeder; print it at actual size")
                    }
                }
            }
            Section("Clean up") { CleanupToggles(filters: $scan.cleanup, drop: $scan.dropColor) }
            HStack {
                if scan.isScanning {
                    ProgressView().controlSize(.small)
                    Button("Stop") { scan.stop() }
                } else {
                    Button(scan.pages.isEmpty ? String(localized: "Scan") : String(localized: "Scan More")) { scan.scan() }
                        .keyboardShortcut("r", modifiers: .command)
                        .buttonStyle(.borderedProminent)
                        .disabled(scan.caps == nil)
                    CameraButton(scan: scan)
                    PhoneButton(scan: scan)
                }
            }
            ScannerShareCard(printer: scan.owner)
        }
        .formStyle(.grouped)
        .disabled(scan.isSaving)
    }
}

/// The four clean up filters as switches (Scan settings › Clean up, a preset's, the review's Clean up view). `wholePage`
/// false (a scan of photos): only what suits a print, descreen and restore colors.
struct CleanupToggles: View {
    @Binding var filters: PageFilters
    var wholePage = true
    /// The color Drop a color drops (roadmap 4.7); nil: no choice shown.
    var drop: Binding<DropColor>?
    /// Pick from the Page (the review's Clean up view only).
    var pick: (() -> Void)?

    var body: some View {
        if wholePage {
            Toggle("Crop to the paper", isOn: on(.cropToPaper))
                .help("Takes off the lid around the sheet; a page it can't be sure of stays whole")
            Toggle("Whiten the background", isOn: on(.whiten))
                .help("Evens grey or yellowed paper out to white and removes specks; faint writing stays")
        }
        Toggle("Descreen printed pictures", isOn: on(.descreen))
            .help("Takes the dots out of pictures from magazines and newspapers")
        Toggle("Restore faded colors", isOn: on(.restoreColors))
            .help("Brings back the blacks and colors of a faded print")
        if wholePage {
            Toggle("Drop a color", isOn: on(.dropColor))
                .help("A pen's or a form's color becomes white; black print stays")
            if filters.contains(.dropColor), let drop { DropColorChoice(drop: drop, pick: pick) }
            Toggle("Remove punch holes", isOn: on(.punchHoles))
                .help("Round hole marks near the edges are filled with the paper's color")
        }
    }

    private func on(_ filter: PageFilters) -> Binding<Bool> {
        Binding(get: { filters.contains(filter) }, set: { (wanted: Bool) in
            if wanted { filters.insert(filter) } else { filters.remove(filter) }
        })
    }
}

/// The color Drop a color drops: red, green, blue, or one picked off a page (shown with its swatch), and Pick from the Page.
struct DropColorChoice: View {
    @Binding var drop: DropColor
    var pick: (() -> Void)?

    var body: some View {
        Picker("Color to drop", selection: $drop) {
            Text("Red").tag(DropColor.red)
            Text("Green").tag(DropColor.green)
            Text("Blue").tag(DropColor.blue)
            if !drop.isNamed {
                Label { Text("Picked color") } icon: {
                    Image(systemName: "circle.fill").foregroundStyle(Color(red: Double(drop.r) / 255, green: Double(drop.g) / 255, blue: Double(drop.b) / 255))
                }
                .tag(drop)
            }
        }
        if let pick {
            Button("Pick from the Page") { pick() }.help("Then click a mark on the page in the color to drop")
        }
    }
}

/// Text language for recognition: Automatic (Vision tells), then each language Vision reads on this Mac.
struct TextLanguagePicker: View {
    @Binding var language: String?
    private static let languages = ScanPdf.textLanguages()

    /// The language as Vision names it ("ru" from a Windows preset shows as Russian, "ru-RU", the language text is read
    /// in); what's stored changes only when another is picked.
    private var shown: Binding<String?> {
        let tags = Self.languages.map(\.tag)
        let vision = { (stored: String?) -> String? in stored.map { ScanPdf.visionTag($0, among: tags) ?? $0 } }
        return Binding(get: { vision(language) }, set: { (picked: String?) in if picked != vision(language) { language = picked } })
    }

    var body: some View {
        let selected = shown
        return Picker("Text language", selection: selected) {
            Text("Automatic").tag(String?.none)
            ForEach(Self.languages, id: \.tag) { (l: (tag: String, name: String)) in Text(l.name).tag(Optional(l.tag)) }
            // A language a preset from Windows (or another Mac) names that Vision doesn't read here.
            if let language = selected.wrappedValue, !Self.languages.contains(where: { $0.tag == language }) {
                Text("\(language) (not on this Mac: Automatic)").tag(Optional(language))
            }
        }
        .help("The language of the text on the pages, for the searchable PDF's text")
    }
}

private struct RestoreBanner: View {
    let left: LeftOverScan
    /// Off while a scan or save runs: its pages would land in that review.
    let canRestore: Bool
    let restore: () -> Void
    let discard: () -> Void

    /// "3 scanned pages from 6 Nov 2026 at 10:05 weren't saved."
    static func leftText(_ pages: Int, _ when: String) -> String {
        pages == 1 ? String(localized: "1 scanned page from \(when) wasn't saved.")
            : String(localized: "\(pages) scanned pages from \(when) weren't saved.")
    }

    var body: some View {
        HStack {
            Label(Self.leftText(left.scan.pages.count, left.scan.savedUtc.formatted(date: .abbreviated, time: .shortened)),
                  systemImage: "clock.arrow.circlepath")
            Spacer()
            Button("Restore") { restore() }
                .disabled(!canRestore)
            Button("Discard") { discard() }
        }
        .padding(10)
        .background(.yellow.opacity(0.15))
    }
}

private struct PageGrid: View {
    let scan: ScanModel
    @Binding var cropping: String?
    @Binding var photos: String?
    @Binding var cleaning: String?
    @Binding var joining: String?

    var body: some View {
        ScrollView {
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 170), spacing: 14)], spacing: 14) {
                let starts = scan.pages.fileStarts, count = scan.pages.pages.count, keepSeparators = scan.pages.keepSeparators
                ForEach(Array(scan.pages.pages.enumerated()), id: \.element.id) { (i: Int, page: ScannedPage) in
                    PageTile(scan: scan, page: page, number: i + 1, isLast: i + 1 == count, keepSeparators: keepSeparators,
                             file: starts[page.id] ?? 0, cropping: $cropping, photos: $photos, cleaning: $cleaning, joining: $joining)
                }
            }
            .padding(14)
        }
    }
}

/// One page of the review. What it shows of the others (its number, whether it's last, separators kept) comes from the grid,
/// and its thumbnail from its own `PageThumbnail`: a change to another page doesn't redraw it.
private struct PageTile: View {
    let scan: ScanModel
    let page: ScannedPage
    let number: Int
    let isLast: Bool
    let keepSeparators: Bool
    /// The file this page starts (0: none, or only one file).
    let file: Int
    @Binding var cropping: String?
    /// The page whose photos are being adjusted (a scan of the glass that was looked for photos).
    @Binding var photos: String?
    /// The page in the Clean up view.
    @Binding var cleaning: String?
    /// The page in the join sheet (with the next one).
    @Binding var joining: String?

    var body: some View {
        let _ = Perf.drawn("page tile")
        VStack(spacing: 6) {
            ZStack {
                if let image = scan.thumbnail(page.id).image {
                    Image(nsImage: image).resizable().interpolation(.high).aspectRatio(contentMode: .fit)
                        .shadow(radius: 1)
                        .overlay { if let photos = page.photos, !photos.isEmpty { PhotoBoxes(photos: photos) } }
                } else {
                    Rectangle().fill(.background.secondary).aspectRatio(0.77, contentMode: .fit).overlay { ProgressView().controlSize(.small) }
                }
            }
            .frame(height: 200)
            .opacity(page.skipped || (page.isSeparator && !keepSeparators) ? 0.35 : 1)
            .onTapGesture(count: 2) { if page.photos != nil { photos = page.id } else { cropping = page.id } }
            HStack(spacing: 4) {
                if file > 0 {
                    Text("File \(file)").font(.caption.weight(.semibold)).padding(.horizontal, 5).padding(.vertical, 1)
                        .background(.tint.opacity(0.2), in: .capsule)
                }
                Text("\(number)").font(.caption.monospacedDigit().weight(.semibold))
                if !page.note.isEmpty { Text(page.note).font(.caption).foregroundStyle(.secondary) }
            }
            HStack(spacing: 2) {
                Button { scan.turn(page.id, -1) } label: { Image(systemName: "rotate.left") }.help("Turn left")
                Button { scan.turn(page.id, 1) } label: { Image(systemName: "rotate.right") }.help("Turn right")
                if page.photos != nil {
                    Button { photos = page.id } label: { Image(systemName: "photo.on.rectangle") }.help("Photos")
                } else {
                    Button { cropping = page.id } label: { Image(systemName: "crop") }.help("Crop")
                }
                Button { cleaning = page.id } label: { Image(systemName: "wand.and.stars") }
                    .help("Clean up: crop to the paper, whiten, descreen, restore colors")
                    .accessibilityLabel("Clean up page")
                if page.skipped {
                    Button("Keep") { scan.keepPage(page.id) }
                } else {
                    Button { scan.delete(page.id) } label: { Image(systemName: "trash") }.help("Delete")
                }
            }
            .buttonStyle(.borderless)
        }
        .padding(8)
        .background(.background.secondary.opacity(0.5), in: .rect(cornerRadius: 8))
        .contextMenu {
            Button("Turn Left") { scan.turn(page.id, -1) }
            Button("Turn Right") { scan.turn(page.id, 1) }
            // A page of photos is never saved itself: each photo is cut out (Turn turns them all).
            if !page.hasPhotos {
                Button("Crop…") { cropping = page.id }
                if !page.edits.isEmpty { Button("Undo Edits") { scan.reset(page.id) } }
            }
            Button("Clean Up…") { cleaning = page.id }
            Button("Join with the Next Page…") { joining = page.id }
                .disabled(isLast || page.isSeparator || page.photos != nil)
            if page.photos != nil {
                Button("Photos…") { photos = page.id }
                Button("Find Photos Again") { Task { await scan.findPhotosAgain(page.id) } }
                if page.hasPhotos { Button("Save the Whole Scan") { scan.setPhotos(page.id, []) } }
            }
            Divider()
            if page.isSeparator {
                Button("Not a Separator") { scan.notSeparator(page.id) }
            } else {
                Button(page.startsFile ? String(localized: "Don't Start a New File Here") : String(localized: "Start a New File Here")) { scan.toggleStartsFile(page.id) }
                    .disabled(number <= 1)
                Button("Use as a Separator Sheet") { scan.useAsSeparator(page.id) }
            }
            Divider()
            Button("Move Earlier") { scan.move(page.id, by: -1) }.disabled(number <= 1)
            Button("Move Later") { scan.move(page.id, by: 1) }.disabled(isLast)
            Divider()
            if page.skipped { Button("Keep") { scan.keepPage(page.id) } } else { Button("Don't Save") { scan.skipPage(page.id) } }
            Button("Delete", role: .destructive) { scan.delete(page.id) }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(label(number))
        .draggable(page.id)
        .dropDestination(for: String.self) { ids, _ in
            guard let id = ids.first, id != page.id, let to = scan.pages.number(page.id) else { return false }
            scan.move(id, to: to - 1)
            return true
        }
    }
}

extension PageTile {
    fileprivate func label(_ number: Int) -> String {
        let start = file > 0 ? String(localized: ", starts file \(file)") : ""
        return page.note.isEmpty ? String(localized: "Page \(number)\(start)") : String(localized: "Page \(number)\(start), \(page.note.lowercased())")
    }
}

/// The photos found on the glass, outlined and numbered on the page's thumbnail (boxes in units of the scan's width, y down).
private struct PhotoBoxes: View {
    let photos: [PhotoBox]

    var body: some View {
        GeometryReader { geo in
            let scale = geo.size.width
            ForEach(Array(photos.enumerated()), id: \.offset) { i, box in
                let corners = box.corners().map { CGPoint(x: $0.x * scale, y: $0.y * scale) }
                Path { path in path.addLines(corners); path.closeSubpath() }
                    .stroke(Color.accentColor, lineWidth: 2)
                Text("\(i + 1)").font(.caption2.weight(.bold)).foregroundStyle(.white)
                    .padding(3).background(Color.accentColor, in: .circle)
                    .position(x: box.centerX * scale, y: box.centerY * scale)
            }
        }
        .accessibilityHidden(true)
    }
}

private struct SaveBar: View {
    let scan: ScanModel
    let recent: () -> Void

    var body: some View {
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                if let problem = scan.problem { Text(problem).foregroundStyle(.red).fixedSize(horizontal: false, vertical: true) }
                Text(scan.status).foregroundStyle(.secondary)
            }
            Button("Recent Scans…", action: recent)
                .buttonStyle(.link)
                .help("The last scans saved on this Mac: open, show, email or print them again")
            if !scan.savedPdfs.isEmpty && InkvoltPdfApp.url != nil {
                Button("Open in Inkvolt PDF") { scan.openSavedInInkvoltPdf() }
                    .buttonStyle(.link)
                    .help(scan.savedPdfs.count == 1 ? String(localized: "Open the PDF just saved in Inkvolt PDF") : String(localized: "Open the PDFs just saved in Inkvolt PDF"))
            }
            Spacer()
            if scan.canSwapBacks {
                Button("Backs in the Other Order") { scan.swapBacks() }
                    .help("For a scanner whose output tray reverses the stack: matches the backs to the fronts the other way round. Undo puts them back.")
            }
            if let name = scan.undoName, scan.canUndo {
                Button("Undo") { scan.undo() }.help("Undo: \(name.lowercased())")
            }
            if scan.isSaving {
                ProgressView().controlSize(.small)
                Button("Cancel") { scan.cancelSave() }.help("Stop saving: the pages stay")
            }
            Button("Clear") { scan.clear() }.disabled(scan.pages.isEmpty || scan.isScanning || scan.isSaving)
            Button("Print…") { Task { await scan.printPages() } }
                .help("Print the pages: a copy")
                .disabled(scan.pages.toSave.isEmpty || scan.isScanning || scan.isSaving)
            if scan.showsSaveName {
                TextField("File name", text: Binding(get: { scan.saveName }, set: { scan.editSaveName($0) }))
                    .frame(width: 240)
                    .help("The name the preset gives the file, read from the first page. Change it before saving.")
                    .accessibilityLabel("File name")
            }
            if let p = scan.preset {
                Button("Save (\(p.name))") { Task { await scan.saveWithPreset() } }
                    .disabled(scan.pages.toSave.isEmpty || scan.isScanning || scan.isSaving)
            }
            Button("Save…") { save() }
                .keyboardShortcut("s", modifiers: .command)
                .buttonStyle(.borderedProminent)
                .disabled(scan.pages.toSave.isEmpty || scan.isScanning || scan.isSaving)
        }
        .padding(12)
    }

    /// The save panel (a sandboxed app writes only where the user points): a file for a PDF or one image, a folder for several
    /// (a batch's files, or several images).
    private func save() {
        if scan.savesSeveralFiles {
            let files = scan.format == .jpeg ? scan.imagesPerFile.reduce(0, +) : scan.imagesPerFile.count
            let panel = NSOpenPanel()
            panel.canChooseDirectories = true
            panel.canChooseFiles = false
            panel.canCreateDirectories = true
            panel.prompt = String(localized: "Save Here")
            panel.message = scan.format == .jpeg ? String(localized: "Choose the folder for the \(files) images.")
                : String(localized: "Choose the folder for the \(files) files.")
            guard panel.runModal() == .OK, let url = panel.url else { return }
            Task { await scan.save(to: url) }
            return
        }
        let panel = NSSavePanel()
        panel.allowedContentTypes = [scan.format == .jpeg ? .jpeg : .pdf]
        panel.nameFieldStringValue = scan.suggestedName
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url else { return }
        Task { await scan.save(to: url) }
    }
}

/// Crop: the page enlarged; drag a box over the part to keep.
private struct CropSheet: View {
    let scan: ScanModel
    let id: String
    @Environment(\.dismiss) private var dismiss
    @State private var image: NSImage?
    @State private var box: CropBox = .full
    @State private var dragStart: CGPoint?

    var body: some View {
        VStack(spacing: 12) {
            Text("Drag over the part of the page to keep.").foregroundStyle(.secondary)
            GeometryReader { geo in
                if let image {
                    let fit = fitted(image.size, in: geo.size)
                    ZStack(alignment: .topLeading) {
                        Image(nsImage: image).resizable().frame(width: fit.width, height: fit.height)
                        Rectangle().fill(.black.opacity(0.35)).frame(width: fit.width, height: fit.height)
                            .mask {
                                Rectangle().overlay {
                                    Rectangle().frame(width: box.width * fit.width, height: box.height * fit.height)
                                        .position(x: (box.x + box.width / 2) * fit.width, y: (box.y + box.height / 2) * fit.height)
                                        .blendMode(.destinationOut)
                                }
                                .compositingGroup()
                            }
                        Rectangle().strokeBorder(.white, lineWidth: 2)
                            .frame(width: box.width * fit.width, height: box.height * fit.height)
                            .offset(x: box.x * fit.width, y: box.y * fit.height)
                    }
                    .frame(width: fit.width, height: fit.height)
                    .contentShape(Rectangle())
                    .gesture(DragGesture(minimumDistance: 4).onChanged { g in
                        let start = dragStart ?? g.startLocation
                        dragStart = start
                        let x0 = min(start.x, g.location.x) / fit.width, y0 = min(start.y, g.location.y) / fit.height
                        let x1 = max(start.x, g.location.x) / fit.width, y1 = max(start.y, g.location.y) / fit.height
                        box = CropBox(x0, y0, x1 - x0, y1 - y0).clamp()
                    }.onEnded { _ in dragStart = nil })
                    .position(x: geo.size.width / 2, y: geo.size.height / 2)
                } else {
                    ProgressView().position(x: geo.size.width / 2, y: geo.size.height / 2)
                }
            }
            .frame(minWidth: 520, minHeight: 620)
            HStack {
                Button("Whole Page") { box = .full }
                Spacer()
                Button("Cancel", role: .cancel) { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Crop") {
                    scan.crop(id, shown: box)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .task {
            box = scan.pages.page(id)?.edits.shownCrop ?? .full
            image = await scan.image(id)
        }
    }

    private func fitted(_ size: NSSize, in space: CGSize) -> CGSize {
        guard size.width > 0, size.height > 0 else { return space }
        let scale = min(space.width / size.width, space.height / size.height)
        return CGSize(width: size.width * scale, height: size.height * scale)
    }
}

/// Clean up: one page, large, with the filters to turn on and off (the Windows app's Clean up view). The preview is drawn off
/// the main thread, at most 1600 pixels; a newer choice stops the one being drawn. Done gives the page what's chosen, All
/// Pages every page that is saved; each is one step of Undo. A scan of photos is cleaned photo by photo (the first shown):
/// no paper to crop to or whiten.
private struct CleanSheet: View {
    let scan: ScanModel
    let id: String
    @Environment(\.dismiss) private var dismiss
    @State private var filters: PageFilters
    @State private var asScanned = false
    @State private var image: NSImage?
    @State private var note = String(localized: "Working…")
    @State private var applying = false
    /// All Pages' stop: the view's Cancel while it looks at the pages.
    @State private var stopAll: BatchStop?
    /// The color Drop a color drops on this page (roadmap 4.7), and whether the next click on the page picks it.
    @State private var drop: DropColor
    @State private var picking = false

    init(scan: ScanModel, id: String) {
        self.scan = scan
        self.id = id
        _filters = State(initialValue: scan.pages.page(id)?.edits.filters ?? [])
        _drop = State(initialValue: scan.pages.page(id)?.edits.drop ?? scan.dropColor)
    }

    private struct Choice: Hashable {
        var filters: PageFilters
        var asScanned: Bool
        var drop: DropColor
    }

    private var photos: Bool { scan.pages.page(id)?.hasPhotos ?? false }

    private var title: String {
        let n = scan.pages.number(id) ?? 1
        return photos ? String(localized: "Clean up the photos on page \(n) (photo 1 shown)") : String(localized: "Clean up page \(n)")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.headline)
            HStack(alignment: .top, spacing: 18) {
                choices.frame(width: 250)
                shown
            }
            HStack {
                Button("All Pages") { apply(all: true) }.help("Gives every page these choices").disabled(applying)
                if let progress = scan.cleanProgress {
                    ProgressView(value: Double(progress.done), total: Double(max(progress.total, 1))).frame(width: 140)
                    Text("\(progress.done) of \(progress.total) pages").foregroundStyle(.secondary).monospacedDigit()
                }
                Spacer()
                Button("Cancel", role: .cancel) { cancel() }.keyboardShortcut(.cancelAction)
                    .disabled(applying && stopAll == nil)
                Button("Done") { apply(all: false) }.keyboardShortcut(.defaultAction).disabled(applying)
            }
        }
        .padding(18)
        .frame(minWidth: 820, minHeight: 660)
        .task(id: Choice(filters: filters, asScanned: asScanned, drop: drop)) { await draw() }
    }

    private var choices: some View {
        VStack(alignment: .leading, spacing: 8) {
            CleanupToggles(filters: $filters, wholePage: !photos, drop: $drop) { startPicking() }
            Divider()
            Toggle("Show as scanned", isOn: $asScanned).help("Shows the page without the filters, to compare")
            Text(note).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
        }
        .toggleStyle(.checkbox)
        .disabled(applying)
    }

    private var shown: some View {
        GeometryReader { geo in
            ZStack {
                if let image {
                    Image(nsImage: image).resizable().interpolation(.high).aspectRatio(contentMode: .fit)
                        .shadow(radius: 1)
                        .accessibilityLabel(asScanned ? String(localized: "The page as scanned") : String(localized: "The page as it will be saved"))
                } else {
                    ProgressView()
                }
            }
            .frame(width: geo.size.width, height: geo.size.height)
            .contentShape(Rectangle())
            .onTapGesture { (location: CGPoint) in if picking, let image { picked(at: location, in: geo.size, of: image) } }
            .onHover { inside in if picking { if inside { NSCursor.crosshair.push() } else { NSCursor.pop() } } }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    /// Pick from the Page: the page shown as scanned, the next click on it takes its color.
    private func startPicking() {
        picking = true
        asScanned = true
        note = String(localized: "Click a mark on the page in the color to drop.")
        AccessibilityNotification.Announcement(note).post()
    }

    /// The click at `location` on the page drawn fitted in `size`: its color (the average of a small square) is the one to
    /// drop, when it has a hue; grey, black or the paper is said and the next click tried.
    private func picked(at location: CGPoint, in size: CGSize, of image: NSImage) {
        guard let cg = image.cgImage(forProposedRect: nil, context: nil, hints: nil), cg.width > 0, cg.height > 0 else { return }
        let scale = min(size.width / CGFloat(cg.width), size.height / CGFloat(cg.height))
        let (dw, dh) = (CGFloat(cg.width) * scale, CGFloat(cg.height) * scale)
        let (fx, fy) = ((location.x - (size.width - dw) / 2) / dw, (location.y - (size.height - dh) / 2) / dh)
        guard fx >= 0, fy >= 0, fx < 1, fy < 1 else { return }
        let (px, py) = (Int(fx * CGFloat(cg.width)), Int(fy * CGFloat(cg.height))) // bounded: fractions of the image's own size
        var rgba = [UInt8](repeating: 0, count: 5 * 5 * 4)
        let drawn: Bool = rgba.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(data: buffer.baseAddress, width: 5, height: 5, bitsPerComponent: 8, bytesPerRow: 20,
                                          space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue) else { return false }
            // The 5 × 5 pixels around the click (Core Graphics counts rows from the bottom).
            context.draw(cg, in: CGRect(x: -(px - 2), y: -(cg.height - 1 - py - 2), width: cg.width, height: cg.height))
            return true
        }
        guard drawn else { return }
        var sums = (0, 0, 0)
        for i in 0..<25 { sums = (sums.0 + Int(rgba[i * 4]), sums.1 + Int(rgba[i * 4 + 1]), sums.2 + Int(rgba[i * 4 + 2])) }
        let color = DropColor(UInt8(sums.0 / 25), UInt8(sums.1 / 25), UInt8(sums.2 / 25))
        guard color.isColorful else {
            note = String(localized: "That spot has no color to drop (it's grey, black or the paper): click a colored mark.")
            AccessibilityNotification.Announcement(note).post()
            return
        }
        picking = false
        NSCursor.arrow.set()
        drop = color
        filters.insert(.dropColor)
        asScanned = false
    }

    /// The page with the choices; a newer choice cancels this task, which stops the filters.
    private func draw() async {
        let stop = BatchStop()
        let wanted = asScanned ? PageFilters() : filters
        note = String(localized: "Working…")
        let result = await withTaskCancellationHandler {
            await scan.cleanPreview(id, wanted, drop: drop, stop: stop)
        } onCancel: {
            stop.stop()
        }
        guard !Task.isCancelled, let result else { return }
        image = result.image
        if !picking { note = asScanned ? String(localized: "As scanned.") : result.note }
        AccessibilityNotification.Announcement(note).post()
    }

    /// All Pages sets only the switches this view shows (a page of photos has no crop or whiten): the other pages keep
    /// their own.
    private func apply(all: Bool) {
        applying = true
        note = String(localized: "Working…")
        let (chosen, color) = (filters, drop)
        let stop = all ? BatchStop() : nil
        stopAll = stop
        let shown = PageFilters.switches(photos: photos)
        Task {
            if let stop { await scan.applyCleanToAll(chosen, shown: shown, drop: color, stop: stop) } else { await scan.applyClean(id, chosen, drop: color) }
            dismiss()
        }
    }

    /// Cancel: closes the view; while All Pages looks at the pages, stops it first (no page changes).
    private func cancel() {
        if let stopAll { stopAll.stop() } else { dismiss() }
    }
}

/// Photos: the scan of the glass, large, with a box over each photo, each saved as its own picture. The boxes are moved,
/// resized and turned by hand, or drawn for a photo that wasn't found (`PhotoBoxEditor`; the Windows app's photo view).
private struct PhotosSheet: View {
    let scan: ScanModel
    let id: String
    @Environment(\.dismiss) private var dismiss
    @State private var image: NSImage?
    @State private var editor = PhotoBoxEditor(boxes: [], aspect: 1)
    @State private var widthInches = 8.5
    @State private var hover = PhotoBoxEditor.Grip.draw
    @State private var finding = false
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Each box is saved as its own picture. Drag a box, its corners, or its round handle (the photo's top) to turn it; drag on the glass to mark a photo. Tab picks a box; arrows move it, Shift-arrows resize it, Option-arrows turn it, Delete removes it.")
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            GeometryReader { geo in
                if let image {
                    let fit = fitted(image.size, in: geo.size)
                    glass(image, fit)
                        .position(x: geo.size.width / 2, y: geo.size.height / 2)
                } else {
                    ProgressView().position(x: geo.size.width / 2, y: geo.size.height / 2)
                }
            }
            .frame(minWidth: 660, idealWidth: 700, minHeight: 380, idealHeight: 500)
            Text(editor.status(widthInches: widthInches))
                .fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("Add Photo") { change { $0.add() } }
                    .help("A box in the middle of the glass, for a photo that wasn't found")
                Button("Remove Photo") { change { $0.removeSelected() } }
                    .disabled(editor.selectedBox == nil)
                Button("Turn Saved Photo") { change { $0.turnSelected() } }
                    .help("Saves the selected photo turned a quarter clockwise")
                    .disabled(editor.selectedBox == nil)
                Button("Find Again") { findAgain() }
                    .help("Looks for the photos again, dropping the changes made here")
                    .disabled(finding)
                Spacer()
                Button("Cancel", role: .cancel) { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Done") {
                    scan.setPhotos(id, editor.boxes)
                    dismiss()
                }
                .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18)
        .task {
            let boxes = scan.pages.page(id)?.photos ?? []
            let shape = scan.scanShape(id)
            widthInches = shape?.widthInches ?? 8.5
            editor = PhotoBoxEditor(boxes: boxes, aspect: shape?.aspect ?? 11 / 8.5)
            image = await scan.image(id, asScanned: true)
            focused = true
        }
    }

    /// The scan drawn `fit` points large, taking drags, the pointer and the keys.
    private func glass(_ image: NSImage, _ fit: CGSize) -> some View {
        let width: Double = fit.width
        return PhotoCanvas(image: image, boxes: editor.boxes, selected: editor.selected, focused: focused)
            .frame(width: fit.width, height: fit.height)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { g in
                    if !editor.isDragging { editor.press(at: point(g.startLocation, width), pageWidth: width) }
                    editor.drag(to: point(g.location, width), snap: NSEvent.modifierFlags.contains(.shift))
                }
                .onEnded { _ in
                    editor.release()
                    focused = true
                    announce()
                })
            .onContinuousHover { phase in
                if case .active(let at) = phase { hover = editor.grip(at: point(at, width), pageWidth: width) }
            }
            .pointerStyle(pointer)
            .focusable()
            .focused($focused)
            .focusEffectDisabled()
            .onKeyPress(phases: [.down, .repeat]) { key(press: $0) }
            .accessibilityLabel("Photos on the glass")
            .accessibilityValue(editor.status(widthInches: widthInches))
            .accessibilityHint("Tab picks a photo. Arrow keys move it, Shift-arrow keys resize it, Option-arrow keys turn it, Delete removes it.")
    }

    private var pointer: PointerStyle {
        switch hover {
        case .rotate: return .link
        case .corner(0): return .frameResize(position: .topLeading)
        case .corner(1): return .frameResize(position: .topTrailing)
        case .corner(2): return .frameResize(position: .bottomTrailing)
        case .corner: return .frameResize(position: .bottomLeading)
        case .move: return editor.isDragging ? .grabActive : .grabIdle
        case .draw, .none: return .rectSelection
        }
    }

    private func key(press: KeyPress) -> KeyPress.Result {
        let shift = press.modifiers.contains(.shift)
        let option = press.modifiers.contains(.option)
        // Shift-Tab arrives as a back tab.
        let backTab = press.characters == "\u{19}"
        if press.key == .tab || backTab {
            guard editor.selectNext(backwards: shift || backTab) else { return .ignored }
            announce()
            return .handled
        }
        if press.key == .delete || press.key == .deleteForward {
            guard editor.selectedBox != nil else { return .ignored }
            change { $0.removeSelected() }
            return .handled
        }
        let step: (dx: Int, dy: Int)
        switch press.key {
        case .leftArrow: step = (-1, 0)
        case .rightArrow: step = (1, 0)
        case .upArrow: step = (0, -1)
        case .downArrow: step = (0, 1)
        default: return .ignored
        }
        guard editor.selectedBox != nil else { return .ignored }
        editor.nudge(dx: step.dx, dy: step.dy, resize: shift && !option, turn: option, coarse: option && shift)
        return .handled
    }

    private func change(_ body: (inout PhotoBoxEditor) -> Void) {
        body(&editor)
        announce()
    }

    private func findAgain() {
        finding = true
        Task {
            if let found = await scan.photosFound(id) {
                editor.replaceAll(found)
                announce(found.count == 1 ? String(localized: "1 photo found") : String(localized: "\(found.count) photos found"))
            }
            finding = false
        }
    }

    /// VoiceOver says what changed (the Windows app's `Prompt.Announce`).
    private func announce(_ text: String? = nil) {
        let info: [NSAccessibility.NotificationUserInfoKey: Any] = [
            .announcement: text ?? editor.status(widthInches: widthInches),
            .priority: NSAccessibilityPriorityLevel.high.rawValue,
        ]
        NSAccessibility.post(element: NSApp as Any, notification: .announcementRequested, userInfo: info)
    }

    private func point(_ location: CGPoint, _ width: Double) -> PhotoPoint {
        PhotoPoint(Double(location.x) / width, Double(location.y) / width)
    }

    private func fitted(_ size: NSSize, in space: CGSize) -> CGSize {
        guard size.width > 0, size.height > 0 else { return space }
        let scale = min(space.width / size.width, space.height / size.height)
        return CGSize(width: size.width * scale, height: size.height * scale)
    }
}

/// The scan with the glass dimmed outside the photos, each outlined and numbered as it's saved; the selected one with its
/// corner handles and its turning handle (boxes in units of the scan's width, y down).
private struct PhotoCanvas: View {
    let image: NSImage
    let boxes: [PhotoBox]
    let selected: Int
    let focused: Bool

    var body: some View {
        Canvas { ctx, size in
            let width: Double = size.width
            let page = CGRect(origin: .zero, size: size)
            ctx.draw(Image(nsImage: image), in: page)
            ctx.drawLayer { layer in
                layer.fill(Path(page), with: .color(.black.opacity(0.4)))
                layer.blendMode = .clear
                for box in boxes { layer.fill(outline(box, width), with: .color(.black)) }
            }
            for (i, box) in boxes.enumerated() {
                draw(box, number: i + 1, selected: i == selected, width: width, in: &ctx)
            }
        }
        .accessibilityHidden(true)
    }

    private func draw(_ box: PhotoBox, number: Int, selected: Bool, width: Double, in ctx: inout GraphicsContext) {
        let shape = outline(box, width)
        let accent = GraphicsContext.Shading.color(.accentColor)
        ctx.stroke(shape, with: .color(.black.opacity(0.5)), lineWidth: 4)
        ctx.stroke(shape, with: selected ? accent : .color(.white), lineWidth: selected && focused ? 3 : 2)

        // The number, as the photos are saved.
        let centre = CGPoint(x: box.centerX * width, y: box.centerY * width)
        let disc = Path(ellipseIn: CGRect(x: centre.x - 14, y: centre.y - 14, width: 28, height: 28))
        ctx.fill(disc, with: selected ? accent : .color(.black.opacity(0.4)))
        ctx.draw(Text("\(number)").font(.system(size: 15, weight: .semibold)).foregroundStyle(.white), at: centre)
        guard selected else { return }

        let h: Double = PhotoBoxEditor.handle
        let corners: [CGPoint] = box.corners().map { CGPoint(x: $0.x * width, y: $0.y * width) }
        for c in corners {
            let square = Path(CGRect(x: c.x - h / 2, y: c.y - h / 2, width: h, height: h))
            ctx.fill(square, with: .color(.white))
            ctx.stroke(square, with: .color(.black.opacity(0.5)), lineWidth: 1)
        }
        let top = CGPoint(x: (corners[0].x + corners[1].x) / 2, y: (corners[0].y + corners[1].y) / 2)
        let at = PhotoBoxEditor.rotateHandle(box, pageWidth: width)
        let handle = CGPoint(x: at.x * width, y: at.y * width)
        var line = Path()
        line.move(to: top)
        line.addLine(to: handle)
        ctx.stroke(line, with: accent, lineWidth: 2)
        let r: Double = h / 2 + 1
        let dot = Path(ellipseIn: CGRect(x: handle.x - r, y: handle.y - r, width: 2 * r, height: 2 * r))
        ctx.fill(dot, with: .color(.white))
        ctx.stroke(dot, with: accent, lineWidth: 2)
    }

    private func outline(_ box: PhotoBox, _ width: Double) -> Path {
        var p = Path()
        p.addLines(box.corners().map { CGPoint(x: $0.x * width, y: $0.y * width) })
        p.closeSubpath()
        return p
    }
}

/// Use a Camera (roadmap 4.12): the settings here, or a preset's from its menu.
private struct CameraButton: View {
    @Bindable var scan: ScanModel
    @Environment(AppModel.self) private var app

    var body: some View {
        Menu("Use a Camera…") {
            ForEach(app.presets, id: \.id) { p in Button(String(localized: "With \(p.name)")) { scan.scanWithCamera(p) } }
        } primaryAction: {
            scan.scanWithCamera()
        }
        .fixedSize()
        .help(String(localized: "A webcam, a document camera or your iPhone takes each page: its picture is made a flat page at these settings (or a preset's, from the menu)"))
    }
}

/// Use Your Phone (roadmap 4.6): the settings here, or a preset's from its menu.
private struct PhoneButton: View {
    @Bindable var scan: ScanModel
    @Environment(AppModel.self) private var app

    var body: some View {
        Menu("Use Your Phone…") {
            ForEach(app.presets, id: \.id) { p in Button(String(localized: "With \(p.name)")) { scan.scanWithPhone(p) } }
        } primaryAction: {
            scan.scanWithPhone()
        }
        .fixedSize()
        .disabled(scan.openingPhone)
        .help(String(localized: "Any phone's camera takes each page, through its browser over this Wi-Fi: scan the code this Mac shows, and each photo is made a flat page at these settings (or a preset's, from the menu)"))
    }
}
