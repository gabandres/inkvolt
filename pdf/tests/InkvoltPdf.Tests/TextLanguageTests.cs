using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

/// <summary>
/// The language of typed text, for spell check (roadmap 4.1): Spanish typed in an English interface is checked in Spanish;
/// a text too short or too mixed to tell is left to the spell checker's own rule.
/// </summary>
public class TextLanguageTests
{
    private static readonly string[] All = ["es-ES", "es-MX", "en-US", "en-GB", "fr-FR", "pt-BR", "de-DE", "it-IT"];

    /// <summary>About 120 words of Spanish, as a long form field holds.</summary>
    public const string Spanish =
        "Por medio de la presente solicito que se revise el estado de la cuenta del cliente, ya que en los últimos meses se han " +
        "registrado varios cargos que no corresponden a los servicios contratados. El cliente indica que nunca autorizó el cambio " +
        "de plan y que tampoco recibió ninguna notificación por correo ni por teléfono. Además, la dirección que aparece en la " +
        "factura no es la correcta, porque se mudó hace más de un año y ya había actualizado sus datos en la oficina principal. " +
        "Pedimos que se corrija la información, que se devuelvan los cargos indebidos y que se le envíe una carta con el detalle " +
        "de los ajustes realizados. Quedamos atentos a su respuesta y agradecemos de antemano la atención prestada a este caso, " +
        "que para nosotros es muy importante.";

    [Theory]
    [InlineData(Spanish, "es")]
    [InlineData("¿Dónde está la oficina? El señor García llamó por teléfono y dejó un mensaje para usted.", "es")]
    [InlineData("Formulario de prueba hola esta es una prueba", "es")] // a few words typed after a heading
    [InlineData("Please send the signed form back to the office by the end of the week, and keep a copy for your records.", "en")]
    [InlineData("Nous vous remercions de votre demande et nous allons vous répondre dans les plus brefs délais.", "fr")]
    [InlineData("Não foi possível enviar o documento porque o arquivo está com um problema; por favor, tente de novo mais tarde.", "pt")]
    [InlineData("Bitte senden Sie das unterschriebene Formular bis Ende der Woche an das Büro und behalten Sie eine Kopie für sich.", "de")]
    [InlineData("Vi ringraziamo per la richiesta e vi risponderemo il prima possibile con tutte le informazioni della pratica.", "it")]
    public void TheLanguageOfATextIsGuessed(string text, string language) => Assert.Equal(language, TextLanguage.Guess(text, All));

    [Theory]
    [InlineData("")]
    [InlineData("Juan Pérez")]
    [InlineData("OK")]
    [InlineData("Calle 5 #23, San Juan, PR 00901")]
    [InlineData("12/05/2026 $1,234.50")]
    public void AShortTextHasNoGuess(string text) => Assert.Null(TextLanguage.Guess(text, All));

    [Fact]
    public void HalfOneLanguageHalfAnotherHasNoGuess() =>
        Assert.Null(TextLanguage.Guess("the form is in the office; el formulario de la casa está en la oficina del centro", All));

    [Fact]
    public void ALanguageWithoutADictionaryIsNoGuess()
    {
        // Spanish without a Spanish dictionary: not Portuguese, nor anything else that shares its small words.
        Assert.Null(TextLanguage.Guess(Spanish, ["en-US", "pt-BR", "fr-FR", "it-IT"]));
        Assert.Equal("es", TextLanguage.Guess(Spanish, ["es"]));
    }

    [Fact]
    public void TheGuessedLanguageTakesTheRegionPreferred()
    {
        // Windows in Mexican Spanish, the interface in English: Spanish text is checked in es-MX.
        Assert.Equal("es-MX", TextLanguage.Tag(Spanish, All, SpellChecker.Languages(null, "en", "es-MX")));
        // Nothing preferred in Spanish: the first Spanish dictionary Windows lists.
        Assert.Equal("es-ES", TextLanguage.Tag(Spanish, All, SpellChecker.Languages(null, "en", "en-US")));
        Assert.Equal("es", TextLanguage.Tag(Spanish, ["es", "en-US"], ["en-US"]));
        Assert.Null(TextLanguage.Tag("Juan Pérez", All, ["en-US"]));
    }

    [Fact]
    public void OnlyTheStartOfAHugeTextIsRead()
    {
        var text = Spanish + new string(' ', TextLanguage.MaxChars) + string.Concat(Enumerable.Repeat("the and of to is ", 5_000));
        Assert.Equal("es", TextLanguage.Guess(text, All));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++) TextLanguage.Guess(new string('x', 1_000_000), All);
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void AHostileTextIsNoGuess()
    {
        Assert.Null(TextLanguage.Guess(new string('ñ', 100_000), All)); // one word, however Spanish its letters
        Assert.Null(TextLanguage.Guess("￼\u0000\uD800 ​", All));
    }
}
