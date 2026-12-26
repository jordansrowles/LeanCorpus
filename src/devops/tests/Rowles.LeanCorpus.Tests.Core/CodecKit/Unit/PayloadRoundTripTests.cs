using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.CodecKit.Formats;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Codecs;

[Category(TestCategory.Unit)]
[Area(TestArea.CodecKit)]
[Scope(TestScope.Mutation)]
public sealed class PayloadRoundTripTests : IDisposable
{
    private readonly string _tempDir;

    public PayloadRoundTripTests()
    {
        _tempDir = RepositoryTemporaryStorage.NewPath("tests", "ll_payload_");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Theory(DisplayName = "Postings: Round-trip")]
    [InlineData(new[] { 0 }, new[] { 1 })]
    [InlineData(new[] { 0 }, new[] { 2 })]
    [InlineData(new[] { 0, 3 }, new[] { 2, 1 })]
    [InlineData(new[] { 0, 1 }, new[] { 1, 2 })]
    public void RoundTrip(int[] docIds, int[] freqs)
    {
        // Positions and payloads are covered by PostingsStoreReferenceTests.
        var posPath = Path.Combine(_tempDir, "test.pos");
        WritePosFile(posPath, docIds, freqs, out long offset);

        using var input = new IndexInput(posPath);
        using var postings = PostingsEnum.Create(input, offset);
        for (int i = 0; i < docIds.Length; i++)
        {
            Assert.True(postings.MoveNext());
            Assert.Equal((docIds[i], freqs[i]), (postings.DocId, postings.Freq));
        }

        Assert.False(postings.MoveNext());
    }

    private static void WritePosFile(string posPath, int[] docIds, int[] freqs, out long termOffset)
    {
        using var output = new IndexOutput(posPath);
        using var _scope = CodecFileHeader.BeginStreamingWrite(output, CodecConstants.PostingsVersion);

        using var bw = new BlockPostingsWriter(output);
        long bodyOffset = output.Position;
        bw.StartTerm();
        for (int i = 0; i < docIds.Length; i++)
            bw.AddPosting(docIds[i], freqs[i]);
        var meta = bw.FinishTerm();
        termOffset = output.Position;
        output.WriteInt64(bodyOffset);
        output.WriteInt32(meta.DocFreq);
        output.WriteInt64(meta.SkipOffset);
        output.WriteBoolean(true);
        output.WriteBoolean(false);
        output.WriteBoolean(false);
    }
}
