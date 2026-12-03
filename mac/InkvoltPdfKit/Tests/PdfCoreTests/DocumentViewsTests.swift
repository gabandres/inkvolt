import Foundation
import Testing
@testable import PdfCore

/// Ported from DocumentReadsTests.cs: what a document window's views read from one content, read once (`DocumentViews`,
/// roadmap 3.8). Adapted: the Mac reads them all in one parse rather than a reader at a time, so the tests on which
/// readers run and on cached faults become one on a document that can't be read; the session reads an edit's views
/// on the edit's worker before the content is swapped in, and an undo's when first asked (PLAN, "Speed").
struct DocumentViewsTests {
    /// The navigation form with a note and an attachment.
    private static func sample() throws -> [UInt8] {
        var data = Core1TestPdf.navigation()
        data = try Annotations.addNote(data, nil, 0, 400, 50, "Una nota", author: "Ana")
        data = try Attachments.add(data, nil, "notes.txt", [1, 2, 3])
        return data
    }

    @Test func EveryReaderAskedTogetherRunsOverOneReadAndReadsWhatItWouldAlone() throws {
        let data = try Self.sample()
        let views = DocumentViews.read(data, nil)
        #expect(views.comments == (try Annotations.read(data, nil)))
        #expect(views.comments.count == 1)
        #expect(views.links == (try Links.read(data, nil)))
        #expect(!views.links.isEmpty)
        #expect(views.stamps == (try TextStamps.read(data, nil)) + (try SignatureStamps.read(data, nil)))
        let form = try FormEditor.readForm(data, nil)
        #expect(views.widgets == form.widgets && views.placesLeftOut == form.placesLeftOut && !views.widgets.isEmpty)
        #expect(views.bookmarks == (try Bookmarks.read(data, nil)))
        #expect(!views.bookmarks.isEmpty)
        #expect(views.attachments == (try Attachments.list(data, nil)))
        #expect(views.attachments.count == 1)
        #expect(views.layers == (try Layers.list(data, nil)) && views.layerOrder.isEmpty)
        #expect(views.textLayers == (try TextLayer.words(data, nil)))
        #expect(views.language == nil)
        let tagged = TestPdf.make(1, catalogExtra: "/Lang (es-MX)")
        #expect(DocumentViews.read(tagged, nil).language == "es-MX" && SpellChecker.documentLanguage(tagged, nil) == "es-MX")
    }

    @Test func ADocumentThatCantBeReadHasNoViews() {
        let views = DocumentViews.read(Array("%PDF-1.7\nnot a pdf at all".utf8), nil)
        #expect(views.comments.isEmpty && views.widgets.isEmpty && views.bookmarks.isEmpty && views.language == nil)
        let locked = DocumentViews.read(TestPdf.encrypted(1, "secret"), nil)
        #expect(locked.comments.isEmpty && locked.links.isEmpty)
    }

    @Test func AnEditsViewsAreReadBeforeItsContentIsSwappedIn() async throws {
        let session = try DocumentSession.fromBytes(try Self.sample(), "v.pdf")
        defer { session.close() }
        #expect(session.views.comments.count == 1)
        final class Seen: @unchecked Sendable { var comments: [Int] = [] }
        let seen = Seen()
        session.contentChanged = { _ in seen.comments.append(session.views.comments.count) }
        let r = await session.edit(EditRequest("Add note") { d, pw in try Annotations.addNote(d, pw, 0, 100, 100, "Otra", author: "Ana") },
                                   prompts: EditTransactionTests.ScriptedPrompts())
        #expect(r.outcome == .done)
        #expect(seen.comments == [2])
        try session.undo()
        #expect(session.views.comments.count == 1) // the content an undo goes back to, read when asked
        try session.redo()
        #expect(session.views.comments.count == 2)
    }
}
