using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Index Snapshot.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexSnapshotTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "ll-snap-");

    public IndexSnapshotTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    /// <summary>
    /// Verifies the Create Snapshot: Returns Committed And Buffered Documents Without Committing scenario.
    /// </summary>
    [Fact(DisplayName = "Create Snapshot: Returns Committed And Buffered Documents Without Committing")]
    public void CreateSnapshot_ReturnsCommittedAndBufferedDocumentsWithoutCommitting()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 100 });

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);

        var snapshot = writer.CreateSnapshot();

        Assert.NotNull(snapshot);
        Assert.Single(snapshot.Segments);
        Assert.Equal("seg_0", snapshot.Segments[0].SegmentId);
        Assert.Equal(1, snapshot.Segments[0].DocCount);

        Assert.Equal(0, snapshot.CommitGeneration);
        Assert.Empty(Directory.GetFiles(_dir, "segments_*"));
        writer.ReleaseSnapshot(snapshot);

        // With a commit, the snapshot names its generation and also has what came after it.
        writer.Commit();
        writer.AddDocument(CreateDocument("later"));
        IndexSnapshot later = writer.CreateSnapshot();
        Assert.Equal(1, later.CommitGeneration);
        Assert.Equal(["seg_0", "seg_1"], later.Segments.Select(static segment => segment.SegmentId));
        Assert.Equal(["segments_1"], Directory.GetFiles(_dir, "segments_*").Select(Path.GetFileName));
        using (var published = new IndexSearcher(directory))
            Assert.Equal(1, published.Stats.TotalDocCount);
        writer.ReleaseSnapshot(later);
    }

    [Fact(DisplayName = "Create Snapshot: Exposes Deeply Immutable Segment Descriptors")]
    public void CreateSnapshot_ExposesDeeplyImmutableSegmentDescriptors()
    {
        using var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 1 });
        var document = CreateDocument("snapshot metadata");
        document.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, 2f])));
        document.Add(new GeoPointField("place", 51.5, -0.1));
        writer.AddDocument(document);
        writer.Commit();

        SegmentInfo source = Assert.Single(writer.CommittedSegments);
        source.TotalBytes = 4096;
        source.CodecBytes["test"] = 512;
#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
        source.MinSequenceNumber = 41;
        source.MaxSequenceNumber = 43;
#pragma warning restore CS0618
        source.EarliestSoftDeleteTimestamp = 19;

        var snapshot = writer.CreateSnapshot();

        var descriptor = Assert.IsType<SegmentDescriptor>(Assert.Single(snapshot.Segments));
        Assert.Equal(4096, descriptor.TotalBytes);
        Assert.Equal(512, descriptor.CodecBytes["test"]);
#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
        Assert.Equal(41, descriptor.MinSequenceNumber);
        Assert.Equal(43, descriptor.MaxSequenceNumber);
#pragma warning restore CS0618
        Assert.Equal(19, descriptor.EarliestSoftDeleteTimestamp);
        Assert.Equal(2, Assert.Single(descriptor.VectorFields).Dimension);

        source.TotalBytes = 0;
        source.CodecBytes["test"] = 0;
#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
        source.MinSequenceNumber = null;
        source.MaxSequenceNumber = null;
#pragma warning restore CS0618
        source.EarliestSoftDeleteTimestamp = null;
        source.VectorFields[0] = new VectorFieldInfo { FieldName = "embedding", Dimension = 3 };

        Assert.Equal(4096, descriptor.TotalBytes);
        Assert.Equal(512, descriptor.CodecBytes["test"]);
#pragma warning disable CS0618 // Covers the deprecated sequence ranges until their 5.0 removal (ADR061).
        Assert.Equal(41, descriptor.MinSequenceNumber);
        Assert.Equal(43, descriptor.MaxSequenceNumber);
#pragma warning restore CS0618
        Assert.Equal(19, descriptor.EarliestSoftDeleteTimestamp);
        Assert.Equal(2, Assert.Single(descriptor.VectorFields).Dimension);

        IList<SegmentDescriptor> snapshotSegments = Assert.IsAssignableFrom<IList<SegmentDescriptor>>(snapshot.Segments);
        Assert.True(snapshotSegments.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => snapshotSegments[0] = descriptor);

        IDictionary<string, long> codecBytes = Assert.IsAssignableFrom<IDictionary<string, long>>(descriptor.CodecBytes);
        Assert.True(codecBytes.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => codecBytes["test"] = 0);

        IList<VectorFieldInfo> vectorFields = Assert.IsAssignableFrom<IList<VectorFieldInfo>>(descriptor.VectorFields);
        Assert.True(vectorFields.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => vectorFields[0] = new VectorFieldInfo());

        IList<string> fieldNames = Assert.IsAssignableFrom<IList<string>>(descriptor.FieldNames);
        Assert.Contains("body", fieldNames);
        Assert.Throws<NotSupportedException>(() => fieldNames[0] = "changed");
        IList<SpatialFieldInfo> spatialFields = Assert.IsAssignableFrom<IList<SpatialFieldInfo>>(descriptor.SpatialFields);
        Assert.Equal("place", Assert.Single(spatialFields).FieldName);
        Assert.Throws<NotSupportedException>(() => spatialFields.Clear());
        Assert.True(descriptor.FormatVersions is null or IDictionary<string, int> { IsReadOnly: true });
        source.FieldNames.Clear();
        source.SpatialFields.Clear();
        Assert.Contains("body", descriptor.FieldNames);
        Assert.Single(descriptor.SpatialFields);

        writer.ReleaseSnapshot(snapshot);
    }

    [Fact(DisplayName = "Snapshot: Preserves Old Segments After New Commit")]
    public void Snapshot_PreservesOldSegmentsAfterNewCommit()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        AddAndCommit("first document");
        AddAndCommit("second document");
        var before = SegmentFiles("seg_0", "seg_1");
        Assert.NotEmpty(before);

        var snapshot = writer.CreateSnapshot();
        AddAndCommit("third document");
        AddAndCommit("fourth document");
        writer.DeleteDocuments(new TermQuery("body", "first"));
        writer.ForceMerge(1);
        writer.Commit();

        Assert.Equal(["seg_0", "seg_1"], snapshot.Segments.Select(static segment => segment.SegmentId));
        Assert.Equal([1, 1], snapshot.Segments.Select(static segment => segment.LiveDocCount));
        var held = SegmentFiles("seg_0", "seg_1");
        Assert.All(before, file => Assert.Equal(file.Value, held[file.Key]));

        // Once released, nothing keeps the old segments and the next merge replaces them.
        writer.ReleaseSnapshot(snapshot);
        writer.ForceMerge(1);
        writer.Commit();
        Assert.Empty(SegmentFiles("seg_0", "seg_1"));

        void AddAndCommit(string body)
        {
            writer.AddDocument(CreateDocument(body));
            writer.Commit();
        }

        Dictionary<string, string> SegmentFiles(params string[] segmentIds) => Directory.GetFiles(_dir)
            .Where(path => segmentIds.Contains(Path.GetFileName(path).Split('.', '_') is [var a, var b, ..] ? $"{a}_{b}" : ""))
            .ToDictionary(static path => Path.GetFileName(path), static path => Convert.ToHexString(File.ReadAllBytes(path)));
    }

    /// <summary>
    /// Verifies the Snapshot: Can Be Used To Open Searcher scenario.
    /// </summary>
    [Fact(DisplayName = "Snapshot: Can Be Used To Open Searcher")]
    public void Snapshot_CanBeUsedToOpenSearcher()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 100 });

        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"document number {i}"));
            writer.AddDocument(doc);
        }
        writer.Commit();

        var snapshot = writer.CreateSnapshot();

        // Open a searcher using the snapshot's segment list
        using var searcher = new IndexSearcher(directory, snapshot.Segments);
        var results = searcher.Search(new TermQuery("body", "document"), 10, TestContext.Current.CancellationToken);

        Assert.Equal(5, results.TotalHits);

        writer.ReleaseSnapshot(snapshot);
    }

    /// <summary>
    /// Verifies the Held Snapshot: Protects Commit Files And Segments During Background Merge scenario.
    /// </summary>
    [Fact(DisplayName = "Held Snapshot: Protects Commit Files And Segments During Background Merge")]
    public void HeldSnapshot_ProtectsCommitFilesAndSegmentsDuringBackgroundMerge()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            MaxBufferedDocs = 1,
            MergeThreshold = 2,
        });

        writer.AddDocument(CreateDocument("alpha anchor"));
        writer.Commit();

        var snapshot = writer.CreateSnapshot();
        var protectedSegmentId = snapshot.Segments[0].SegmentId;

        writer.AddDocument(CreateDocument("bravo anchor"));
        writer.Commit();

        writer.AddDocument(CreateDocument("charlie anchor"));
        writer.Commit();
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();

        // The two later segments have been merged. The one the snapshot holds has not.
        Assert.Equal(2, writer.CommittedSegments.Count);
        Assert.Contains(writer.CommittedSegments, segment => segment.SegmentId == protectedSegmentId);
        Assert.True(File.Exists(Path.Combine(_dir, "segments_1")));
        Assert.True(File.Exists(Path.Combine(_dir, "stats_1.json")));
        Assert.True(File.Exists(Path.Combine(_dir, protectedSegmentId + ".dic")));
        Assert.True(File.Exists(Path.Combine(_dir, protectedSegmentId + ".pos")));

        // Once released, the same writer merges that segment and removes its files.
        writer.ReleaseSnapshot(snapshot);
        writer.AddDocument(CreateDocument("delta anchor"));
        writer.Commit();
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.False(File.Exists(Path.Combine(_dir, "segments_1")));
        Assert.False(File.Exists(Path.Combine(_dir, protectedSegmentId + ".dic")));
    }

    /// <summary>
    /// Verifies the Held Snapshot: Searcher Still Works After Multiple Later Commits scenario.
    /// </summary>
    [Fact(DisplayName = "Held Snapshot: Searcher Still Works After Multiple Later Commits")]
    public void HeldSnapshot_SearcherStillWorksAfterMultipleLaterCommits()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = new KeepLatestCommitPolicy(),
            MaxBufferedDocs = 1,
            MergeThreshold = 2,
        });

        writer.AddDocument(CreateDocument("alpha snapshot-only"));
        writer.Commit();

        var snapshot = writer.CreateSnapshot();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                writer.AddDocument(CreateDocument($"later document {i}"));
                writer.Commit();
            }

            using var snapshotSearcher = new IndexSearcher(directory, snapshot.Segments);

            Assert.Equal(1, snapshotSearcher.Search(new TermQuery("body", "alpha"), 10, TestContext.Current.CancellationToken).TotalHits);
            Assert.Equal(0, snapshotSearcher.Search(new TermQuery("body", "later"), 10, TestContext.Current.CancellationToken).TotalHits);
            Assert.All(snapshot.Segments, segment =>
            {
                Assert.True(File.Exists(Path.Combine(_dir, segment.SegmentId + ".seg")));
                Assert.True(File.Exists(Path.Combine(_dir, segment.SegmentId + ".stats.json")));
            });
        }
        finally
        {
            writer.ReleaseSnapshot(snapshot);
        }
    }

    /// <summary>
    /// Verifies the Releasing Snapshot: Allows Old Commit Files To Be Pruned By Later Commit scenario.
    /// </summary>
    [Fact(DisplayName = "Releasing Snapshot: Allows Old Commit Files To Be Pruned By Later Commit")]
    public void ReleasingSnapshot_AllowsOldCommitFilesToBePrunedByLaterCommit()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = new KeepLatestCommitPolicy(),
            MaxBufferedDocs = 1,
        });

        writer.AddDocument(CreateDocument("first generation"));
        writer.Commit();

        var snapshot = writer.CreateSnapshot();

        writer.AddDocument(CreateDocument("second generation"));
        writer.Commit();

        Assert.True(File.Exists(Path.Combine(_dir, "segments_1")));
        Assert.True(File.Exists(Path.Combine(_dir, "stats_1.json")));

        writer.ReleaseSnapshot(snapshot);

        writer.AddDocument(CreateDocument("third generation"));
        writer.Commit();

        Assert.False(File.Exists(Path.Combine(_dir, "segments_1")));
        Assert.False(File.Exists(Path.Combine(_dir, "stats_1.json")));
    }

    /// <summary>
    /// Verifies the Releasing One Snapshot: Does Not Unprotect Segments Held By Another Snapshot scenario.
    /// </summary>
    [Fact(DisplayName = "Releasing One Snapshot: Does Not Unprotect Segments Held By Another Snapshot")]
    public void ReleasingOneSnapshot_DoesNotUnprotectSegmentsHeldByAnotherSnapshot()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = new KeepLatestCommitPolicy(),
            MaxBufferedDocs = 1,
            MergeThreshold = 2,
        });

        writer.AddDocument(CreateDocument("shared protected generation"));
        writer.Commit();

        var firstSnapshot = writer.CreateSnapshot();
        var secondSnapshot = writer.CreateSnapshot();
        var protectedSegmentIds = firstSnapshot.Segments.Select(segment => segment.SegmentId).ToArray();

        writer.ReleaseSnapshot(secondSnapshot);

        writer.AddDocument(CreateDocument("newer generation"));
        writer.Commit();

        Assert.True(File.Exists(Path.Combine(_dir, "segments_1")));
        Assert.True(File.Exists(Path.Combine(_dir, "stats_1.json")));
        Assert.All(protectedSegmentIds, segmentId =>
        {
            Assert.True(File.Exists(Path.Combine(_dir, segmentId + ".seg")));
            Assert.True(File.Exists(Path.Combine(_dir, segmentId + ".stats.json")));
        });

        writer.ReleaseSnapshot(firstSnapshot);
    }

    /// <summary>
    /// Verifies the Release Snapshot: Allows Repeated Release scenario.
    /// </summary>
    [Fact(DisplayName = "Release Snapshot: Allows Repeated Release")]
    public void ReleaseSnapshot_AllowsRepeatedRelease()
    {
        var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MaxBufferedDocs = 100 });

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "test"));
        writer.AddDocument(doc);
        writer.Commit();

        var snapshot = writer.CreateSnapshot();
        writer.ReleaseSnapshot(snapshot);
        writer.ReleaseSnapshot(snapshot);
        Assert.Empty(writer.HeldSnapshots);
    }

    [Theory(DisplayName = "Snapshot: Never holds a replaced document beside its replacement")]
    [InlineData(true)]
    [InlineData(false)]
    public void Snapshot_AppliesWaitingDeletes(bool committedFirst)
    {
        using var directory = new MMapDirectory(_dir);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(CreateDocument("replaced"));
        writer.AddDocument(CreateDocument("deleted"));
        writer.AddDocument(CreateDocument("kept"));
        if (committedFirst)
            writer.Commit();
        writer.UpdateDocument("body", "replaced", CreateDocument("replacement"));
        writer.DeleteDocuments(new TermQuery("body", "deleted"));

        var snapshot = writer.CreateSnapshot();
        using (var searcher = new IndexSearcher(directory, snapshot.Segments))
        {
            Assert.Equal(2, searcher.Count(new MatchAllDocsQuery()));
            Assert.Equal(1, searcher.Count(new TermQuery("body", "replacement")));
            Assert.Equal(1, searcher.Count(new TermQuery("body", "kept")));
        }

        writer.ReleaseSnapshot(snapshot);
        writer.Commit();
        using var committed = new IndexSearcher(directory);
        Assert.Equal(2, committed.Count(new MatchAllDocsQuery()));
    }

    [Theory(DisplayName = "Dispose: Waits for a refresh or snapshot that has begun")]
    [InlineData("refresh")]
    [InlineData("snapshot")]
    [InlineData("release")]
    public void Dispose_WaitsForRunningViews(string view)
    {
        using var directory = new MMapDirectory(_dir);
        var writer = new IndexWriter(directory, new IndexWriterConfig(), TimeSpan.FromMilliseconds(50));
        writer.AddDocument(CreateDocument("text"));
        writer.Commit();
        var held = writer.CreateSnapshot();
        writer.DeleteDocuments(new TermQuery("body", "text"));

        Exception? failure = null;
        var running = new Thread(() => failure = Record.Exception(() =>
        {
            switch (view)
            {
                case "refresh": _ = writer.GetNrtSegments(); break;
                case "snapshot": _ = writer.CreateSnapshot(); break;
                default: writer.ReleaseSnapshot(held); break;
            }
        }));

        // This thread holds the lock that the view needs, so the view has begun but cannot go on.
        lock (writer.WriteLock)
        {
            running.Start();
            Assert.True(SpinWait.SpinUntil(() => running.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(30)));
            Assert.Throws<TimeoutException>(writer.Dispose);
            Assert.True(writer.WriteLockOwned);
        }

        running.Join();
        Assert.Null(failure);
        writer.Dispose();
        Assert.False(writer.WriteLockOwned);
    }

    [Fact(DisplayName = "Release Snapshot: After closing, leaves the files of the next writer alone")]
    public void ReleaseSnapshot_AfterClosing_DeletesNothing()
    {
        using var directory = new MMapDirectory(_dir);
        var closed = new IndexWriter(directory, new IndexWriterConfig());
        closed.AddDocument(CreateDocument("deleted"));
        closed.AddDocument(CreateDocument("kept"));
        closed.Commit();
        var snapshot = closed.CreateSnapshot();
        closed.Dispose();

        using (var next = new IndexWriter(directory, new IndexWriterConfig()))
        {
            next.DeleteDocuments(new TermQuery("body", "deleted"));
            // Writes which documents are deleted to a file that no commit names yet.
            _ = next.GetNrtSegments();
            closed.ReleaseSnapshot(snapshot);
            next.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Count(new MatchAllDocsQuery()));
        Assert.Equal(1, searcher.Count(new TermQuery("body", "kept")));
    }

    private static LeanDocument CreateDocument(string body)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        return document;
    }
}
