using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>A cursor finds the positions of a document by skipping those before it, whichever way it got there.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class PostingsPositionsTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Postings: A cursor reads the positions of the document it is at")]
    [InlineData(1, 1, false, false)]
    [InlineData(2, 5, false, true)]
    [InlineData(3, 300, false, false)]
    [InlineData(4, 300, true, false)]
    [InlineData(5, 2_000, true, true)]
    [InlineData(6, 2_000, false, true)]
    [InlineData(7, 66_000, false, false)] // More than are decoded at once.
    [InlineData(8, 66_000, true, false)]
    [InlineData(9, 2_000, true, false, true)] // The number of positions is stored, as when a merge does not know it.
    [InlineData(10, 66_000, false, false, true)]
    public void Cursor_ReadsThePositionsOfItsDocument(int seed, int count, bool payloads, bool oldLayout, bool storedCounts = false)
    {
        var random = new Random(seed); // NOSONAR: S2245, repeatable test data.
        Posting[] postings = RandomPostings(random, count, payloads);
        var (path, offset, _) = Write(postings, payloads, oldLayout, storedCounts);
        using var input = new IndexInput(path);
        using var cursor = PostingsEnum.CreateWithPositions(input, offset);
        Assert.Equal(count, cursor.DocFreq);

        for (int round = 0; round < 12; round++)
        {
            cursor.Reset();
            Assert.Equal([], cursor.GetCurrentPositions().ToArray());
            // Some rounds read every document, others jump and leave most positions alone.
            int longestJump = round % 3 == 0 ? 1 : random.Next(2, count + 2);
            for (int index = -1; ;)
            {
                index += random.Next(1, longestJump + 1);
                if (index >= count)
                {
                    Assert.False(cursor.Advance(postings[^1].Document + 1));
                    Assert.Equal([], cursor.GetCurrentPositions().ToArray());
                    break;
                }

                if (longestJump == 1)
                    Assert.True(cursor.MoveNext());
                else // Any number after the document before leads to the same one.
                    Assert.True(cursor.Advance(random.Next(index == 0 ? 0 : postings[index - 1].Document + 1, postings[index].Document + 1)));
                Assert.Equal(postings[index].Document, cursor.DocId);
                Assert.Equal(postings[index].Positions.Length, cursor.Freq);
                if (random.Next(3) == 0)
                    continue;
                for (int time = 0; time < 2; time++)
                    Assert.Equal(postings[index].Positions, cursor.GetCurrentPositions().ToArray());
                for (int i = 0; i < postings[index].Positions.Length; i++)
                    Assert.Equal(postings[index].Payloads[i], cursor.GetPayload(i).ToArray());
                Assert.True(cursor.GetPayload(postings[index].Positions.Length).IsEmpty);
            }
        }
    }

    [Fact(DisplayName = "Postings: A copy that is behind the original still reads its own positions")]
    public void Copy_BehindTheOriginal_ReadsItsOwnPositions()
    {
        var random = new Random(9); // NOSONAR: S2245, repeatable test data.
        Posting[] postings = RandomPostings(random, 100, payloads: false);
        var (path, offset, _) = Write(postings, payloads: false, oldLayout: false);
        using var input = new IndexInput(path);
        using var original = PostingsEnum.CreateWithPositions(input, offset);
        Assert.True(original.Advance(postings[10].Document));
        var copy = original;
        Assert.True(original.Advance(postings[90].Document));

        Assert.Equal(postings[90].Positions, original.GetCurrentPositions().ToArray());
        Assert.Equal(postings[10].Positions, copy.GetCurrentPositions().ToArray());
        Assert.Equal(postings[90].Positions, original.GetCurrentPositions().ToArray());
    }

    [Theory(DisplayName = "Postings: Damaged positions are reported, whether they are read or skipped")]
    [InlineData(false, 0)]
    [InlineData(false, 9)]
    [InlineData(true, 0)]
    [InlineData(true, 9)]
    public void DamagedPositions_Throw(bool payloads, int index)
    {
        var random = new Random(3); // NOSONAR: S2245, repeatable test data.
        Posting[] postings = RandomPostings(random, 10, payloads);
        var (path, offset, positionsStart) = Write(postings, payloads, oldLayout: true);
        byte[] bytes = File.ReadAllBytes(path);
        byte[][] damages =
        [
            [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], // No number is that long.
            [0xFF, 0xFF, 0xFF, 0xFF, 0x0F], // The number is negative.
            [0xFF, 0xFF, 0xFF, 0xFF, 0x07], // More positions than the file has bytes.
        ];
        foreach (byte[] damage in damages)
        {
            byte[] damaged = [.. bytes];
            damage.CopyTo(damaged, positionsStart);
            string damagedPath = path + ".damaged";
            File.WriteAllBytes(damagedPath, damaged);
            using var input = new IndexInput(damagedPath);
            using var cursor = PostingsEnum.CreateWithPositions(input, offset);
            Assert.True(cursor.Advance(postings[index].Document));
            Assert.Throws<InvalidDataException>(() => cursor.GetCurrentPositions());
            Assert.Throws<InvalidDataException>(() => cursor.GetCurrentPositions());
        }
    }

    [Fact(DisplayName = "Postings: Positions that stop before the last document are reported")]
    public void TruncatedPositions_Throw()
    {
        var random = new Random(5); // NOSONAR: S2245, repeatable test data.
        foreach (bool payloads in (bool[])[false, true])
        {
            Posting[] postings = RandomPostings(random, 10, payloads);
            var (path, offset, positionsStart) = Write(postings, payloads, oldLayout: true);
            byte[] bytes = File.ReadAllBytes(path);
            for (int length = positionsStart + 1; length < bytes.Length; length++)
            {
                string shortPath = $"{path}.{length}";
                File.WriteAllBytes(shortPath, bytes[..length]);
                using var input = new IndexInput(shortPath);
                using var cursor = PostingsEnum.CreateWithPositions(input, offset);
                Assert.True(cursor.Advance(postings[^1].Document));
                Assert.Throws<InvalidDataException>(() => cursor.GetCurrentPositions());
            }
        }
    }

    private static Posting[] RandomPostings(Random random, int count, bool payloads)
    {
        var postings = new Posting[count];
        int document = -1;
        for (int i = 0; i < count; i++)
        {
            document += random.Next(4) == 0 ? random.Next(1, 50) : 1;
            int[] positions = new int[random.Next(12) == 0 ? random.Next(1, 200) : random.Next(1, 7)];
            bool far = random.Next(4) == 0;
            int position = 0;
            for (int j = 0; j < positions.Length; j++)
                positions[j] = position += far && random.Next(4) == 0 ? random.Next(3_000_000) : random.Next(128);
            byte[][] values = [.. positions.Select(_ => new byte[payloads ? random.Next(30) == 0 ? random.Next(300) : random.Next(3) : 0])];
            foreach (byte[] value in values)
                random.NextBytes(value);
            postings[i] = new Posting(document, positions, values);
        }

        return postings;
    }

    /// <summary>Writes one term. The old layout puts its positions at the very end of the file.</summary>
    private (string Path, long Offset, int PositionsStart) Write(Posting[] postings, bool payloads, bool oldLayout, bool storedCounts = false)
    {
        string path = Path.Combine(fixture.Path, $"{Guid.NewGuid():N}.pos");
        return oldLayout ? WriteOldLayout(path, postings, payloads) : (path, WriteTerm(path, postings, payloads, storedCounts), 0);
    }

    private static long WriteTerm(string path, Posting[] postings, bool payloads, bool storedCounts)
    {
        using var output = new IndexOutput(path);
        using var scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);
        var encoder = new PostingsTermEncoder(output);
        encoder.StartTerm(hasFreqs: true, hasPositions: true, payloads);
        foreach (var posting in postings)
            encoder.AddPosting(posting.Document, posting.Positions.Length, norm: 0, storedCounts ? -1 : posting.Positions.Length);
        Assert.Equal(storedCounts, encoder.FinishDocuments());
        foreach (var posting in postings)
            encoder.WritePositions(posting.Positions, posting.Payloads);
        return encoder.FinishTerm();
    }

    private static (string Path, long Offset, int PositionsStart) WriteOldLayout(string path, Posting[] postings, bool payloads)
    {
        long skipStart;
        using (var scratch = new IndexOutput(path))
        {
            using var writer = new BlockPostingsWriter(scratch, PostingsFileHeader.V4);
            writer.StartTerm();
            foreach (var posting in postings)
                writer.AddPosting(posting.Document, posting.Positions.Length, norm: 0);
            skipStart = writer.FinishTerm().SkipOffset;
        }

        byte[] documents = File.ReadAllBytes(path);
        using var output = new BinaryWriter(File.Create(path));
        output.Write(PostingsFileHeader.V3);
        long offset = output.BaseStream.Position;
        output.Write(postings.Length);
        output.Write(offset + sizeof(int) + sizeof(long) + 3 + skipStart);
        output.Write(true);
        output.Write(true);
        output.Write(payloads);
        output.Write(documents);
        int positionsStart = (int)output.BaseStream.Position;
        foreach (var posting in postings)
        {
            output.Write7BitEncodedInt(posting.Positions.Length);
            int previous = 0;
            for (int i = 0; i < posting.Positions.Length; i++)
            {
                output.Write7BitEncodedInt(posting.Positions[i] - previous);
                previous = posting.Positions[i];
                if (!payloads)
                    continue;
                output.Write7BitEncodedInt(posting.Payloads[i].Length);
                output.Write(posting.Payloads[i]);
            }
        }

        return (path, offset, positionsStart);
    }

    private sealed record Posting(int Document, int[] Positions, byte[][] Payloads);
}
