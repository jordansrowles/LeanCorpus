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
[Scope(TestScope.Mutation)]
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
        Assert.Equal(["x"], MatchingIds(path, new TermQuery("body", "new")));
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
        Assert.Equal(["x"], MatchingIds(path, new TermQuery("body", "new")));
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

    [Theory(DisplayName = "Delete Ordering: Repeated Delete Applies To Documents Added Between Deletes")]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedDelete_AppliesToDocumentsAddedBetweenDeletes(bool soft)
    {
        string path = NewPath("repeated");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            Action<TermQuery> delete = soft ? writer.SoftDeleteDocuments : writer.DeleteDocuments;
            writer.AddDocument(Doc("x", "first"));
            delete(new TermQuery("id", "x"));
            writer.AddDocument(Doc("x", "second"));
            delete(new TermQuery("id", "x"));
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

    [Theory(DisplayName = "Delete Ordering: Background Merge Keeps Documents Added After A Pending Delete")]
    [InlineData("term")]
    [InlineData("prefix")]
    [InlineData("fuzzy")]
    public void BackgroundMerge_KeepsDocumentsAddedAfterPendingDelete(string kind)
    {
        string path = NewPath("merge-" + kind);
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
            writer.DeleteDocuments(kind switch
            {
                "term" => new TermQuery("id", "x"),
                "prefix" => new PrefixQuery("id", "x"),
                _ => new FuzzyQuery("id", "x", maxEdits: 1, maxExpansions: 1),
            });
            for (int i = 0; i < 6; i++)
                writer.AddDocument(Doc("x", $"after{i}"));
            writer.WaitForMerges();

            // Merges ran with the delete queued and carried each document's admission number,
            // so nothing was applied to only some segments.
            Assert.True(metrics.Merges > 0, "No background merge ran while the delete was queued.");
            Assert.Equal(0, metrics.Applications);
            writer.Commit();
            writer.WaitForMerges();
            writer.Commit();
        }

        Assert.Equal(6, CommittedCount(path, new TermQuery("id", "x")));
        for (int i = 0; i < 6; i++)
            Assert.Equal(1, CommittedCount(path, new TermQuery("body", $"after{i}")));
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
        Assert.Equal(
            Enumerable.Range(0, producers).SelectMany(static p => Enumerable.Range(0, perProducer).Select(i => $"p{p}-{i}")).Order(StringComparer.Ordinal),
            MatchingIds(path, new TermQuery("body", "new")));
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
        Assert.Equal(1, searcher.Count(new TermQuery("body", "new")));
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

    [Theory(DisplayName = "Delete Ordering: A Delete Issued After An Import Reaches The Imported Documents")]
    [InlineData("term", false)]
    [InlineData("term", true)]
    [InlineData("query", false)]
    [InlineData("query", true)]
    public void AddIndexes_ThenDelete_ReachesImportedDocuments(string kind, bool soft)
    {
        string sourcePath = NewPath("import-then-delete-source");
        using (var sourceDirectory = new MMapDirectory(sourcePath))
        using (var sourceWriter = new IndexWriter(sourceDirectory, Config()))
        {
            sourceWriter.AddDocument(Doc("x1", "imported"));
            sourceWriter.AddDocument(Doc("y1", "imported"));
            sourceWriter.Commit();
        }

        string path = NewPath("import-then-delete-target");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            writer.AddDocument(Doc("y1", "local"));
            // Leaves a delete the import must ignore, so the segment keeps its own state.
            writer.DeleteDocuments(new TermQuery("id", "y1"));
            using (var sourceDirectory = new MMapDirectory(sourcePath))
                writer.AddIndexes(sourceDirectory);

            Query target = kind == "term" ? new TermQuery("id", "x1") : new PrefixQuery("id", "x");
            if (soft)
                writer.SoftDeleteDocuments(target);
            else
                writer.DeleteDocuments(target);
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "x1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "y1")));
    }

    [Fact(DisplayName = "Query Deletes: Soft Delete By Query Keeps The Document Until Its Retention Ends")]
    public void SoftDeleteByQuery_KeepsDocumentForRetention()
    {
        using var directory = new MMapDirectory(NewPath("soft-query-retention"));
        using var writer = new IndexWriter(directory, Config(static config =>
        {
            config.SoftDeletesEnabled = true;
            config.SoftDeleteRetentionSeconds = 3600;
        }));
        writer.AddDocument(Doc("a1", "x"));
        writer.AddDocument(Doc("b1", "x"));
        writer.Commit();

        long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        writer.SoftDeleteDocuments(new PrefixQuery("id", "a"));
        writer.Commit();
        long after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        using (var reader = new SegmentReader(directory, Assert.Single(writer.CommittedSegments)))
        {
            Assert.False(reader.IsLive(0));
            Assert.True(reader.IsSoftDeleted(0, out long timestamp));
            Assert.InRange(timestamp, before, after);
            Assert.True(reader.IsLive(1));
        }

        writer.AddDocument(Doc("c1", "x"));
        writer.Commit();
        writer.ForceMerge(1);
        var merged = Assert.Single(writer.CommittedSegments);
        Assert.Equal((3, 2), (merged.DocCount, merged.LiveDocCount));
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
        Assert.Throws<NotSupportedException>(() => writer.DeleteDocuments(new MoreLikeThisQuery(0, ["body"])));
        Assert.Throws<NotSupportedException>(() => writer.DeleteDocuments(new RrfQuery().Add(new TermQuery("id", "a")).Add(new TermQuery("body", "x"))));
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

    #region Whole-index query matching

    [Theory(DisplayName = "Query Deletes: Bounded Fuzzy Expansion Selects What Search Selects Across Segments")]
    [InlineData("hard")]
    [InlineData("soft")]
    [InlineData("update")]
    [InlineData("nested")]
    public void BoundedFuzzy_SelectsWhatSearchSelects(string mode)
    {
        string path = NewPath("fuzzy-" + mode);
        var fuzzy = new FuzzyQuery("word", "cat", maxEdits: 1, maxExpansions: 1);
        Query query = mode == "nested"
            ? new BooleanQuery.Builder()
                .Add(fuzzy, Occur.Must)
                .Add(new TermQuery("body", "x"), Occur.Must)
                .Build()
            : fuzzy;

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            // Two segments: the exact term in one, a one-edit neighbour in the other.
            writer.AddDocument(Word("a", "cat"));
            writer.Commit();
            writer.AddDocument(Word("b", "bat"));
            writer.Commit();
        }

        string[] searched = MatchingIds(path, query);
        Assert.Equal(["a"], searched);

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true)))
        {
            switch (mode)
            {
                case "soft":
                    writer.SoftDeleteDocuments(query);
                    break;
                case "update":
                    writer.UpdateDocuments(query, Word("c", "dog"));
                    break;
                default:
                    writer.DeleteDocuments(query);
                    break;
            }
            writer.Commit();
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "a")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "b")));
        Assert.Equal(mode == "update" ? 1 : 0, CommittedCount(path, new TermQuery("id", "c")));
    }

    #endregion

    #region Hard and soft precedence

    [Theory(DisplayName = "Deletes: A Hard Delete Wins Over A Soft Delete Of The Same Document")]
    [InlineData("soft-then-hard")]
    [InlineData("hard-then-soft")]
    [InlineData("soft-committed-then-hard")]
    public void HardDelete_WinsOverSoftDelete(string order)
    {
        string path = NewPath("precedence-" + order);
        var config = Config(static config =>
        {
            config.SoftDeletesEnabled = true;
            config.SoftDeleteRetentionSeconds = 3600;
        });

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(Doc("a1", "x"));
            writer.AddDocument(Doc("c1", "x"));
            writer.AddDocument(Doc("b1", "x"));
            writer.Commit();

            // c1 is soft deleted only, so retention keeps it: the control for the target a1.
            writer.SoftDeleteDocuments(new TermQuery("id", "c1"));
            switch (order)
            {
                case "soft-then-hard":
                    writer.SoftDeleteDocuments(new TermQuery("id", "a1"));
                    writer.DeleteDocuments(new PrefixQuery("id", "a"));
                    break;
                case "hard-then-soft":
                    writer.DeleteDocuments(new PrefixQuery("id", "a"));
                    writer.SoftDeleteDocuments(new TermQuery("id", "a1"));
                    break;
                default:
                    // Search no longer sees a1 once its soft delete is applied, so only a term
                    // delete, which reads postings, can still promote it.
                    writer.SoftDeleteDocuments(new TermQuery("id", "a1"));
                    writer.Commit();
                    writer.DeleteDocuments(new TermQuery("id", "a1"));
                    break;
            }
            writer.Commit();

            var segment = Assert.Single(writer.CommittedSegments);
            using (var reader = new SegmentReader(directory, segment))
            {
                Assert.False(reader.IsLive(0));
                Assert.False(reader.IsSoftDeleted(0, out _));
                Assert.True(reader.IsSoftDeleted(1, out _));
                Assert.True(reader.IsLive(2));
            }

            // Retention keeps the soft-deleted control through a merge and reclaims the target.
            writer.AddDocument(Doc("d1", "x"));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
            Assert.Equal(3, Assert.Single(writer.CommittedSegments).DocCount);
        }

        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "a1")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "c1")));
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "b1")));
    }

    #endregion

    #region Rewritten ranked queries

    public static TheoryData<string> RankedTargets => new() { "vector", "more-like-this", "rrf" };

    [Theory(DisplayName = "Query Deletes: Ranked Queries Reached Through Rewrite Are Rejected")]
    [MemberData(nameof(RankedTargets))]
    public void RankedQueriesThroughRewrite_AreRejected(string target)
    {
        string path = NewPath("rewrite-" + target);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(static config => config.SoftDeletesEnabled = true));
        Query ranked = target switch
        {
            "vector" => new VectorQuery("embedding", [1f, 0f], topK: 1),
            "more-like-this" => new MoreLikeThisQuery(0, ["body"]),
            _ => new RrfQuery().Add(new TermQuery("id", "a")),
        };
        var wrapped = new RewritesTo(ranked);
        var doublyWrapped = new RewritesTo(wrapped);
        var nested = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "x"), Occur.Must)
            .Add(new RewritesTo(ranked), Occur.Must)
            .Build();

        foreach (var query in new Query[] { wrapped, doublyWrapped, nested })
        {
            Assert.Throws<NotSupportedException>(() => writer.DeleteDocuments(query));
            Assert.Throws<NotSupportedException>(() => writer.SoftDeleteDocuments(query));
            Assert.Throws<NotSupportedException>(() => writer.UpdateDocuments(query, Doc("z", "x")));
        }

        // Nothing was queued or added, and later commits still work.
        Assert.Equal(0, writer.DeleteQueue.Count);
        writer.AddDocument(Doc("a", "x"));
        writer.Commit();
        Assert.Equal(1, CommittedCount(path, new TermQuery("id", "a")));
        Assert.Equal(0, CommittedCount(path, new TermQuery("id", "z")));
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

    private static string[] MatchingIds(string path, Query query)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        int count = searcher.Count(query);
        if (count == 0)
            return [];
        return searcher.Search(query, count).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static LeanDocument Word(string id, string word)
    {
        var document = Doc(id, "x");
        document.Add(new StringField("word", word));
        return document;
    }

    private static LeanDocument Tagged(string id, string tags)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new TextField("tags", tags));
        return document;
    }

    /// <summary>A custom query that search executes as whatever it rewrites to.</summary>
    private sealed class RewritesTo(Query target) : Query
    {
        public override string Field => target.Field;
        public override Query Rewrite() => target;
        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }

    private sealed class DeleteApplicationCounter : IMetricsCollector
    {
        private int _applications;
        private int _merges;

        public int Applications => Volatile.Read(ref _applications);

        public void RecordSearchLatency(TimeSpan elapsed) { }
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public int Merges => Volatile.Read(ref _merges);

        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) => Interlocked.Increment(ref _merges);
        public void RecordCommit(TimeSpan elapsed) { }

        public void RecordDeleteApplication(TimeSpan elapsed, int terms, int changedSegments)
            => Interlocked.Increment(ref _applications);

        public MetricsSnapshot GetSnapshot() => MetricsSnapshot.Empty;
    }

    #endregion
}
