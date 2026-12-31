using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit.Chaos;

[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
public sealed class PostingsReplayTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(300)]
    public void ReservedFlagIsRejectedAcrossPostingLayouts(int count)
    {
        Assert.Equal(5, CodecCatalog.Default.GetFile("leancorpus.postings.data").CurrentFormatVersion);
        string path = Path.Combine(fixture.Path, $"postings-{count}.pos");
        long offset;
        using (var output = new IndexOutput(path))
        {
            using var frame = CodecFileHeader.BeginStreamingWrite(output, PostingsFileHeader.V5);
            var encoder = new PostingsTermEncoder(output);
            encoder.StartTerm(hasFreqs: false, hasPositions: false, hasPayloads: false);
            for (int doc = 0; doc < count; doc++)
                encoder.AddPosting(doc * 2, 1, 0, 0);
            offset = encoder.FinishTerm();
        }
        using (var input = new IndexInput(path))
        {
            Assert.Equal(PostingsFileHeader.V5, PostingsEnum.ValidateFileHeader(input));
            Assert.Equal(count, PostingsEnum.ReadDocFreq(input, offset));
        }

        var plan = new ChaosReplayEnvelope(1, new("leancorpus.postings.data", "flags", $"v5-{count}"),
            [new ByteMutation(MutationKind.FlipBit, checked((int)offset), 1, [7])], []);
        var replay = ChaosReplayEnvelope.Parse(plan.Serialise());
        File.WriteAllBytes(path, replay.Replay(File.ReadAllBytes(path), new()));
        using var damaged = new IndexInput(path);
        Assert.Equal(PostingsFileHeader.V5, PostingsEnum.ValidateFileHeader(damaged));
        Assert.Throws<InvalidDataException>(() => PostingsTermMetadata.Read(damaged, offset));
    }
}
