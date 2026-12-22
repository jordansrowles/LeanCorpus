using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A merged segment is written with the writer's settings. Before 4.2.2 merges wrote stored fields with
/// the default compression and block size, and point trees with the default leaf size.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeSettingsTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 40;
    private const int BlockSize = 4;
    private const int LeafSize = 4;

    public enum MergePath
    {
        ForceMerge,
        Background,
        AddIndexes,
    }

    [Theory(DisplayName = "A merged segment keeps the writer's compression, block size and point leaf size")]
    [InlineData(MergePath.ForceMerge)]
    [InlineData(MergePath.Background)]
    [InlineData(MergePath.AddIndexes)]
    public void MergedSegment_KeepsTheWritersSettings(MergePath path)
    {
        // The same documents flushed as one segment show the files these settings produce.
        string flushed = NewPath();
        Index(flushed, Config(NoMergePolicy.Instance, maxBufferedDocs: 1000), commitEvery: DocumentCount);
        string defaultLeaves = NewPath();
        var defaults = Config(NoMergePolicy.Instance, maxBufferedDocs: 1000);
        defaults.BKDMaxLeafSize = BKDDefaultLeafSize;
        Index(defaultLeaves, defaults, commitEvery: DocumentCount);
        Assert.NotEqual(PointFileLengths(defaultLeaves), PointFileLengths(flushed));

        string merged = Merge(path);

        string segment = SingleSegment(merged);
        using (var reader = StoredFieldsReader.Open(Path.Combine(merged, segment + ".fdt"), Path.Combine(merged, segment + ".fdx")))
        {
            Assert.Equal(FieldCompressionPolicy.None, reader.Compression);
            Assert.Equal(BlockSize, reader.BlockSize);
        }

        Assert.Equal(PointFileLengths(flushed), PointFileLengths(merged));
        using var searcher = new IndexSearcher(new MMapDirectory(merged));
        Assert.Equal(DocumentCount, searcher.Stats.TotalDocCount);
        for (int docId = 0; docId < DocumentCount; docId++)
            Assert.Single(searcher.GetStoredFields(docId)["body"]);
    }

    private const int BKDDefaultLeafSize = 512;

    private string Merge(MergePath path)
    {
        string dir = NewPath();
        switch (path)
        {
            case MergePath.ForceMerge:
                Index(dir, Config(NoMergePolicy.Instance, maxBufferedDocs: 10), commitEvery: DocumentCount);
                Assert.True(SegmentIds(dir).Count > 1);
                using (var writer = new IndexWriter(new MMapDirectory(dir), Config(NoMergePolicy.Instance, maxBufferedDocs: 10)))
                {
                    writer.ForceMerge(1);
                    writer.Commit();
                }
                return dir;

            case MergePath.Background:
                // Two committed segments of 20 documents; the second commit starts a merge of both.
                var policy = new LogByteSizeMergePolicy(mergeThreshold: 2);
                using (var writer = new IndexWriter(new MMapDirectory(dir), Config(policy, maxBufferedDocs: 1000)))
                {
                    AddDocuments(writer, commitEvery: DocumentCount / 2);
                    writer.WaitForMerges();
                    writer.Commit();
                }
                return dir;

            case MergePath.AddIndexes:
                string source = NewPath();
                Index(source, Config(NoMergePolicy.Instance, maxBufferedDocs: 10), commitEvery: DocumentCount);
                Assert.True(SegmentIds(source).Count > 1);
                using (var sourceDirectory = new MMapDirectory(source))
                using (var writer = new IndexWriter(new MMapDirectory(dir), Config(NoMergePolicy.Instance, maxBufferedDocs: 10)))
                {
                    writer.AddIndexes(sourceDirectory);
                    writer.Commit();
                }
                return dir;

            default:
                throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    private static IndexWriterConfig Config(IMergePolicy policy, int maxBufferedDocs) => new()
    {
        CompressionPolicy = FieldCompressionPolicy.None,
        StoredFieldBlockSize = BlockSize,
        BKDMaxLeafSize = LeafSize,
        MergePolicy = policy,
        MaxBufferedDocs = maxBufferedDocs,
        UseCompoundFile = false,
    };

    private static void Index(string dir, IndexWriterConfig config, int commitEvery)
    {
        using var writer = new IndexWriter(new MMapDirectory(dir), config);
        AddDocuments(writer, commitEvery);
    }

    private static void AddDocuments(IndexWriter writer, int commitEvery)
    {
        for (int i = 0; i < DocumentCount; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            document.Add(new TextField("body", $"merged document number {i}"));
            document.Add(new NumericField("price", i * 1.5));
            document.Add(new Int64Field("stamp", 1_000_000L + i * 7));
            writer.AddDocument(document);
            if ((i + 1) % commitEvery == 0)
                writer.Commit();
        }
    }

    private static (long Doubles, long Int64s) PointFileLengths(string dir)
    {
        string segment = SingleSegment(dir);
        return (new FileInfo(Path.Combine(dir, segment + ".bkd")).Length, new FileInfo(Path.Combine(dir, segment + ".bkdl")).Length);
    }

    private static string SingleSegment(string dir) => Assert.Single(SegmentIds(dir));

    private static IReadOnlyList<string> SegmentIds(string dir) =>
        Rowles.LeanCorpus.Index.IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false)!.SegmentIds;

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
