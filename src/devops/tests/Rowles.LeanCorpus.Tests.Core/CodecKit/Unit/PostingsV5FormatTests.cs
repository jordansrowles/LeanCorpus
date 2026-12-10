using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

/// <summary>
/// Pins the version 5 postings layout with hand-derived bytes and checks its corruption handling.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
public sealed class PostingsV5FormatTests : IDisposable
{
    private readonly string _dir = RepositoryTemporaryStorage.NewPath("tests", "postings_v5_");

    public PostingsV5FormatTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_dir);

    #region Literal layout

    [Fact(DisplayName = "Postings v5: literal bytes for docs-only, inline singleton and explicit-count terms")]
    public void LiteralLayout_MatchesHandDerivedBytes()
    {
        string path = Path.Combine(_dir, "literal.pos");
        long bodyStart;
        long[] offsets = new long[3];
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, PostingsFileHeader.V5);
            bodyStart = output.Position;
            var encoder = new PostingsTermEncoder(output);

            // Docs only: tail deltas without a count or frequencies, then flags, docFreq, docBytes.
            encoder.StartTerm(hasFreqs: false, hasPositions: false, hasPayloads: false);
            encoder.AddPosting(3, 1, 0, 0);
            encoder.AddPosting(7, 1, 0, 0);
            encoder.AddPosting(8, 1, 0, 0);
            offsets[0] = encoder.FinishTerm();

            // Inline singleton with derived counts: position deltas, then the record carries doc, freq and length.
            encoder.StartTerm(hasFreqs: true, hasPositions: true, hasPayloads: false);
            encoder.AddPosting(5, 2, 0, 2);
            encoder.FinishDocuments();
            encoder.WritePositions([1, 4]);
            offsets[1] = encoder.FinishTerm();

            // A position count that differs from the frequency forces explicit counts.
            encoder.StartTerm(hasFreqs: true, hasPositions: true, hasPayloads: false);
            encoder.AddPosting(0, 1, 0, 1);
            encoder.AddPosting(2, 2, 0, 1);
            Assert.True(encoder.FinishDocuments());
            encoder.WritePositions([2]);
            encoder.WritePositions([0]);
            offsets[2] = encoder.FinishTerm();
        }

        // The legacy streaming frame ends with an Int64 body length trailer.
        byte[] body = File.ReadAllBytes(path)[(int)bodyStart..^sizeof(long)];
        Assert.Equal(
            "030401" + "000303" +
            "0103" + "13050202" +
            "00020001" + "01020100" + "0B020404",
            Convert.ToHexString(body));
        Assert.Equal([bodyStart + 3, bodyStart + 8, bodyStart + 20], offsets);

        using var input = new IndexInput(path);
        Assert.Equal(PostingsFileHeader.V5, PostingsEnum.ValidateFileHeader(input));
        Assert.Equal([(3, 1, ""), (7, 1, ""), (8, 1, "")], Read(input, offsets[0]));
        Assert.Equal([(5, 2, "1,4")], Read(input, offsets[1]));
        Assert.Equal([(0, 1, "2"), (2, 2, "0")], Read(input, offsets[2]));

        var singleton = PostingsTermMetadata.Read(input, offsets[1]);
        Assert.True(singleton.IsInlineSingleton);
        Assert.False(singleton.ExplicitPositionCounts);
        Assert.True(PostingsTermMetadata.Read(input, offsets[2]).ExplicitPositionCounts);
        Assert.Equal(1, PostingsEnum.ReadDocFreq(input, offsets[1]));
        Assert.Equal(3, PostingsEnum.ReadDocFreq(input, offsets[0]));
    }

    [Theory(DisplayName = "Postings v5: block terms round-trip with compact skip data")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BlockTerms_RoundTripWithSkipData(bool hasFreqs, bool hasPositions)
    {
        const int docCount = 300;
        string path = Path.Combine(_dir, $"block_{hasFreqs}_{hasPositions}.pos");
        long offset;
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, PostingsFileHeader.V5);
            var encoder = new PostingsTermEncoder(output);
            encoder.StartTerm(hasFreqs, hasPositions, hasPayloads: false);
            for (int i = 0; i < docCount; i++)
                encoder.AddPosting(i * 3, (i % 4) + 1, (byte)(i % 7), hasPositions ? (i % 4) + 1 : 0);
            encoder.FinishDocuments();
            if (hasPositions)
            {
                for (int i = 0; i < docCount; i++)
                    encoder.WritePositions(Enumerable.Range(0, (i % 4) + 1).Select(p => p * 2 + i % 3).ToArray());
            }

            offset = encoder.FinishTerm();
        }

        using var input = new IndexInput(path);
        _ = PostingsEnum.ValidateFileHeader(input);
        var rows = Read(input, offset);
        Assert.Equal(docCount, rows.Count);
        for (int i = 0; i < docCount; i++)
        {
            int freq = hasFreqs ? (i % 4) + 1 : 1;
            string positions = hasPositions
                ? string.Join(',', Enumerable.Range(0, (i % 4) + 1).Select(p => p * 2 + i % 3))
                : "";
            Assert.Equal((i * 3, freq, positions), rows[i]);
        }

        var block = BlockPostingsEnum.Create(input, PostingsTermMetadata.Read(input, offset));
        try
        {
            Assert.Equal(docCount / PackedIntCodec.BlockSize, block.SkipEntries.Length);
            Assert.Equal(127 * 3, block.SkipEntries[0].LastDocId);
            Assert.Equal(hasFreqs ? 4 : 1, block.SkipEntries[0].MaxFreqInBlock);
            Assert.Equal(6, block.SkipEntries[0].MaxNormInBlock);
            Assert.Equal(200 * 3, block.Advance(599));
            Assert.Equal(299 * 3, block.Advance(299 * 3));
            Assert.Equal(BlockPostingsEnum.NoMoreDocs, block.Advance(299 * 3 + 1));
        }
        finally
        {
            block.Dispose();
        }
    }

    #endregion

    #region Writer guards and corruption

    [Fact(DisplayName = "Postings v5: derived counts reject a mismatched position count")]
    public void DerivedCounts_RejectMismatchedPositionCount()
    {
        using var output = new IndexOutput(Path.Combine(_dir, "guard.pos"));
        var encoder = new PostingsTermEncoder(output);
        encoder.StartTerm(hasFreqs: true, hasPositions: true, hasPayloads: false);
        encoder.AddPosting(0, 2, 0, 2);
        Assert.False(encoder.FinishDocuments());
        Assert.Throws<InvalidOperationException>(() => encoder.WritePositions([1]));
    }

    [Fact(DisplayName = "Postings v5: an empty term writes nothing")]
    public void EmptyTerm_WritesNothing()
    {
        using var output = new IndexOutput(Path.Combine(_dir, "empty.pos"));
        var encoder = new PostingsTermEncoder(output);
        long before = output.Position;
        encoder.StartTerm(hasFreqs: true, hasPositions: true, hasPayloads: false);
        Assert.Equal(-1, encoder.FinishTerm());
        Assert.Equal(before, output.Position);
    }

    [Theory(DisplayName = "Postings v5: corrupt term records are rejected")]
    [InlineData("80", "unknown flags")]
    [InlineData("04", "payloads without positions")]
    [InlineData("0000", "zero document frequency")]
    [InlineData("0002FFFFFFFFFFFFFFFFFF01", "length beyond the record")]
    [InlineData("00027F", "body before the file")]
    public void CorruptRecords_AreRejected(string recordHex, string reason)
    {
        string path = Path.Combine(_dir, "corrupt.pos");
        long offset;
        using (var output = new IndexOutput(path))
        {
            using var _scope = CodecFileHeader.BeginStreamingWrite(output, PostingsFileHeader.V5);
            offset = output.Position;
            output.WriteBytes(Convert.FromHexString(recordHex));
        }

        using var input = new IndexInput(path);
        _ = PostingsEnum.ValidateFileHeader(input);
        var error = Record.Exception(() =>
        {
            using var postings = PostingsEnum.Create(input, offset);
            while (postings.MoveNext())
            {
            }
        });
        Assert.True(error is InvalidDataException or EndOfStreamException,
            $"Expected a corruption error for {reason}, got {error?.GetType().Name ?? "none"}.");
    }

    #endregion

    #region Helpers

    private static List<(int DocId, int Freq, string Positions)> Read(IndexInput input, long offset)
    {
        using var postings = PostingsEnum.CreateWithPositions(input, offset);
        var rows = new List<(int, int, string)>();
        while (postings.MoveNext())
            rows.Add((postings.DocId, postings.Freq, string.Join(',', postings.GetCurrentPositions().ToArray())));
        return rows;
    }

    #endregion
}
