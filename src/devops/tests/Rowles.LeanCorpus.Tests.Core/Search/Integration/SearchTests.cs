using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for Search.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearchTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public SearchTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "Term Query: Exact Match Returns Correct Doc IDs")]
    public void TermQuery_ExactMatch_ReturnsCorrectDocIds()
    {
        var dir = new MMapDirectory(SubDir("term_exact"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", i == 2 || i == 4 ? "corpus rocks" : "other text"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "corpus"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.TotalHits);
        var docIds = results.ScoreDocs.Select(sd => sd.DocId).OrderBy(id => id).ToArray();
        Assert.Equal(new[] { 2, 4 }, docIds);
    }

    [Fact(DisplayName = "Term Query: No Match Returns Empty Results")]
    public void TermQuery_NoMatch_ReturnsEmptyResults()
    {
        var dir = new MMapDirectory(SubDir("term_nomatch"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "some existing content"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "nonexistent"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(0, results.TotalHits);
    }

    [Fact(DisplayName = "Boolean Query: Must And Requires Both Terms")]
    public void BooleanQuery_MustAnd_RequiresBothTerms()
    {
        var dir = new MMapDirectory(SubDir("bool_must"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var texts = new[] { "fast search", "fast indexing", "slow search", "fast search engine" };
        foreach (var text in texts)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", text));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "fast"), Occur.Must)
            .Add(new TermQuery("body", "search"), Occur.Must)
            .Build();
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(0, 3);
    }

    /// <param name="queryType">The queryType value for the test case.</param>
    /// <param name="pattern">The pattern value for the test case.</param>
    [Theory(DisplayName = "Boolean Query: Must Pattern Clause Matches Analysed Term")]
    [InlineData("prefix", "wor")]
    [InlineData("wildcard", "wor*")]
    [InlineData("wildcard", "*or*")]
    public void BooleanQuery_MustPatternClause_MatchesAnalysedTerm(string queryType, string pattern)
    {
        var pathPattern = pattern.Replace("*", "star", StringComparison.Ordinal);
        var dir = new MMapDirectory(SubDir($"bool_must_{queryType}_{pathPattern}"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("title", "hello world"));
        doc.Add(new StringField("id", "1"));
        writer.AddDocument(doc);
        var other = new LeanDocument();
        other.Add(new TextField("title", "hello people"));
        other.Add(new StringField("id", "world"));
        writer.AddDocument(other);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        Query clause = queryType == "prefix"
            ? new PrefixQuery("title", pattern)
            : new WildcardQuery("title", pattern);
        var query = new BooleanQuery.Builder()
            .Add(clause, Occur.Must)
            .Build();
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(0);
    }

    [Fact(DisplayName = "Stored Parameter: False Indexes Without Storing Field Values")]
    public void StoredParameter_False_IndexesWithoutStoringFieldValues()
    {
        var dir = new MMapDirectory(SubDir("stored_false"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("title", "hello world", stored: false));
        doc.Add(new StringField("id", "1", stored: false));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("title", "world"), 10, TestContext.Current.CancellationToken);
        var stored = searcher.GetStoredFields(results.ScoreDocs[0].DocId);

        results.AssertDocuments(0);
        searcher.AssertFinds(new TermQuery("id", "1"), 0);
        Assert.False(stored.ContainsKey("title"));
        Assert.False(stored.ContainsKey("id"));
    }

    [Fact(DisplayName = "Stored Field: Stores Value Without Indexing")]
    public void StoredField_StoresValueWithoutIndexing()
    {
        var dir = new MMapDirectory(SubDir("stored_only"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "findable text", stored: false));
        doc.Add(new StoredField("title", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "findable"), 10, TestContext.Current.CancellationToken);
        var stored = searcher.GetStoredFields(results.ScoreDocs[0].DocId);
        var storedOnlyResults = searcher.Search(new TermQuery("title", "hello world"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(1, results.TotalHits);
        Assert.Equal("hello world", stored["title"][0]);
        Assert.Equal(0, storedOnlyResults.TotalHits);
    }

    [Fact(DisplayName = "Boolean Query: Should Or Returns Union")]
    public void BooleanQuery_ShouldOr_ReturnsUnion()
    {
        var dir = new MMapDirectory(SubDir("bool_should"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var texts = new[] { "alpha one", "beta two", "alpha beta", "beta three", "gamma four" };
        foreach (var text in texts)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", text));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "alpha"), Occur.Should)
            .Add(new TermQuery("body", "beta"), Occur.Should)
            .Build();
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(0, 1, 2, 3);
    }

    [Fact(DisplayName = "Boolean Query: Must Not Excludes Documents")]
    public void BooleanQuery_MustNot_ExcludesDocuments()
    {
        var dir = new MMapDirectory(SubDir("bool_mustnot"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var texts = new[] { "search fast", "search slow", "search quick" };
        foreach (var text in texts)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", text));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "search"), Occur.Must)
            .Add(new TermQuery("body", "slow"), Occur.MustNot)
            .Build();
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(0, 2);
    }

    [Fact(DisplayName = "Scorer: BM25 Higher Term Frequency Ranks Higher")]
    public void Scorer_Bm25_HigherTermFrequencyRanksHigher()
    {
        var dir = new MMapDirectory(SubDir("bm25_tf"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var docA = new LeanDocument();
        docA.Add(new TextField("body", "performance is good"));
        writer.AddDocument(docA);

        var docB = new LeanDocument();
        docB.Add(new TextField("body", "performance performance performance performance performance"));
        writer.AddDocument(docB);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "performance"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.TotalHits);
        // Doc B (index 1) should rank higher due to higher term frequency
        Assert.Equal(1, results.ScoreDocs[0].DocId);
    }

    [Fact(DisplayName = "Index Searcher: Parallel Segments All Segments Contribute Results")]
    public void IndexSearcher_ParallelSegments_AllSegmentsContributeResults()
    {
        var dir = new MMapDirectory(SubDir("parallel_seg"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 1 };
        using var writer = new IndexWriter(dir, config);

        var uniqueTerms = new[] { "alpha", "bravo", "charlie", "delta" };
        foreach (var term in uniqueTerms)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", term));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        foreach (var term in uniqueTerms)
        {
            var results = searcher.Search(new TermQuery("body", term), 10, TestContext.Current.CancellationToken);
            Assert.True(results.TotalHits >= 1,
                $"Expected at least 1 result for term '{term}', got {results.TotalHits}");
        }
    }

    [Fact(DisplayName = "Segment Reader: A missing norms file is refused on open")]
    public void SegmentReader_MissingNormsFile_IsRefusedOnOpen()
    {
        var dirPath = SubDir("segment_integrity");
        var dir = new MMapDirectory(dirPath);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "integrity check"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        File.Delete(System.IO.Path.Combine(dirPath, "seg_0.nrm"));

        var error = Assert.Throws<InvalidDataException>(() => new IndexSearcher(dir).Dispose());
        Assert.Contains("seg_0.nrm", error.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Range Query: Numeric Field Returns In Range Documents")]
    public void RangeQuery_NumericField_ReturnsInRangeDocuments()
    {
        var dir = new MMapDirectory(SubDir("range_numeric"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var prices = new[] { 10, 25, 50, 75, 100 };
        foreach (var price in prices)
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", price));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RangeQuery("price", 20, 60), 10, TestContext.Current.CancellationToken);
        results.AssertDocuments(1, 2);
    }

    [Fact(DisplayName = "Range Query: Exclusive Bounds Exclude Boundary Values")]
    public void RangeQuery_ExclusiveBounds_ExcludeBoundaryValues()
    {
        var dir = new MMapDirectory(SubDir("range_numeric_exclusive"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        foreach (var price in new[] { 10, 20, 30 })
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", price));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RangeQuery("price", 10, 30, includeMin: false, includeMax: false), 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(1);
    }

    [Fact(DisplayName = "Phrase Query: Ordered Terms Matches Exact Phrase")]
    public void PhraseQuery_OrderedTerms_MatchesExactPhrase()
    {
        var dir = new MMapDirectory(SubDir("phrase_exact"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc1 = new LeanDocument();
        doc1.Add(new TextField("body", "the quick brown fox"));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new TextField("body", "brown quick fox"));
        writer.AddDocument(doc2);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PhraseQuery("body", "quick", "brown"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal(0, results.ScoreDocs[0].DocId);
    }

    [Fact(DisplayName = "Index Stats: Scores do not depend on how documents are split over segments")]
    public void IndexStats_CrossSegmentScores_AreComparable()
    {
        // The word is common in the first pair of documents and rare in the others.
        string[] texts =
        [
            "relevance relevance padding", "relevance filler", "relevance topic alphabet", "extra filler text",
            "a rather longer text that has no match at all", "one more",
        ];
        var one = Search("cross_seg_scores_one", maxBufferedDocs: 100, segments: 1);
        var several = Search("cross_seg_scores", maxBufferedDocs: 2, segments: 3);

        one.AssertDocuments(0, 1, 2);
        Assert.Equal(one.ScoreDocs.Select(hit => (hit.DocId, hit.Score)), several.ScoreDocs.Select(hit => (hit.DocId, hit.Score)));

        TopDocs Search(string name, int maxBufferedDocs, int segments)
        {
            var dir = new MMapDirectory(SubDir(name));
            using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = maxBufferedDocs, MergePolicy = NoMergePolicy.Instance, IndexingConcurrency = 1 });
            foreach (string text in texts)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", text));
                writer.AddDocument(doc);
            }
            writer.Commit();
            Assert.Equal(segments, System.IO.Directory.GetFiles(SubDir(name), "*.seg").Length);

            using var searcher = new IndexSearcher(dir);
            return searcher.Search(new TermQuery("body", "relevance"), 10, TestContext.Current.CancellationToken);
        }
    }

    [Fact(DisplayName = "Vector Query: Cosine Similarity Top K Returned")]
    public void VectorQuery_CosineSimilarity_TopKReturned()
    {
        var dir = new MMapDirectory(SubDir("vector_cosine"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        // Three docs with different 4-d vectors
        float[][] vectors =
        [
            [1f, 0f, 0f, 0f],   // doc 0 — axis X
            [0f, 1f, 0f, 0f],   // doc 1 — axis Y
            [0.9f, 0.1f, 0f, 0f] // doc 2 — mostly X
        ];

        for (int i = 0; i < vectors.Length; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"doc {i}"));
            doc.Add(new VectorField("embedding", new ReadOnlyMemory<float>(vectors[i])));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var query = new VectorQuery("embedding", [1f, 0f, 0f, 0f], topK: 2);
        var results = searcher.Search(query, 10, TestContext.Current.CancellationToken);

        // Doc 0 is an exact match, doc 2 is close and doc 1 is orthogonal. The query asks for two.
        results.AssertRanking(0, 2);
    }

    [Fact(DisplayName = "Vector Query: Cosine Similarity Scores Descending")]
    public void VectorQuery_CosineSimilarity_ScoresDescending()
    {
        var dir = new MMapDirectory(SubDir("vector_scores"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc1 = new LeanDocument();
        doc1.Add(new VectorField("vec", new ReadOnlyMemory<float>([0f, 1f, 0f])));
        writer.AddDocument(doc1);

        var doc2 = new LeanDocument();
        doc2.Add(new VectorField("vec", new ReadOnlyMemory<float>([1f, 0f, 0f])));
        writer.AddDocument(doc2);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new VectorQuery("vec", [1f, 0f, 0f], topK: 10), 10, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.TotalHits);
        Assert.True(results.ScoreDocs[0].Score >= results.ScoreDocs[1].Score);
        Assert.Equal(1, results.ScoreDocs[0].DocId); // exact match
    }

    [Fact(DisplayName = "Cosine Similarity: Identical Vectors Returns One")]
    public void CosineSimilarity_IdenticalVectors_ReturnsOne()
    {
        float[] v = [1f, 2f, 3f, 4f];
        float sim = VectorQuery.CosineSimilarity(v, v);
        Assert.InRange(sim, 0.999f, 1.001f);
    }

    [Fact(DisplayName = "Cosine Similarity: Orthogonal Vectors Returns Zero")]
    public void CosineSimilarity_OrthogonalVectors_ReturnsZero()
    {
        float[] a = [1f, 0f, 0f];
        float[] b = [0f, 1f, 0f];
        float sim = VectorQuery.CosineSimilarity(a, b);
        Assert.InRange(sim, -0.001f, 0.001f);
    }

    [Fact(DisplayName = "Cosine Similarity: Empty Vectors Returns Zero")]
    public void CosineSimilarity_EmptyVectors_ReturnsZero()
    {
        Assert.Equal(0f, VectorQuery.CosineSimilarity([], []));
    }

    [Fact(DisplayName = "Index Stats: Computes Per Field Average Length")]
    public void IndexStats_ComputesPerFieldAverageLength()
    {
        var dir = new MMapDirectory(SubDir("stats_avglen"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        // Doc with 3 tokens
        var doc1 = new LeanDocument();
        doc1.Add(new TextField("body", "one two three"));
        doc1.Add(new TextField("title", "one two three four five six"));
        writer.AddDocument(doc1);

        // Doc with 1 token
        var doc2 = new LeanDocument();
        doc2.Add(new TextField("body", "single"));
        doc2.Add(new TextField("title", "one two three four"));
        writer.AddDocument(doc2);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var stats = searcher.Stats;

        Assert.Equal(2, stats.TotalDocCount);
        Assert.Equal(2, stats.LiveDocCount);
        Assert.Equal(2f, stats.GetAvgFieldLength("body"));
        Assert.Equal(5f, stats.GetAvgFieldLength("title"));
    }

    [Fact(DisplayName = "BM25: Norms Integration Shorter Doc Ranks Higher For Same Term Freq")]
    public void Bm25_NormsIntegration_ShorterDocRanksHigherForSameTermFreq()
    {
        var dir = new MMapDirectory(SubDir("bm25_norms"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        // The short one is second, so that a tie would leave it there.
        foreach (string text in new[] { "search is one of many words in this very long document body text", "search" })
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", text));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "search"), 10, TestContext.Current.CancellationToken);

        results.AssertRanking(1, 0);
        Assert.True(results.ScoreDocs[0].Score > results.ScoreDocs[1].Score);
    }

    [Fact(DisplayName = "Numeric Field: A range between the values finds those inside it")]
    public void NumericField_RangeQuery_FindsValuesInside()
    {
        var dir = new MMapDirectory(SubDir("numeric_idx"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        for (int i = 0; i < 10; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("score", i * 10));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new RangeQuery("score", 25, 55), 10, TestContext.Current.CancellationToken);

        results.AssertDocuments(3, 4, 5);
    }

    [Fact(DisplayName = "Commit: Leaves the commit file and no temporary ones")]
    public void Commit_LeavesNoTemporaryFiles()
    {
        var dirPath = SubDir("atomic_commit");
        var dir = new MMapDirectory(dirPath);
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "commit test"));
        writer.AddDocument(doc);
        writer.Commit();

        string[] files = [.. System.IO.Directory.GetFiles(dirPath).Select(file => System.IO.Path.GetFileName(file))];
        Assert.Contains("segments_1", files);
        Assert.DoesNotContain(files, static file => file.EndsWith(".tmp", StringComparison.Ordinal) || file.EndsWith(".pending", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Top Docs Collector: Returns the first page and counts every match")]
    public void TopDocsCollector_ReturnsFirstPageAndCountsAll()
    {
        var dir = new MMapDirectory(SubDir("topn_collect"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        for (int i = 0; i < 20; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", i == 13 ? "common common" : "common"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "common"), 5, TestContext.Current.CancellationToken);

        Assert.Equal(20, results.TotalHits);
        // The best one first. The others tie and stay in index order.
        results.AssertRanking(13, 0, 1, 2, 3);
    }

    [Fact(DisplayName = "Segment Merger: Below Threshold No Merge")]
    public void SegmentMerger_BelowThreshold_NoMerge()
    {
        var dir = new MMapDirectory(SubDir("merger_nomerge"));
        var merger = new SegmentMerger(dir, mergeThreshold: 20);

        var segments = new List<SegmentInfo>();
        for (int i = 0; i < 5; i++)
            segments.Add(new SegmentInfo { SegmentId = $"seg_{i}", DocCount = 1, LiveDocCount = 1, FieldNames = ["body"] });

        int ordinal = 100;
        var result = merger.MaybeMerge(segments, ref ordinal);

        Assert.Equal(5, result.Count);
    }

    [Fact(DisplayName = "Phrase Query: Multi Segment Matches Across Segments")]
    public void PhraseQuery_MultiSegment_MatchesAcrossSegments()
    {
        var dir = new MMapDirectory(SubDir("phrase_multiseg"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 3 };
        using var writer = new IndexWriter(dir, config);

        // Segment 1: Index first batch of documents
        for (int i = 0; i < 3; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("content", "the quick brown fox jumps over the lazy dog"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        // Segment 2: Index second batch of documents
        for (int i = 0; i < 3; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("content", "the quick brown fox runs in the field"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new PhraseQuery("content", "quick", "brown", "fox"), 10, TestContext.Current.CancellationToken);

        // Should match all 6 documents across both segments
        Assert.Equal(6, results.TotalHits);
    }
}
