using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class TwoPhaseCommitTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public TwoPhaseCommitTests(TestDirectoryFixture fixture, ITestOutputHelper output)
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

    [Fact(DisplayName = "Two-phase: PrepareCommit then Commit publishes data")]
    public void PrepareCommit_ThenCommit_PublishesData()
    {
        var dir = new MMapDirectory(SubDir("twophase_pub"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        writer.AddDocument(CreateDoc("body", "hello world"));
        writer.PrepareCommit();

        // Verify .pending file exists.
        var pendingFiles = System.IO.Directory.GetFiles(SubDir("twophase_pub"), "segments_*.pending");
        Assert.NotEmpty(pendingFiles);

        // Verify no segments_N file published yet (generation should be 0, no file).
        var segFiles = System.IO.Directory.GetFiles(SubDir("twophase_pub"), "segments_*")
            .Where(f => !f.EndsWith(".pending", StringComparison.Ordinal)).ToArray();
        Assert.Empty(segFiles);

        writer.Commit();

        // After Commit, .pending should be gone and segments_N should exist.
        pendingFiles = System.IO.Directory.GetFiles(SubDir("twophase_pub"), "segments_*.pending");
        Assert.Empty(pendingFiles);

        segFiles = System.IO.Directory.GetFiles(SubDir("twophase_pub"), "segments_*")
            .Where(f => !f.EndsWith(".pending", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(segFiles);
        Assert.Empty(DirtyFileTracker.Snapshot(SubDir("twophase_pub"),
            static fileName => fileName.StartsWith("segments_", StringComparison.Ordinal)));

        AssertHolds(dir, "hello", "world");
    }

    [Fact(DisplayName = "Two-phase: PrepareCommit then Rollback discards data")]
    public void PrepareCommit_ThenRollback_DiscardsData()
    {
        var dir = new MMapDirectory(SubDir("twophase_rollback"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 3 });

        writer.AddDocument(CreateDoc("body", "ephemeral data 1"));
        writer.AddDocument(CreateDoc("body", "ephemeral data 2"));
        writer.AddDocument(CreateDoc("body", "ephemeral data 3"));
        writer.PrepareCommit();
        writer.Rollback();

        // .pending should be deleted.
        var pendingFiles = System.IO.Directory.GetFiles(SubDir("twophase_rollback"), "segments_*.pending");
        Assert.Empty(pendingFiles);

        // No segments_N should exist either.
        var segNFiles = System.IO.Directory.GetFiles(SubDir("twophase_rollback"), "segments_*")
            .Where(f => !f.EndsWith(".pending", StringComparison.Ordinal)).ToArray();
        Assert.Empty(segNFiles);

        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(0, searcher.Search(new MatchAllDocsQuery(), 1, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Two-phase: Rollback before PrepareCommit is a no-op")]
    public void Rollback_WithoutPrepareCommit_IsNoOp()
    {
        var dir = new MMapDirectory(SubDir("twophase_noprep_rollback"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        writer.AddDocument(CreateDoc("body", "test"));
        writer.Rollback(); // no prepare — should not throw

        // Normal Commit should still work.
        writer.Commit();
        var segFiles = System.IO.Directory.GetFiles(SubDir("twophase_noprep_rollback"), "segments_*")
            .Where(f => !f.EndsWith(".pending", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(segFiles);
        AssertHolds(dir, "test");
    }

    [Fact(DisplayName = "Two-phase: Commit without PrepareCommit still works (backward compat)")]
    public void Commit_WithoutPrepare_WorksNormally()
    {
        var dir = new MMapDirectory(SubDir("twophase_normal"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        writer.AddDocument(CreateDoc("body", "normal commit"));
        writer.Commit();

        var segFiles = System.IO.Directory.GetFiles(SubDir("twophase_normal"), "segments_*")
            .Where(f => !f.EndsWith(".pending", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(segFiles);
        AssertHolds(dir, "normal", "commit");
    }

    [Fact(DisplayName = "Two-phase: Closing the writer after PrepareCommit abandons the batch")]
    public void DisposeAfterPrepareCommit_AbandonsTheBatch()
    {
        var subDir = SubDir("twophase_dispose_prepared");
        using (var writer = new IndexWriter(new MMapDirectory(subDir), new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("body", "kept"));
            writer.Commit();
            writer.AddDocument(CreateDoc("body", "staged"));
            writer.PrepareCommit();
        }

        Assert.Empty(System.IO.Directory.GetFiles(subDir, "segments_*.pending"));
        AssertHits(subDir, kept: 1, staged: 0);

        // The next writer must not publish it either.
        using (var writer = new IndexWriter(new MMapDirectory(subDir), new IndexWriterConfig()))
            writer.Commit();
        AssertHits(subDir, kept: 1, staged: 0);
    }

    [Fact(DisplayName = "Two-phase: A crash after PrepareCommit abandons the batch")]
    public void CrashAfterPrepareCommit_AbandonsTheBatch()
    {
        var subDir = SubDir("twophase_crash");
        var crashImage = SubDir("twophase_crash_image");
        using (var writer = new IndexWriter(new MMapDirectory(subDir), new IndexWriterConfig()))
        {
            writer.AddDocument(CreateDoc("body", "kept"));
            writer.Commit();
            writer.AddDocument(CreateDoc("body", "staged"));
            writer.PrepareCommit();

            // The files as a crash at this point leaves them: prepared, never committed or rolled back.
            foreach (var file in System.IO.Directory.GetFiles(subDir))
            {
                if (System.IO.Path.GetFileName(file) != "write.lock")
                    System.IO.File.Copy(file, System.IO.Path.Combine(crashImage, System.IO.Path.GetFileName(file)));
            }
        }

        Assert.NotEmpty(System.IO.Directory.GetFiles(crashImage, "segments_*.pending"));
        AssertHits(crashImage, kept: 1, staged: 0);

        using (var writer = new IndexWriter(new MMapDirectory(crashImage), new IndexWriterConfig()))
        {
            Assert.False(writer.HasPreparedCommit);
            writer.Commit();
        }

        Assert.Empty(System.IO.Directory.GetFiles(crashImage, "segments_*.pending"));
        AssertHits(crashImage, kept: 1, staged: 0);
    }

    private static void AssertHits(string path, int kept, int staged)
    {
        using var searcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(new MMapDirectory(path));
        Assert.Equal(kept, searcher.Search(new Rowles.LeanCorpus.Search.Queries.TermQuery("body", "kept"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(staged, searcher.Search(new Rowles.LeanCorpus.Search.Queries.TermQuery("body", "staged"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Two-phase: Double PrepareCommit overwrites previous")]
    public void DoublePrepareCommit_OverwritesPrevious()
    {
        var path = SubDir("twophase_double");
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig());

        writer.AddDocument(CreateDoc("body", "kept"));
        writer.PrepareCommit();
        writer.AddDocument(CreateDoc("body", "staged"));
        writer.PrepareCommit();
        Assert.Single(System.IO.Directory.GetFiles(path, "segments_*.pending"));

        writer.Commit();

        Assert.Equal(1, writer.CurrentCommitGeneration);
        Assert.Empty(System.IO.Directory.GetFiles(path, "segments_*.pending"));
        AssertHits(path, kept: 1, staged: 1);
    }

    [Fact(DisplayName = "Two-phase: Preparing puts the statistics of the prepared commit on disk")]
    public void Prepare_PersistsItsOwnStatistics()
    {
        var path = SubDir("twophase_stats");
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { DurableCommits = true });
        for (int generation = 1; generation <= 3; generation++)
        {
            writer.AddDocument(CreateDoc("body", "kept"));
            writer.PrepareCommit();
            string stats = Path.GetFileName(IndexStats.GetStatsPath(path, generation));
            Assert.True(File.Exists(Path.Combine(path, stats)));
            Assert.Empty(DirtyFileTracker.Snapshot(path, name => name == stats));
            writer.Commit();
        }
    }

    /// <summary>
    /// Everything that follows publication (removing old commits and deletion files, merging, removing merged
    /// segments, honouring snapshots) must be the same whether or not the commit was prepared first.
    /// </summary>
    [Theory(DisplayName = "Two-phase: Cleanup, merging and snapshots work as they do for a plain commit")]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_CleansUpAndMerges(bool prepareFirst)
    {
        const int documents = 12;
        var path = SubDir($"twophase_lifecycle_{prepareFirst}");
        var config = new IndexWriterConfig { MergePolicy = new TieredMergePolicy(3) };
        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            Add(0);
            Commit();
            var snapshot = writer.CreateSnapshot();
            for (int id = 1; id < documents; id++)
            {
                Add(id);
                if (id % 3 == 0)
                    writer.DeleteDocuments(new TermQuery("id", $"doc-{id - 1}"));
                Commit();
            }

            // The snapshot still opens the first commit, which would otherwise be gone by now.
            Assert.True(System.IO.File.Exists(System.IO.Path.Combine(path, "segments_1")));
            using (var old = new IndexSearcher(new MMapDirectory(path), snapshot.Segments))
                Assert.Equal(["doc-0"], Ids(old));

            writer.ReleaseSnapshot(snapshot);
            Add(documents);
            Commit();
            // Publishes any merge that the last commit started.
            Commit();

            string[] segments = [.. writer.CommittedSegments.Select(static segment => segment.SegmentId).Order(StringComparer.Ordinal)];
            Assert.InRange(segments.Length, 1, 6);
            Assert.Equal(segments, FileNames("*.seg").Select(static name => name[..^".seg".Length]).Order(StringComparer.Ordinal));
            Assert.Equal([$"segments_{writer.CurrentCommitGeneration}"], FileNames("segments_*"));
            Assert.All(segments, segment => Assert.InRange(FileNames(segment + "_gen_*.del").Length, 0, 1));

            void Add(int id) => writer.AddDocument(CreateDocWithId($"doc-{id}"));

            void Commit()
            {
                if (prepareFirst)
                {
                    writer.PrepareCommit();
                    Assert.True(writer.HasPreparedCommit);
                }

                writer.Commit();
                Assert.False(writer.HasPreparedCommit);
                writer.WaitForMerges(TestContext.Current.CancellationToken);
            }
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(["doc-0", "doc-1", "doc-10", "doc-11", "doc-12", "doc-3", "doc-4", "doc-6", "doc-7", "doc-9"], Ids(searcher));

        string[] FileNames(string pattern) => [.. System.IO.Directory.GetFiles(path, pattern).Select(static file => System.IO.Path.GetFileName(file))];

        static string[] Ids(IndexSearcher searcher) =>
        [
            .. searcher.Search(new MatchAllDocsQuery(), 100, TestContext.Current.CancellationToken).ScoreDocs
                .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).Order(StringComparer.Ordinal),
        ];
    }

    private static LeanDocument CreateDocWithId(string id)
    {
        var doc = CreateDoc("body", "kept");
        doc.Add(new StringField("id", id, stored: true));
        return doc;
    }

    [Fact(DisplayName = "Two-phase: HasPreparedCommit reflects state correctly")]
    public void HasPreparedCommit_ReflectsState()
    {
        var dir = new MMapDirectory(SubDir("twophase_hasprep"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        Assert.False(writer.HasPreparedCommit);

        writer.AddDocument(CreateDoc("body", "test"));
        writer.PrepareCommit();
        Assert.True(writer.HasPreparedCommit);

        writer.Commit();
        Assert.False(writer.HasPreparedCommit);
    }

    /// <summary>
    /// Verifies the writer cannot roll back or retry after a failure following the irreversible
    /// commit-file rename. This covers the same checkpoint-publication failure mode identified
    /// in LUCENE-5958 and tracked for Lucene.NET review in issue #1293.
    /// </summary>
    [Fact(DisplayName = "Two-phase: post-publication sync failure preserves published commit")]
    public void Commit_PostPublicationSyncFailure_PreservesPublishedCommitAndPoisonsWriter()
    {
        var path = SubDir("twophase-post-publication-sync-failure");
        var config = new IndexWriterConfig { DurableCommits = true };
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);

        writer.AddDocument(CreateDoc("body", "published despite sync failure"));
        writer.PrepareCommit();
        config.PreparedCommitPublicationSync = _ => throw new IOException("injected post-publication sync failure");

        Assert.Throws<IOException>(writer.Commit);

        Assert.False(writer.HasPreparedCommit);
        Assert.NotEmpty(System.IO.Directory.GetFiles(path, "segments_*")
            .Where(static file => !file.EndsWith(".pending", StringComparison.Ordinal)));
        Assert.Empty(System.IO.Directory.GetFiles(path, "segments_*.pending"));

        Assert.Throws<InvalidOperationException>(writer.Commit);
        Assert.Throws<InvalidOperationException>(writer.Rollback);
        Assert.Throws<InvalidOperationException>(
            () => writer.DeleteDocuments(new TermQuery("body", "published")));

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new MatchAllDocsQuery(), 1, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Two-phase: PrepareCommit includes pending deletions")]
    public void PrepareCommit_IncludesPendingDeletions()
    {
        var path = SubDir("twophase_del");
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { MaxBufferedDocs = 2 });

        writer.AddDocument(CreateDoc("body", "kept"));
        writer.AddDocument(CreateDoc("body", "staged"));
        writer.Commit();

        writer.DeleteDocuments(new TermQuery("body", "staged"));
        writer.PrepareCommit();
        AssertHits(path, kept: 1, staged: 1);
        writer.Commit();
        AssertHits(path, kept: 1, staged: 0);
    }

    private static LeanDocument CreateDoc(params string[] fieldPairs)
    {
        var doc = new LeanDocument();
        for (int i = 0; i < fieldPairs.Length; i += 2)
            doc.Add(new TextField(fieldPairs[i], fieldPairs[i + 1]));
        return doc;
    }

    /// <summary>A new searcher finds one document, with each of the words.</summary>
    private static void AssertHolds(MMapDirectory directory, params string[] words)
    {
        using var searcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(directory);
        Assert.Equal(1, searcher.Stats.TotalDocCount);
        foreach (string word in words)
            Assert.Equal(1, searcher.Search(new Rowles.LeanCorpus.Search.Queries.TermQuery("body", word), 10, TestContext.Current.CancellationToken).TotalHits);
    }
}
