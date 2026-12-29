using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Regression coverage for ordered repeated and batched replacement updates.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexWriterBulkUpdateTests : IClassFixture<TestDirectoryFixture>
{
    private const int ReplacementCount = 100;
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public IndexWriterBulkUpdateTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact(DisplayName = "Replacement Updates: Repeated And Batched Updates Apply Deletes Once And Form One Segment")]
    public void ReplacementUpdates_ApplyDeletesOnceAndFormOneSegment()
    {
        string oldPath = NewPath("unbatched");
        string batchPath = NewPath("batched");
        CountingMetricsCollector oldMetrics = new();
        CountingMetricsCollector batchMetrics = new();
        int oldSegmentGrowth;
        int batchSegmentGrowth;

        using (var oldDirectory = new MMapDirectory(oldPath))
        using (var oldWriter = new IndexWriter(oldDirectory, CreateConfig(oldMetrics)))
        {
            oldWriter.AddDocuments(Enumerable.Range(0, ReplacementCount)
                .Select(static id => CreateDocument(id, "original"))
                .ToArray());
            oldWriter.Commit();
            int segmentsBefore = oldWriter.GetNrtSegments().Count;

            for (int id = 0; id < ReplacementCount; id++)
                oldWriter.UpdateDocument("id", $"doc-{id}", CreateDocument(id, "replacement"));

            oldWriter.Commit();
            oldSegmentGrowth = oldWriter.GetNrtSegments().Count - segmentsBefore;
        }

        using (var batchDirectory = new MMapDirectory(batchPath))
        using (var batchWriter = new IndexWriter(batchDirectory, CreateConfig(batchMetrics)))
        {
            batchWriter.AddDocuments(Enumerable.Range(0, ReplacementCount)
                .Select(static id => CreateDocument(id, "original"))
                .ToArray());
            batchWriter.Commit();
            int segmentsBefore = batchWriter.GetNrtSegments().Count;

            (string Term, LeanDocument Replacement)[] replacements = Enumerable.Range(0, ReplacementCount)
                .Select(static id => ($"doc-{id}", CreateDocument(id, "replacement")))
                .ToArray();
            batchWriter.UpdateDocuments("id", replacements);
            batchWriter.Commit();
            batchSegmentGrowth = batchWriter.GetNrtSegments().Count - segmentsBefore;
        }

        _output.WriteLine(
            $"Repeated UpdateDocument: {oldMetrics.DeleteApplicationCount} deletion passes, {oldSegmentGrowth} segments added; batch: {batchMetrics.DeleteApplicationCount} deletion pass, {batchSegmentGrowth} segment added.");

        // Updates no longer flush the buffer or apply deletes per call (#166): both paths
        // defer the deletes to one commit-time pass and buffer replacements into one segment.
        Assert.Equal(1, oldMetrics.DeleteApplicationCount);
        Assert.Equal(ReplacementCount, oldMetrics.DeleteTermCount);
        Assert.Equal(1, oldMetrics.ChangedSegmentCount);
        Assert.Equal(1, oldSegmentGrowth);

        Assert.Equal(1, batchMetrics.DeleteApplicationCount);
        Assert.Equal(ReplacementCount, batchMetrics.DeleteTermCount);
        Assert.Equal(1, batchMetrics.ChangedSegmentCount);
        Assert.Equal(1, batchSegmentGrowth);
        foreach (string path in new[] { oldPath, batchPath })
        {
            using var directory = new MMapDirectory(path);
            using var searcher = new IndexSearcher(directory);
            Assert.Equal((0, ReplacementCount), (searcher.Count(new TermQuery("body", "original")), searcher.Count(new TermQuery("body", "replacement"))));
        }
    }

    private string NewPath(string suffix)
    {
        string path = Path.Combine(_fixture.Path, $"bulk-update-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static IndexWriterConfig CreateConfig(IMetricsCollector metrics) => new()
    {
        MaxBufferedDocs = 1_000,
        MergePolicy = NoMergePolicy.Instance,
        Metrics = metrics,
    };

    [Theory(DisplayName = "Replacement Updates: A refused batch changes nothing and the writer goes on")]
    [InlineData("repeated term")]
    [InlineData("null term")]
    [InlineData("null document")]
    [InlineData("vector of another length")]
    [InlineData("bad field name")]
    [InlineData("null batch")]
    public void RefusedBatch_ChangesNothing(string fault)
    {
        string path = NewPath("refused-" + fault.Replace(' ', '-'));
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, CreateConfig(new CountingMetricsCollector())))
        {
            for (int id = 0; id < 2; id++)
                writer.AddDocument(WithVector(CreateDocument(id, "original"), 3));
            writer.Commit();

            // The first update is good, so a batch applied one by one would already have changed it.
            var good = ("doc-0", CreateDocument(0, "replacement"));
            Action update = fault switch
            {
                "repeated term" => () => writer.UpdateDocuments("id", [good, ("doc-0", CreateDocument(1, "replacement"))]),
                "null term" => () => writer.UpdateDocuments("id", [good, (null!, CreateDocument(1, "replacement"))]),
                "null document" => () => writer.UpdateDocuments("id", [good, ("doc-1", null!)]),
                "vector of another length" => () => writer.UpdateDocuments("id", [good, ("doc-1", WithVector(CreateDocument(1, "replacement"), 4))]),
                "bad field name" => () => writer.UpdateDocuments("", [good]),
                _ => () => writer.UpdateDocuments("id", null!),
            };
            Assert.ThrowsAny<ArgumentException>(update);
            writer.UpdateDocuments("id", []);
            Assert.Equal((2, 0), Counts(writer.GetNrtSegments()));

            writer.UpdateDocuments("id", [("doc-1", CreateDocument(1, "replacement"))]);
            writer.Commit();
        }

        using var committed = new MMapDirectory(path);
        using var searcher = new IndexSearcher(committed);
        Assert.Equal((1, 1), (searcher.Count(new TermQuery("body", "original")), searcher.Count(new TermQuery("body", "replacement"))));

        static (int Live, int Deleted) Counts(IReadOnlyList<SegmentInfo> segments)
            => (segments.Sum(static segment => segment.LiveDocCount), segments.Sum(static segment => segment.DocCount - segment.LiveDocCount));
    }

    private static LeanDocument WithVector(LeanDocument document, int length)
    {
        document.Add(new VectorField("vector", Enumerable.Repeat(1f, length).ToArray()));
        return document;
    }

    private static LeanDocument CreateDocument(int id, string body)
    {
        LeanDocument document = new();
        document.Add(new StringField("id", $"doc-{id}"));
        document.Add(new TextField("body", body));
        return document;
    }

    private sealed class CountingMetricsCollector : IMetricsCollector
    {
        public int DeleteApplicationCount { get; private set; }
        public int DeleteTermCount { get; private set; }
        public int ChangedSegmentCount { get; private set; }

        public void RecordSearchLatency(TimeSpan elapsed) { }
        public void RecordCacheHit() { }
        public void RecordCacheMiss() { }
        public void RecordFlush(TimeSpan elapsed) { }
        public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { }
        public void RecordCommit(TimeSpan elapsed) { }

        public void RecordDeleteApplication(TimeSpan elapsed, int terms, int changedSegments)
        {
            DeleteApplicationCount++;
            DeleteTermCount += terms;
            ChangedSegmentCount += changedSegments;
        }

        public MetricsSnapshot GetSnapshot() => MetricsSnapshot.Empty;
    }
}
