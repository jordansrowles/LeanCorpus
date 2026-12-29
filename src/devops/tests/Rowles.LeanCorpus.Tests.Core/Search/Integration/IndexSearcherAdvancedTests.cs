using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Searcher;

/// <summary>
/// Gap-coverage tests for <see cref="IndexSearcher"/> targeting branches not yet
/// covered: Metrics property, span queries (Near, Or, Not), CollectChildDocsIntoBitArray
/// via BlockJoin with a non-TermQuery child, and ExecuteVectorQuery.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class IndexSearcherAdvancedTests : IDisposable
{
    private readonly string _dir;

    public IndexSearcherAdvancedTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_isa_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    // Metrics property

    [Fact(DisplayName = "IndexSearcher: Metrics Returns Default NullMetricsCollector")]
    public void Metrics_DefaultConfig_ReturnsNullMetricsCollector()
    {
        var dir = SubDir("metrics_default");
        using var mmap = BuildIndex(dir, "hello world");
        using var searcher = new IndexSearcher(mmap);

        var metrics = searcher.Metrics;

        Assert.IsType<NullMetricsCollector>(metrics);
    }

    [Fact(DisplayName = "IndexSearcher: Metrics Returns Custom Collector From Config")]
    public void Metrics_CustomConfig_ReturnsSameInstance()
    {
        var dir = SubDir("metrics_custom");
        using var mmap = BuildIndex(dir, "hello world");
        var custom = new DefaultMetricsCollector();
        var config = new IndexSearcherConfig { Metrics = custom };
        using var searcher = new IndexSearcher(mmap, config);

        Assert.Same(custom, searcher.Metrics);
    }

    // Span queries

    [Fact(DisplayName = "IndexSearcher: SpanNearQuery In-Order Match Returns Hit")]
    public void Search_SpanNearQuery_InOrderMatch_ReturnsHit()
    {
        using var index = SearchIndex.OfTexts("quick brown fox", "brown quick fox", "quick red brown fox");

        index.AssertFinds(new SpanNearQuery(
            [new SpanTermQuery("body", "quick"), new SpanTermQuery("body", "brown")], slop: 0, inOrder: true), 0);
    }

    [Fact(DisplayName = "IndexSearcher: SpanNearQuery Out-Of-Order Slop Match Returns Hit")]
    public void Search_SpanNearQuery_OutOfOrderSlop_ReturnsHit()
    {
        using var index = SearchIndex.OfTexts("quick brown fox", "quick one two three brown", "brown quick fox");

        index.AssertFinds(new SpanNearQuery(
            [new SpanTermQuery("body", "brown"), new SpanTermQuery("body", "quick")], slop: 2, inOrder: false), 0, 2);
    }

    [Fact(DisplayName = "IndexSearcher: SpanNearQuery No Match Returns Empty")]
    public void Search_SpanNearQuery_NoMatch_ReturnsEmpty()
    {
        using var index = SearchIndex.OfTexts("quick brown fox");
        SpanNearQuery QuickThen(string word) => new([new SpanTermQuery("body", "quick"), new SpanTermQuery("body", word)], slop: 0, inOrder: true);

        index.AssertFinds(QuickThen("brown"), 0);
        index.AssertFinds(QuickThen("fox"));
        index.AssertFinds(QuickThen("absent"));
    }

    [Fact(DisplayName = "IndexSearcher: SpanOrQuery Returns Docs Matching Any Clause")]
    public void Search_SpanOrQuery_ReturnsDocsMatchingAnyClause()
    {
        using var index = SearchIndex.OfTexts("apple pie", "banana split", "cherry cake");

        index.AssertFinds(new SpanOrQuery(new SpanTermQuery("body", "apple"), new SpanTermQuery("body", "cherry")), 0, 2);
    }

    [Fact(DisplayName = "IndexSearcher: SpanOrQuery With No Matching Clauses Returns Empty")]
    public void Search_SpanOrQuery_NoMatch_ReturnsEmpty()
    {
        var dir = SubDir("span_or_empty");
        using var mmap = BuildIndex(dir, "apple pie");
        using var searcher = new IndexSearcher(mmap);

        var query = new SpanOrQuery(
            new SpanTermQuery("body", "cherry"),
            new SpanTermQuery("body", "mango"));

        var result = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.TotalHits);
    }

    [Fact(DisplayName = "IndexSearcher: SpanNotQuery Excludes Only Overlapping Spans")]
    public void Search_SpanNotQuery_ExcludesOnlyOverlappingSpans()
    {
        using var index = SearchIndex.OfTexts("apple pie tastes great", "apple cherry cake", "apple tart tastes great pie");
        var apple = new SpanTermQuery("body", "apple");

        // Overlap rule (ADR048): "cherry" lies beside the "apple" span, not on it.
        index.AssertFinds(new SpanNotQuery(apple, new SpanTermQuery("body", "cherry")), 0, 1, 2);
        index.AssertFinds(new SpanNotQuery(apple, new SpanTermQuery("body", "apple")));

        // "pie" lies inside the span from "apple" to "great" of the first document, and after that of the last.
        var appleToGreat = new SpanNearQuery([apple, new SpanTermQuery("body", "great")], slop: 2, inOrder: true);
        index.AssertFinds(appleToGreat, 0, 2);
        index.AssertFinds(new SpanNotQuery(appleToGreat, new SpanTermQuery("body", "pie")), 2);
    }

    [Fact(DisplayName = "IndexSearcher: SpanNotQuery With No Include Matches Returns Empty")]
    public void Search_SpanNotQuery_NoIncludeMatches_ReturnsEmpty()
    {
        using var index = SearchIndex.OfTexts("cherry cake", "plain cake");
        var cherry = new SpanTermQuery("body", "cherry");

        index.AssertFinds(new SpanNotQuery(new SpanTermQuery("body", "cake"), cherry), 0, 1);
        index.AssertFinds(new SpanNotQuery(new SpanTermQuery("body", "apple"), cherry));
    }

    // CollectChildDocsIntoBitArray via BlockJoinQuery with non-TermQuery child

    [Fact(DisplayName = "IndexSearcher: BlockJoinQuery With BooleanQuery Child Finds The Parents")]
    public void Search_BlockJoinQuery_BooleanQueryChild_FindsTheParents()
    {
        var dir = SubDir("bjq_bitarray");
        using var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            for (int i = 0; i < 3; i++)
            {
                var block = new List<LeanDocument>();

                var child = new LeanDocument();
                child.Add(new TextField("body", i == 1 ? "child remark" : $"child note about topic {i}"));
                child.Add(new StringField("type", "child"));
                block.Add(child);

                var parent = new LeanDocument();
                parent.Add(new TextField("title", $"parent post {i}"));
                parent.Add(new StringField("type", "parent"));
                block.Add(parent);

                writer.AddDocumentBlock(block);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);

        var childQuery = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "child"), Occur.Must)
            .Add(new TermQuery("body", "note"), Occur.Must)
            .Build();
        var bjq = new BlockJoinQuery(childQuery);

        var result = searcher.Search(bjq, 10, TestContext.Current.CancellationToken);

        // Each block is a child and then its parent; the child of the second block is no note.
        result.AssertDocuments(1, 5);
    }

    // ExecuteVectorQuery

    [Fact(DisplayName = "IndexSearcher: VectorQuery Returns Nearest Neighbours")]
    public void Search_VectorQuery_ReturnsNearestNeighbours()
    {
        var dir = SubDir("vec_query");
        using var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { BuildHnswOnFlush = false }))
        {
            for (int i = 0; i < 5; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, 4f - i, 0f])));
                writer.AddDocument(doc);
            }
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var query = new VectorQuery("embedding", [1f, 0f, 0f], topK: 3);

        var result = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        // The last vector points the same way as the query, each one before it further away.
        Assert.Equal([4, 3, 2], result.ScoreDocs.Select(static hit => hit.DocId));
    }

    [Fact(DisplayName = "IndexSearcher: VectorQuery On Empty Index Returns Empty")]
    public void Search_VectorQuery_EmptyIndex_ReturnsEmpty()
    {
        var dir = SubDir("vec_query_empty");
        using var mmap = new MMapDirectory(dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
            writer.Commit();
        using var searcher = new IndexSearcher(mmap);

        var query = new VectorQuery("embedding", [1f, 0f, 0f], topK: 3);
        var result = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.TotalHits);
    }

    // Helpers

    private static MMapDirectory BuildIndex(string dir, params string[] bodies)
    {
        var mmap = new MMapDirectory(dir);
        using var writer = new IndexWriter(mmap, new IndexWriterConfig());
        foreach (var body in bodies)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", body));
            writer.AddDocument(doc);
        }
        writer.Commit();
        return mmap;
    }
}
