using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Contains unit tests for Index Size.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public class IndexSizeTests : IDisposable
{
    private readonly string _dir;

    public IndexSizeTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "size_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch { }
    }

    /// <summary>
    /// Verifies the Calculate: Reports Non Zero Size scenario.
    /// </summary>
    [Fact(DisplayName = "Calculate: Reports Non Zero Size")]
    public void Calculate_ReportsNonZeroSize()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "hello world"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var report = IndexSizeCalculator.Calculate(_dir);

        Assert.True(report.TotalSizeBytes > 0);
        Assert.True(report.SegmentCount >= 1);
        Assert.True(report.CommitFileSizeBytes > 0);
    }

    /// <summary>
    /// Verifies the Calculate: Segment Breakdown Has Files scenario.
    /// </summary>
    [Fact(DisplayName = "Calculate: Segment Breakdown Has Files")]
    public void Calculate_SegmentBreakdown_HasFiles()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "testing segment sizes"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var report = IndexSizeCalculator.Calculate(_dir);

        Assert.NotEmpty(report.Segments);
        var seg = report.Segments[0];
        Assert.True(seg.TotalSizeBytes > 0);
        Assert.True(seg.FileSizes.Count > 0);
        // Should have at least .dic and .pos
        Assert.True(seg.FileSizes.ContainsKey(".dic") || seg.FileSizes.ContainsKey(".seg"));
    }

    [Fact(DisplayName = "Calculate: Totals Match The Files On Disk")]
    public void Calculate_TotalsMatchTheFilesOnDisk()
    {
        // Vector, deletion and statistics files all belong to the one segment; the lock file belongs to none.
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig { UseCompoundFile = false });
        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", $"document number {i} with some words"));
            doc.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, i])));
            writer.AddDocument(doc);
        }
        writer.Commit();
        writer.DeleteDocuments(new TermQuery("body", "3"));
        writer.Commit();
        Assert.NotEmpty(Directory.GetFiles(_dir, "*_v_*"));
        Assert.NotEmpty(Directory.GetFiles(_dir, "*_gen_*.del"));

        var report = IndexSizeCalculator.Calculate(_dir);

        var segment = Assert.Single(report.Segments);
        Assert.Equal("seg_0", segment.SegmentName);
        long segmentBytes = BytesOf(segment.SegmentName + ".*") + BytesOf(segment.SegmentName + "_*");
        long commitBytes = BytesOf("segments_*");
        long statsBytes = BytesOf("stats_*");
        Assert.True(segmentBytes > 0 && commitBytes > 0 && statsBytes > 0);
        Assert.Equal(segmentBytes, segment.TotalSizeBytes);
        Assert.Equal(commitBytes, report.CommitFileSizeBytes);
        Assert.Equal(statsBytes, report.StatsFileSizeBytes);
        Assert.Equal(BytesOf("*"), report.TotalSizeBytes);

        long BytesOf(string pattern) => Directory.GetFiles(_dir, pattern).Sum(static file => new FileInfo(file).Length);
    }

    /// <summary>
    /// Verifies the Calculate: Formatted Size Is Readable scenario.
    /// </summary>
    [Fact(DisplayName = "Calculate: Formatted Size Is Readable")]
    public void Calculate_FormattedSize_IsReadable()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "format test"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        var report = IndexSizeCalculator.Calculate(_dir);
        Assert.False(string.IsNullOrEmpty(report.TotalSizeFormatted));
        Assert.Equal(Directory.GetFiles(_dir).Sum(static file => new FileInfo(file).Length), report.TotalSizeBytes);
        foreach (var (bytes, text) in new (long, string)[]
        {
            (0, "0 B"), (1023, "1023 B"), (1024, "1.0 KB"), (1536, "1.5 KB"), (1024 * 1024, "1.0 MB"),
            (5L * 1024 * 1024 / 2, "2.5 MB"), (1024L * 1024 * 1024, "1.00 GB"), (5L * 1024 * 1024 * 1024 / 4, "1.25 GB"),
        })
            Assert.Equal(text, new IndexSizeReport { DirectoryPath = _dir, TotalSizeBytes = bytes }.TotalSizeFormatted);
    }

    /// <summary>
    /// Verifies the Calculate: Missing Directory Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Calculate: Missing Directory Throws")]
    public void Calculate_MissingDirectory_Throws()
    {
        Assert.Throws<DirectoryNotFoundException>(
            () => IndexSizeCalculator.Calculate(Path.Combine(_dir, "nonexistent")));
    }

    /// <summary>
    /// Verifies the Searcher Get Index Size: Works scenario.
    /// </summary>
    [Fact(DisplayName = "Searcher Get Index Size: Works")]
    public void SearcherGetIndexSize_Works()
    {
        using var writer = new IndexWriter(new MMapDirectory(_dir), new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "searcher api test"));
        writer.AddDocument(doc);
        writer.Commit();
        writer.Dispose();

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var report = searcher.GetIndexSize();

        IndexSizeReport calculated = IndexSizeCalculator.Calculate(_dir);
        Assert.Equal(Directory.GetFiles(_dir).Sum(static file => new FileInfo(file).Length), report.TotalSizeBytes);
        Assert.Equal((calculated.TotalSizeBytes, calculated.CommitFileSizeBytes, calculated.StatsFileSizeBytes, 1),
            (report.TotalSizeBytes, report.CommitFileSizeBytes, report.StatsFileSizeBytes, report.SegmentCount));
        Assert.Equal(_dir, report.DirectoryPath);
    }
}
