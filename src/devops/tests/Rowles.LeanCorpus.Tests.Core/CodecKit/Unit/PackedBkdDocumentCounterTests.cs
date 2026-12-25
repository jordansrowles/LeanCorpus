using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Codecs.PackedBkd.Internal;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;

/// <summary>
/// Documents with spatial values are counted with one bit each, or by sorting them in a temporary file when the bits do
/// not fit in the memory left for the build. Both are compared with a set.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class PackedBkdDocumentCounterTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private static readonly PackedBkdConfig s_config = new(2, 2, 4, 16);

    [Theory(DisplayName = "Packed BKD Document Counter: Memory and file counts match a set")]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(300, 90)]
    [InlineData(1_500, 700)]
    [InlineData(1_500, 100_000)]
    [InlineData(1_200, int.MaxValue)]
    public void Count_MatchesASet(int records, int documents)
    {
        var random = new Random(records + documents); // NOSONAR: S2245, repeatable test data.
        int[] ids = [.. Enumerable.Range(0, records).Select(_ => random.Next(documents))];
        int expected = ids.ToHashSet().Count;
        string spill = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));

        long bits = (((long)ids.Max() - ids.Min()) / 64) + 1;
        if (bits < 1 << 20)
        {
            var plenty = new PackedBkdBuildMemoryTracker(long.MaxValue);
            Assert.Equal(expected, Count(ids, plenty, spill));
            Assert.Equal(0, plenty.CurrentBytes);
            Assert.InRange(plenty.PeakBytes, bits * sizeof(ulong), Math.Max(128, bits * 2 * sizeof(ulong)));
            Assert.False(Directory.Exists(spill), "Counting in memory needs no file.");
        }

        // Enough for the two values the file sort holds, but not for the smallest set of bits.
        var little = new PackedBkdBuildMemoryTracker(2 * sizeof(int));
        Assert.Equal(expected, Count(ids, little, spill));
        Assert.Equal(0, little.CurrentBytes);
        Assert.Equal(2 * sizeof(int), little.PeakBytes);
        Assert.Empty(Directory.GetFiles(spill));
    }

    [Fact(DisplayName = "Packed BKD Document Counter: A build without memory fails and leaves nothing behind")]
    public void Count_WithoutMemory_LeavesNothingBehind()
    {
        string spill = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        var none = new PackedBkdBuildMemoryTracker(0);
        Assert.Throws<OutOfMemoryException>(() => Count([3, 1, 2], none, spill));
        Assert.Equal(0, none.CurrentBytes);
        Assert.Empty(Directory.GetFiles(spill));
    }

    [Theory(DisplayName = "Packed BKD Document Counter: A cancelled count stops and leaves nothing behind")]
    [InlineData(long.MaxValue)]
    [InlineData(2 * sizeof(int))]
    public void Count_WhenCancelled_LeavesNothingBehind(long budget)
    {
        string spill = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(spill);
        var tracker = new PackedBkdBuildMemoryTracker(budget);
        int[] ids = [.. Enumerable.Range(0, 5_000)];
        // Both ways read the source twice. Each pass is stopped part way through.
        foreach (int reads in new[] { 1_500, 6_500 })
        {
            using var cancellation = new CancellationTokenSource();
            var source = new CancellingSource(new PackedBkdMemoryRecordSource(Records(ids), s_config.RecordBytes), cancellation, reads);
            Assert.Throws<OperationCanceledException>(
                () => PackedBkdDocumentCounter.Count(source, s_config, tracker, spill, cancellation.Token));
            Assert.Equal(0, tracker.CurrentBytes);
            Assert.Empty(Directory.GetFiles(spill));
        }
    }

    private static int Count(int[] ids, PackedBkdBuildMemoryTracker tracker, string spill)
        => PackedBkdDocumentCounter.Count(
            new PackedBkdMemoryRecordSource(Records(ids), s_config.RecordBytes), s_config, tracker, spill, CancellationToken.None);

    private static byte[] Records(int[] ids)
    {
        var records = new byte[ids.Length * s_config.RecordBytes];
        records.AsSpan().Fill(0xA5);
        for (int i = 0; i < ids.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(records.AsSpan((i * s_config.RecordBytes) + s_config.PackedBytesLength), ids[i]);
        return records;
    }

    private sealed class CancellingSource(PackedBkdMemoryRecordSource records, CancellationTokenSource cancellation, int reads)
        : IPackedBkdRecordSource
    {
        private int _reads;

        public int Count => records.Count;

        public void Read(int index, Span<byte> destination)
        {
            if (++_reads == reads)
                cancellation.Cancel();
            records.Read(index, destination);
        }
    }
}
