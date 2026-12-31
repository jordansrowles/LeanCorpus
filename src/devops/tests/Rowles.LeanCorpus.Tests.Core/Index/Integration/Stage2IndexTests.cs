using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Tests for Stage 2 index features: deletion policy, background merge, BKD, term vectors,
/// compound file, payload support.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class Stage2IndexTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public Stage2IndexTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    #region Index Deletion Policy

    /// <summary>
    /// Verifies the Keep Latest Commit Policy: Prunes Old Commit Files scenario.
    /// </summary>
    [Fact(DisplayName = "Keep Latest Commit Policy: Prunes Old Commit Files")]
    public void KeepLatestCommitPolicy_PrunesOldCommitFiles()
    {
        var dir = new MMapDirectory(SubDir("del_policy_latest"));
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, DeletionPolicy = new KeepLatestCommitPolicy(), MaxBufferedDocs = 5 };

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < 3; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document {i}"));
                writer.AddDocument(doc);
                writer.Commit();
            }
        }

        // Only the latest segments_N file should remain
        var commitFiles = Directory.GetFiles(dir.DirectoryPath, "segments_*");
        Assert.Equal("segments_3", Path.GetFileName(Assert.Single(commitFiles)));
    }

    /// <summary>
    /// Verifies the Keep Last N Commits Policy: Keeps Specified Count scenario.
    /// </summary>
    [Fact(DisplayName = "Keep Last N Commits Policy: Keeps Specified Count")]
    public void KeepLastNCommitsPolicy_KeepsSpecifiedCount()
    {
        var dir = new MMapDirectory(SubDir("del_policy_n"));
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, DeletionPolicy = new KeepLastNCommitsPolicy(2), MaxBufferedDocs = 5 };

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < 5; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document {i}"));
                writer.AddDocument(doc);
                writer.Commit();
            }
        }

        Assert.Equal(["segments_4", "segments_5", "stats_4.json", "stats_5.json"], CommitAndStatsFiles(dir.DirectoryPath));
    }

    [Fact(DisplayName = "Keep Last N Commits Policy: A held snapshot keeps its commit and statistics, and other files stay")]
    public void KeepLastNCommitsPolicy_KeepsTheCommitOfAHeldSnapshot()
    {
        using var dir = new MMapDirectory(SubDir("del_policy_n_snapshot"));
        string[] others = ["segments_old", "stats_notes.json"];
        foreach (string name in others)
            File.WriteAllText(Path.Combine(dir.DirectoryPath, name), "not a commit");
        using var writer = new IndexWriter(dir, new IndexWriterConfig { DeletionPolicy = new KeepLastNCommitsPolicy(1), MergePolicy = NoMergePolicy.Instance });

        CommitOne("first");
        var snapshot = writer.CreateSnapshot();
        CommitOne("second");
        CommitOne("third");
        // Every commit still names the segment of the snapshot.
        Assert.Equal(["segments_1", "segments_2", "segments_3", "segments_old", "stats_1.json", "stats_2.json", "stats_3.json", "stats_notes.json"],
            CommitAndStatsFiles(dir.DirectoryPath));

        writer.ReleaseSnapshot(snapshot);
        CommitOne("fourth");
        Assert.Equal(["segments_4", "segments_old", "stats_4.json", "stats_notes.json"], CommitAndStatsFiles(dir.DirectoryPath));

        void CommitOne(string body)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", body));
            writer.AddDocument(doc);
            writer.Commit();
        }
    }

    [Fact(DisplayName = "Keep Last N Commits Policy: At least one commit must be kept")]
    public void KeepLastNCommitsPolicy_RejectsZero()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new KeepLastNCommitsPolicy(0));

    private static string[] CommitAndStatsFiles(string path)
        => [.. Directory.GetFiles(path).Select(static file => Path.GetFileName(file))
            .Where(static name => name.StartsWith("segments_", StringComparison.Ordinal) || name.StartsWith("stats_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    #endregion

    #region Background Merge

    /// <summary>
    /// Verifies the Background Merge: Commit Returns Immediately Merge Runs In Background scenario.
    /// </summary>
    [Fact(DisplayName = "Background Merge: Commit Returns Immediately Merge Runs In Background")]
    public async Task BackgroundMerge_CommitReturnsImmediately_MergeRunsInBackground()
    {
        var dir = new MMapDirectory(SubDir("bg_merge"));
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MaxBufferedDocs = 2, UseCompoundFile = true };

        using (var writer = new IndexWriter(dir, config))
        {
            using var mayMerge = new ManualResetEventSlim();
            using var hooks = new WriterTestHooks(writer)
            {
                MergeStarting = () => mayMerge.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken),
            };

            // Create multiple small segments to trigger merge
            for (int i = 0; i < 20; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new TextField("body", $"document number {i} with some text"));
                writer.AddDocument(doc);
                if (i % 2 == 1) writer.Commit();
            }

            var merge = writer.MergeTask;
            Assert.NotNull(merge);

            // Every commit came back while the merge was still waiting.
            Assert.False(merge.IsCompleted);
            mayMerge.Set();
            await merge;
            writer.Commit();
            // Dispose waits for any in-progress background merge to complete.
        }

        // Should be searchable after merge completes
        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "document"), 100, TestContext.Current.CancellationToken);
        results.AssertDocuments([.. Enumerable.Range(0, 20)]);
        Assert.True(searcher.GetSegmentReaders().Count < 10, "Ten commits of two documents each were merged.");
        Assert.NotEmpty(Directory.GetFiles(dir.DirectoryPath, "*.cfs"));
    }

    #endregion

    #region BKD Tree

    /// <summary>
    /// Verifies the BKD Tree: Write And Read Range Query scenario.
    /// </summary>
    [Fact(DisplayName = "BKD Tree: Write And Read Range Query")]
    public void BKDTree_WriteAndRead_RangeQuery()
    {
        var path = Path.Combine(SubDir("bkd_rw"), "test.bkd");
        var fieldPoints = new Dictionary<string, List<(double Value, int DocId)>>
        {
            ["price"] = [(10.0, 0), (20.0, 1), (30.0, 2), (40.0, 3), (50.0, 4)]
        };
        BKDWriter.Write(path, fieldPoints);

        using var reader = BKDReader.Open(path);
        var results = reader.RangeQuery("price", 15.0, 35.0);
        Assert.Equal([1, 2], results.Select(static point => point.DocId).Order());

        // Both ends belong to the range.
        Assert.Equal([1, 2, 3], reader.RangeQuery("price", 20.0, 40.0).Select(static point => point.DocId).Order());
        Assert.Empty(reader.RangeQuery("price", 20.5, 29.5));
    }

    /// <summary>
    /// Verifies the BKD Tree: Empty Range Returns No Results scenario.
    /// </summary>
    [Fact(DisplayName = "BKD Tree: Empty Range Returns No Results")]
    public void BKDTree_EmptyRange_ReturnsNoResults()
    {
        var path = Path.Combine(SubDir("bkd_empty"), "test.bkd");
        var fieldPoints = new Dictionary<string, List<(double Value, int DocId)>>
        {
            ["price"] = [(10.0, 0), (20.0, 1)]
        };
        BKDWriter.Write(path, fieldPoints);

        using var reader = BKDReader.Open(path);
        var results = reader.RangeQuery("price", 100.0, 200.0);
        Assert.Empty(results);
    }

    /// <summary>
    /// Verifies the BKD Tree: Missing Field Returns Empty scenario.
    /// </summary>
    [Fact(DisplayName = "BKD Tree: Missing Field Returns Empty")]
    public void BKDTree_MissingField_ReturnsEmpty()
    {
        var path = Path.Combine(SubDir("bkd_missing"), "test.bkd");
        var fieldPoints = new Dictionary<string, List<(double Value, int DocId)>>
        {
            ["price"] = [(10.0, 0)]
        };
        BKDWriter.Write(path, fieldPoints);

        using var reader = BKDReader.Open(path);
        var results = reader.RangeQuery("nonexistent", 0.0, 100.0);
        Assert.Empty(results);
    }

    #endregion

    #region Term Vectors

    /// <summary>
    /// Verifies the Term Vectors: Write And Read Round Trips scenario.
    /// </summary>
    [Fact(DisplayName = "Term Vectors: Write And Read Round Trips")]
    public void TermVectors_WriteAndRead_RoundTrips()
    {
        var sub = SubDir("tv_rw");
        var tvdPath = Path.Combine(sub, "test.tvd");
        var tvxPath = Path.Combine(sub, "test.tvx");

        var docs = new Dictionary<string, List<TermVectorEntry>>[]
        {
            new(StringComparer.Ordinal)
            {
                ["body"] = [new TermVectorEntry("hello", 2, [0, 5]), new TermVectorEntry("world", 1, [3])]
            },
            new(StringComparer.Ordinal)
            {
                ["body"] = [new TermVectorEntry("foo", 1, [0])]
            }
        };

        TermVectorsWriter.Write(tvdPath, tvxPath, docs);
        using var reader = TermVectorsReader.Open(tvdPath, tvxPath);

        var tv0 = reader.GetTermVector(0);
        Assert.Equal(["body"], tv0.Keys);
        Assert.Equal(["hello 2: 0,5", "world 1: 3"], tv0["body"].Select(Describe).Order(StringComparer.Ordinal));

        var tv1 = reader.GetTermVector(1);
        Assert.Equal(["body"], tv1.Keys);
        Assert.Equal(["foo 1: 0"], tv1["body"].Select(Describe));

        static string Describe(TermVectorEntry entry) => $"{entry.Term} {entry.Freq}: {string.Join(',', entry.Positions)}";
    }

    /// <summary>
    /// Verifies the Term Vectors: Get Term Vector By Field Returns Correct Field scenario.
    /// </summary>
    [Fact(DisplayName = "Term Vectors: Get Term Vector By Field Returns Correct Field")]
    public void TermVectors_GetTermVectorByField_ReturnsCorrectField()
    {
        var sub = SubDir("tv_field");
        var tvdPath = Path.Combine(sub, "test.tvd");
        var tvxPath = Path.Combine(sub, "test.tvx");

        var docs = new Dictionary<string, List<TermVectorEntry>>[]
        {
            new(StringComparer.Ordinal)
            {
                ["title"] = [new TermVectorEntry("test", 1, [0])],
                ["body"] = [new TermVectorEntry("content", 1, [0])]
            }
        };

        TermVectorsWriter.Write(tvdPath, tvxPath, docs);
        using var reader = TermVectorsReader.Open(tvdPath, tvxPath);

        var titleTV = reader.GetTermVector(0, "title");
        Assert.NotNull(titleTV);
        Assert.Single(titleTV);
        Assert.Equal("test", titleTV[0].Term);

        var bodyTV = reader.GetTermVector(0, "body");
        Assert.NotNull(bodyTV);
        Assert.Equal("content", Assert.Single(bodyTV).Term);
    }

    /// <summary>
    /// Verifies the Term Vectors: Integration With Index Writer scenario.
    /// </summary>
    [Fact(DisplayName = "Term Vectors: Integration With Index Writer")]
    public void TermVectors_IntegrationWithIndexWriter()
    {
        var dir = new MMapDirectory(SubDir("tv_integration"));
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, StoreTermVectors = true };

        using (var writer = new IndexWriter(dir, config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "quick brown fox quick"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(dir);
        var vector = Assert.Single(searcher.GetSegmentReaders()).GetTermVectors(0)!;
        Assert.Equal(["body"], vector.Keys);
        Assert.Equal(
            ["brown 1: 1", "fox 1: 2", "quick 2: 0,3"],
            vector["body"].Select(static entry => $"{entry.Term} {entry.Freq}: {string.Join(',', entry.Positions)}").Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Verifies the Compound File Feature: Writes One Container And Searches scenario.
    /// </summary>
    [Fact(DisplayName = "Compound File Feature: Writes One Container And Searches")]
    public void CompoundFileFeature_WritesOneContainerAndSearches()
    {
        var dir = new MMapDirectory(SubDir("cfs_enabled"));

        using (var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            Schema = FieldUsageSchemas.SortAndFacet,
            UseCompoundFile = true,
            StoreTermVectors = true
        }))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            doc.Add(new StoredField("label", "one"));
            doc.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, 2f, 3f])));
            writer.AddDocument(doc);
            writer.Commit();
        }

        AssertOnlyContainer(dir);

        using var searcher = new IndexSearcher(dir);
        var results = searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        Assert.Equal(1, results.TotalHits);
        Assert.Equal("one", searcher.GetStoredFields(results.ScoreDocs[0].DocId)["label"][0]);

        var segmentInfo = SegmentInfo.ReadFrom(Directory.GetFiles(dir.DirectoryPath, "*.seg").Single());
        using var segmentReader = new SegmentReader(dir, segmentInfo);
        var vector = segmentReader.GetVector("embedding", 0);
        Assert.NotNull(vector);
        Assert.Equal(1f / MathF.Sqrt(14f), vector![0], 5);
        Assert.Equal(2f / MathF.Sqrt(14f), vector[1], 5);
        Assert.Equal(3f / MathF.Sqrt(14f), vector[2], 5);
        Assert.NotNull(segmentReader.GetTermVectors(0));
    }

    /// <summary>
    /// Verifies the Compound File Feature: Reads DocValues And Points From Slices scenario.
    /// </summary>
    [Fact(DisplayName = "Compound File Feature: Reads DocValues And Points From Slices")]
    public void CompoundFileFeature_ReadsDocValuesAndPointsFromSlices()
    {
        var dir = new MMapDirectory(SubDir("cfs_docvalues"));

        using (var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = true }))
        {
            var first = new LeanDocument();
            first.Add(new TextField("body", "first document"));
            first.Add(new NumericField("price", 10.5));
            first.Add(new Int64Field("sequence", 100));
            first.Add(new StringField("tag", "alpha"));
            first.Add(new BinaryField("payload", new byte[] { 1, 2, 3 }));
            writer.AddDocument(first);

            var second = new LeanDocument();
            second.Add(new TextField("body", "second document"));
            second.Add(new NumericField("price", 20.5));
            second.Add(new Int64Field("sequence", 200));
            second.Add(new StringField("tag", "bravo"));
            second.Add(new BinaryField("payload", new byte[] { 4, 5, 6 }));
            writer.AddDocument(second);
            writer.Commit();
        }

        AssertOnlyContainer(dir);
        using var searcher = new IndexSearcher(dir);
        var reader = searcher.GetSegmentReaders()[0];
        Assert.Equal([10.5, 20.5], reader.GetNumericDocValues("price")!);
        Assert.Equal([100L, 200L], reader.GetInt64DocValues("sequence")!);
        Assert.Equal(["alpha", "bravo"], reader.GetSortedSetDocValues("tag")!.Select(static values => values[0]));
        Assert.True(reader.TryGetBinaryDocValues("payload", 1, out var payload));
        Assert.Equal(new byte[] { 4, 5, 6 }, payload[0]);

        searcher.AssertFinds(new RangeQuery("price", 20, 21), 1);
        searcher.AssertFinds(new Int64RangeQuery("sequence", 150, 250), 1);
    }

    /// <summary>
    /// Verifies the Compound File Feature: Corrupt Container Fails When Opened scenario.
    /// </summary>
    [Fact(DisplayName = "Compound File Feature: Corrupt Container Fails When Opened")]
    public void CompoundFileFeature_CorruptContainerFailsWhenOpened()
    {
        var path = SubDir("cfs_corrupt");
        var dir = new MMapDirectory(path);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = true }))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        var cfsPath = Directory.GetFiles(path, "*.cfs").Single();
        using (var stream = new FileStream(cfsPath, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            stream.WriteByte(0);
        }

        Assert.Throws<InvalidDataException>(() => new IndexSearcher(dir));
    }

    [Fact(DisplayName = "Compound File Feature: Corrupt Member Header Fails Validation And Recovery")]
    public void CompoundFileFeature_CorruptMemberHeaderFailsValidationAndRecovery()
    {
        var path = SubDir("cfs_corrupt_member");
        var dir = new MMapDirectory(path);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = true }))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            writer.AddDocument(doc);
            writer.Commit();
        }

        CorruptCompoundMemberHeader(Directory.GetFiles(path, "*.cfs").Single(), ".dic");

        Assert.False(IndexValidator.Check(dir).IsHealthy);
        Assert.Throws<InvalidDataException>(() => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false));
    }

    private static void CorruptCompoundMemberHeader(string path, string extension)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        _ = reader.ReadInt32();
        _ = reader.ReadInt32();
        int count = reader.ReadInt32();
        long memberOffset = -1;
        for (int i = 0; i < count; i++)
        {
            string name = reader.ReadString();
            long offset = reader.ReadInt64();
            _ = reader.ReadInt64();
            if (name.EndsWith(extension, StringComparison.Ordinal))
                memberOffset = offset;
        }

        Assert.True(memberOffset >= 0);
        stream.Position = memberOffset;
        stream.WriteByte(0xFF);
        stream.Flush(flushToDisk: true);
    }

    #endregion

    #region Pluggable Similarity via Config

    /// <summary>
    /// Verifies the Index Writer Config: Default Similarity Is BM25 scenario.
    /// </summary>
    [Fact(DisplayName = "Index Writer Config: Default Similarity Is BM25")]
    public void IndexWriterConfig_DefaultSimilarity_IsBm25()
    {
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet };
        Assert.IsType<Bm25Similarity>(config.Similarity);
    }

    /// <summary>
    /// Verifies the Index Writer Config: Custom Similarity Is Retained scenario.
    /// </summary>
    [Fact(DisplayName = "Index Writer Config: Custom Similarity Is Retained")]
    public void IndexWriterConfig_CustomSimilarity_IsRetained()
    {
        var config = new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, Similarity = TfIdfSimilarity.Instance };
        Assert.IsType<TfIdfSimilarity>(config.Similarity);
    }

    // Everything of the segment is in its container; only its description and statistics lie beside it.
    private static void AssertOnlyContainer(MMapDirectory directory)
        => Assert.Equal([".cfs", ".json", ".seg"], Directory.GetFiles(directory.DirectoryPath, "seg_*").Select(static file => Path.GetExtension(file)).Order(StringComparer.Ordinal));

    #endregion
}
