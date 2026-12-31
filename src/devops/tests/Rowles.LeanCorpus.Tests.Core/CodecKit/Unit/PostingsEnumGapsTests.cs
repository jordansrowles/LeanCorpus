using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;
using System.Buffers;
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

    [Theory(DisplayName = "PostingsEnum: Create Iterates DocIds And Frequencies")]
    [InlineData(3)]
    [InlineData(128)]
    [InlineData(400)]
    public void Create_IteratesDocIdsAndFrequencies(int count)
    {
        var (path, offset) = WriteCurrentFormatPostings(count);
        using var input = new IndexInput(path);
        using var postings = PostingsEnum.Create(input, offset);

        for (int i = 0; i < count; i++)
        {
            Assert.True(postings.MoveNext());
            Assert.Equal(Posting(i), (postings.DocId, postings.Freq));
        }

        Assert.False(postings.MoveNext());
    }

    [Theory(DisplayName = "PostingsEnum: Combined MoveNext Returns DocIds And Frequencies")]
    [InlineData(3)]
    [InlineData(128)]
    [InlineData(400)]
    public void Create_CombinedMoveNext_ReturnsDocIdsAndFrequencies(int count)
    {
        var (path, offset) = WriteCurrentFormatPostings(count);
        using var input = new IndexInput(path);
        using var postings = PostingsEnum.Create(input, offset);

        for (int i = 0; i < count; i++)
        {
            Assert.True(postings.MoveNext(out int document, out int frequency));
            Assert.Equal(Posting(i), (document, frequency));
        }

        Assert.False(postings.MoveNext(out int noDocument, out int noFrequency));
        Assert.Equal((-1, 1), (noDocument, noFrequency));
    }

    [Theory(DisplayName = "PostingsEnum: Create Advance Seeks To Target DocId")]
    [InlineData(3)]
    [InlineData(128)]
    [InlineData(1000)]
    public void Create_Advance_SeeksToTargetDocId(int count)
    {
        var (path, offset) = WriteCurrentFormatPostings(count);
        using var input = new IndexInput(path);
        int last = Posting(count - 1).Document;
        for (int target = 0; target <= last + 1; target += count > 3 ? 37 : 1)
        {
            using var postings = PostingsEnum.Create(input, offset);
            var expected = Enumerable.Range(0, count).Select(Posting).Where(posting => posting.Document >= target).ToArray();

            Assert.Equal(expected.Length > 0, postings.Advance(target));
            if (expected.Length == 0)
                continue;
            Assert.Equal(expected[0], (postings.DocId, postings.Freq));

            // And on from there.
            Assert.Equal(expected.Length > 1, postings.MoveNext());
            if (expected.Length > 1)
                Assert.Equal(expected[1], (postings.DocId, postings.Freq));
            Assert.False(postings.Advance(last + 1));
        }
    }

    [Theory(DisplayName = "PostingsEnum: Create Reset Rewinds Cursor")]
    [InlineData(3)]
    [InlineData(400)]
    public void Create_Reset_RewindsCursor(int count)
    {
        var (path, offset) = WriteCurrentFormatPostings(count);
        using var input = new IndexInput(path);
        using var postings = PostingsEnum.Create(input, offset);
        foreach (int moves in new[] { 1, count - 1, count, count + 1 })
        {
            for (int i = 0; i < moves; i++)
                postings.MoveNext();

            postings.Reset();

            for (int i = 0; i < count; i++)
            {
                Assert.True(postings.MoveNext());
                Assert.Equal(Posting(i), (postings.DocId, postings.Freq));
            }

            postings.Reset();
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

        // An array that was given back twice would now be handed out twice.
        var rented = Enumerable.Range(0, 64).Select(static _ => ArrayPool<int>.Shared.Rent(128)).ToArray();
        Assert.Equal(rented.Length, rented.Distinct(ReferenceEqualityComparer.Instance).Count());
        foreach (int[] array in rented)
            ArrayPool<int>.Shared.Return(array);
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
        using var output = new IndexOutput(path);
        using var scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);
        var encoder = new PostingsTermEncoder(output);
        encoder.StartTerm(hasFreqs: true, hasPositions: true, hasPayloads: false);
        encoder.AddPosting(0, first.Length, norm: 0, first.Length);
        encoder.AddPosting(1, second.Length, norm: 0, second.Length);
        encoder.FinishDocuments();
        encoder.WritePositions(first);
        encoder.WritePositions(second);
        return (path, encoder.FinishTerm());
    }

    /// <summary>The first three are 2 once, 5 twice and 9 three times.</summary>
    private static (int Document, int Frequency) Posting(int i) => (i * 3 + 2 + i / 2, i % 9 + 1);

    private (string Path, long Offset) WriteCurrentFormatPostings(int count = 3)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pos");

        long offset;
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);

            var encoder = new PostingsTermEncoder(output);
            encoder.StartTerm(hasFreqs: true, hasPositions: false, hasPayloads: false);
            for (int i = 0; i < count; i++)
                encoder.AddPosting(Posting(i).Document, Posting(i).Frequency, 0, positionCount: 0);
            offset = encoder.FinishTerm();
        }

        return (path, offset);
    }

}
