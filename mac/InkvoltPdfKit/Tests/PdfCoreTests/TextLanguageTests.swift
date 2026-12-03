import Foundation
import Testing
@testable import PdfCore

/// Ported from TextLanguageTests.cs: the language of typed text, for spell check (roadmap 4.1): Spanish typed in an English
/// interface is checked in Spanish; a text too short or too mixed to tell is left to the spell checker's own rule.
struct TextLanguageTests {
    private static let all = ["es-ES", "es-MX", "en-US", "en-GB", "fr-FR", "pt-BR", "de-DE", "it-IT"]

    /// About 120 words of Spanish, as a long form field holds.
    static let spanish =
        "Por medio de la presente solicito que se revise el estado de la cuenta del cliente, ya que en los últimos meses se han "
        + "registrado varios cargos que no corresponden a los servicios contratados. El cliente indica que nunca autorizó el cambio "
        + "de plan y que tampoco recibió ninguna notificación por correo ni por teléfono. Además, la dirección que aparece en la "
        + "factura no es la correcta, porque se mudó hace más de un año y ya había actualizado sus datos en la oficina principal. "
        + "Pedimos que se corrija la información, que se devuelvan los cargos indebidos y que se le envíe una carta con el detalle "
        + "de los ajustes realizados. Quedamos atentos a su respuesta y agradecemos de antemano la atención prestada a este caso, "
        + "que para nosotros es muy importante."

    @Test(arguments: [
        (spanish, "es"),
        ("¿Dónde está la oficina? El señor García llamó por teléfono y dejó un mensaje para usted.", "es"),
        ("Formulario de prueba hola esta es una prueba", "es"), // a few words typed after a heading
        ("Please send the signed form back to the office by the end of the week, and keep a copy for your records.", "en"),
        ("Nous vous remercions de votre demande et nous allons vous répondre dans les plus brefs délais.", "fr"),
        ("Não foi possível enviar o documento porque o arquivo está com um problema; por favor, tente de novo mais tarde.", "pt"),
        ("Bitte senden Sie das unterschriebene Formular bis Ende der Woche an das Büro und behalten Sie eine Kopie für sich.", "de"),
        ("Vi ringraziamo per la richiesta e vi risponderemo il prima possibile con tutte le informazioni della pratica.", "it"),
    ])
    func TheLanguageOfATextIsGuessed(_ text: String, _ language: String) {
        #expect(TextLanguage.guess(text, Self.all) == language)
    }

    @Test(arguments: ["", "Juan Pérez", "OK", "Calle 5 #23, San Juan, PR 00901", "12/05/2026 $1,234.50"])
    func AShortTextHasNoGuess(_ text: String) {
        #expect(TextLanguage.guess(text, Self.all) == nil)
    }

    @Test func HalfOneLanguageHalfAnotherHasNoGuess() {
        #expect(TextLanguage.guess("the form is in the office; el formulario de la casa está en la oficina del centro", Self.all) == nil)
    }

    @Test func ALanguageWithoutADictionaryIsNoGuess() {
        // Spanish without a Spanish dictionary: not Portuguese, nor anything else that shares its small words.
        #expect(TextLanguage.guess(Self.spanish, ["en-US", "pt-BR", "fr-FR", "it-IT"]) == nil)
        #expect(TextLanguage.guess(Self.spanish, ["es"]) == "es")
    }

    @Test func TheGuessedLanguageTakesTheRegionPreferred() {
        // A Mac in Mexican Spanish, the interface in English: Spanish text is checked in es-MX.
        #expect(TextLanguage.tag(Self.spanish, Self.all, SpellChecker.languages(nil, "en", "es-MX")) == "es-MX")
        // Nothing preferred in Spanish: the first Spanish dictionary the Mac lists.
        #expect(TextLanguage.tag(Self.spanish, Self.all, SpellChecker.languages(nil, "en", "en-US")) == "es-ES")
        #expect(TextLanguage.tag(Self.spanish, ["es", "en-US"], ["en-US"]) == "es")
        #expect(TextLanguage.tag("Juan Pérez", Self.all, ["en-US"]) == nil)
    }

    @Test func OnlyTheStartOfAHugeTextIsRead() {
        let text = Self.spanish + String(repeating: " ", count: TextLanguage.maxChars) + String(repeating: "the and of to is ", count: 5_000)
        #expect(TextLanguage.guess(text, Self.all) == "es")
        let started = Date()
        let huge = String(repeating: "x", count: 1_000_000)
        for _ in 0..<100 { _ = TextLanguage.guess(huge, Self.all) }
        #expect(Date().timeIntervalSince(started) < 2, "\(Date().timeIntervalSince(started)) s")
    }

    @Test func AHostileTextIsNoGuess() {
        #expect(TextLanguage.guess(String(repeating: "ñ", count: 100_000), Self.all) == nil) // one word, however Spanish its letters
        #expect(TextLanguage.guess("\u{FFFC}\u{0}\u{FFFD} \u{200B}", Self.all) == nil)
    }
}
