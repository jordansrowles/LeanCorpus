using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics;

/// <summary>
/// Unit tests covering the IndexSizeReport.TotalSizeFormatted computed property,
/// which exercises all four FormatBytes branches (B, KB, MB, GB).
/// Also covers SegmentSizeReport.AddFile (internal) and the SegmentDataSizeBytes
/// and SegmentCount computed properties.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class IndexSizeReportFormatTests
{
    // ── FormatBytes branches ──────────────────────────────────────────────────

    [Theory(DisplayName = "Total Size: Takes the largest unit that fits")]
    [InlineData(0L, "0 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1.0 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData((1024L * 1024) - 1, "1024.0 KB")]
    [InlineData(1024L * 1024, "1.0 MB")]
    [InlineData((1024L * 1024 * 1024) - 1, "1024.0 MB")]
    [InlineData(1024L * 1024 * 1024, "1.00 GB")]
    [InlineData(1024L * 1024 * 1024 * 5 / 2, "2.50 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024 * 3, "3072.00 GB")]
    public void TotalSize_TakesTheLargestUnitThatFits(long bytes, string expected)
        => Assert.Equal(expected, new IndexSizeReport { DirectoryPath = "test", TotalSizeBytes = bytes }.TotalSizeFormatted);

    // ── Computed properties ───────────────────────────────────────────────────

    /// <summary>Verifies SegmentCount reflects the number of segments.</summary>
    [Fact(DisplayName = "IndexSizeReport: SegmentCount Reflects Segment List")]
    public void IndexSizeReport_SegmentCount_ReflectsSegmentList()
    {
        var seg1 = new SegmentSizeReport { SegmentName = "seg_0" };
        var seg2 = new SegmentSizeReport { SegmentName = "seg_1" };

        var report = new IndexSizeReport
        {
            DirectoryPath = "test",
            Segments = [seg1, seg2]
        };

        Assert.Equal(2, report.SegmentCount);
    }

    /// <summary>Verifies SegmentDataSizeBytes is the sum of all segment sizes.</summary>
    [Fact(DisplayName = "IndexSizeReport: SegmentDataSizeBytes Is Sum Of Segments")]
    public void IndexSizeReport_SegmentDataSizeBytes_IsSumOfSegments()
    {
        var seg1 = new SegmentSizeReport { SegmentName = "seg_0" };
        seg1.AddFile(".dic", 1000);
        seg1.AddFile(".pos", 500);

        var seg2 = new SegmentSizeReport { SegmentName = "seg_1" };
        seg2.AddFile(".dic", 2000);

        var report = new IndexSizeReport
        {
            DirectoryPath = "test",
            Segments = [seg1, seg2]
        };

        Assert.Equal(3500, report.SegmentDataSizeBytes);
    }

    // ── SegmentSizeReport.AddFile ─────────────────────────────────────────────

    /// <summary>Verifies AddFile accumulates size for the same extension.</summary>
    [Fact(DisplayName = "SegmentSizeReport: AddFile Accumulates Same Extension")]
    public void SegmentSizeReport_AddFile_AccumulatesSameExtension()
    {
        var seg = new SegmentSizeReport { SegmentName = "seg_0" };
        seg.AddFile(".dic", 1000);
        seg.AddFile(".dic", 500);

        Assert.Equal(1500, seg.FileSizes[".dic"]);
        Assert.Equal(1500, seg.TotalSizeBytes);
    }

    /// <summary>Verifies AddFile tracks multiple distinct extensions.</summary>
    [Fact(DisplayName = "SegmentSizeReport: AddFile Tracks Multiple Extensions")]
    public void SegmentSizeReport_AddFile_TracksMultipleExtensions()
    {
        var seg = new SegmentSizeReport { SegmentName = "seg_0" };
        seg.AddFile(".dic", 1000);
        seg.AddFile(".pos", 2000);
        seg.AddFile(".fdt", 3000);

        Assert.Equal(3, seg.FileSizes.Count);
        Assert.Equal(6000, seg.TotalSizeBytes);
    }

    /// <summary>Verifies a fresh SegmentSizeReport starts with zero size.</summary>
    [Fact(DisplayName = "SegmentSizeReport: Fresh Instance Has Zero Size")]
    public void SegmentSizeReport_FreshInstance_HasZeroSize()
    {
        var seg = new SegmentSizeReport { SegmentName = "seg_0" };
        Assert.Equal(0, seg.TotalSizeBytes);
        Assert.Empty(seg.FileSizes);
    }
}
