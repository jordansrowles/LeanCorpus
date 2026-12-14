using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Recovery;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

/// <summary>
/// ADR054 rejection reasons produced by real faults at the storage funnel, rather than by editing
/// files: recovery must fall back past the faulted generation, name the reason and file, and change nothing.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class RecoveryRejectionChaosTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    public static TheoryData<string, string, string> Faults => new()
    {
        { nameof(StorageEffect.Deny), "segments_2", "access_denied" },
        { nameof(StorageEffect.Fail), "segments_2", "io_error" },
        { nameof(StorageEffect.Deny), ".pos", "access_denied" },
        { nameof(StorageEffect.Fail), ".pos", "io_error" },
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public void FaultedGenerationIsRejectedWithItsReason(string effect, string suffix, string reason)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;
        // Keep both commits so recovery has an older generation to fall back to.
        var config = ChaosIndexes.Config();
        config.DeletionPolicy = new KeepLastNCommitsPolicy(2);
        Assert.Equal(2, ChaosIndexes.Create(root, config, "first", "second"));
        string[] before = Listing(root);

        RecoveryProbe.RecoveryRecord record;
        using (var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Open, Enum.Parse<StorageEffect>(effect), suffix)))
        {
            record = RecoveryProbe.Recover(root, path => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false));
            Assert.True(plan.HitCount(0) > 0);
        }

        Assert.Equal("selected", record.Outcome);
        Assert.Equal(1, record.Generation);
        var rejection = Assert.Single(record.Rejections);
        Assert.Equal(2, rejection.Generation);
        Assert.Equal(reason, rejection.Reason);
        Assert.EndsWith(suffix, rejection.FileName, StringComparison.Ordinal);
        // A rejection is not a repair: every file is unchanged and the newest generation still wins afterwards.
        Assert.Equal(before, Listing(root));
        Assert.Equal(2, ChaosIndexes.Generation(root));
        Assert.Equal(1, ChaosIndexes.Hits(root, "second"));
    }

    private static string[] Listing(string root) => Directory.EnumerateFiles(root).Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetFileName(file)}:{new FileInfo(file).Length}").ToArray();
}
