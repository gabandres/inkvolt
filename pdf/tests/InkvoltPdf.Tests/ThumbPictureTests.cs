using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

/// <summary>
/// When a page thumbnail asks for its picture (<see cref="ThumbPicture"/>): an old picture shown after a change keeps asking
/// until the new one lands, though the job asked for was dropped by the next change.
/// </summary>
public class ThumbPictureTests
{
    [Fact]
    public void AThumbnailDrawnAnewAsksAgainAfterTheNextChangeDroppedItsJob()
    {
        var t = new ThumbPicture();
        Assert.True(t.Shown()); // a list item binds: asked once
        Assert.False(t.Shown());
        t.Landed();

        Assert.Equal(ThumbStep.Ask, t.Changed(drawnAnew: true)); // an edit on its page
        // A quick edit on another page: the queue was cleared, the first job never came back. Still the old picture.
        Assert.Equal(ThumbStep.Ask, t.Changed(drawnAnew: false));
        Assert.Equal(ThumbStep.Ask, t.Changed(drawnAnew: false));
        t.Landed();
        Assert.Equal(ThumbStep.None, t.Changed(drawnAnew: false)); // up to date: nothing to do
    }

    [Fact]
    public void AFailedRenderOfAnOldPictureIsAskedAgainOnceNotInALoop()
    {
        var t = new ThumbPicture();
        Assert.True(t.Shown());
        t.Landed();
        Assert.Equal(ThumbStep.Ask, t.Changed(drawnAnew: true));

        Assert.True(t.Failed()); // the list item showing it is told: it asks again
        Assert.True(t.Shown());
        Assert.False(t.Failed()); // failed again: no immediate retry loop, asked when bound again
        Assert.True(t.Shown());

        Assert.Equal(ThumbStep.Ask, t.Changed(drawnAnew: false)); // the next change asks again, and may retry once more
        Assert.True(t.Failed());
    }

    [Fact]
    public void AThumbnailWithoutAPictureWaitsForAListItem()
    {
        var t = new ThumbPicture();
        Assert.Equal(ThumbStep.Notify, t.Changed(drawnAnew: true)); // never shown: a list item showing it asks
        Assert.True(t.Shown());
        Assert.False(t.Failed()); // a new thumbnail's failure asks again when bound, not at once
        Assert.True(t.Shown());
        t.Landed();

        t.Released(); // too many pictures kept: dropped, asked again when bound
        Assert.Equal(ThumbStep.Notify, t.Changed(drawnAnew: false));
        Assert.True(t.Shown());
    }
}
