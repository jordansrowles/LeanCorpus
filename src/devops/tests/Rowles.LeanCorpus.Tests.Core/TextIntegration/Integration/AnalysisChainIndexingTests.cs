#pragma warning disable CS0618 // The obsolete accent filter is tested until it is removed.
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Stemmers;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.TextIntegration;

/// <summary>
/// Indexing cannot undo half a document, so a token the postings buffer refuses stops the writer. No tokeniser with any
/// two filters may produce one.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.TextIntegration)]
public sealed class AnalysisChainIndexingTests
{
    private static readonly Dictionary<string, Func<ISpanTokeniser>> s_tokenisers = new(StringComparer.Ordinal)
    {
        ["standard"] = static () => new Tokeniser(),
        ["whitespace"] = static () => new WhitespaceTokeniser(),
        ["letter"] = static () => new LetterTokeniser(),
        ["keyword"] = static () => new KeywordTokeniser(),
        ["n-gram"] = static () => new NGramTokeniser(1, 3),
        ["edge n-gram"] = static () => new EdgeNGramTokeniser(1, 4),
        ["pattern"] = static () => new PatternTokeniser(@"\w+"),
        ["path"] = static () => new PathTreeTokeniser(),
        ["cjk"] = static () => new CJKBigramTokeniser(),
        ["icu"] = static () => new IcuTokeniser(),
        ["url"] = static () => new UrlEmailTokeniser(),
        ["wiki"] = static () => new MediaWikiTokeniser(),
    };

    private static readonly Func<ISpanTokenFilter>[] s_filters =
    [
        static () => new LowercaseFilter(), static () => new StopWordFilter(), static () => new LengthFilter(2, 6),
        static () => new PorterStemmerFilter(), static () => new StemTokenFilter(new EnglishStemmer()),
        static () => new TruncateTokenFilter(2), static () => new HyphenatedWordsFilter(), static () => new CommonGramsFilter(["the", "of"]),
        static () => new TypeTokenFilter(["word"]), static () => new LimitTokenCountFilter(3), static () => new ElisionFilter(),
        static () => new MetaphoneFilter(), static () => new PhoneticAlternatesFilter(), static () => new WordDelimiterFilter(),
        static () => new PatternReplaceFilter("[aeiou]+", string.Empty), static () => new SynonymGraphFilter(Synonyms()),
        static () => new CachingTokenFilter(), static () => new KeepWordFilter(["the", "wi", "fi", "red"]),
        static () => new ShingleFilter(2, 3), static () => new KeywordMarkerFilter(["the"]), static () => new AccentFoldingFilter(),
        static () => new ClassicFilter(), static () => new DecimalDigitFilter(), static () => new FlattenGraphFilter(),
        static () => new ReverseStringFilter(), static () => new UniqueTokenFilter(),
    ];

    private static readonly string[] s_texts =
    [
        "", " ", "the", "the of the", "the red Wi-Fi of l'été", "red the red", "wi- fi -wi ---", "a/b//c/../d.txt",
        "I.B.M.'s 1,234.5 \u0663\u0664 x@y.com http://a.b/c?d=e#f", "[[link|text]] '''bold''' {{t|x}} <ref>r</ref> == h ==",
        "\u4e2d\u6587\u5b57 \u304b\u306a \ud55c\uae00 \u0e44\u0e17\u0e22", "e\u0301 \u0130I\u0131\u00df\ufb01 \ud83d\ude00\ud83d\ude00 \ud800x\udc00 a\0b", "aeiou aeiou the aeiou",
    ];

    public static TheoryData<string> Tokenisers => [.. s_tokenisers.Keys];

    [Theory(DisplayName = "Analysis Chains: No built-in tokeniser and pair of filters produces a token the index refuses")]
    [MemberData(nameof(Tokenisers))]
    public void EveryPairOfFilters_ProducesIndexableTokens(string tokeniser)
    {
        var problems = new List<string>();
        var sink = new MaterialisingTokenSink();
        foreach (var first in s_filters)
        {
            foreach (var second in s_filters)
            {
                ISpanTokenFilter[] filters = [first(), second(), new FlattenGraphFilter()];
                var analyser = new Analyser(s_tokenisers[tokeniser](), filters);
                foreach (string text in s_texts)
                {
                    sink.Reset();
                    Exception? error = Record.Exception(() => analyser.Analyse(text, sink));
                    var refused = sink.Tokens.Where(token => token.StartOffset < 0 || token.EndOffset < token.StartOffset
                        || token.EndOffset > text.Length || token.PositionIncrement < 0 || token.PositionLength != 1).Select(static token => $"[{token.Text}] {token.StartOffset}-{token.EndOffset} +{token.PositionIncrement} length {token.PositionLength}");
                    string problem = error is null ? string.Join(' ', refused) : $"{error.GetType().Name}: {error.Message}";
                    // Shingles need one word at each position, and the filter says so.
                    if (problem.Length > 0 && !problem.Contains("ShingleFilter requires one linear token", StringComparison.Ordinal))
                        problems.Add($"{filters[0].GetType().Name}, {filters[1].GetType().Name}, '{text}': {problem}");
                }
            }
        }
        Assert.True(problems.Count == 0, $"{problems.Count} problems\n{string.Join('\n', problems.Take(20))}".Replace('\0', '0'));
    }

    private static SynonymMap Synonyms()
    {
        var map = new SynonymMap();
        map.Add("red", ["dark red", "crimson"]);
        map.Add("wi fi", ["wireless"]);
        map.Add("the", ["a long one"]);
        return map;
    }
}
