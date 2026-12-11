using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
[Technique(TestTechnique.PropertyBased)]
public sealed class SegmentReaderCorruptionTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public SegmentReaderCorruptionTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 8)]
    public void SegmentReader_CorruptedNumericDocValues_ThrowsOnRead(NonNegativeInt byteOffset)
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_dvn_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new NumericField("price", 1.0));
            doc1.Add(new StringField("id", "a"));
            writer.AddDocument(doc1);
            var doc2 = new LeanDocument();
            doc2.Add(new NumericField("price", 2.0));
            doc2.Add(new StringField("id", "b"));
            writer.AddDocument(doc2);
            writer.Commit();
        }
        var dvnFile = Directory.GetFiles(path, "*.dvn").Single();
        FlipByte(dvnFile, 0);
        Assert.ThrowsAny<Exception>((Action)(() =>
        {
            using var searcher = new IndexSearcher(directory);
            var reader = searcher.GetSegmentReaders()[0];
            _ = reader.GetNumericDocValues("price");
        }));
    }

    [Fact]
    public void SegmentReader_CorruptedNumericDocValuesChecksumCanBeRetriedWithoutPoisoningOtherColumns()
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_dvn_checksum_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        SegmentInfo segmentInfo;
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", 1.0));
            doc.Add(new StringField("category", "alpha"));
            writer.AddDocument(doc);
            writer.Commit();
            segmentInfo = writer.GetNrtSegments()[0];
        }

        var dvnFile = Directory.GetFiles(path, "*.dvn").Single();
        FlipByte(dvnFile, new FileInfo(dvnFile).Length - 1);

        using var reader = new SegmentReader(directory, segmentInfo);
        var firstFailure = Assert.Throws<CodecFileException>(
            () => reader.GetNumericDocValues("price"));
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, firstFailure.ErrorCode);

        Assert.True(reader.TryGetSortedDocValue("category", 0, out var category));
        Assert.Equal("alpha", category);

        var retryFailure = Assert.Throws<CodecFileException>(
            () => reader.GetNumericDocValues("price"));
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, retryFailure.ErrorCode);
    }

    [Property(MaxTest = 8)]
    public void SegmentReader_CorruptedVectorFile_ThrowsOnRead(NonNegativeInt byteOffset)
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_vec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc1 = new LeanDocument();
            doc1.Add(new VectorField("vec", new ReadOnlyMemory<float>([1.0f, 2.0f, 3.0f]), 3));
            doc1.Add(new StringField("id", "a"));
            writer.AddDocument(doc1);
            var doc2 = new LeanDocument();
            doc2.Add(new VectorField("vec", new ReadOnlyMemory<float>([4.0f, 5.0f, 6.0f]), 3));
            doc2.Add(new StringField("id", "b"));
            writer.AddDocument(doc2);
            writer.Commit();
        }
        var vecFile = Directory.GetFiles(path, "*.vec").Single();
        FlipByte(vecFile, 0);
        Assert.ThrowsAny<Exception>((Action)(() =>
        {
            using var searcher = new IndexSearcher(directory);
            var reader = searcher.GetSegmentReaders()[0];
            _ = reader.GetVector(0);
        }));
    }


    [Property(MaxTest = 8)]
    public void SegmentReader_CorruptedNorms_ThrowsOnRead(NonNegativeInt byteOffset)
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_nrm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            doc.Add(new StringField("id", "a"));
            writer.AddDocument(doc);
            writer.Commit();
        }
        var nrmFile = Directory.GetFiles(path, "*.nrm").Single();
        FlipByte(nrmFile, 0);
        Assert.ThrowsAny<Exception>((Action)(() =>
        {
            using var searcher = new IndexSearcher(directory);
            var reader = searcher.GetSegmentReaders()[0];
            _ = reader.GetNorm(0, "body");
        }));
    }

    [Fact]
    public void SegmentReader_CorruptedSortedNumericDocValues_FailsOnSingleValueRead()
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_dsn_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        SegmentInfo segmentInfo;
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var doc = new LeanDocument();
            doc.Add(new NumericField("price", 1.5));
            doc.Add(new StringField("id", "a"));
            writer.AddDocument(doc);
            writer.Commit();
            segmentInfo = writer.GetNrtSegments()[0];
        }

        var dsnFile = Directory.GetFiles(path, "*.dsn").Single();
        FlipByte(dsnFile, new FileInfo(dsnFile).Length - 1);

        // The single-value fast path must surface the damage, never return a value, and stay
        // failing on retry.
        using var reader = new SegmentReader(directory, segmentInfo);
        var failure = Assert.Throws<CodecFileException>(
            () => reader.TryGetSingleSortedNumericValue("price", 0, out _, out _));
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, failure.ErrorCode);
        var retry = Assert.Throws<CodecFileException>(
            () => reader.TryGetSingleSortedNumericValue("price", 0, out _, out _));
        Assert.Equal(CodecFileErrorCode.ChecksumMismatch, retry.ErrorCode);
    }

    private static void FlipByte(string path, long offset)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = offset;
        int original = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)~original);
    }

    private static void CorruptWindow(string path, long offset, int length)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = offset;
        var buf = new byte[length];
        int read = stream.Read(buf, 0, length);
        for (int i = 0; i < read; i++)
            buf[i] = (byte)~buf[i];
        stream.Position = offset;
        stream.Write(buf, 0, read);
    }
}
