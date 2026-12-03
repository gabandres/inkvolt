using System.Collections.Frozen;

namespace InkvoltPdf.Core;

/// <summary>
/// Which language a typed text is in, for spell check (roadmap 4.1): Spanish typed into a form in an English interface is
/// checked with the Spanish dictionary. A guess from the small words every sentence has (articles, prepositions,
/// conjunctions: "el", "the", "und") and the letters only some languages write ("ñ", "ß", "ã"), among Spanish, English,
/// French, Portuguese, German and Italian. A text too short to tell, or as much one language as another, has no guess
/// (<see langword="null"/>): the spell checker's own rule decides then (<see cref="SpellChecker.Languages"/>).
/// </summary>
public static class TextLanguage
{
    /// <summary>Characters read at most: the start of a long text says its language as well as all of it.</summary>
    public const int MaxChars = 4_000;

    /// <summary>Words a text needs before it is guessed.</summary>
    public const int MinWords = 4;

    /// <summary>Weighted small words (and letters) the winner needs at least.</summary>
    private const double MinScore = 2.0;

    /// <summary>The winner's score over the runner-up's at least: less is "as much one as the other".</summary>
    private const double MinLead = 1.5;

    private static readonly string[] Known = ["es", "en", "fr", "pt", "de", "it"];

    private static readonly Dictionary<string, string> Small = new()
    {
        ["es"] = "el la los las de del al que y o en un una unos es son por con para se no lo le les su sus como más pero ya este esta estos " +
                 "estas eso muy también fue ha han hay está están desde todo nos cuando sobre entre usted ustedes gracias ser tiene mi ni sin " +
                 "porque donde hasta según aquí sí qué cómo",
        ["en"] = "the and of to is in that it for with was on are this be have you not from by at or which but we they will would there their " +
                 "has been an if what all can my your our he she his her i please thank yes these those were should could about into",
        ["fr"] = "le la les de des du et est un une en que qui dans pour pas sur au aux avec ce cette ces il elle nous vous sont ne par plus " +
                 "mais ou être été très je merci son sa ses leur leurs y a à où aussi comme tout",
        ["pt"] = "o a os as de que e do da dos das em um uma é não para com por mais se na no nos ao aos como mas foi ele ela isso está são " +
                 "também muito você obrigado obrigada seu sua pelo pela pelos pelas ou já há quando sobre entre",
        ["de"] = "der die das und ist nicht ein eine einen zu den dem mit von sich auf für des im es auch wir sie ich sind wird oder aber bei " +
                 "nach wie noch um werden hat haben kann dass danke bitte ihr ihre",
        ["it"] = "il lo la gli le di che e è un una per non con del della dei delle nel nella si sono da al alla anche come più ma questo " +
                 "questa ha grazie molto essere i ci gli perché",
    };

    /// <summary>Each small word: the languages that write it (a word several share counts that much less for each).</summary>
    private static readonly FrozenDictionary<string, string[]> Words = Small
        .SelectMany(kv => kv.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().Select(w => (Word: w, Lang: kv.Key)))
        .GroupBy(x => x.Word, StringComparer.Ordinal)
        .ToFrozenDictionary(g => g.Key, g => g.Select(x => x.Lang).ToArray(), StringComparer.Ordinal);

    /// <summary>
    /// The language <paramref name="text"/> is written in ("es", "en", "fr", "pt", "de" or "it"), when that is one of
    /// <paramref name="available"/> (the languages, or language tags, there is a dictionary for); null when the text is too
    /// short to tell, is as much one language as another, or is in a language without a dictionary.
    /// </summary>
    public static string? Guess(string text, IEnumerable<string> available)
    {
        var scores = Scores(text, out var words);
        if (words < MinWords) return null;
        var ranked = scores.OrderByDescending(kv => kv.Value).ToList();
        if (ranked.Count == 0 || ranked[0].Value < MinScore) return null;
        if (ranked.Count > 1 && ranked[0].Value < ranked[1].Value * MinLead) return null;
        var best = ranked[0].Key;
        // A language without a dictionary is no guess: its words would all be "misspelled" in the next one's.
        return available.Any(a => Primary(a) == best) ? best : null;
    }

    /// <summary>
    /// The language tag to check <paramref name="text"/> in: the guessed language (<see cref="Guess"/>) in the region of the
    /// first of <paramref name="preferred"/> that is the same language ("es-MX" for Windows in Mexican Spanish), else as
    /// the dictionary list names it ("es-ES"), else the bare language. Null when there is no guess.
    /// </summary>
    public static string? Tag(string text, IReadOnlyCollection<string> available, IEnumerable<string> preferred)
    {
        if (Guess(text, available) is not { } lang) return null;
        return preferred.FirstOrDefault(p => Primary(p) == lang)
            ?? available.FirstOrDefault(a => Primary(a) == lang && a.Contains('-'))
            ?? lang;
    }

    private static string Primary(string tag) => tag.Split('-', '_')[0].ToLowerInvariant();

    /// <summary>The weighted count of each language's small words and letters in the text's start, and how many words it has.</summary>
    internal static Dictionary<string, double> Scores(string text, out int words)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string lang, double by) => scores[lang] = scores.GetValueOrDefault(lang) + by;
        words = 0;
        var span = text.AsSpan(0, Math.Min(text.Length, MaxChars));
        Span<char> lower = stackalloc char[24];
        var i = 0;
        while (i < span.Length)
        {
            var c = span[i];
            if (!char.IsLetter(c))
            {
                if (c is '¿' or '¡') Add("es", 1);
                i++;
                continue;
            }
            var start = i;
            while (i < span.Length && char.IsLetter(span[i])) i++;
            var word = span[start..i];
            words++;
            foreach (var ch in word)
                switch (char.ToLowerInvariant(ch))
                {
                    case 'ñ': Add("es", 1); break;
                    case 'ß': Add("de", 1); break;
                    case 'ä' or 'ö' or 'ü': Add("de", 0.5); break;
                    case 'ã' or 'õ': Add("pt", 1); break;
                    case 'ç': Add("fr", 0.25); Add("pt", 0.25); break;
                    case 'œ' or 'ê' or 'î' or 'û' or 'ë' or 'ï': Add("fr", 0.5); break;
                    case 'è' or 'ù': Add("fr", 0.25); Add("it", 0.25); break;
                    case 'ì' or 'ò': Add("it", 0.5); break;
                }
            if (word.Length > lower.Length) continue;
            var w = lower[..word.Length];
            word.ToLowerInvariant(w);
            if (!Words.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(w, out var langs)) continue;
            foreach (var lang in langs) Add(lang, 1.0 / langs.Length);
        }
        foreach (var lang in Known) scores.TryAdd(lang, 0);
        return scores;
    }
}
