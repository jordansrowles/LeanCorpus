using FsCheck;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Validation;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class CorruptionFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private static readonly HashSet<string> MutatableExtensions = [".dic", ".pos", ".fdt", ".fdx", ".seg"];
    private readonly ChaosDirectoryFixture _fixture;

    public CorruptionFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 16)]
    public void Validator_HeaderByteMutation_ReturnsStructuredRepairAdvice(NonNegativeInt selector)
    {
        using var directory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "validator_header_flip");
        var files = Directory
            .GetFiles(directory.DirectoryPath)
            .Where(static path => MutatableExtensions.Contains(System.IO.Path.GetExtension(path)))
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(files);

        var target = files[selector.Get % files.Length];
        FlipByte(target, offset: 0);

        var result = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });

        Assert.False(result.IsHealthy);
        Assert.NotEmpty(result.DetailedIssues);
        Assert.All(result.DetailedIssues, static issue => Assert.NotEmpty(issue.SuggestedActions));

        // One of them names the file, and says to put it right from a backup or from the documents.
        var named = result.DetailedIssues.Where(issue => issue.FileName is not null && target.EndsWith(issue.FileName, StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(named);
        Assert.All(named, static issue => Assert.Contains(issue.SuggestedActions, static action => action.Contains("estore", StringComparison.Ordinal)));
    }

    private static void FlipByte(string path, long offset)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = offset;
        var value = stream.ReadByte();
        Assert.NotEqual(-1, value);
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 0x5A));
    }
}
