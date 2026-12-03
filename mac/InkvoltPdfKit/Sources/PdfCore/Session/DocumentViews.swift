import Foundation

/// What a document window's views read from one content of a document (the Windows app's `DocumentReads`, roadmap 3.8):
/// comments, links, Fill & Sign items, form fields, bookmarks, attachments, layers, recognized text layers and the
/// document's language, read in one parse instead of one each. A session reads them for each new content on the edit's
/// worker, before the content is swapped in (`DocumentSession.views`), so the main thread only shows them. Each part
/// failing alone leaves that part empty (as each reader's own failure did); a document that can't be read at all has
/// none.
public struct DocumentViews: Sendable {
    /// Comments (markup annotations, drawings, stamps, pictures), hidden ones included.
    public var comments: [AnnotationInfo] = []
    public var links: [LinkInfo] = []
    /// Fill & Sign's text, marks, signatures and pictures.
    public var stamps: [TextStamp] = []
    public var widgets: [FormWidget] = []
    /// Places a form's widgets were left off (`FormEditor.readForm`).
    public var placesLeftOut = 0
    public var bookmarks: [Bookmark] = []
    public var attachments: [AttachmentInfo] = []
    public var layers: [LayerInfo] = []
    public var layerOrder: [LayerOrderNode] = []
    /// Each page's Inkvolt text layer (`TextLayer.words`).
    public var textLayers: [Int: OcrLayer] = [:]
    /// The catalog's /Lang as a language tag.
    public var language: String?

    public init() {}

    /// Reads them all from one parse of `data`.
    public static func read(_ data: [UInt8], _ password: String?) -> DocumentViews {
        var v = DocumentViews()
        guard let doc = try? PdfEdit.openToRead(data, password) else { return v }
        v.comments = (try? Annotations.read(doc)) ?? []
        v.links = (try? Links.read(doc, quads: false)) ?? []
        v.stamps = ((try? TextStamps.read(doc)) ?? []) + ((try? SignatureStamps.read(doc)) ?? [])
        if let form = try? FormEditor.readWidgets(doc) { (v.widgets, v.placesLeftOut) = form }
        v.bookmarks = (try? Bookmarks.read(doc)) ?? []
        v.attachments = (try? Attachments.list(doc)) ?? []
        v.layers = Layers.listIn(doc)
        v.layerOrder = v.layers.isEmpty ? [] : Layers.readOrder(doc)
        if TextLayer.mayHaveLayer(data) { v.textLayers = (try? TextLayer.words(doc)) ?? [:] }
        v.language = SpellChecker.tag(doc.catalog.text("Lang"))
        return v
    }
}
