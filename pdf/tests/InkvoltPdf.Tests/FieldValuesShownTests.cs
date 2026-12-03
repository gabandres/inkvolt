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
        Assert.False(shown.Pictured(0, pictured.Contains)); // page 2 still shows the old value
        Assert.Equal("Ana", shown.Value("name"));
        Assert.False(shown.Pictured(1, pictured.Contains)); // a page the field isn't on

        pictured.Add(2);
        Assert.True(shown.Pictured(2, pictured.Contains));
        Assert.Null(shown.Value("name"));
        Assert.True(shown.IsEmpty);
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
