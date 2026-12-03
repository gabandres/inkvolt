using InkvoltPdf.Core;

namespace InkvoltPdf.Tests;

/// <summary>
/// What a person typed or changed in an editor (roadmap 4.1): only those words are spell checked, never the text the
/// field held when it opened.
/// </summary>
public class EditedRangesTests
{
    private sealed class WordList(params string[] words) : ISpellingDictionary
    {
        private readonly HashSet<string> _words = new(words, StringComparer.OrdinalIgnoreCase);
        public List<string> Asked { get; } = [];
        public string Language => "es-ES";
        public bool IsKnown(string word)
        {
            Asked.Add(word);
            return _words.Contains(word);
        }
        public IReadOnlyList<string> Suggest(string word) => [];
        public bool Add(string word) => _words.Add(word);
    }

    /// <summary>Each step's text in turn, as an editor tells its changes.</summary>
    private static EditedRanges Typed(params string[] texts)
    {
        var r = new EditedRanges();
        for (var i = 1; i < texts.Length; i++) r.Change(texts[i - 1], texts[i]);
        return r;
    }

    [Fact]
    public void NothingIsEditedWhenTheFieldOpens()
    {
        var r = new EditedRanges();
        Assert.True(r.IsEmpty);
        r.Change("hola mundo", "hola mundo");
        Assert.True(r.IsEmpty);
    }

    [Fact]
    public void TypingAtTheEndMarksWhatWasTyped()
    {
        var r = Typed("Hola", "Hola ", "Hola m", "Hola mu");
        Assert.Equal([(4, 7)], r.Ranges);
        Assert.Equal(7, r.TypingAt);
    }

    [Fact]
    public void TypingInTheMiddleMovesTheStretchesAfterIt()
    {
        var r = Typed("aaa bbb ccc", "aaa bbb ccc x"); // [11,13)
        r.Change("aaa bbb ccc x", "aaa yy bbb ccc x"); // "yy " at 4
        Assert.Equal([(4, 7), (14, 16)], r.Ranges);
    }

    [Fact]
    public void ADeletionLeavesItsPlaceEdited()
    {
        var r = Typed("hola mundo", "holamundo");
        Assert.Equal([(4, 4)], r.Ranges);
        Assert.Null(r.TypingAt);
    }

    [Fact]
    public void TouchingStretchesBecomeOne()
    {
        var r = Typed("ab", "abc", "abcd", "xabcd");
        Assert.Equal([(0, 1), (3, 5)], r.Ranges);
        r.Change("xabcd", "xabYcd"); // at the second's start: joins it
        Assert.Equal([(0, 1), (3, 6)], r.Ranges);
        r.Change("xabYcd", "xbYcd"); // "a" deleted, next to the first
        Assert.Equal([(0, 1), (2, 5)], r.Ranges);
        r.Change("xbYcd", "xYcd"); // "b" deleted: both meet there
        Assert.Equal([(0, 4)], r.Ranges);
    }

    [Fact]
    public void ManyStretchesStayFew()
    {
        var text = string.Concat(Enumerable.Repeat("palabra ", 500));
        var r = new EditedRanges();
        for (var i = 0; i < 300; i++)
        {
            var at = i * 13 % text.Length;
            var next = text.Insert(at, "z");
            r.Change(text, next);
            text = next;
        }
        Assert.True(r.Ranges.Count <= EditedRanges.MaxRanges);
        Assert.All(r.Ranges, x => Assert.True(x.Start <= x.End && x.End <= text.Length));
    }

    [Fact]
    public void OnlyTheEditedWordsAreChecked()
    {
        var words = new WordList("hola", "mundo", "esto", "es");
        var check = new SpellChecker(words);
        const string before = "Ezto ez un tezto con herores";
        var after = before + " hola mundoo";
        var r = Typed(before, after);
        var (found, complete) = check.Check(after, r.Ranges);
        Assert.True(complete);
        Assert.Equal([new Misspelling(after.Length - 6, "mundoo")], found);
        Assert.Equal(["hola", "mundoo"], words.Asked); // the field's old words never reach the dictionary
    }

    [Fact]
    public void AWordChangedInsideIsCheckedWhole()
    {
        var check = new SpellChecker(new WordList("casa", "grande"));
        var r = Typed("una caza grande", "una casza grande");
        Assert.Equal([new Misspelling(4, "casza")], check.Check("una casza grande", r.Ranges).Found);
        r.Change("una casza grande", "una casa grande"); // corrected
        Assert.Empty(check.Check("una casa grande", r.Ranges).Found);
    }

    [Fact]
    public void JoiningTwoWordsChecksTheJoinedWord()
    {
        var check = new SpellChecker(new WordList("hola", "mundo"));
        var r = Typed("hola mundo", "holamundo");
        Assert.Equal([new Misspelling(0, "holamundo")], check.Check("holamundo", r.Ranges).Found);
    }

    [Fact]
    public void LookupsStopAtTheLimitAndGoOnNextTime()
    {
        var words = new WordList("uno");
        var check = new SpellChecker(words);
        const string text = "aa bb cc dd ee";
        var r = Typed("", text);
        var (first, complete) = check.Check(text, r.Ranges, maxLookups: 2);
        Assert.False(complete);
        Assert.Equal(["aa", "bb"], first.Select(m => m.Word));
        var (all, done) = check.Check(text, r.Ranges, maxLookups: 2);
        Assert.False(done);
        Assert.Equal(4, all.Count);
        Assert.True(check.Check(text, r.Ranges, maxLookups: 2).Complete);
        Assert.Equal(5, words.Asked.Count); // each word asked once, its answer remembered
    }

    [Fact]
    public void TheWordBeingTypedIsUnderlinedOnceTheCaretLeavesIt()
    {
        var check = new SpellChecker(new WordList("hola"));
        var r = Typed("", "h", "ho", "hol", "holx");
        var found = check.Check("holx", r.Ranges).Found;
        Assert.Single(found);
        Assert.Empty(r.Underlined(found, caret: 4)); // still typing it
        Assert.Single(r.Underlined(found, caret: 0)); // the caret went elsewhere
        r.Change("holx", "holx ");
        Assert.Single(r.Underlined(check.Check("holx ", r.Ranges).Found, caret: 5)); // a space ends it
    }

    [Fact]
    public void RangesPastTheTextAreSafe()
    {
        var check = new SpellChecker(new WordList("hola"));
        Assert.Empty(check.Check("hola", [(10, 20), (-5, -1), (3, 2)]).Found);
        Assert.Empty(check.Check("", [(0, 0)]).Found);
    }
}
