using System.Globalization;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search.Highlighting;

/// <summary>What all highlighters have in common.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class SnippetTests
{
    private const string Family = "\U0001F469\u200D\U0001F469\u200D\U0001F467";

    public static TheoryData<string> Highlighters => ["text", "postings", "vectors", "hybrid"];

    [Theory(DisplayName = "Snippets: Threads That Share A Highlighter Each Get Their Own Text")]
    [MemberData(nameof(Highlighters))]
    public void SharedHighlighter_KeepsTextsApart(string kind)
    {
        var highlighter = Create(kind);
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, thread =>
        {
            string text = string.Join(' ', Enumerable.Repeat($"river{thread}", 20));
            string expected = string.Join(' ', Enumerable.Repeat($"<b>river{thread}</b>", 20));
            var vectors = Vectors(text);
            for (int i = 0; i < 3_000; i++)
                Assert.Equal(expected, highlighter.GetBestFragment(text, new TermQuery("body", $"river{thread}"), kind == "hybrid" ? null : vectors));
        });
    }

    [Theory(DisplayName = "Snippets: Words Found By A Prefix, A Pattern Or A Misspelling Are Marked")]
    [MemberData(nameof(Highlighters))]
    public void PatternQueries_MarkTheWordsTheyFind(string kind)
    {
        var highlighter = Create(kind);
        const string Text = "a castle by the canal and a cottage in castleton";
        (Query Query, string Expected)[] cases =
        [
            (new PrefixQuery("body", "castle"), "a <b>castle</b> by the canal and a cottage in <b>castleton</b>"),
            (new WildcardQuery("body", "ca*l*"), "a <b>castle</b> by the <b>canal</b> and a cottage in <b>castleton</b>"),
            (new WildcardQuery("body", "c?nal"), "a castle by the <b>canal</b> and a cottage in castleton"),
            (new FuzzyQuery("body", "cotage", 1), "a castle by the canal and a <b>cottage</b> in castleton"),
            (new BooleanQuery.Builder().Add(new PrefixQuery("body", "cast"), Occur.Must).Add(new TermQuery("body", "canal"), Occur.Should).Build(),
                "a <b>castle</b> by the <b>canal</b> and a cottage in <b>castleton</b>"),
        ];

        foreach (var (query, expected) in cases)
            Assert.Equal(expected, highlighter.GetBestFragment(Text, query, Vectors(Text)));
    }

    [Fact(DisplayName = "Snippets: A Pattern Ignores Case In Plain Text And Never Marks A Stop Word")]
    public void Patterns_InPlainText()
    {
        Assert.Equal("The <b>Thames</b>, then", new Highlighter().GetBestFragment("The Thames, then", new PrefixQuery("body", "tha")));
        Assert.Equal("the <b>theatre</b>", new Highlighter().GetBestFragment("the theatre", new PrefixQuery("body", "the")));
    }

    [Theory(DisplayName = "Snippets: No Character Is Cut In Half")]
    [MemberData(nameof(Highlighters))]
    public void Characters_AreNeverCut(string kind)
    {
        var highlighter = Create(kind);
        foreach (string character in (string[])["\U0001F600", "e\u0301", Family, "\U0001F1EC\U0001F1E7", "\r\n"])
        {
            string text = string.Concat(Enumerable.Repeat(character, 9)) + " river " + string.Concat(Enumerable.Repeat(character, 9));
            var whole = StringInfo.ParseCombiningCharacters(text).Append(text.Length).ToHashSet();
            for (int length = 0; length <= text.Length + 1; length++)
            {
                foreach (string term in (string[])["river", "absent"])
                {
                    string marked = highlighter.GetBestFragment(text, new TermQuery("body", term), Vectors(text), length);
                    string plain = marked.Replace("<b>", "", StringComparison.Ordinal).Replace("</b>", "", StringComparison.Ordinal);
                    bool cutStart = plain.StartsWith("...", StringComparison.Ordinal);
                    if (cutStart && plain != "...")
                        plain = plain[3..];
                    if (plain.EndsWith("...", StringComparison.Ordinal))
                        plain = plain[..^3];
                    Assert.True(plain.Length <= length, $"{kind} {length}");
                    if (plain.Length == 0)
                        continue;
                    int start = cutStart ? text.LastIndexOf(plain, StringComparison.Ordinal) : 0;
                    Assert.Equal(plain, text.Substring(start, plain.Length));
                    Assert.True(StringInfo.ParseCombiningCharacters(plain).Length > 0 && !char.IsLowSurrogate(plain[0]) && !char.IsHighSurrogate(plain[^1]));
                    if (!cutStart)
                        Assert.Contains(plain.Length, whole);
                }
            }
        }
    }

    [Theory(DisplayName = "Snippets: A Match Nearly As Long As The Snippet Is Still Marked")]
    [MemberData(nameof(Highlighters))]
    public void LongMatch_IsMarked(string kind)
    {
        string text = string.Concat(Enumerable.Repeat("a b c d ", 10)) + "Birmingham e f g";

        Assert.Equal("...<b>Birmingham</b>...", Create(kind).GetBestFragment(text, new TermQuery("body", "Birmingham"), Vectors(text), 10));
    }

    [Theory(DisplayName = "Snippets: A Short Piece Of A Long Text Takes Little Memory To Build")]
    [MemberData(nameof(Highlighters))]
    public void ShortPiece_TakesLittleMemory(string kind)
    {
        // The matches of a long text need memory, but the tags of all of them do not.
        const int Count = 20_000;
        string text = string.Join(' ', Enumerable.Repeat("river", Count));
        var highlighter = kind == "text" ? new Highlighter(new string('<', 100), new string('>', 100)) : Create(kind, new string('<', 100), new string('>', 100));
        var vectors = Vectors(text);
        highlighter.GetBestFragment("river", new TermQuery("body", "river"), Vectors("river"));

        long before = GC.GetAllocatedBytesForCurrentThread();
        highlighter.GetBestFragment(text, new TermQuery("body", "river"), vectors, 40);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < Count * 200, $"{allocated:N0} bytes");
    }

    [Theory(DisplayName = "Snippets: A Negative Length Is Refused")]
    [MemberData(nameof(Highlighters))]
    public void NegativeLength_IsRefused(string kind)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Create(kind).GetBestFragment("a river", new TermQuery("body", "river"), Vectors("a river"), -1));

    private static IHighlighter Create(string kind, string preTag = "<b>", string postTag = "</b>") => kind switch
    {
        "text" => new Highlighter(preTag, postTag),
        "postings" => new PostingsHighlighter(preTag, postTag),
        "vectors" => new TermVectorHighlighter(preTag, postTag),
        "hybrid" => new HybridHighlighter(preTag, postTag),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The term vectors of a text whose words are divided by white space.</summary>
    private static List<TermVectorEntry> Vectors(string text)
    {
        var words = new List<(string Term, int Start)>();
        for (int start = 0, end; start < text.Length; start = end + 1)
        {
            end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
                end++;
            if (end > start)
                words.Add((text[start..end], start));
        }

        return [.. words.Select(static (word, position) => (word.Term, word.Start, Position: position)).GroupBy(static word => word.Term)
            .Select(static group => new TermVectorEntry(group.Key, group.Count(), [.. group.Select(static word => word.Position)],
                StartOffsets: [.. group.Select(static word => word.Start)], EndOffsets: [.. group.Select(static word => word.Start + word.Term.Length)]))];
    }
}
