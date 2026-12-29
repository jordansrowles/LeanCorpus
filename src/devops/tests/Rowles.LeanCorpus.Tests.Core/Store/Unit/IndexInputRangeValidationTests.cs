using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class IndexInputRangeValidationTests : IDisposable
{
    private readonly string _dir;

    public IndexInputRangeValidationTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_iirv_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    [Fact(DisplayName = "IndexInput: Seek Rejects Positions Outside Mapped Range")]
    public void Seek_RejectsPositionsOutsideMappedRange()
    {
        using var input = OpenInput([1, 2, 3, 4]);

        Assert.Throws<ArgumentOutOfRangeException>(() => input.Seek(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.Seek(input.Length + 1));
        Assert.Equal(0, input.Position);
    }

    [Fact(DisplayName = "IndexInput: Ref Readers Reject Negative Cursors")]
    public void RefReaders_RejectNegativeCursors()
    {
        using var input = OpenInput([1, 2, 3, 4, 5, 6, 7, 8]);
        var ints = new int[1];
        var singles = new float[1];

        long position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadByte(ref position));
        Assert.Equal(-1, position);

        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadBoolean(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadSpan(1, ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadInt32(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadInt32Array(ints, 1, ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadInt64(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadSingle(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadSingleArray(singles, 1, ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadLengthPrefixedString(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadVarInt(ref position));
        position = -1;
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadVarIntFast(ref position));
    }

    [Fact(DisplayName = "IndexInput: Negative Counts Are Rejected Before Pointer Arithmetic")]
    public void Readers_RejectNegativeCounts()
    {
        using var input = OpenInput([1, 2, 3, 4]);
        var ints = new int[1];
        var singles = new float[1];
        long position = 0;

        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadBytes(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadSpan(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadInt32Array(ints, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadSingleArray(singles, -1, ref position));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.ReadUtf8String(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.CompareUtf8BytesAndAdvance(-1, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.CompareCharsAndAdvance(-1, []));
    }

    [Fact(DisplayName = "IndexInput: Huge Counts Fail Before Allocation or Pointer Arithmetic")]
    public void Readers_RejectHugeCounts()
    {
        using var input = OpenInput([1, 2, 3, 4]);
        var ints = new int[1];
        var singles = new float[1];
        long position = 0;

        Assert.Throws<EndOfStreamException>(() => input.ReadBytes(int.MaxValue));
        Assert.Throws<EndOfStreamException>(() => input.ReadSpan(int.MaxValue));
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32Array(ints, int.MaxValue));
        Assert.Throws<EndOfStreamException>(() => input.ReadSingleArray(singles, int.MaxValue, ref position));
        Assert.Equal(0, input.Position);
        Assert.Equal(0, position);
    }

    [Fact(DisplayName = "IndexInput: Overflowed Ref Cursors Fail Before Pointer Arithmetic")]
    public void RefReaders_RejectOverflowedCursors()
    {
        using var input = OpenInput([1, 2, 3, 4, 5, 6, 7, 8]);
        var ints = new int[1];
        var singles = new float[1];

        long position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadByte(ref position));
        Assert.Equal(long.MaxValue, position);

        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadSpan(1, ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32Array(ints, 1, ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadInt64(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadSingle(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadSingleArray(singles, 1, ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadVarInt(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadVarIntFast(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadLengthPrefixedString(ref position));
        position = long.MaxValue;
        Assert.Throws<EndOfStreamException>(() => input.ReadBoolean(ref position));
    }

    [Fact(DisplayName = "IndexInput: Readers Throw ObjectDisposedException After Dispose")]
    public void Readers_AfterDispose_ThrowObjectDisposedException()
    {
        var input = OpenInput(new byte[64]);
        input.Dispose();

        long position = 0;
        Assert.All(new Action[]
        {
            () => input.Seek(0), () => input.Prefetch(), () => input.ReadByte(), () => input.ReadBoolean(), () => input.ReadBytes(1),
            () => input.ReadBytes(new byte[1]), () => input.ReadBytesAt(0, 1), () => input.ReadSpan(1), () => input.BorrowSpan(1),
            () => input.ReadInt32(), () => input.ReadInt32Array(new int[1], 1), () => input.ReadInt64(), () => input.ReadSingle(),
            () => input.ReadDouble(), () => input.ReadLengthPrefixedString(), () => input.ReadUtf8String(1), () => input.ReadVarInt(),
            () => input.ReadVarIntFast(), () => input.CompareUtf8BytesAndAdvance(1, "a"u8), () => input.CompareCharsAndAdvance(1, "a"),
            () => input.ReadPackedUnsigned(0, 0, 8), () => input.OpenSlice(0, 1), () => input.OpenSharedSlice(0, 1),
            () => input.ReadByte(ref position), () => input.ReadBoolean(ref position), () => input.ReadSpan(1, ref position),
            () => input.ReadInt32(ref position), () => input.ReadInt32Array(new int[1], 1, ref position), () => input.ReadInt64(ref position),
            () => input.ReadSingle(ref position), () => input.ReadSingleArray(new float[1], 1, ref position),
            () => input.ReadLengthPrefixedString(ref position), () => input.ReadVarInt(ref position), () => input.ReadVarIntFast(ref position),
        }, static read => Assert.Throws<ObjectDisposedException>(read));
        Assert.Equal(0, position);
    }

    private IndexInput OpenInput(byte[] bytes)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".dat");
        File.WriteAllBytes(path, bytes);
        return new IndexInput(path);
    }
}
