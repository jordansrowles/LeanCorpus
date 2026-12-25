using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Compatibility;
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
[Technique(TestTechnique.PropertyBased)]
public sealed class GuardrailChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public GuardrailChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    public void FutureTermDictionaryVersions_AreAlwaysRejected(int version)
    {
        using var directory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "future_guardrail");
        Assert.Equal(1, CodecConstants.TermDictionaryVersion);
        WriteCodecVersion(Directory.GetFiles(directory.DirectoryPath, "*.dic").Single(), version);

        var result = IndexCompatibility.Check(directory);

        Assert.Equal(IndexCompatibilityStatus.UnsupportedFutureFormat, result.Status);
        Assert.False(result.CanRead);
        Assert.False(result.CanWrite);
        Assert.False(result.CanValidate);
        Assert.True(result.MustReject);
        Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory));
    }

    private static void WriteCodecVersion(string path, int version)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Position = 6;
        stream.Write(BitConverter.GetBytes(version));
    }
}
