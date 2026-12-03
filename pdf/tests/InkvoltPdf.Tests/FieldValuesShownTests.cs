using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

/// <summary>
/// A committed field value drawn over its widgets (<see cref="FieldValuesShown"/>) until the pictures of its pages, made
/// from the document that holds it, land: it never goes back to the old value in between.
/// </summary>
public class FieldValuesShownTests
{
    [Fact]
    public void AValueTheDocumentTookStaysDrawnUntilEveryPageOfItsFieldHasItsNewPicture()
    {
        var pictured = new HashSet<int>();
        var shown = new FieldValuesShown();
        shown.Taken("name", "Ana", [0, 2, 2], pictured.Contains); // the fields were read again before the pages were drawn
        Assert.Equal("Ana", shown.Value("name"));

        pictured.Add(0);
        Assert.False(shown.Pictured(pictured.Contains)); // page 2 still shows the old value
        Assert.Equal("Ana", shown.Value("name"));
        pictured.Add(1);
        Assert.False(shown.Pictured(pictured.Contains)); // a page the field isn't on

        pictured.Add(2);
        Assert.True(shown.Pictured(pictured.Contains));
        Assert.Null(shown.Value("name"));
        Assert.True(shown.IsEmpty);
    }

    [Fact]
    public void AValueTheDocumentNoLongerHoldsGoesWhenTheFieldsAreReadAgain()
    {
        // "Name" on pages 0-4, only page 0 on screen: the others never get a picture, so the value would stay drawn for
        // ever. Undo (or Reset Form, an import, a script) gives the field back its old value: the drawn one goes at once.
        var shown = new FieldValuesShown();
        shown.Taken("name", "Ana", [0, 1, 2, 3, 4], _ => false);
        shown.Taken("agree", "Yes", [1], _ => false); // a check box
        shown.Taken("city", "Ponce", [0], _ => false);
        var document = new Dictionary<string, string> { ["name"] = "", ["agree"] = "Off", ["city"] = "Ponce" };

        Assert.True(shown.Read(f => document.GetValueOrDefault(f)));
        Assert.Null(shown.Value("name"));
        Assert.Null(shown.Value("agree"));
        Assert.Equal("Ponce", shown.Value("city")); // still the document's: drawn until its page's picture lands

        Assert.True(shown.Read(_ => null)); // the field is gone (Remove Field, a new form)
        Assert.True(shown.IsEmpty);
        Assert.False(shown.Read(_ => null));
    }

    [Fact]
    public void AValueWhosePagesAreDrawnAlreadyIsntKeptAndARefusalTakesItBack()
    {
        var shown = new FieldValuesShown();
        shown.Taken("city", "Ponce", [1], _ => true); // the pictures came first
        Assert.Null(shown.Value("city"));

        shown.Taken("city", "Ponce", [1], _ => false);
        shown.Forget("city");
        Assert.Null(shown.Value("city"));
        shown.Taken("a", "1", [0], _ => false);
        shown.Clear();
        Assert.True(shown.IsEmpty);
    }
}
