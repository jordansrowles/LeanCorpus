using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class FieldPayloadChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public FieldPayloadChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Norms: Truncated Boost Tail Is Rejected")]
    public void Norms_TruncatedBoostTail_IsRejected()
    {
        var path = Path.Combine(_fixture.Path, $"norms-chaos-{Guid.NewGuid():N}.nrm");
        NormsWriter.Write(
            path,
            new Dictionary<string, float[]>(StringComparer.Ordinal) { ["body"] = [0.5f, 0.25f] },
            new Dictionary<string, float[]>(StringComparer.Ordinal) { ["body"] = [2.0f, 1.0f] });
        Assert.Equal([2.0f, 1.0f], NormsReader.Read(path).Boosts["body"]);

        CutBody(path, "leancorpus.norms.data", bytesRemoved: 2);

        Assert.Throws<InvalidDataException>(() => NormsReader.Read(path));
        Assert.Throws<InvalidDataException>(() => NormsReader.EnumerateFields(path));
    }

    [Fact(DisplayName = "Term Vectors: Truncated Payload Tail Is Rejected")]
    public void TermVectors_TruncatedPayloadTail_IsRejected()
    {
        var basePath = Path.Combine(_fixture.Path, $"tv-chaos-{Guid.NewGuid():N}");
        TermVectorsWriter.Write(
            basePath + ".tvd",
            basePath + ".tvx",
            [
                new Dictionary<string, List<TermVectorEntry>>(StringComparer.Ordinal)
                {
                    ["body"] = [new TermVectorEntry("hello", 1, [0], [new byte[] { 0xAA, 0xBB }])]
                }
            ]);
        using (var reader = TermVectorsReader.Open(basePath + ".tvd", basePath + ".tvx"))
            Assert.Equal([0xAA, 0xBB], Assert.Single(Assert.Single(reader.GetTermVector(0)!["body"]).Payloads!));

        CutBody(basePath + ".tvd", "leancorpus.term-vectors.data", bytesRemoved: 1);

        using var damaged = TermVectorsReader.Open(basePath + ".tvd", basePath + ".tvx");
        var error = Assert.Throws<InvalidDataException>(() => damaged.GetTermVector(0));
        Assert.Contains("beyond the data body", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Removes the end of the body and writes a valid frame round the rest, so that the reader itself
    /// must notice, not the checksum.
    /// </summary>
    private static void CutBody(string path, string formatId, int bytesRemoved)
    {
        var descriptor = CodecCatalog.Default.GetFile(formatId);
        byte[] body;
        using (var input = new IndexInput(path))
        using (var frame = CodecFileReader.Open(input, descriptor))
            body = frame.ReadBody();
        File.Delete(path);
        using var output = new IndexOutput(path);
        using var session = CodecFileWriter.Begin(output, descriptor);
        session.Output.WriteBytes(body.AsSpan(0, body.Length - bytesRemoved));
        session.Complete();
    }
}
