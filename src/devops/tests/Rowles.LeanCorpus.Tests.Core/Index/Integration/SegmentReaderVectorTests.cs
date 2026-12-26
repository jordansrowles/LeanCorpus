using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Coverage tests for vector-related methods on <see cref="SegmentReader"/>:
/// GetVector(int), GetVector(string, int), EnsureVectorReaderNoLock (cache and missing-path branches).
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentReaderVectorTests: IDisposable
{
    private readonly string _dir;

    public SegmentReaderVectorTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_sr_vec_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private (MMapDirectory Dir, IndexSearcher Searcher) BuildAndOpen(Action<IndexWriter> populate)
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            populate(writer);
            writer.Commit();
        }
        return (mmap, new IndexSearcher(mmap));
    }

    // GetVector(int docId) — field-less legacy overload

    [Fact(DisplayName = "SegmentReader: GetVector DocId With Vector Field Returns Vector")]
    public void GetVector_DocId_WithVectorField_ReturnsVector()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", "test", stored: false));
            doc.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var vec = reader.GetVector(0);
            Assert.NotNull(vec);
            AssertUnitVector([1f, 2f, 3f], vec);
        }
    }

    [Fact(DisplayName = "SegmentReader: Writer Owns Accepted Vector Values")]
    public void Writer_OwnsAcceptedVectorValues()
    {
        var mmap = new MMapDirectory(_dir);
        var source = new[] { 1f, 2f, 3f };
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { NormaliseVectors = false }))
        {
            var doc = new LeanDocument();
            doc.Add(new VectorField("embed", source));
            writer.AddDocument(doc);
            Array.Fill(source, 99f);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        float[] vector = Assert.IsType<float[]>(searcher.GetSegmentReaders()[0].GetVector("embed", 0));
        Assert.Equal([1f, 2f, 3f], vector);
    }

    [Fact(DisplayName = "SegmentReader: Vector Dimension Mismatch Rejects Only That Document")]
    public void Writer_VectorDimensionMismatch_RejectsOnlyThatDocument()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { NormaliseVectors = false }))
        {
            var first = new LeanDocument();
            first.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            writer.AddDocument(first);

            var mismatch = new LeanDocument();
            mismatch.Add(new VectorField("embed", new float[] { 1f, 2f }));
            Assert.Throws<ArgumentException>(() => writer.AddDocument(mismatch));

            var second = new LeanDocument();
            second.Add(new VectorField("embed", new float[] { 4f, 5f, 6f }));
            writer.AddDocument(second);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(2, reader.MaxDoc);
        Assert.Equal([1f, 2f, 3f], reader.GetVector("embed", 0));
        Assert.Equal([4f, 5f, 6f], reader.GetVector("embed", 1));
    }

    [Fact]
    public void Writer_ReopenedIndex_EnforcesCommittedVectorDimension()
    {
        var mmap = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { NormaliseVectors = false }))
        {
            var document = new LeanDocument();
            document.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            writer.AddDocument(document);
            writer.Commit();
        }

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig { NormaliseVectors = false }))
        {
            var mismatch = new LeanDocument();
            mismatch.Add(new VectorField("embed", new float[] { 1f, 2f }));
            Assert.Throws<ArgumentException>(() => writer.AddDocument(mismatch));

            var accepted = new LeanDocument();
            accepted.Add(new VectorField("embed", new float[] { 4f, 5f, 6f }));
            writer.AddDocument(accepted);
            writer.Commit();
        }
    }

    [Fact(DisplayName = "SegmentReader: GetVector DocId No Vector Field Returns Null")]
    public void GetVector_DocId_NoVectorField_ReturnsNull()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello world"));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Null(reader.GetVector(0));
        }
    }

    // GetVector(string fieldName, int docId)

    [Fact(DisplayName = "SegmentReader: GetVector FieldName DocId Returns Vector")]
    public void GetVector_FieldName_DocId_ReturnsVector()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", "test", stored: false));
            doc.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var vec = reader.GetVector("embed", 0);
            Assert.NotNull(vec);
            AssertUnitVector([1f, 2f, 3f], vec);
        }
    }

    [Fact(DisplayName = "SegmentReader: GetVector FieldName Missing Field Returns Null")]
    public void GetVector_FieldName_MissingField_ReturnsNull()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", "test", stored: false));
            doc.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            Assert.Null(reader.GetVector("nosuchfield", 0));
        }
    }

    [Fact(DisplayName = "SegmentReader: GetVector Empty FieldName Single Vector Field Falls Back To First")]
    public void GetVector_EmptyFieldName_SingleVectorField_FallsBackToFirst()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", "test", stored: false));
            doc.Add(new VectorField("embed", new float[] { 4f, 5f, 6f }));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            var vec = reader.GetVector(string.Empty, 0);
            Assert.NotNull(vec);
            AssertUnitVector([4f, 5f, 6f], vec);
        }
    }

    // EnsureVectorReaderNoLock — cache and missing-path branches

    [Fact(DisplayName = "SegmentReader: EnsureVectorReaderNoLock Cached Reader Returns Same Instance")]
    public void EnsureVectorReaderNoLock_CachedReader_ReturnsSameInstance()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", "test", stored: false));
            doc.Add(new VectorField("embed", new float[] { 1f, 2f, 3f }));
            w.AddDocument(doc);
        });
        using (dir) using (searcher)
        {
            var reader = searcher.GetSegmentReaders()[0];
            using var lease = reader.AcquireReadLease();
            Assert.Null(VectorFieldInternals.Reader(lease.State, "embed"));
            var first = reader.GetVector("embed", 0);
            var open = VectorFieldInternals.Reader(lease.State, "embed");
            Assert.NotNull(open);
            Assert.Equal(first, reader.GetVector("embed", 0));
            Assert.Same(open, VectorFieldInternals.Reader(lease.State, "embed"));
        }
    }

    [Fact(DisplayName = "SegmentReader: A missing vector file is reported, not read as an absent field")]
    public void MissingVectorFile_IsReported()
    {
        var (dir, searcher) = BuildAndOpen(w =>
        {
            var doc = new LeanDocument();
            doc.Add(new VectorField("embed", new float[] { 0f, 1f, 0f }));
            w.AddDocument(doc);
        });
        using (dir)
        {
            using (searcher)
                Assert.Equal([0f, 1f, 0f], searcher.GetSegmentReaders()[0].GetVector("embed", 0)!);
            string file = Assert.Single(Directory.GetFiles(dir.DirectoryPath, "*.vec"));
            File.Delete(file);

            var error = Assert.Throws<InvalidDataException>(() =>
            {
                using var reopened = new IndexSearcher(dir);
                _ = reopened.GetSegmentReaders()[0].GetVector("embed", 0);
            });
            Assert.Contains(Path.GetFileName(file), error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>The writer stores a vector at length one by default.</summary>
    private static void AssertUnitVector(float[] written, float[] actual)
    {
        float length = MathF.Sqrt(written.Sum(static value => value * value));
        Assert.Equal(written.Length, actual.Length);
        for (int i = 0; i < written.Length; i++)
            Assert.Equal(written[i] / length, actual[i], 5);
    }
}
