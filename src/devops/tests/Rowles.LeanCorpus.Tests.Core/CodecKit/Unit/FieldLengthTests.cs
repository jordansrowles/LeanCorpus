using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Contains unit tests for Field Length.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public class FieldLengthTests : IDisposable
{
    private readonly string _dir;

    public FieldLengthTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "fln_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch { /* mmap handles may linger on Windows */ }
    }

    /// <summary>
    /// Verifies the Round-trip: Single Field Exact Counts scenario.
    /// </summary>
    [Fact(DisplayName = "Round-trip: Single Field Exact Counts")]
    public void RoundTrip_SingleField_ExactCounts()
    {
        var path = Path.Combine(_dir, "test.fln");
        var data = new Dictionary<string, int[]>
        {
            ["body"] = [5, 10, 0, 100, 65535]
        };

        FieldLengthWriter.Write(path, data);
        var loaded = FieldLengthReader.TryRead(path, 5);

        Assert.NotNull(loaded);
        Assert.Single(loaded);
        Assert.Equal(data["body"], loaded["body"]);
    }

    /// <summary>
    /// Verifies the Round-trip: Multiple Fields scenario.
    /// </summary>
    [Fact(DisplayName = "Round-trip: Multiple Fields")]
    public void RoundTrip_MultipleFields()
    {
        var path = Path.Combine(_dir, "multi.fln");
        var data = new Dictionary<string, int[]>
        {
            ["title"] = [3, 7, 12],
            ["body"] = [50, 200, 1000]
        };

        FieldLengthWriter.Write(path, data);
        var loaded = FieldLengthReader.TryRead(path, 3);

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded.Count);
        Assert.Equal(data["title"], loaded["title"]);
        Assert.Equal(data["body"], loaded["body"]);
    }

    [Fact(DisplayName = "Flush: Field lengths persist only the logical document range")]
    public void Flush_FieldLengths_PersistOnlyLogicalDocumentRange()
    {
        var path = Path.Combine(_dir, "logical-range.fln");
        var data = new Dictionary<string, int[]>
        {
            ["body"] = [17, 23, 42, 0x12345678, int.MaxValue]
        };

        FieldLengthWriter.Write(path, data, docCount: 3);
        var loaded = FieldLengthReader.TryRead(path, 3);

        Assert.NotNull(loaded);
        Assert.Equal([17, 23, 42], loaded["body"]);
        Assert.Equal(3, loaded["body"].Length);
    }

    [Fact(DisplayName = "Flush: Field lengths persist the logical range for every field")]
    public void Flush_FieldLengths_PersistLogicalRangeForEveryField()
    {
        var path = Path.Combine(_dir, "multi-field-logical-range.fln");
        var data = new Dictionary<string, int[]>
        {
            ["body"] = [17, 23, 42, 0x12345678],
            ["title"] = [3, 7, 11, int.MaxValue]
        };

        FieldLengthWriter.Write(path, data, docCount: 3);
        var loaded = FieldLengthReader.TryRead(path, 3);

        Assert.NotNull(loaded);
        Assert.Equal([17, 23, 42], loaded["body"]);
        Assert.Equal([3, 7, 11], loaded["title"]);
    }

    [Fact(DisplayName = "Flush: Field lengths reject a document count beyond the source range")]
    public void Flush_FieldLengths_RejectDocumentCountBeyondSourceRange()
    {
        var path = Path.Combine(_dir, "short-range.fln");
        var data = new Dictionary<string, int[]>
        {
            ["body"] = [17, 23]
        };

        Assert.Throws<ArgumentException>(() => FieldLengthWriter.Write(path, data, docCount: 3));
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// Verifies the Try Read: Missing File Returns Null scenario.
    /// </summary>
    [Fact(DisplayName = "Try Read: Missing File Returns Null")]
    public void TryRead_MissingFile_ReturnsNull()
    {
        var result = FieldLengthReader.TryRead(Path.Combine(_dir, "nonexistent.fln"), 0);
        Assert.Null(result);
    }

    /// <summary>
    /// Verifies field lengths above UInt16 are persisted exactly.
    /// </summary>
    [Fact(DisplayName = "Field lengths above UInt16 round-trip exactly")]
    public void FieldLengthsBeyondUshortMax_RoundTripExactly()
    {
        var path = Path.Combine(_dir, "large-lengths.fln");
        var data = new Dictionary<string, int[]>
        {
            ["field"] = [65535, 65536, 100000, 1_000_000]
        };

        FieldLengthWriter.Write(path, data);
        var loaded = FieldLengthReader.TryRead(path, 4);

        Assert.NotNull(loaded);
        Assert.Equal(data["field"], loaded["field"]);
    }

    [Fact(DisplayName = "Field lengths reject negative token counts")]
    public void FieldLengths_NegativeTokenCount_ThrowsArgumentOutOfRange()
    {
        var path = Path.Combine(_dir, "negative-length.fln");
        var data = new Dictionary<string, int[]>
        {
            ["field"] = [1, -1]
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => FieldLengthWriter.Write(path, data));
        Assert.False(File.Exists(path));
    }

    /// <summary>
    /// Verifies the Index Writer: Writes Fln File scenario.
    /// </summary>
    [Fact(DisplayName = "Index Writer: Writes Fln File")]
    public void IndexWriter_Writes_FlnFile()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "the quick brown fox jumps"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var flnFiles = Directory.GetFiles(_dir, "*.fln");
        Assert.NotEmpty(flnFiles);
    }

    /// <summary>
    /// Verifies the Segment Reader: Uses Exact Lengths When Fln Exists scenario.
    /// </summary>
    [Fact(DisplayName = "Segment Reader: Uses Exact Lengths When Fln Exists")]
    public void SegmentReader_UsesExactLengths_WhenFlnExists()
    {
        // One byte cannot hold a length of 500 or 600 exactly, so only the .fln file can give these answers.
        IndexRepeatedWord(500, 600, 3);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var reader = Assert.Single(searcher.GetSegmentReaders());

        Assert.Equal(500, reader.GetFieldLength(0, "body"));
        Assert.Equal(600, reader.GetFieldLength(1, "body"));
        Assert.Equal(3, reader.GetFieldLength(2, "body"));
    }

    /// <summary>
    /// Verifies the Backward Compat: No Fln File Falls Back To Norms scenario.
    /// </summary>
    [Fact(DisplayName = "Backward Compat: No Fln File Falls Back To Norms")]
    public void BackwardCompat_NoFlnFile_FallsBackToNorms()
    {
        // Index, then delete .fln files to simulate old index format
        IndexRepeatedWord(20, 3, 9);
        string[] lengthFiles = Directory.GetFiles(_dir, "*.fln");
        Assert.NotEmpty(lengthFiles);
        foreach (var f in lengthFiles)
            File.Delete(f);

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var reader = Assert.Single(searcher.GetSegmentReaders());

        // Short lengths survive the one-byte norm to within one token.
        Assert.InRange(reader.GetFieldLength(0, "body"), 19, 21);
        Assert.InRange(reader.GetFieldLength(1, "body"), 2, 4);
        Assert.InRange(reader.GetFieldLength(2, "body"), 8, 10);

        // One match each, so only the field length can order them: shortest first.
        var results = searcher.Search(new TermQuery("body", "needle"), 10, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 0], results.ScoreDocs.Select(static hit => hit.DocId));
        Assert.True(results.ScoreDocs[0].Score > results.ScoreDocs[1].Score);
        Assert.True(results.ScoreDocs[1].Score > results.ScoreDocs[2].Score);
    }

    /// <summary>Indexes one document per length, each with the word "needle" once and filler for the rest.</summary>
    private void IndexRepeatedWord(params int[] lengths)
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        foreach (int length in lengths)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", string.Join(' ', Enumerable.Repeat("filler", length - 1).Append("needle"))));
            writer.AddDocument(doc);
        }

        writer.Commit();
    }

    /// <summary>
    /// Verifies the Exact Lengths: More Accurate Than Quantised Norms scenario.
    /// </summary>
    [Fact(DisplayName = "Exact Lengths: More Accurate Than Quantised Norms")]
    public void ExactLengths_MoreAccurate_ThanQuantisedNorms()
    {
        // Write a doc where norms quantisation would lose precision
        var flnPath = Path.Combine(_dir, "precision.fln");
        var data = new Dictionary<string, int[]>
        {
            // Token count 500 — norms = 1/(1+500) = 0.001996, quantised to byte 1/255 ≈ 0.00392
            // Inverse: round(1/0.00392 - 1) = round(254.1) = 254, not 500
            ["body"] = [500]
        };

        FieldLengthWriter.Write(flnPath, data);
        var loaded = FieldLengthReader.TryRead(flnPath, 1);

        Assert.NotNull(loaded);
        Assert.Equal(500, loaded["body"][0]); // Exact, not 254
    }
}
