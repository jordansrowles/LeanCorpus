using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;
using System.Text;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class PostingsEnumGapsTests : IDisposable
{
    private readonly string _dir;

    public PostingsEnumGapsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "pe_gaps_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact(DisplayName = "PostingsEnum: ValidateFileHeader Valid Header Returns Version")]
    public void ValidateFileHeader_ValidHeader_ReturnsVersion()
    {
        var path = Path.Combine(_dir, "test_valid.pos");
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);
        }
        using var input = new IndexInput(path);
        byte version = PostingsEnum.ValidateFileHeader(input);
        Assert.Equal(CodecConstants.PostingsVersion, version);
    }

    [Fact(DisplayName = "PostingsEnum: ValidateFileHeader Unsupported Version Throws")]
    public void ValidateFileHeader_UnsupportedVersion_Throws()
    {
        var path = Path.Combine(_dir, "test_future.pos");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((byte)99); // version = 99 (unsupported)
            bw.Write((byte)0);  // body length VarInt = 0
        }

        using var input = new IndexInput(path);
        Assert.Throws<InvalidDataException>(() => PostingsEnum.ValidateFileHeader(input));
    }

    [Fact(DisplayName = "PostingsEnum: Create Iterates DocIds And Frequencies")]
    public void Create_IteratesDocIdsAndFrequencies()
    {
        var (path, offset) = WriteCurrentFormatPostings();
        using var input = new IndexInput(path);
        var pe = PostingsEnum.Create(input, offset);
        try
        {
            Assert.True(pe.MoveNext());
            Assert.Equal(2, pe.DocId);

            Assert.True(pe.MoveNext());
            Assert.Equal(5, pe.DocId);

            Assert.True(pe.MoveNext());
            Assert.Equal(9, pe.DocId);

            Assert.False(pe.MoveNext());
        }
        finally
        {
            pe.Dispose();
        }
    }

    [Fact(DisplayName = "PostingsEnum: Combined MoveNext Returns DocIds And Frequencies")]
    public void Create_CombinedMoveNext_ReturnsDocIdsAndFrequencies()
    {
        var (path, offset) = WriteCurrentFormatPostings();
        using var input = new IndexInput(path);
        using var pe = PostingsEnum.Create(input, offset);

        Assert.True(pe.MoveNext(out int firstDocId, out int firstFrequency));
        Assert.Equal(2, firstDocId);
        Assert.Equal(1, firstFrequency);

        Assert.True(pe.MoveNext(out int secondDocId, out int secondFrequency));
        Assert.Equal(5, secondDocId);
        Assert.Equal(2, secondFrequency);

        Assert.True(pe.MoveNext(out int thirdDocId, out int thirdFrequency));
        Assert.Equal(9, thirdDocId);
        Assert.Equal(3, thirdFrequency);

        Assert.False(pe.MoveNext(out int exhaustedDocId, out int exhaustedFrequency));
        Assert.Equal(-1, exhaustedDocId);
        Assert.Equal(1, exhaustedFrequency);
    }

    [Fact(DisplayName = "PostingsEnum: Create Advance Seeks To Target DocId")]
    public void Create_Advance_SeeksToTargetDocId()
    {
        var (path, offset) = WriteCurrentFormatPostings();
        using var input = new IndexInput(path);
        var pe = PostingsEnum.Create(input, offset);
        try
        {
            Assert.True(pe.MoveNext());
            Assert.Equal(2, pe.DocId);

            // Advance to doc id 5
            Assert.True(pe.Advance(5));
            Assert.Equal(5, pe.DocId);

            // Advance past end
            Assert.False(pe.Advance(100));
            Assert.True(pe.DocId >= 100 || pe.DocId == int.MinValue);
        }
        finally
        {
            pe.Dispose();
        }
    }

    [Fact(DisplayName = "PostingsEnum: Create Reset Rewinds Cursor")]
    public void Create_Reset_RewindsCursor()
    {
        var (path, offset) = WriteCurrentFormatPostings();
        using var input = new IndexInput(path);
        var pe = PostingsEnum.Create(input, offset);
        try
        {
            Assert.True(pe.MoveNext());
            Assert.Equal(2, pe.DocId);

            pe.Reset();

            Assert.True(pe.MoveNext());
            Assert.Equal(2, pe.DocId);
        }
        finally
        {
            pe.Dispose();
        }
    }

    [Fact(DisplayName = "PostingsEnum: Disposing One Copy Invalidates Every Copy Exactly Once")]
    public void Dispose_Copy_InvalidatesEveryCopy()
    {
        var (path, offset) = WriteCurrentFormatPostings();
        using var input = new IndexInput(path);
        var original = PostingsEnum.CreateWithPositions(input, offset);
        var copy = original;

        original.Dispose();

        Assert.Equal(-1, copy.DocId);
        Assert.Equal(1, copy.Freq);
        Assert.False(copy.Advance(2));
        copy.Reset();
        Assert.True(copy.GetPayload(0).IsEmpty);
        Assert.Throws<ObjectDisposedException>(() => copy.MoveNext());
        Assert.Throws<ObjectDisposedException>(() => copy.MoveNext(out _, out _));

        copy.Dispose();
    }

    [Theory(DisplayName = "PostingsEnum: Reading Positions Through A Copy Keeps The Original's Positions")]
    [InlineData(1)]
    [InlineData(400)]
    public void GetCurrentPositions_AfterACopyMoved_StillBelongToTheDocument(int count)
    {
        // With many positions the shared buffer has to grow.
        int[] second = Enumerable.Range(0, count).Select(static i => 9 + i * 3).ToArray();
        var (path, offset) = WritePostingsWithPositions([3], second);
        using var input = new IndexInput(path);
        using var original = PostingsEnum.CreateWithPositions(input, offset);
        Assert.True(original.MoveNext());
        Assert.Equal([3], original.GetCurrentPositions().ToArray());

        var copy = original;
        Assert.True(copy.MoveNext());
        Assert.Equal(second, copy.GetCurrentPositions().ToArray());

        Assert.Equal(0, original.DocId);
        Assert.Equal([3], original.GetCurrentPositions().ToArray());
        Assert.Equal(1, copy.DocId);
        Assert.Equal(second, copy.GetCurrentPositions().ToArray());
    }

    /// <summary>Writes a term of two documents, 0 and 1, with the given positions.</summary>
    private (string Path, long Offset) WritePostingsWithPositions(int[] first, int[] second)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pos");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(CodecConstants.PostingsVersion);
        // The last block: two documents, the steps between their numbers, and each frequency less one.
        writer.Write7BitEncodedInt(2);
        writer.Write7BitEncodedInt(0);
        writer.Write7BitEncodedInt(1);
        writer.Write7BitEncodedInt(first.Length - 1);
        writer.Write7BitEncodedInt(second.Length - 1);
        long skipOffset = writer.BaseStream.Position;
        writer.Write(0);
        foreach (int[] positions in (int[][])[first, second])
        {
            writer.Write7BitEncodedInt(positions.Length);
            int previous = 0;
            foreach (int position in positions)
            {
                writer.Write7BitEncodedInt(position - previous);
                previous = position;
            }
        }

        long offset = writer.BaseStream.Position;
        writer.Write((long)sizeof(byte));
        writer.Write(2);
        writer.Write(skipOffset);
        writer.Write(true);
        writer.Write(true);
        writer.Write(false);
        return (path, offset);
    }

    private (string Path, long Offset) WriteCurrentFormatPostings()
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pos");

        long offset;
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);

            long bodyOffset = output.Position;
            using var blockWriter = new BlockPostingsWriter(output);
            blockWriter.StartTerm();
            blockWriter.AddPosting(2, 1);
            blockWriter.AddPosting(5, 2);
            blockWriter.AddPosting(9, 3);
            var meta = blockWriter.FinishTerm();
            offset = output.Position;
            output.WriteInt64(bodyOffset);
            output.WriteInt32(meta.DocFreq);
            output.WriteInt64(meta.SkipOffset);
            output.WriteBoolean(true);
            output.WriteBoolean(false);
            output.WriteBoolean(false);
        }

        return (path, offset);
    }

}
