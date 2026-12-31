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

    [Property(MaxTest = 12)]
    public void SegmentReader_CorruptedNumericDocValues_ThrowsOnRead(NonNegativeInt byteOffset)
        => AssertDamageIsReported(
            "*.dvn",
            byteOffset.Get,
            static document => document.Add(new NumericField("price", 1.5)),
            static reader => Assert.Equal([1.5], reader.GetNumericDocValues("price")!));

    [Fact]
    public void SegmentReader_CorruptedNumericDocValuesChecksumCanBeRetriedWithoutPoisoningStringColumns()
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

    [Fact(DisplayName = "Stored fields: A second file that cannot be opened does not leave the first one open")]
    public void StoredFields_SecondFileCannotBeOpened()
    {
        var path = Path.Combine(_fixture.Path, $"sr_stored_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        SegmentInfo segmentInfo;
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = false }))
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("category", "alpha"));
            writer.AddDocument(doc);
            writer.Commit();
            segmentInfo = writer.GetNrtSegments()[0];
        }

        string values = segmentInfo.SegmentId + ".fdt";
        using (var reader = new SegmentReader(directory, segmentInfo))
        using (new FileStream(Path.Combine(path, segmentInfo.SegmentId + ".fdx"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => reader.GetStoredFields(0));

        // The directory puts off deleting a file until nothing has it open.
        directory.DeleteFile(values);
        Assert.False(File.Exists(Path.Combine(path, values)));
    }

    [Property(MaxTest = 12)]
    public void SegmentReader_CorruptedVectorFile_ThrowsOnRead(NonNegativeInt byteOffset)
        => AssertDamageIsReported(
            "*.vec",
            byteOffset.Get,
            static document => document.Add(new VectorField("vec", new ReadOnlyMemory<float>([0f, 1f, 0f]), 3)),
            static reader => Assert.Equal([0f, 1f, 0f], reader.GetVector(0)!));


    [Property(MaxTest = 12)]
    public void SegmentReader_CorruptedNorms_ThrowsOnRead(NonNegativeInt byteOffset)
        => AssertDamageIsReported(
            "*.nrm",
            byteOffset.Get,
            static document => document.Add(new TextField("body", "hello world")),
            static reader => Assert.InRange(reader.GetNorm(0, "body"), 0.01f, 1f));

    /// <summary>Reads one value from a sound file, damages one byte of the file, and expects reading to report it.</summary>
    private void AssertDamageIsReported(string pattern, int byteOffset, Action<LeanDocument> addField, Action<SegmentReader> read)
    {
        var path = Path.Combine(_fixture.Path, $"sr_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }))
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "a"));
            addField(document);
            writer.AddDocument(document);
            writer.Commit();
        }

        Read();
        string file = Assert.Single(Directory.GetFiles(path, pattern));
        FlipByte(file, byteOffset % new FileInfo(file).Length);
        Assert.Throws<InvalidDataException>(Read);

        void Read()
        {
            using var searcher = new IndexSearcher(directory);
            read(Assert.Single(searcher.GetSegmentReaders()));
        }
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
