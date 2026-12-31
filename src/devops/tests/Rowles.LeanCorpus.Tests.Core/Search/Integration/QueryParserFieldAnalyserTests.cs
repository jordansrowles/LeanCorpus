using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Wildcards, prefixes and ranges get the letters of the index from the analyser of their own field, as words do.
/// The index has one document with a text and an exact code, and one that no search here should find.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class QueryParserFieldAnalyserTests : IClassFixture<QueryParserFieldAnalyserTests.LeedsIndex>
{
    private readonly IndexSearcher _searcher;

    public QueryParserFieldAnalyserTests(LeedsIndex index) => _searcher = index.Searcher;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, IAnalyser> CodeIsExact => new() { ["code"] = new KeywordAnalyser() };

    #region Searches

    [Theory(DisplayName = "Query Parser Fields: Every kind of search finds text and exact values, whatever its capitals")]
    [InlineData("Universities")]
    [InlineData("Universit*")]
    [InlineData("UNIVERS*ties")]
    [InlineData("?niversitieS")]
    [InlineData("[Unicorn TO Unix]")]
    [InlineData("{Unicorn TO UNIX}")]
    [InlineData("[Unicorn TO *]")]
    [InlineData("Universitees~1")]
    [InlineData("\"Two Universities\"")]
    [InlineData("code:AB12")]
    [InlineData("code:AB*")]
    [InlineData("code:A?12")]
    [InlineData("code:[AB11 TO AB13]")]
    [InlineData("code:AB13~1")]
    [InlineData("code:\"AB12\"")]
    [InlineData("code:\"AB12\"~2")]
    [InlineData("+code:AB* +Universit* -title:X*")]
    [InlineData("(Nothing* OR code:AB*) AND Leed?")]
    [InlineData("Universit*^2")]
    public void EverySearch_FindsTheDocument(string search)
    {
        Assert.Equal(["one"], Find(new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = CodeIsExact }, search));
        Assert.Equal(["one"], Find(new QueryParser("body", static () => new StandardAnalyser()) { FieldAnalysers = CodeIsExact }, search));
        Assert.Equal(["one"], Find(new AnalysingQueryParser("body", new StandardAnalyser()) { FieldAnalysers = CodeIsExact }, search));
        Assert.Equal(["one"], Find(new ComplexPhraseQueryParser("body", new StandardAnalyser()) { FieldAnalysers = CodeIsExact }, search));
    }

    [Theory(DisplayName = "Query Parser Fields: An exact value is not found with other capitals, nor without naming its field")]
    [InlineData("code:ab*", true)]
    [InlineData("code:[ab11 TO ab13]", true)]
    [InlineData("code:AB*", false)]
    [InlineData("code:[AB11 TO AB13]", false)]
    public void ExactValue_KeepsItsCapitals(string search, bool named)
        => Assert.Equal([], Find(new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = named ? CodeIsExact : [] }, search));

    [Fact(DisplayName = "Query Parser Fields: Searching with a text query prepares wildcards too")]
    public void SearchOverloads_PrepareWildcards()
    {
        Assert.Equal(1, _searcher.Search("Universit*", "body", 10).TotalHits);
        Assert.Equal(1, _searcher.Search("[Unicorn TO Unix]", "body", 10, new StandardAnalyser(), Ct).TotalHits);
        Assert.Equal(1, _searcher.Search("AB*", "code", 10, new KeywordAnalyser()).TotalHits);
    }

    #endregion

    #region Text that cannot be prepared

    [Theory(DisplayName = "Query Parser Fields: Text that the analyser splits is used as typed, and refused by the strict parser")]
    [InlineData("Wi-Fi*", "Wi-Fi*")]
    // One part cannot be prepared, so none of it is.
    [InlineData("Leeds*Wi-Fi?", "Leeds*Wi-Fi?")]
    public void SplitWildcard_IsUsedAsTyped(string search, string expected)
    {
        Query query = new QueryParser("body", new StandardAnalyser()).Parse(search);

        Assert.Equal(expected, query is PrefixQuery prefix ? prefix.Prefix + "*" : Assert.IsType<WildcardQuery>(query).Pattern);
        Assert.Throws<QueryParseException>(() => new AnalysingQueryParser("body", new StandardAnalyser()).Parse(search));
    }

    [Fact(DisplayName = "Query Parser Fields: Each end of a range is prepared on its own")]
    public void SplitRangeEnd_IsUsedAsTyped()
    {
        var range = Assert.IsType<TermRangeQuery>(new QueryParser("body", new StandardAnalyser()).Parse("[2026-12-31 TO Zebra]"));

        Assert.Equal(("2026-12-31", "zebra"), (range.LowerTerm, range.UpperTerm));
        Assert.Throws<QueryParseException>(() => new AnalysingQueryParser("body", new StandardAnalyser()).Parse("[2026-12-31 TO Zebra]"));
    }

    [Fact(DisplayName = "Query Parser Fields: An analyser that cannot prepare words leaves wildcards and ranges as typed")]
    public void AnalyserWithoutNormaliser_LeavesTheText()
    {
        var parser = new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = new Dictionary<string, IAnalyser> { ["own"] = new LowercasingAnalyser() } };

        Assert.Equal(new PrefixQuery("own", "Univ"), parser.Parse("own:Univ*"));
        Assert.Equal("U?iV", Assert.IsType<WildcardQuery>(parser.Parse("own:U?iV")).Pattern);
        var range = Assert.IsType<TermRangeQuery>(parser.Parse("own:[A TO B]"));
        Assert.Equal(("A", "B"), (range.LowerTerm, range.UpperTerm));
        // Its words are analysed as ever.
        Assert.Equal(new TermQuery("own", "univ"), parser.Parse("own:Univ"));
    }

    [Theory(DisplayName = "Query Parser Fields: Escaped operators stay letters and regular expressions stay as typed")]
    [InlineData("code:A\\*B*", "A*B")]
    [InlineData("code:A\\?B*", "A?B")]
    public void EscapedOperator_IsALetter(string search, string prefix)
    {
        var parser = new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = CodeIsExact };

        Assert.Equal(prefix, Assert.IsType<PrefixQuery>(parser.Parse(search)).Prefix);
        Assert.Equal("Univ.*", Assert.IsType<RegexpQuery>(parser.Parse("/Univ.*/")).Pattern);
    }

    #endregion

    #region Setting the analysers

    [Fact(DisplayName = "Query Parser Fields: The analysers are copied, compared by exact field name and never null")]
    public void FieldAnalysers_AreCopied()
    {
        Dictionary<string, IAnalyser> given = CodeIsExact;
        var parser = new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = given };
        given.Clear();

        Assert.Equal(["code"], parser.FieldAnalysers.Keys);
        Assert.Equal(["one"], Find(parser, "code:AB*"));
        Assert.Equal("ab", Assert.IsType<PrefixQuery>(parser.Parse("Code:AB*")).Prefix);
        Assert.Empty(new QueryParser("body", new StandardAnalyser()).FieldAnalysers);
        Assert.Throws<ArgumentNullException>(() => new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = null! });
        Assert.Throws<ArgumentNullException>(() => new QueryParser("body", new StandardAnalyser()) { FieldAnalysers = new Dictionary<string, IAnalyser> { ["code"] = null! } });
    }

    [Fact(DisplayName = "Query Parser Fields: A shared parser needs analysers that can be copied, and copies one for each parse")]
    public void SharedParser_CopiesAnalysers()
    {
        var refused = Assert.Throws<ArgumentException>(() => new QueryParser("body", static () => new StandardAnalyser())
        {
            FieldAnalysers = new Dictionary<string, IAnalyser> { ["own"] = new LowercasingAnalyser() }
        });
        Assert.Contains("'own'", refused.Message, StringComparison.Ordinal);

        var original = new CountingAnalyser();
        var parser = new QueryParser("body", static () => new StandardAnalyser()) { FieldAnalysers = new Dictionary<string, IAnalyser> { ["code"] = original } };
        parser.Parse("Two* words");
        Assert.Equal(0, original.Copies);
        parser.Parse("code:A code:B* code:[C TO D]");
        Assert.Equal(1, original.Copies);
        Assert.False(original.Used);

        Parallel.For(0, 500, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, number =>
        {
            var both = Assert.IsType<BooleanQuery>(parser.Parse($"Leeds{number}* code:AB{number}*"));
            Assert.Equal([new PrefixQuery("body", $"leeds{number}"), new PrefixQuery("code", $"AB{number}")], both.Clauses.Select(clause => clause.Query));
        });
        Assert.False(original.Used);
    }

    [Fact(DisplayName = "Query Parser Fields: A derived parser is told the field of each wildcard and range")]
    public void DerivedParser_IsToldTheField()
    {
        var parser = new RecordingParser();

        parser.Parse("Univ* code:AB* code:[A TO B]");

        Assert.Equal(["body:Univ*", "code:AB*", "code:A", "code:B"], parser.Seen);
    }

    #endregion

    private string[] Find(QueryParser parser, string search)
    {
        TopDocs hits = _searcher.Search(parser.Parse(search), 10, Ct);
        return [.. hits.ScoreDocs.Select(hit => _searcher.GetStoredFields(hit.DocId)["id"][0])];
    }

    public sealed class LeedsIndex : IDisposable
    {
        private readonly TestDirectoryFixture _folder = new();
        private readonly MMapDirectory _directory;

        public LeedsIndex()
        {
            _directory = new MMapDirectory(_folder.Path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig()))
            {
                Add(writer, "one", "Two universities near Leeds", "AB12");
                Add(writer, "two", "A castle near Kent", "CD34");
                writer.Commit();
            }
            Searcher = new IndexSearcher(_directory);
        }

        internal IndexSearcher Searcher { get; }

        public void Dispose()
        {
            Searcher.Dispose();
            _directory.Dispose();
            _folder.Dispose();
        }

        private static void Add(IndexWriter writer, string id, string body, string code)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", id));
            document.Add(new TextField("body", body));
            document.Add(new StringField("code", code));
            writer.AddDocument(document);
        }
    }

    /// <summary>Lower-cases the whole text, and says nothing about preparing single words.</summary>
    private sealed class LowercasingAnalyser : IAnalyser
    {
        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink) => sink.Add(input.ToString().ToLowerInvariant(), 0, input.Length);
    }

    /// <summary>Counts its copies, and notes whether the original itself was ever used.</summary>
    private sealed class CountingAnalyser : IThreadLocalAnalyser, ITermNormaliser
    {
        private int _copies;

        internal int Copies => _copies;
        internal bool Used { get; private set; }

        public IAnalyser CreateThreadLocalAnalyser()
        {
            Interlocked.Increment(ref _copies);
            return new KeywordAnalyser();
        }

        public void Analyse(ReadOnlySpan<char> input, ISpanTokenSink sink) => Used = true;

        public bool TryNormalise(ReadOnlySpan<char> input, out string normalised)
        {
            Used = true;
            normalised = input.ToString();
            return true;
        }
    }

    private sealed class RecordingParser() : QueryParser("body", new StandardAnalyser())
    {
        internal List<string> Seen { get; } = [];

        protected override string AnalyseMultiTerm(string field, string term)
        {
            Seen.Add($"{field}:{term}");
            return base.AnalyseMultiTerm(field, term);
        }

        protected override string AnalyseRangeBound(string field, string term)
        {
            Seen.Add($"{field}:{term}");
            return base.AnalyseRangeBound(field, term);
        }
    }
}
