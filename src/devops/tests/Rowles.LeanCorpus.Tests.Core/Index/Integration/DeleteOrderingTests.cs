using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Regression coverage for #166: a delete applies only to documents admitted before it,
/// updates do not force a segment per call, and update-by-query uses query semantics.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class DeleteOrderingTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public DeleteOrderingTests(TestDirectoryFixture fixture) => _fixture = fixture;

    #region Delete then add

    [Fact(DisplayName = "Delete Ordering: Hard Delete Then Add Keeps The Added Document")]
    public void HardDeleteThenAdd_KeepsAddedDocument()
    {
        string path = NewPath("hard");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("x", "old"));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "new"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("body", "new")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("body", "old")));
    }

    [Fact(DisplayName = "Delete Ordering: Hard Delete Then Add In One Buffer Keeps The Added Document")]
    public void HardDeleteThenAdd_InOneBuffer_KeepsAddedDocument()
    {
        string path = NewPath("hard-buffered");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("x", "old"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "new"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("body", "old")));
    }

    [Fact(DisplayName = "Delete Ordering: Soft Delete Then Add Keeps The Added Document")]
    public void SoftDeleteThenAdd_KeepsAddedDocument()
    {
        string path = NewPath("soft");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            writer.AddDocument(Doc("x", "old"));
            writer.Commit();

            writer.SoftDeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "new"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("body", "old")));
    }

    [Fact(DisplayName = "Delete Ordering: Automatic Flushes Between Delete And Add Keep Later Documents")]
    public void AutomaticFlushBetweenDeleteAndAdd_KeepsLaterDocuments()
    {
        string path = NewPath("auto-flush");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.MaxBufferedDocs = 2)))
        {
            for (int i = 0; i < 5; i++)
                writer.AddDocument(Doc("x", $"before{i}"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            for (int i = 0; i < 5; i++)
                writer.AddDocument(Doc("x", $"after{i}"));
            writer.Commit();
        }

        Assert.Equal(5, CommittedCount(path, new TermQuery("id", "x")));
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(0, CommittedCount(path, new TermQuery("body", $"before{i}")));
            Assert.Equal(1, CommittedCount(path, new TermQuery("body", $"after{i}")));
        }
    }

    [Fact(DisplayName = "Delete Ordering: Repeated Delete Applies To Documents Added Between Deletes")]
    public void RepeatedDelete_AppliesToDocumentsAddedBetweenDeletes()
    {
        string path = NewPath("repeated");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("x", "first"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "second"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "third"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("body", "third")));
    }

    [Fact(DisplayName = "Delete Ordering: Index Sort Keeps Per Document Order After Permutation")]
    public void IndexSort_KeepsPerDocumentOrderAfterPermutation()
    {
        string path = NewPath("sorted");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config =>
                   config.IndexSort = new IndexSort(SortField.Numeric("rank")))))
        {
            // Falling ranks make the ascending index sort reverse admission order at flush.
            writer.AddDocument(Doc("x", "old", rank: 10));
            writer.AddDocument(Doc("y", "keep", rank: 9));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "new", rank: 1));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("body", "new")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "y")));
    }

    [Fact(DisplayName = "Delete Ordering: Background Merge Keeps Documents Added After A Pending Delete")]
    public void BackgroundMerge_KeepsDocumentsAddedAfterPendingDelete()
    {
        string path = NewPath("merge");
        var metrics = new DeleteApplicationCounter();
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(config =>
               {
                   // One segment per document, and a segment ceiling that makes admission schedule
                   // merges while the delete is still queued.
                   config.MaxBufferedDocs = 1;
                   config.MergeThrottleSegments = 3;
                   config.MergePolicy = new TieredMergePolicy { SegmentsPerTier = 2, MaxMergeAtOnce = 2 };
                   config.Metrics = metrics;
               })))
        {
            for (int i = 0; i < 4; i++)
                writer.AddDocument(Doc("x", $"before{i}"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            for (int i = 0; i < 6; i++)
                writer.AddDocument(Doc("x", $"after{i}"));
            writer.WaitForMerges();

            Assert.True(metrics.Applications > 0, "No merge resolved the queued delete before commit.");
            writer.Commit();
            writer.WaitForMerges();
            writer.Commit();
        }

        Assert.Equal(6, CommittedCount(path, new TermQuery("id", "x")));
        for (int i = 0; i < 4; i++)
            Assert.Equal(0, CommittedCount(path, new TermQuery("body", $"before{i}")));
    }

    [Fact(DisplayName = "Delete Ordering: Imported Segments Are Not Affected By Earlier Pending Deletes")]
    public void AddIndexes_NotAffectedByEarlierPendingDeletes()
    {
        string sourcePath = NewPath("import-source");
        using (var sourceDirectory = new MMapDirectory(sourcePath))
        using (var sourceWriter = new IndexWriter(sourceDirectory, Config()))
        {
            sourceWriter.AddDocument(Doc("x", "imported"));
            sourceWriter.Commit();
        }

        string path = NewPath("import-target");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("x", "local"));
            writer.DeleteDocuments(new TermQuery("id", "x"));
            using (var sourceDirectory = new MMapDirectory(sourcePath))
                writer.AddIndexes(sourceDirectory);
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "x")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("body", "imported")));
    }

    [Fact(DisplayName = "Delete Ordering: Concurrent Producers Keep Every Re-Added Document")]
    public void ConcurrentProducers_KeepEveryReAddedDocument()
    {
        const int producers = 4;
        const int perProducer = 50;
        string path = NewPath("concurrent");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config =>
               {
                   config.MaxBufferedDocs = 7;
                   config.IndexingConcurrency = producers;
               })))
        {
            for (int p = 0; p < producers; p++)
            {
                for (int i = 0; i < perProducer; i++)
                    writer.AddDocument(Doc($"p{p}-{i}", "old"));
            }

            Parallel.For(0, producers, new ParallelOptions { MaxDegreeOfParallelism = producers }, p =>
            {
                for (int i = 0; i < perProducer; i++)
                {
                    writer.DeleteDocuments(new TermQuery("id", $"p{p}-{i}"));
                    writer.AddDocument(Doc($"p{p}-{i}", "new"));
                }
            });
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("body", "old")));
        Assert.Equal(producers * perProducer, CommittedCount(path, new TermQuery("body", "new")));
    }

    #endregion

    #region Updates

    [Fact(DisplayName = "Updates: Sequential Updates Do Not Create A Segment Per Call")]
    public void SequentialUpdates_DoNotCreateSegmentPerCall()
    {
        const int updates = 50;
        string path = NewPath("updates");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config());
        for (int i = 0; i < updates; i++)
            writer.AddDocument(Doc($"d{i}", "original"));
        writer.Commit();
        int before = writer.GetNrtSegments().Count;

        for (int i = 0; i < updates; i++)
            writer.UpdateDocument("id", $"d{i}", Doc($"d{i}", "replacement"));
        writer.Commit();

        Assert.Equal(1, writer.GetNrtSegments().Count - before);
        Assert.Equal(0, CommittedCount(path, new TermQuery("body", "original")));
        Assert.Equal(updates, CommittedCount(path, new TermQuery("body", "replacement")));
    }

    [Fact(DisplayName = "Updates: Near Real Time Segments Hide The Replaced Document")]
    public void NrtSegments_HideReplacedDocument()
    {
        string path = NewPath("nrt");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config());
        writer.AddDocument(Doc("x", "old"));
        writer.Commit();

        writer.UpdateDocument("id", "x", Doc("x", "new"));

        using var searcher = new IndexSearcher(directory, writer.GetNrtSegments());
        Assert.Equal(1, searcher.Count(new TermQuery("id", "x")));
        Assert.Equal(0, searcher.Count(new TermQuery("body", "old")));
    }

    [Fact(DisplayName = "Updates: Must Clauses Replace Only Documents Matching Every Clause")]
    public void UpdateByQuery_MustClauses_ReplaceOnlyIntersection()
    {
        string path = NewPath("must");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Tagged("1", "alpha"));
            writer.AddDocument(Tagged("2", "beta"));
            writer.AddDocument(Tagged("3", "alpha beta"));
            writer.AddDocument(Tagged("4", "gamma"));
            writer.Commit();

            var both = new BooleanQuery.Builder()
                .Add(new TermQuery("tags", "alpha"), Occur.Must)
                .Add(new TermQuery("tags", "beta"), Occur.Must)
                .Build();
            writer.UpdateDocuments(both, Tagged("3r", "replacement"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "2")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "3")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "4")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "3r")));
    }

    [Fact(DisplayName = "Updates: Must Not Clauses Are Honoured")]
    public void UpdateByQuery_MustNotClauses_AreHonoured()
    {
        string path = NewPath("must-not");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Tagged("1", "alpha"));
            writer.AddDocument(Tagged("2", "alpha gamma"));
            writer.Commit();

            var query = new BooleanQuery.Builder()
                .Add(new TermQuery("tags", "alpha"), Occur.Must)
                .Add(new TermQuery("tags", "gamma"), Occur.MustNot)
                .Build();
            writer.UpdateDocuments(query, Tagged("1r", "replacement"));
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "2")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "1r")));
    }

    [Fact(DisplayName = "Updates: Non Term Queries Are Supported")]
    public void UpdateByQuery_PrefixQuery_IsSupported()
    {
        string path = NewPath("prefix");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("a1", "x"));
            writer.AddDocument(Doc("a2", "x"));
            writer.AddDocument(Doc("b1", "x"));
            writer.Commit();

            writer.UpdateDocuments(new PrefixQuery("id", "a"), Doc("c1", "x"));
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new PrefixQuery("id", "a")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "b1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "c1")));
    }

    [Fact(DisplayName = "Updates: Replacement Matching The Query Survives")]
    public void UpdateByQuery_ReplacementMatchingQuery_Survives()
    {
        string path = NewPath("self-match");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Tagged("1", "alpha"));
            writer.UpdateDocuments(new TermQuery("tags", "alpha"), Tagged("2", "alpha"));
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "2")));
    }

    #endregion

    #region Query deletes

    [Fact(DisplayName = "Query Deletes: Delete By Boolean Query Removes Only Matches")]
    public void DeleteByQuery_RemovesOnlyMatches()
    {
        string path = NewPath("delete-query");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Tagged("1", "alpha"));
            writer.AddDocument(Tagged("2", "alpha beta"));
            writer.AddDocument(Tagged("3", "beta"));

            var query = new BooleanQuery.Builder()
                .Add(new TermQuery("tags", "alpha"), Occur.Must)
                .Add(new TermQuery("tags", "beta"), Occur.Must)
                .Build();
            writer.DeleteDocuments(query);
            writer.AddDocument(Tagged("4", "alpha beta"));
            writer.Commit();
        }

        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "1")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "2")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "3")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "4")));
    }

    [Fact(DisplayName = "Query Deletes: Soft Delete By Query Hides Matches")]
    public void SoftDeleteByQuery_HidesMatches()
    {
        string path = NewPath("soft-query");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            writer.AddDocument(Doc("a1", "x"));
            writer.AddDocument(Doc("b1", "x"));
            writer.Commit();

            writer.SoftDeleteDocuments(new PrefixQuery("id", "a"));
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "a1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "b1")));
    }

    [Fact(DisplayName = "Query Deletes: Numeric Range Query Deletes Only Earlier Matches")]
    public void DeleteByRangeQuery_DeletesOnlyEarlierMatches()
    {
        string path = NewPath("range");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(Doc("low", "x", rank: 1));
            writer.AddDocument(Doc("high", "x", rank: 10));
            writer.DeleteDocuments(new RangeQuery("rank", 0, 5));
            writer.AddDocument(Doc("later", "x", rank: 2));
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "low")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "high")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "later")));
    }

    [Fact(DisplayName = "Query Deletes: Ranked Queries Are Rejected When Queued")]
    public void RankedQueries_AreRejectedWhenQueued()
    {
        string path = NewPath("ranked");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config());
        var vector = new VectorQuery("embedding", [1f, 0f], topK: 1);
        var nested = new BooleanQuery.Builder()
            .Add(new TermQuery("id", "a"), Occur.Must)
            .Add(vector, Occur.Must)
            .Build();

        Assert.Throws<NotSupportedException>(() => writer.DeleteDocuments(vector));
        Assert.Throws<NotSupportedException>(() => writer.DeleteDocuments(nested));
        Assert.Throws<NotSupportedException>(() => writer.UpdateDocuments(vector, Doc("a", "x")));

        // A rejected call queues nothing, so commits keep working.
        writer.AddDocument(Doc("a", "x"));
        writer.Commit();
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "a")));
    }

    [Fact(DisplayName = "Query Deletes: Soft Delete By Query Requires Soft Deletes")]
    public void SoftDeleteByQuery_RequiresSoftDeletes()
    {
        string path = NewPath("soft-query-disabled");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config());
        Assert.Throws<InvalidOperationException>(() => writer.SoftDeleteDocuments(new PrefixQuery("id", "a")));
    }

    #endregion

    #region Helpers

    private string NewPath(string suffix)
    {
        string path = Path.Combine(_fixture.Path, $"delete-ordering-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static IndexWriterConfig Config(Action<IndexWriterConfig>? configure = null)
    {
        var config = new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance };
        configure?.Invoke(config);
        return config;
    }

    private static int CommittedCount(string path, Query query)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return searcher.Count(query);
    }

    private static LeanDocument Doc(string id, string body, double? rank = null)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("body", body));
        if (rank is { } value)
            document.Add(new NumericField("rank", value));
        return document;
    }

    private static LeanDocument Tagged(string id, string tags)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("tags", tags));
        return document;
    }

    private sealed class DeleteApplicationCounter : IMetricsCollector
    {
        private int _applications;

        public int Applications => Volatile.Read(ref _applications);

        public void RecordSearchLatency(TimeSpan elapsed) { }
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { }
        public void RecordCommit(TimeSpan elapsed) { }

        public void RecordDeleteApplication(TimeSpan elapsed, int terms, int changedSegments)
            => Interlocked.Increment(ref _applications);

        public MetricsSnapshot GetSnapshot() => MetricsSnapshot.Empty;
    }

    #endregion
}
