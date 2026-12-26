using System.Globalization;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>A query is run as it is written, and never answered with the cached result of another.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class QueryRewriteIdentityTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    #region Cached results

    [Theory(DisplayName = "Query identity: Ignoring case inside a pattern keeps cultures apart")]
    [InlineData("(?i)I")]
    [InlineData("(?i:I)")]
    [InlineData("(?mi-s)I")]
    public void IgnoringCaseInsideAPattern_KeepsCulturesApart(string pattern)
    {
        using var searcher = Open(["i"], ["ı"]);
        Assert.Equal([0], Search(searcher, InCulture("en-GB", () => new RegexpQuery("f", pattern))));
        Assert.Equal([1], Search(searcher, InCulture("tr-TR", () => new RegexpQuery("f", pattern))));
        Assert.Equal([0], Search(searcher, InCulture("en-GB", () => new RegexpQuery("f", pattern))));
        Assert.Equal(new RegexpQuery("f", "London"), InCulture("tr-TR", () => new RegexpQuery("f", "London")));
    }

    [Fact(DisplayName = "Query identity: The terms of a query cannot be replaced from outside")]
    public void Terms_CannotBeReplaced()
    {
        using var searcher = Open(["leeds"], ["york"]);
        Query[] queries =
        [
            new TermsQuery("f", "leeds"u8.ToArray()), new TermInSetQuery("f", ["leeds"]), new SynonymQuery("f", ["leeds"]),
        ];
        foreach (var query in queries)
        {
            Assert.Equal([0], Search(searcher, query));
            object terms = query switch
            {
                TermsQuery bytes => bytes.Terms,
                TermInSetQuery set => set.Terms,
                _ => ((SynonymQuery)query).Terms,
            };
            Assert.IsNotType<string[]>(terms);
            Assert.IsNotType<ReadOnlyMemory<byte>[]>(terms);
        }

        // Even through memory that is not really read-only, the query stays one query: what it finds is what it says.
        var changed = new TermsQuery("f", "leeds"u8.ToArray());
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(changed.Terms[0], out var bytesOfTerm));
        "york\0"u8[..4].CopyTo(bytesOfTerm.AsSpan());
        Assert.NotEqual(new TermsQuery("f", "leeds"u8.ToArray()), changed);
        Search(searcher, changed);
        Assert.Equal([0], Search(searcher, new TermsQuery("f", "leeds"u8.ToArray())));
        Assert.Equal([1], Search(searcher, new TermsQuery("f", "york"u8.ToArray())));
        Assert.IsNotType<Dictionary<string, float>>(new CombinedFieldsQuery(["f"], ["leeds"], fieldWeights: new Dictionary<string, float> { ["f"] = 2 }).FieldWeights);
    }

    [Fact(DisplayName = "Query identity: Emptying the fuzzy matches of a segment does not empty its cache")]
    public void FuzzyMatches_AreACopy()
    {
        using var searcher = Open(["leeds"]);
        var reader = searcher.GetSegmentReaders()[0];
        for (int i = 0; i < 2; i++)
        {
            var matches = reader.GetFuzzyMatches("f\0", "leads", 1);
            Assert.Single(matches);
            matches.Clear();
        }

        Assert.Equal([0], Search(searcher, new FuzzyQuery("f", "leads", 1)));
    }

    #endregion

    #region Boosts

    [Theory(DisplayName = "Query boosts: A boost outside brackets multiplies the one inside")]
    [InlineData("(leeds^2)^3", 6f)]
    [InlineData("((leeds^2)^3)^0.5", 3f)]
    [InlineData("(\"leeds york\"^2)^3", 6f)]
    [InlineData("(leeds york^4)^3", 3f)]
    [InlineData("(leeds^=2)^3", 3f)]
    [InlineData("(leeds)^3", 3f)]
    public void OuterBoost_MultipliesTheInner(string text, float expected)
        => Assert.Equal(expected, new QueryParser("f", new StandardAnalyser()).Parse(text).Boost);

    [Fact(DisplayName = "Query boosts: Boosts whose product is too large are refused")]
    public void BoostsWithATooLargeProduct_AreRefused()
        => Assert.Throws<QueryParseException>(() => new QueryParser("f", new StandardAnalyser()).Parse("(leeds^1e30)^1e30"));

    [Fact(DisplayName = "Query boosts: Whole-number queries are equal only when their boosts are")]
    public void WholeNumberQueries_CompareBoostsExactly()
    {
        foreach (Func<Query> create in new Func<Query>[] { () => new Int64RangeQuery("n", 5, 5), () => new Int64PointInSetQuery("n", [5]) })
        {
            Query one = create(), almost = create();
            almost.Boost = MathF.BitIncrement(1f);
            Assert.NotEqual(one, almost);
            Assert.Equal(one, create());
        }
    }

    [Fact(DisplayName = "Query boosts: A boost close to one counts the same alone and in a Boolean query")]
    public void BoostCloseToOne_CountsEverywhere()
    {
        using var searcher = Open(["leeds york"]);
        const float Boost = 1.0000005f;
        Func<Query>[] queries =
        [
            () => new Int64RangeQuery("n", 0, 5), () => new Int64PointInSetQuery("n", [0]), () => new RangeQuery("d", 0, 5),
            () => new TermQuery("t", "leeds"), () => new PhraseQuery("t", "leeds", "york"),
            () => new SpanNearQuery([new SpanTermQuery("t", "leeds"), new SpanTermQuery("t", "york")], 0, true),
            () => new SpanOrQuery([new SpanTermQuery("t", "leeds"), new SpanTermQuery("t", "york")]),
        ];
        foreach (var create in queries)
        {
            var plain = create();
            var boosted = create();
            boosted.Boost = Boost;
            var first = Assert.Single(searcher.Search(plain, 1).ScoreDocs);
            float score = searcher.Search(boosted, 1).ScoreDocs[0].Score;
            Assert.True(score.Equals(first.Score * Boost), $"{plain.GetType().Name}: {first.Score:R} became {score:R}"); // NOSONAR: S1244, the scores must be exactly equal.
            Assert.Equal(score, searcher.Search(new BooleanQuery.Builder().Add(boosted, Occur.Must).Build(), 1).ScoreDocs[0].Score);
        }
    }

    #endregion

    #region Function scores

    [Fact(DisplayName = "Function score: The value source is prepared for the searcher")]
    public void ValueSource_IsPrepared()
    {
        using var searcher = Open(["leeds"], ["leeds"], ["york"]);
        foreach (Query inner in new Query[] { new TermQuery("f", "leeds"), new PrefixQuery("f", "lee") })
        {
            var source = new CountedSource();
            var query = new FunctionScoreQuery(inner, source, ScoreMode.Replace);
            Query nested = new BooleanQuery.Builder().Add(new ConstantScoreQuery(new MatchAllDocsQuery(), 0), Occur.Must).Add(query, Occur.Must).Build();
            foreach (var each in new[] { query, nested, new ConstantScoreQuery(query, 7) })
            {
                var hits = searcher.Search(each, 10);
                Assert.Equal([7f, 7f], hits.ScoreDocs.Select(static hit => hit.Score));
            }

            Assert.Equal(1, source.Prepared);
            Assert.Equal(7f, searcher.Search(new FunctionScoreQuery(inner, DoubleValuesSource.Constant(0).Add(new CountedSource()), ScoreMode.Replace), 1).ScoreDocs[0].Score);
        }
    }

    private sealed class CountedSource : DoubleValuesSource
    {
        internal int Prepared;

        public override bool NeedsScores => false;

        public override DoubleValuesSource Rewrite(IndexSearcher searcher)
        {
            Interlocked.Increment(ref Prepared);
            return Constant(7);
        }

        public override bool TryGetValue(IndexSearcher searcher, int docId, double score, out double value)
            => throw new InvalidOperationException("The source was not prepared.");
    }

    #endregion

    #region Helpers

    private IndexSearcher Open(params string[][] segments)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            foreach (string[] values in segments)
            {
                foreach (string value in values)
                {
                    var document = new LeanDocument();
                    document.Add(new StringField("f", value));
                    document.Add(new TextField("t", value));
                    document.Add(new Int64Field("n", 0));
                    document.Add(new NumericField("d", 0));
                    writer.AddDocument(document);
                }

                writer.Commit();
            }
        }

        return new IndexSearcher(directory, new IndexSearcherConfig { EnableQueryCache = true });
    }

    private static int[] Search(IndexSearcher searcher, Query query)
        => [.. searcher.Search(query, 10).ScoreDocs.Select(static hit => hit.DocId).Order()];

    private static T InCulture<T>(string name, Func<T> create)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(name);
            return create();
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    #endregion
}
