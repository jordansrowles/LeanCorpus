using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Chaos tests for <see cref="SearcherManager"/> that deliberately corrupt commit files
/// to exercise the refresh-failure recording paths.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Search)]
public sealed class SearcherManagerChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public SearcherManagerChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "SearcherManager Chaos: corrupt commit file causes RecordRefreshFailure")]
    public void SearcherManager_CorruptCommitFile_RecordsRefreshFailure()
    {
        using var dir = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "smgr_chaos_record");
        using var mgr = new SearcherManager(dir);

        CorruptAllCommitFiles(dir.DirectoryPath);
        DateTime before = DateTime.UtcNow;
        Assert.False(mgr.MaybeRefresh());
        DateTime after = DateTime.UtcNow;

        Assert.IsType<InvalidDataException>(mgr.LastRefreshError);
        Assert.InRange(Assert.NotNull(mgr.LastRefreshErrorAt), before, after);
        Assert.Equal(1, mgr.ConsecutiveRefreshFailures);
    }

    [Fact(DisplayName = "SearcherManager Chaos: corrupt commit file fires RefreshFailed event")]
    public void SearcherManager_CorruptCommitFile_RefreshFailedEventFires()
    {
        using var dir = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "smgr_chaos_event");
        using var mgr = new SearcherManager(dir);
        var firedCount = 0;
        Exception? capturedEx = null;
        mgr.RefreshFailed += (_, args) =>
        {
            Interlocked.Increment(ref firedCount);
            capturedEx = args.Error;
        };

        CorruptAllCommitFiles(dir.DirectoryPath);
        mgr.MaybeRefresh();

        Assert.True(firedCount >= 1, $"Expected RefreshFailed to fire at least once, got {firedCount}");
        Assert.NotNull(capturedEx);
    }

    [Fact(DisplayName = "SearcherManager Chaos: subscriber exception does not propagate from MaybeRefresh")]
    public void SearcherManager_CorruptCommitFile_SubscriberThrows_NoExceptionPropagates()
    {
        using var dir = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "smgr_chaos_sub_throw");
        using var mgr = new SearcherManager(dir);
        int calls = 0;
        mgr.RefreshFailed += (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("chaos subscriber");
        };

        CorruptAllCommitFiles(dir.DirectoryPath);
        var ex = Record.Exception(() => mgr.MaybeRefresh());

        Assert.Null(ex);
        Assert.Equal(1, calls);
    }

    [Fact(DisplayName = "SearcherManager Chaos: consecutive failure counter increments on repeated corrupt refreshes")]
    public void SearcherManager_CorruptCommitFile_CountsConsecutiveFailures()
    {
        using var dir = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "smgr_chaos_count");
        using var mgr = new SearcherManager(dir);

        CorruptAllCommitFiles(dir.DirectoryPath);
        mgr.MaybeRefresh();
        long after1 = mgr.ConsecutiveRefreshFailures;
        mgr.MaybeRefresh();
        long after2 = mgr.ConsecutiveRefreshFailures;

        Assert.True(after1 > 0);
        Assert.True(after2 > after1, $"Expected counter to grow: after1={after1}, after2={after2}");
    }

    [Fact(DisplayName = "SearcherManager: a refresh with no new commit opens and reads no file")]
    public void SearcherManager_NoNewCommit_RefreshOpensAndReadsNoFile()
    {
        using var dir = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "smgr_noop_refresh");
        using var mgr = new SearcherManager(dir, new SearcherManagerConfig { RefreshInterval = TimeSpan.FromHours(1) });

        // Every open and read in the index fails while the plan is active, so any file access fails the refresh.
        var rules = Enumerable.Range(1, 100)
            .SelectMany(static occurrence => new[]
            {
                new StorageRule(FileOperation.Open, StorageEffect.Fail, "", occurrence),
                new StorageRule(FileOperation.Read, StorageEffect.Fail, "", occurrence),
            })
            .ToArray();
        using (new StorageFaultPlan(dir.DirectoryPath, rules))
            Assert.False(mgr.MaybeRefresh());

        Assert.Null(mgr.LastRefreshError);
        Assert.Equal(0, mgr.ConsecutiveRefreshFailures);
    }

    #region Helpers

    // Corrupts every commit and adds a newer corrupt generation, so a refresh finds a new commit to read
    // and every candidate fails.
    private static void CorruptAllCommitFiles(string directoryPath)
    {
        int newest = 0;
        foreach (var file in Directory.GetFiles(directoryPath, "segments_*"))
        {
            if (file.EndsWith(".tmp", StringComparison.Ordinal) || file.EndsWith(".pending", StringComparison.Ordinal))
                continue;
            File.WriteAllBytes(file, [0xDE, 0xAD, 0xBE, 0xEF]);
            if (int.TryParse(Path.GetFileName(file).AsSpan("segments_".Length), out int generation))
                newest = Math.Max(newest, generation);
        }

        File.WriteAllBytes(Path.Combine(directoryPath, $"segments_{newest + 1}"), [0xDE, 0xAD, 0xBE, 0xEF]);
    }

    #endregion
}
