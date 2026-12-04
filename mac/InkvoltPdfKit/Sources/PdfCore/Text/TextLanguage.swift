import Foundation

/// Which language a typed text is in, for spell check (roadmap 4.1; the Windows app's `TextLanguage`): Spanish typed into a
/// form in an English interface is checked with the Spanish dictionary. A guess from the small words every sentence has
/// (articles, prepositions, conjunctions: "el", "the", "und") and the letters only some languages write ("ñ", "ß", "ã"),
/// among Spanish, English, French, Portuguese, German and Italian. A text too short to tell, or as much one language as
/// another, has no guess (nil): the spell checker's own rule decides then (`SpellChecker.languages`).
public enum TextLanguage {
    /// Characters (UTF-16 units) read at most: the start of a long text says its language as well as all of it.
    public static let maxChars = 4_000

    /// Words a text needs before it is guessed.
    public static let minWords = 4

    /// Weighted small words (and letters) the winner needs at least.
    private static let minScore = 2.0

    /// The winner's score over the runner-up's at least: less is "as much one as the other".
    private static let minLead = 1.5

    private static let known = ["es", "en", "fr", "pt", "de", "it"]

    private static let small: [String: String] = [
        "es": "el la los las de del al que y o en un una unos es son por con para se no lo le les su sus como más pero ya este esta estos "
            + "estas eso muy también fue ha han hay está están desde todo nos cuando sobre entre usted ustedes gracias ser tiene mi ni sin "
            + "porque donde hasta según aquí sí qué cómo",
        "en": "the and of to is in that it for with was on are this be have you not from by at or which but we they will would there their "
            + "has been an if what all can my your our he she his her i please thank yes these those were should could about into",
        "fr": "le la les de des du et est un une en que qui dans pour pas sur au aux avec ce cette ces il elle nous vous sont ne par plus "
            + "mais ou être été très je merci son sa ses leur leurs y a à où aussi comme tout",
        "pt": "o a os as de que e do da dos das em um uma é não para com por mais se na no nos ao aos como mas foi ele ela isso está são "
            + "também muito você obrigado obrigada seu sua pelo pela pelos pelas ou já há quando sobre entre",
        "de": "der die das und ist nicht ein eine einen zu den dem mit von sich auf für des im es auch wir sie ich sind wird oder aber bei "
            + "nach wie noch um werden hat haben kann dass danke bitte ihr ihre",
        "it": "il lo la gli le di che e è un una per non con del della dei delle nel nella si sono da al alla anche come più ma questo "
            + "questa ha grazie molto essere i ci gli perché",
    ]

    /// Each small word: the languages that write it (a word several share counts that much less for each).
    private static let words: [String: [String]] = {
        var result: [String: [String]] = [:]
        for lang in known {
            for w in Set((small[lang] ?? "").split(separator: " ").map(String.init)) { result[w, default: []].append(lang) }
        }
        return result
    }()

    /// The language `text` is written in ("es", "en", "fr", "pt", "de" or "it"), when that is one of `available` (the
    /// languages, or language tags, there is a dictionary for); nil when the text is too short to tell, is as much one
    /// language as another, or is in a language without a dictionary.
    public static func guess(_ text: String, _ available: [String]) -> String? {
        let (scores, count) = scores(text)
        if count < minWords { return nil }
        let ranked = scores.sorted { $0.value != $1.value ? $0.value > $1.value : $0.key < $1.key }
        guard let best = ranked.first, best.value >= minScore else { return nil }
        if ranked.count > 1 && best.value < ranked[1].value * minLead { return nil }
        // A language without a dictionary is no guess: its words would all be "misspelled" in the next one's.
        return available.contains { primary($0) == best.key } ? best.key : nil
    }

    /// The language tag to check `text` in: the guessed language (`guess`) in the region of the first of `preferred` that is
    /// the same language ("es-MX" for a Mac in Mexican Spanish), else as the dictionary list names it ("es-ES"), else the
    /// bare language. Nil when there is no guess.
    public static func tag(_ text: String, _ available: [String], _ preferred: [String]) -> String? {
        guard let lang = guess(text, available) else { return nil }
        return preferred.first { primary($0) == lang }
            ?? available.first { primary($0) == lang && ($0.contains("-") || $0.contains("_")) }
            ?? lang
    }

    private static func primary(_ tag: String) -> String {
        String(tag.split(whereSeparator: { $0 == "-" || $0 == "_" }).first ?? "").lowercased()
    }

    private static func isLetter(_ s: Unicode.Scalar) -> Bool {
        switch s.properties.generalCategory {
        case .uppercaseLetter, .lowercaseLetter, .titlecaseLetter, .modifierLetter, .otherLetter: true
        default: false
        }
    }

    /// The weighted count of each language's small words and letters in the text's start, and how many words it has.
    static func scores(_ text: String) -> (scores: [String: Double], words: Int) {
        var scores: [String: Double] = [:]
        func add(_ lang: String, _ by: Double) { scores[lang, default: 0] += by }
        var count = 0
        let start = String(decoding: Array(text.utf16.prefix(maxChars)), as: UTF16.self)
        let scalars = Array(start.unicodeScalars)
        var i = 0
        while i < scalars.count {
            let c = scalars[i]
            if !isLetter(c) {
                if c == "¿" || c == "¡" { add("es", 1) }
                i += 1
                continue
            }
            let first = i
            while i < scalars.count && isLetter(scalars[i]) { i += 1 }
            count += 1
            let word = scalars[first..<i]
            for ch in word {
                switch ch.properties.lowercaseMapping {
                case "ñ": add("es", 1)
                case "ß": add("de", 1)
                case "ä", "ö", "ü": add("de", 0.5)
                case "ã", "õ": add("pt", 1)
                case "ç": add("fr", 0.25); add("pt", 0.25)
                case "œ", "ê", "î", "û", "ë", "ï": add("fr", 0.5)
                case "è", "ù": add("fr", 0.25); add("it", 0.25)
                case "ì", "ò": add("it", 0.5)
                default: break
                }
            }
            if word.count > 24 { continue }
            var s = String.UnicodeScalarView()
            s.append(contentsOf: word)
            guard let langs = words[String(s).lowercased()] else { continue }
            for lang in langs { add(lang, 1.0 / Double(langs.count)) }
        }
        for lang in known where scores[lang] == nil { scores[lang] = 0 }
        return (scores, count)
    }
}
