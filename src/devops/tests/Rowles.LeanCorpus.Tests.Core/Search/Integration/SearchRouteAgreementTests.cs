using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Every way to run a search has to find the same documents with the same scores: plain, parallel, cached, counted,
/// limited, streamed, paged, collected, and with facets, aggregations or grouping.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearchRouteAgreementTests : IClassFixture<SearchRouteAgreementTests.SharedIndex>
{
    private const int Segments = 4;
    private static readonly string[] Words = ["gable", "gables", "market", "marble", "nation", "national", "stone", "zebra"];

    private static readonly Dictionary<string, Func<Query>> Queries = new()
    {
        ["term"] = static () => new TermQuery("body", "gable") { Boost = 2 },
        ["absent term"] = static () => new TermQuery("body", "absent"),
        ["any of several terms"] = static () => Boolean((new TermQuery("body", "gable"), Occur.Should), (new TermQuery("body", "stone") { Boost = 3 }, Occur.Should), (new TermQuery("title", "zebra"), Occur.Should)),
        ["all of several terms"] = static () => Boolean((new TermQuery("body", "gable"), Occur.Must), (new TermQuery("body", "stone"), Occur.Must), (new TermQuery("title", "zebra"), Occur.MustNot)),
        ["mixed clauses"] = static () => Boolean((new PrefixQuery("body", "ga"), Occur.Must), (new RangeQuery("number", 2, 8), Occur.Should), (new TermQuery("title", "market"), Occur.MustNot)),
        ["phrase"] = static () => new PhraseQuery("body", "gable", "stone"),
        ["sloppy phrase"] = static () => new PhraseQuery("body", 2, "stone", "market"),
        ["several-word phrase"] = static () => new MultiPhraseQuery("body", [["gable", "gables"], ["stone", "zebra"]]),
        ["prefix"] = static () => new PrefixQuery("body", "nation"),
        ["wildcard"] = static () => new WildcardQuery("body", "*ble"),
        ["regular expression"] = static () => new RegexpQuery("body", "mar.*"),
        ["fuzzy"] = static () => new FuzzyQuery("body", "gable", 1),
        ["text range"] = static () => new TermRangeQuery("body", "gables", "nation"),
        ["number range"] = static () => new RangeQuery("number", 3, 7),
        ["whole number range"] = static () => new Int64RangeQuery("whole", 1, 3),
        ["number set"] = static () => new PointInSetQuery("number", 1, 4, 9),
        ["term set"] = static () => new TermInSetQuery("body", "gable", "zebra"),
        ["synonyms"] = static () => new SynonymQuery("body", "gable", "gables"),
        ["best field"] = static () => new DisjunctionMaxQuery(0.2f).Add(new TermQuery("title", "stone")).Add(new TermQuery("body", "stone")),
        ["constant score"] = static () => new ConstantScoreQuery(new TermQuery("body", "gable"), 4),
        ["term with a number function"] = static () => new FunctionScoreQuery(new TermQuery("body", "gable"), "number", ScoreMode.Sum),
        ["prefix with a number function"] = static () => new FunctionScoreQuery(new PrefixQuery("body", "gab"), "number", ScoreMode.Sum),
        ["combined fields"] = static () => new CombinedFieldsQuery(["title", "body"], ["stone", "market"]),
        ["everything"] = static () => new MatchAllDocsQuery(),
        ["nothing"] = static () => new MatchNoDocsQuery(),
        ["field exists"] = static () => new FieldExistsQuery("title"),
        ["spans near each other"] = static () => new SpanNearQuery([new SpanTermQuery("body", "gable"), new SpanTermQuery("body", "stone")], 3, inOrder: false),
        ["either span"] = static () => new SpanOrQuery(new SpanTermQuery("body", "zebra"), new SpanTermQuery("body", "marble")),
        ["interval"] = static () => new IntervalsQuery(new IntervalsPhraseSource("body", "market", "nation")),
        ["map box"] = static () => new GeoBoundingBoxQuery("place", -20, 40, -30, 60),
        ["map distance"] = static () => new GeoDistanceQuery("place", 10, 10, 4_000_000),
        ["parents of matching children"] = static () => new BlockJoinQuery(new TermQuery("body", "gable")) { Boost = 2 },
        ["parents of several children"] = static () => new BlockJoinQuery(new PrefixQuery("body", "gab")),
        [SimilarTo] = static () => new MoreLikeThisQuery(4, ["body"], new MoreLikeThisParameters { MinTermFreq = 1, MinDocFreq = 1 }),
        [Fused] = static () => new RrfQuery().Add(new TermQuery("body", "gable")).Add(new RangeQuery("number", 3, 7)).Add(new TermQuery("title", "zebra"))
    };

    private const string SimilarTo = "similar documents";
    private const string Fused = "combined rankings";

    private readonly SharedIndex _index;

    public SearchRouteAgreementTests(SharedIndex index) => _index = index;

    public static TheoryData<string> Names => [.. Queries.Keys];

    [Theory(DisplayName = "Search routes: Every route gives the same answer")]
    [MemberData(nameof(Names))]
    public async Task EveryRoute_GivesTheSameAnswer(string name)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        var plain = _index.Plain;
        var full = plain.Search(Queries[name](), _index.Total);
        Assert.Equal(full.TotalHits, full.ScoreDocs.Length);
        Assert.Equal(full.ScoreDocs.Length, full.ScoreDocs.Select(static hit => hit.DocId).Distinct().Count());
        Assert.Equal(name is not ("absent term" or "nothing"), full.TotalHits > 0);
        for (int i = 1; i < full.ScoreDocs.Length; i++)
        {
            var (first, second) = (full.ScoreDocs[i - 1], full.ScoreDocs[i]);
            Assert.True(first.Score > second.Score || (first.Score.CompareTo(second.Score) == 0 && first.DocId < second.DocId), $"{first} is before {second}");
        }
        var scores = full.ScoreDocs.ToDictionary(static hit => hit.DocId, static hit => hit.Score);

        foreach (var (kind, searcher) in _index.Searchers)
        {
            Assert.True(searcher.Count(Queries[name]()) == full.TotalHits, $"{kind} counted {searcher.Count(Queries[name]())} instead of {full.TotalHits}");
            var counter = (ICollector)new CountCollector();
            searcher.Search(Queries[name](), counter);
            Assert.True(counter.TotalHits == full.TotalHits, $"{kind} count collector has {counter.TotalHits} instead of {full.TotalHits}");

            // How a combined ranking scores depends on how many results each part gives, so only its full result can be compared.
            foreach (int count in name == Fused ? [_index.Total, int.MaxValue] : new[] { 0, 1, 3, 20, _index.Total, int.MaxValue })
            {
                Top($"{kind} top {count}", searcher.Search(Queries[name](), count), count);
                Top($"{kind} top {count} again", searcher.Search(Queries[name](), count), count);
                Top($"{kind} top {count} with cancellation", searcher.Search(Queries[name](), count, cancellation), count);
                Top($"{kind} top {count} with options", searcher.Search(Queries[name](), count, new SearchOptions { Timeout = TimeSpan.FromMinutes(5) }), count);
                Top($"{kind} top {count} with facets", searcher.SearchWithFacets(Queries[name](), count, "kind").Results, count);
                Top($"{kind} top {count} with aggregations", searcher.SearchWithAggregations(Queries[name](), count, new AggregationRequest("n", "number")).Results, count);
                if (count > 0)
                {
                    Top($"{kind} top {count} with a ranking profile", searcher.Search(new RankingSearchRequest(Queries[name](), count, new RankingProfile("plain", "1"))).TopDocs, count);
                    Top($"{kind} top {count} by score then document", searcher.Search(Queries[name](), count, SortField.Score, SortField.DocId), count);
                    Top($"{kind} top {count} by score", searcher.Search(Queries[name](), count, SortField.Score), count);
                    Top($"{kind} top {count} grouped by a unique field", searcher.SearchWithCollapse(Queries[name](), count, new CollapseField("id")), count);
                    var byDocument = searcher.Search(Queries[name](), count, SortField.DocId);
                    Assert.True(byDocument.ScoreDocs.Select(static hit => hit.DocId).SequenceEqual(scores.Keys.Order().Take(count)), $"{kind} top {count} by document");
                }
            }

            All($"{kind} leaf collector", Collect(new LeafCollector(), searcher), full.TotalHits);
            All($"{kind} collector", Collect(new PlainCollector(), searcher), full.TotalHits);
            All($"{kind} materialised results", searcher.Search(Queries[name](), new SearchOptions()), full.TotalHits);
            foreach (SortField[] sorts in new SortField[][] { [], [SortField.Score, SortField.DocId] })
            {
                var pages = new List<ScoreDoc>();
                var page = searcher.Search(Queries[name](), name == Fused ? _index.Total : 7).ScoreDocs.Take(7).ToArray();
                while (page.Length > 0)
                {
                    pages.AddRange(page);
                    page = searcher.SearchAfter(page[^1], Queries[name](), 7, sorts).ScoreDocs;
                }

                Top($"{kind} pages of seven", new TopDocs(full.TotalHits, [.. pages]), _index.Total);
                if (full.TotalHits > 0)
                    Assert.True(searcher.SearchAfter(full.ScoreDocs[0], Queries[name](), int.MaxValue, sorts).ScoreDocs.Length == full.TotalHits - 1, $"{kind} everything after the first");
            }

            if (name is SimilarTo or Fused)
            {
                Assert.Throws<NotSupportedException>(() => searcher.SearchStreaming(Queries[name]()).ToArray());
                continue;
            }

            foreach (int count in new[] { 1, 3, _index.Total, int.MaxValue })
            {
                ScoreDoc[] streamed = [.. searcher.SearchStreaming(Queries[name](), count)];
                Assert.True(streamed.Select(static hit => hit.DocId).Order().SequenceEqual(full.ScoreDocs.GroupBy(hit => _index.SegmentOf(hit.DocId)).SelectMany(segment => segment.Take(count)).Select(static hit => hit.DocId).Order()),
                    $"{kind} streamed {count} for each segment");
                All($"{kind} streamed {count}", streamed, streamed.Length);
            }

            // A limit that has room for every document gives everything, and one with no room gives nothing.
            All($"{kind} streamed within a limit", searcher.SearchStreaming(Queries[name](), int.MaxValue, SearchOptions.WithBudget((long)_index.Total * ScoreDoc.EstimatedBytes)), full.TotalHits);
            Assert.Empty(searcher.SearchStreaming(Queries[name](), int.MaxValue, SearchOptions.WithBudget(1)));
            All($"{kind} streamed results", searcher.Search(Queries[name](), new SearchOptions { StreamResults = true }), full.TotalHits);
            var asynchronous = new List<ScoreDoc>();
            await foreach (var hit in searcher.SearchAsync(Queries[name](), new SearchOptions(), cancellation))
                asynchronous.Add(hit);
            All($"{kind} asynchronous results", asynchronous, full.TotalHits);
        }

        ScoreDoc[] Collect(PlainCollector collector, IndexSearcher searcher)
        {
            searcher.Search(Queries[name](), collector);
            return [.. collector.Hits];
        }

        void Top(string route, TopDocs results, int count)
        {
            Assert.True(results.TotalHits == full.TotalHits, $"{route} counted {results.TotalHits} instead of {full.TotalHits}");
            Assert.False(results.IsPartial, route);
            All(route, results.ScoreDocs, Math.Min(count, full.TotalHits));
            for (int i = 0; i < results.ScoreDocs.Length; i++)
                Assert.True(Near(results.ScoreDocs[i].Score, full.ScoreDocs[i].Score), $"{route} has {results.ScoreDocs[i]} at {i} instead of {full.ScoreDocs[i]}");
        }

        void All(string route, IEnumerable<ScoreDoc> hits, int expected)
        {
            ScoreDoc[] found = [.. hits];
            Assert.True(found.Length == expected, $"{route} gave {found.Length} documents instead of {expected}");
            Assert.True(found.Select(static hit => hit.DocId).Distinct().Count() == found.Length, $"{route} repeats a document");
            Assert.All(found, hit => Assert.True(scores.TryGetValue(hit.DocId, out float score) && Near(hit.Score, score), $"{route} has {hit.DocId} with {hit.Score}"));
        }
    }

    [Theory(DisplayName = "Search routes: A boost multiplies every score")]
    [MemberData(nameof(Names))]
    public void Boost_MultipliesEveryScore(string name)
    {
        foreach (var (kind, searcher) in _index.Searchers)
        {
            var before = searcher.Search(Queries[name](), _index.Total);
            Query boosted = Queries[name]();
            boosted.Boost *= 4;
            var after = searcher.Search(boosted, _index.Total);
            Assert.True(before.ScoreDocs.Select(static hit => hit.DocId).SequenceEqual(after.ScoreDocs.Select(static hit => hit.DocId)), kind);
            Assert.All(before.ScoreDocs.Zip(after.ScoreDocs), pair => Assert.True(Near(pair.Second.Score, pair.First.Score * 4), $"{kind} {pair}"));
        }
    }

    [Fact(DisplayName = "Search routes: Asking an empty index for everything finds nothing")]
    public void EmptyIndex_HasNothing()
    {
        using var files = new TestDirectoryFixture();
        using var directory = new MMapDirectory(files.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
            writer.Commit();
        using var searcher = new IndexSearcher(directory);
        foreach (var (name, query) in Queries.Where(static pair => pair.Key != SimilarTo))
        {
            Assert.True(searcher.Count(query()) == 0, name);
            Assert.True(searcher.Search(query(), int.MaxValue, TestContext.Current.CancellationToken).TotalHits == 0, name);
            Assert.True(searcher.Search(query(), int.MaxValue, SortField.DocId).TotalHits == 0, name);
            Assert.True(searcher.Search(query(), int.MaxValue, SortField.Score, SortField.DocId).TotalHits == 0, name);
            Assert.True(searcher.Search(query(), int.MaxValue, SearchOptions.Default).TotalHits == 0, name);
            Assert.True(searcher.SearchWithFacets(query(), int.MaxValue, "kind").Results.TotalHits == 0, name);
            Assert.True(searcher.SearchWithCollapse(query(), int.MaxValue, new CollapseField("id")).TotalHits == 0, name);
            Assert.Empty(searcher.SearchStreaming(query(), int.MaxValue));
        }
    }

    [Fact(DisplayName = "Search routes: Every suggestion and every similar word can be asked for")]
    public void EverySuggestion_CanBeAskedFor()
    {
        using var files = new TestDirectoryFixture();
        using var directory = new MMapDirectory(files.Path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, StoreTermVectors = true }))
        {
            for (int i = 0; i < 2; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", string.Join(' ', Enumerable.Range(0, 100).Select(static word => $"first word{word:D3}"))));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var analyser = new Rowles.LeanCorpus.Analysis.Analysers.StandardAnalyser();
        foreach (int count in new[] { 10, 70, 100, 300_000_000, int.MaxValue })
        {
            Assert.Equal(Math.Min(count, 100), searcher.SuggestNext("word", "body", count, analyser).Count);
            Assert.Equal(Math.Min(count, 100), searcher.SuggestNext("first word", "body", count, analyser).Count);
        }

        var everyWord = new MoreLikeThisParameters { MinTermFreq = 1, MinDocFreq = 1, MaxQueryTerms = int.MaxValue };
        Assert.Equal(1, Assert.Single(searcher.Search(new MoreLikeThisQuery(0, ["body"], everyWord), 5).ScoreDocs).DocId);
    }

    [Fact(DisplayName = "Search routes: Explained scores are the scores")]
    public void Explanations_MatchTheScores()
    {
        foreach (var (kind, searcher) in _index.Searchers)
        {
            foreach (string field in new[] { "title", "body" })
            {
                foreach (string word in Words)
                {
                    var query = new TermQuery(field, word) { Boost = 1.5f };
                    var scores = searcher.Search(query, _index.Total).ScoreDocs.ToDictionary(static hit => hit.DocId, static hit => hit.Score);
                    for (int document = -1; document <= _index.Total; document++)
                    {
                        var explanation = searcher.Explain(query, document);
                        Assert.True(scores.TryGetValue(document, out float score) ? explanation is not null && Near(explanation.Score, score) : explanation is null, $"{kind} {field} {word} document {document}");
                    }
                }
            }
        }
    }

    private static bool Near(float a, float b) => Math.Abs(a - b) <= 1e-5f * Math.Max(1, Math.Abs(b));

    private static BooleanQuery Boolean(params (Query Query, Occur Occur)[] clauses)
    {
        var builder = new BooleanQuery.Builder();
        foreach (var (query, occur) in clauses)
            builder.Add(query, occur);
        return builder.Build();
    }

    private class PlainCollector : ICollector
    {
        public List<ScoreDoc> Hits { get; } = [];
        public int TotalHits => Hits.Count;
        public virtual void Collect(int docId, float score) => Hits.Add(new ScoreDoc(docId, score));
    }

    /// <summary>Also requires each document to belong to the segment and scorer that were announced.</summary>
    private sealed class LeafCollector : PlainCollector, ILeafCollector
    {
        private int _ordinal = -1;
        private int _from;
        private int _to;
        private Scorer? _scorer;

        public void SetSegment(int ordinal, int docBase, int maxDoc)
        {
            Assert.Equal(_ordinal + 1, ordinal);
            Assert.Equal(_to, docBase);
            (_ordinal, _from, _to) = (ordinal, docBase, docBase + maxDoc);
        }

        public void SetScorer(Scorer scorer) => _scorer = scorer;

        public override void Collect(int docId, float score)
        {
            Assert.InRange(docId, _from, _to - 1);
            Assert.Equal(docId, _scorer!.DocId);
            Assert.Equal(score, _scorer.Score());
            base.Collect(docId, score);
        }
    }

    public sealed class SharedIndex : IDisposable
    {
        private readonly TestDirectoryFixture _fixture = new();
        private readonly MMapDirectory _directory;
        private readonly int[] _segmentStarts = new int[Segments];

        public SharedIndex()
        {
            var random = new Random(31); // NOSONAR: S2245, repeatable test documents.
            string path = Path.Combine(_fixture.Path, "routes");
            Directory.CreateDirectory(path);
            _directory = new MMapDirectory(path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance, StoreTermVectors = true }))
            {
                for (int segment = 0; segment < Segments; segment++)
                {
                    _segmentStarts[segment] = Total;
                    for (int i = 0; i < 12 + segment * 3; i++)
                        writer.AddDocument(Create(random, "single"));
                    for (int i = 0; i < 5; i++)
                        writer.AddDocumentBlock([Create(random, "child"), Create(random, "child"), Create(random, "parent")]);
                    writer.Commit();
                }

                // Document 4 is the one that similar documents are looked for.
                for (int id = 0; id < Total; id++)
                {
                    if (id % 6 == 2)
                        writer.DeleteDocuments(new TermQuery("id", id.ToString(CultureInfo.InvariantCulture)));
                }
                writer.Commit();
            }

            Plain = Open(static _ => { });
            Searchers =
            [
                ("Plain", Plain),
                ("Parallel", Open(static config => { config.ParallelSearch = true; config.MaxConcurrency = 3; })),
                ("Cached", Open(static config => config.EnableQueryCache = true)),
                ("Skipping", Open(static config => config.EnableBlockMaxWand = true))
            ];
        }

        internal int Total { get; private set; }
        internal IndexSearcher Plain { get; }
        internal List<(string Kind, IndexSearcher Searcher)> Searchers { get; }

        internal int SegmentOf(int document) => Array.FindLastIndex(_segmentStarts, start => start <= document);

        public void Dispose()
        {
            foreach (var (_, searcher) in Searchers)
                searcher.Dispose();
            _directory.Dispose();
            _fixture.Dispose();
        }

        private IndexSearcher Open(Action<IndexSearcherConfig> configure)
        {
            var config = new IndexSearcherConfig { ParallelSearch = false };
            configure(config);
            var searcher = new IndexSearcher(_directory, config);
            Assert.Equal(Segments, searcher.GetSegmentReaders().Count);
            return searcher;
        }

        private LeanDocument Create(Random random, string kind)
        {
            string Text(int length) => string.Join(' ', Enumerable.Range(0, length).Select(_ => Words[random.Next(Words.Length)]));
            var document = new LeanDocument();
            document.Add(new StringField("id", Total++.ToString(CultureInfo.InvariantCulture)));
            document.Add(new StringField("kind", kind));
            document.Add(new TextField("body", Text(random.Next(3, 16)), stored: true));
            if (random.Next(3) != 0)
                document.Add(new TextField("title", Text(2)));
            document.Add(new NumericField("number", random.Next(0, 10)));
            document.Add(new Int64Field("whole", random.Next(0, 5)));
            document.Add(new GeoPointField("place", random.Next(-60, 60), random.Next(-90, 90)));
            return document;
        }
    }
}
