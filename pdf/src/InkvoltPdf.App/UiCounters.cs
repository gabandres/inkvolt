namespace InkvoltPdf.App;

/// <summary>
/// Developer aid (DevScript's <c>uicounts</c>): how often the UI-thread work that fans out from a state change ran, so a
/// change to it can be counted before and after. Plain increments on the UI thread; nothing reads them outside DevScript.
/// </summary>
internal static class UiCounters
{
    public static int StateRaised;    // DocumentTab asked for its state to be shown again (tool, selection, document)
    public static int ViewRaised;     // DocumentTab asked for its page or zoom to be shown again
    public static int StateShown;     // the tab's state handlers ran (MainWindow's full UpdateUi among them)
    public static int ViewShown;      // the page/zoom part ran alone
    public static int FullUi;         // MainWindow.UpdateUi
    public static int ViewUi;         // MainWindow's page/zoom part
    public static int Requery;        // CommandManager.InvalidateRequerySuggested from the window's state
    public static int Relabel;        // MainWindow.RelabelTabs
    public static int ThumbScroll;    // Thumbs.ScrollIntoView for the current page
    public static int Relayout;       // PageViewer.Relayout
    public static int LayoutForced;   // UpdateLayout called by the page view's own code
    public static int PagePaint;      // the page layer painted (every visible page with its marks)
    public static int MarkPaint;      // the selection layer painted (selection, caret, snapshot box)
    public static int CommentFilter;  // the Comments pane filtered its list again
    public static double RelayoutMs, RelayoutMaxMs; // time in PageViewer.Relayout (its forced layout pass included)
    public static double EditorLayoutMs, EditorLayoutMaxMs; // laying out a form field's editor as it opens

    /// <summary>Adds the time since <paramref name="started"/> (Stopwatch.GetTimestamp) to a total and a longest.</summary>
    public static void Took(long started, ref double total, ref double longest)
    {
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        total += ms;
        longest = Math.Max(longest, ms);
    }

    public static string Summary() =>
        $"stateRaised={StateRaised} viewRaised={ViewRaised} stateShown={StateShown} viewShown={ViewShown} fullUi={FullUi} viewUi={ViewUi} " +
        $"requery={Requery} relabel={Relabel} thumbScroll={ThumbScroll} relayout={Relayout} layoutForced={LayoutForced} " +
        $"pagePaint={PagePaint} markPaint={MarkPaint} commentFilter={CommentFilter} relayoutMs={RelayoutMs:0.0} (longest {RelayoutMaxMs:0.0}) editorLayoutMs={EditorLayoutMs:0.0} (longest {EditorLayoutMaxMs:0.0})";

    public static void Reset()
    {
        StateRaised = ViewRaised = StateShown = ViewShown = FullUi = ViewUi = Requery = Relabel = ThumbScroll = Relayout =
            LayoutForced = PagePaint = MarkPaint = CommentFilter = 0;
        RelayoutMs = RelayoutMaxMs = EditorLayoutMs = EditorLayoutMaxMs = 0;
    }
}
