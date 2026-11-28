using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Verifies that enumerating one segment's files uses a segment-ID prefix pattern, returns exactly the
/// files the segment owns when other segment IDs share that prefix, and falls back to a full listing
/// for segment IDs that are not plain file names.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentFileSetEnumerationTests
{
    [Theory(DisplayName = "Enumeration pattern: plain segment IDs use a prefix, others list every file")]
    [InlineData("seg_1", "seg_1*")]
    [InlineData("seg_10", "seg_10*")]
    [InlineData("sub/seg_1", "*")]
    [InlineData("sub\\seg_1", "*")]
    [InlineData("/seg_1", "*")]
    [InlineData("seg_*", "*")]
    [InlineData("seg_?", "*")]
    public void EnumerationPattern_SelectsPrefixOnlyForPlainNames(string segmentId, string expected)
        => Assert.Equal(expected, SegmentFileSet.EnumerationPattern(segmentId));

    [Fact(DisplayName = "Enumerate: returns only the owned files when segment IDs share a prefix")]
    public void Enumerate_SharedPrefix_ReturnsOnlyOwnedFiles()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (string name in new[]
            {
                "seg_1.seg", "seg_1.pos", "seg_1_gen_2.del",
                "seg_10.seg", "seg_10.pos", "seg_11_gen_1.del", "segments_3",
            })
            {
                File.WriteAllBytes(Path.Combine(dir, name), [1]);
            }

            var files = SegmentFileSet.Enumerate(dir, "seg_1").FileNames;

            Assert.Equal(["seg_1.pos", "seg_1.seg", "seg_1_gen_2.del"], files);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact(DisplayName = "Enumerate: a segment ID with a directory part owns nothing and does not throw")]
    public void Enumerate_SegmentIdWithDirectoryPart_ReturnsEmpty()
    {
        var dir = RepositoryTemporaryStorage.NewPath("tests");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "seg_1.seg"), [1]);

            Assert.Empty(SegmentFileSet.Enumerate(dir, "sub/seg_1").FileNames);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
