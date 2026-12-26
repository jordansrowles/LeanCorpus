using OrchardCore.Entities;
using OrchardCore.Indexing;
using OrchardCore.Locking;
using OrchardCore.Locking.Distributed;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Models;
using Rowles.LeanCorpus.OrchardCore.Search.Search;
using Rowles.LeanCorpus.OrchardCore.Search.Storage;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

[Trait("Area", "Orchard")]
public sealed class ProviderIntegrationTests
{
    [Fact]
    public async Task EmptyBatchesAndBlankSearchDoNotCreateAnIndex()
    {
        await using var fixture = new ProviderFixture();
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, []));
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, null!));
        Assert.False(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, null!));
        Assert.False(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, [" ", ""]));
        var result = await fixture.Search.SearchAsync(fixture.Profile, "  ", 0, 10);
        Assert.True(result.Success);
        Assert.Empty(result.ContentItemIds);
        Assert.False(Directory.Exists(fixture.Paths.Resolve(fixture.Profile.IndexFullName).IndexDirectory));
    }

    [Fact]
    public async Task DeleteAllRemovesEveryPageAndSurvivesRestart()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var documents = Enumerable.Range(0, 257).Select(i => Article($"page-{i}", "garden"));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, documents));
        Assert.Equal(257, (await fixture.Search.SearchAsync(fixture.Profile, "garden", 0, 1)).TotalCount);
        Assert.True(await fixture.Documents.DeleteAllDocumentsAsync(fixture.Profile));
        await fixture.RestartAsync();
        var result = await fixture.Search.SearchAsync(fixture.Profile, "garden", 0, 10);
        Assert.True(result.Success);
        Assert.Equal(0, result.TotalCount);
    }

    [Fact]
    public async Task RefreshWithoutContentHandlersPreservesTheOriginalBatch()
    {
        var refresher = new LeanCorpusContentFieldRefresher(null!, null!, [], []);
        DocumentIndex[] batch = [Article("one", "garden")];
        Assert.Same(batch, await refresher.RefreshAsync(batch, new LeanCorpusContentIndexSettings()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task QueuedCacheOperationsCannotOpenHandlesAfterTheirOwnerIsDisposed(int operationKind)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        LeanCorpusIndexPaths paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        LeanCorpusSchemaManifest schema = await fixture.Schemas.ReadAsync(paths.SchemaPath);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> holding = fixture.Handles.WithExclusiveAsync(paths, async entry =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            return true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Task<bool> queued = operationKind switch
        {
            0 => fixture.Handles.WithExclusiveAsync(paths, entry => { entry.Open(false, schema); return true; }),
            1 => fixture.Handles.WithExclusiveAsync(paths, entry => { entry.Open(false, schema); return Task.FromResult(true); }),
            2 => fixture.Handles.WithSearcherAsync(paths, searcher => true, schema),
            3 => fixture.Handles.WithSearcherAsync(paths, (searcher, manifest) => true, () => Task.FromResult(schema)),
            _ => throw new ArgumentOutOfRangeException(nameof(operationKind))
        };
        Task disposing = fixture.Handles.DisposeAsync().AsTask();
        release.SetResult();
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await queued.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            release.TrySetResult();
            await holding.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await disposing.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task DisposingOneTenantReleasesItsWriterWhileAnotherTenantRemainsOpen()
    {
        await using var first = new ProviderFixture();
        await using var second = new ProviderFixture(beside: first);
        Assert.True(await first.Indexes.CreateAsync(first.Profile));
        Assert.True(await second.Indexes.CreateAsync(second.Profile));
        string firstPath = first.Paths.Resolve(first.Profile.IndexFullName).IndexDirectory;

        Guid runtime = Assert.Single(second.Handles.GetDiagnostics().RuntimeIds);
        await first.Handles.DisposeAsync();
        Assert.Equal(runtime, Assert.Single(second.Handles.GetDiagnostics().RuntimeIds));

        using (var directory = new MMapDirectory(firstPath))
        using (var reopened = new IndexWriter(directory, new IndexWriterConfig()))
            reopened.Commit();

        Assert.True(await second.Documents.AddOrUpdateDocumentsAsync(second.Profile,
            [Article("remaining-tenant", "still owns its writer")]));
        Assert.Equal("remaining-tenant", Assert.Single(
            (await second.Search.SearchAsync(second.Profile, "writer", 0, 10)).ContentItemIds));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildRestoresMissingSchemaDirectory(bool interrupted)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        Directory.Delete(Path.GetDirectoryName(paths.SchemaPath)!, recursive: true);
        if (interrupted)
            fixture.Failures.Point = LeanCorpusFailurePoint.ReplacementInstalled;

        Assert.Equal(!interrupted, await fixture.Indexes.RebuildAsync(fixture.Profile));
        Assert.Null(fixture.Failures.Point);
        if (!interrupted)
            Assert.True(File.Exists(paths.SchemaPath));

        await fixture.RestartAsync();
        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(File.Exists(paths.SchemaPath));
        Assert.False(File.Exists(Path.Combine(paths.IndexDirectory, "pending-schema.json")));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("restored", "coastline")]));
        Assert.Equal("restored", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "coastline", 0, 10)).ContentItemIds));
    }

    [Theory]
    [InlineData("ReplacementReady", 7, true)]
    [InlineData("CursorRewound", 0, true)]
    [InlineData("PreviousMoved", 0, true)]
    [InlineData("ReplacementInstalled", 0, false)]
    [InlineData("ReplacementSchemaPublished", 0, false)]
    [InlineData("PreviousRemoved", 0, false)]
    public async Task InterruptedRebuildRecoversOnFirstAccess(string point, long expectedCursor, bool retained)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("original", "coastline")]));
        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 7);
        fixture.Failures.Point = Enum.Parse<LeanCorpusFailurePoint>(point);
        Assert.False(await fixture.Indexes.RebuildAsync(fixture.Profile));
        Assert.Null(fixture.Failures.Point);
        await fixture.RestartAsync();

        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Equal(expectedCursor, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        Assert.False(Directory.Exists(paths.IndexDirectory + ".replaced"));
        Assert.False(Directory.Exists(paths.IndexDirectory + ".rebuild"));
        Assert.False(File.Exists(Path.Combine(paths.IndexDirectory, "pending-schema.json")));
        Assert.Equal(retained, (await fixture.Schemas.ReadAsync(paths.SchemaPath)).Fields.Count > 0);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("original", "coastline")]));
        Assert.Equal("original", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "coastline", 0, 10)).ContentItemIds));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildKeepsThePreviousIndexWhenItsReplacementCannotBeOpened(bool interrupted)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("original", "coastline")]));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        fixture.Failures.Reached = point =>
        {
            if (point != LeanCorpusFailurePoint.ReplacementInstalled)
                return;
            foreach (string commit in Directory.GetFiles(paths.IndexDirectory, "segments_*"))
                File.WriteAllText(commit, "not a LeanCorpus commit");
        };
        if (interrupted)
            fixture.Failures.Point = LeanCorpusFailurePoint.ReplacementInstalled;

        Assert.False(await fixture.Indexes.RebuildAsync(fixture.Profile));
        fixture.Failures.Reached = null;
        await fixture.RestartAsync();

        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Equal("original", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "coastline", 0, 10)).ContentItemIds));
        Assert.False(Directory.Exists(paths.IndexDirectory + ".replaced"));
        Assert.True((await fixture.Schemas.ReadAsync(paths.SchemaPath)).Fields.Count > 0);
    }

    [Theory]
    [InlineData("segments_1.tmp")]
    [InlineData("segments_1.pending")]
    public async Task ALeftoverCommitFileIsNotAnIndex(string leftover)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        await fixture.RestartAsync();
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        foreach (string file in Directory.GetFiles(paths.IndexDirectory))
            File.Delete(file);
        await File.WriteAllTextAsync(Path.Combine(paths.IndexDirectory, leftover), "", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Handles.WithSearcherAsync(paths, _ => true));
        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(File.Exists(Path.Combine(paths.IndexDirectory, leftover)));
    }

    [Theory]
    [InlineData("DuringCursorWrite")]
    [InlineData("AfterCursorFlushBeforePublish")]
    public async Task FailedCursorWritePreservesPublishedState(string point)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 2);
        fixture.Failures.Point = Enum.Parse<LeanCorpusFailurePoint>(point);
        await Assert.ThrowsAsync<IOException>(() => fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 3));
        await fixture.RestartAsync();
        Assert.Equal(2, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
    }

    [Fact]
    public async Task DeleteSucceedsWhenFirstAccessRecoveryCannotComplete()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("original", "coastline")]));
        fixture.Failures.Point = LeanCorpusFailurePoint.PreviousMoved;
        Assert.False(await fixture.Indexes.RebuildAsync(fixture.Profile));
        await fixture.RestartAsync();
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        Assert.True(Directory.Exists(paths.IndexDirectory + ".replaced"));
        // A file at the live path makes restoring the previous generation fail.
        await File.WriteAllTextAsync(paths.IndexDirectory, "blocked", TestContext.Current.CancellationToken);

        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(await fixture.Indexes.DeleteAsync(fixture.Profile));
        Assert.False(File.Exists(paths.IndexDirectory));
        Assert.False(Directory.Exists(paths.IndexDirectory + ".replaced"));
        Assert.False(File.Exists(paths.SchemaPath));
        Assert.False(File.Exists(paths.StatePath));
    }

    [Fact]
    public async Task RevertedSchemaIsRelearnedOnTheNextWriteWithoutRemapping()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        byte[] initial = await File.ReadAllBytesAsync(paths.SchemaPath, TestContext.Current.CancellationToken);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("first", "coastline")]));
        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 1);
        await fixture.RestartAsync();
        var before = SegmentFiles().ToDictionary(static file => file, File.ReadAllBytes);
        Assert.NotEmpty(before);
        // Simulates a lost schema rename after the commit, which directory sync makes a power-loss case only.
        await File.WriteAllBytesAsync(paths.SchemaPath, initial, TestContext.Current.CancellationToken);

        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "coastline", 0, 10)).ContentItemIds);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("second", "coastline")]));
        Assert.Equal(["first", "second"],
            (await fixture.Search.SearchAsync(fixture.Profile, "coastline", 0, 10)).ContentItemIds.Order(StringComparer.Ordinal));
        Assert.Equal(1, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        // The first document is where it was: nothing removed it and wrote it again.
        foreach (var (file, content) in before)
            Assert.Equal(content, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
        Assert.Single(SegmentFiles().Except(before.Keys).Select(static file => Path.GetFileName(file).Split('.')[0]).Distinct());

        string[] SegmentFiles() => Directory.GetFiles(paths.IndexDirectory, "seg_*");
    }

    [Fact]
    public async Task LifecycleSupportsCreateIndexUpdateDeleteAllRebuildAndDelete()
    {
        await using var fixture = new ProviderFixture();
        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.False(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("article-1", "first orchard title") ]));
        Assert.Equal("article-1", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "orchard", 0, 10)).ContentItemIds));

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("article-1", "second revised title") ]));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "first", 0, 10)).ContentItemIds);
        Assert.Equal("article-1", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "revised", 0, 10)).ContentItemIds));

        Assert.True(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, ["missing", "article-1"]));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "revised", 0, 10)).ContentItemIds);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("article-2", "orchard delete all") ]));
        Assert.True(await fixture.Documents.DeleteAllDocumentsAsync(fixture.Profile));
        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "orchard", 0, 10)).ContentItemIds);

        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 24);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("article-3", "rebuild meadow") ]));
        Assert.True(await fixture.Indexes.RebuildAsync(fixture.Profile));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "rebuild", 0, 10)).ContentItemIds);
        Assert.True(await fixture.Indexes.DeleteAsync(fixture.Profile));
        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
    }

    [Fact]
    public async Task BatchUpdateReplacesDocumentsAndKeepsTheLastDuplicateId()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
        [
            Article("batch-1", "original first"),
            Article("batch-2", "original second"),
        ]));

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
        [
            Article("batch-1", "intermediate replacement"),
            Article("batch-2", "updated second"),
            Article("batch-1", "final replacement"),
        ]));

        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "original", 0, 10)).ContentItemIds);
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "intermediate", 0, 10)).ContentItemIds);
        Assert.Equal("batch-1", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "final replacement", 0, 10)).ContentItemIds));
        Assert.Equal("batch-2", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "updated second", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task R8ResetRewindsBeforeDeleteSoReplayRemainsSafeAfterFailure()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        string indexDirectory = fixture.Paths.Resolve(fixture.Profile.IndexFullName).IndexDirectory;
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("reset-item", "reset replays this document") ]));
        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 48);

        fixture.Failures.Point = LeanCorpusFailurePoint.AfterCursorPublish;
        Assert.False(await fixture.Documents.ResetAsync(fixture.Profile));

        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Equal(indexDirectory, fixture.Paths.Resolve(fixture.Profile.IndexFullName).IndexDirectory);
        Assert.Equal("reset-item", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "replays this", 0, 10)).ContentItemIds));

        await fixture.RestartAsync();
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("reset-item", "reset replays this document") ]));
        Assert.Equal("reset-item", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "replays this", 0, 10)).ContentItemIds));

        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 49);
        Assert.True(await fixture.Documents.ResetAsync(fixture.Profile));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "replays this", 0, 10)).ContentItemIds);
    }

    [Fact]
    public async Task IndexHandleIsSharedAcrossOrchardShellReplacement()
    {
        await using var fixture = new ProviderFixture();
        await using var replacementHandles = new LeanCorpusIndexHandleCache(fixture.Paths, lifetime: null, manualRootLifetimeContext: fixture.RootHostContext);
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Guid runtime = Assert.Single(fixture.Handles.GetDiagnostics().RuntimeIds);

        var indexes = new LeanCorpusIndexManager(fixture.Paths, replacementHandles, fixture.Schemas, fixture.Failures,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusIndexManager>.Instance);
        var documents = new LeanCorpusDocumentIndexManager(fixture.Paths, replacementHandles, fixture.Schemas, fixture.Mapper,
            fixture.Failures, Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentIndexManager>.Instance);
        var search = new LeanCorpusSearchService(fixture.Paths, replacementHandles, fixture.Schemas, new LeanCorpusSearchCompiler(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusSearchService>.Instance);

        // Both shells use one open index, and it stays open when the old shell goes.
        Assert.True(await documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("both-shells", "written while both shells run")]));
        Assert.Equal(runtime, Assert.Single(replacementHandles.GetDiagnostics().RuntimeIds));
        Assert.Equal("both-shells", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "both shells", 0, 10)).ContentItemIds));
        await fixture.Handles.DisposeAsync();

        Assert.True(await indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.True(await documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("shell-reload", "reloaded shell writer") ]));
        Assert.Equal(runtime, Assert.Single(replacementHandles.GetDiagnostics().RuntimeIds));
        Assert.Equal("shell-reload", Assert.Single((await search.SearchAsync(fixture.Profile, "shell writer", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task ReplayingCommittedAndUncommittedBatchesIsIdempotent()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));

        fixture.Failures.Point = LeanCorpusFailurePoint.AfterDocumentWriteBeforeCommit;
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("replay", "durable orchard") ]));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "durable", 0, 10)).ContentItemIds);

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("replay", "durable orchard") ]));
        Assert.Equal("replay", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "durable", 0, 10)).ContentItemIds));
        await fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 18);

        fixture.Failures.Point = LeanCorpusFailurePoint.AfterCommitBeforeCursor;
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("replay", "durable orchard updated") ]));
        Assert.Equal(18, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        await fixture.RestartAsync();
        Assert.Equal("replay", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "updated", 0, 10)).ContentItemIds));

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("replay", "durable orchard updated") ]));
        var result = await fixture.Search.SearchAsync(fixture.Profile, "durable", 0, 10);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal("replay", Assert.Single(result.ContentItemIds));
    }

    [Fact]
    public async Task R1FailureBeforeWriteLeavesCursorAndDocumentsUnchangedThenReplaySucceeds()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        fixture.Failures.Point = LeanCorpusFailurePoint.BeforeDocumentWrite;

        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("r1", "replay after before-write failure")]));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "before-write", 0, 10)).ContentItemIds);

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("r1", "replay after before-write failure")]));
        Assert.Equal("r1", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "before-write", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task R2UncommittedWriteCanBeReplayedAfterHandleRestart()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        fixture.Failures.Point = LeanCorpusFailurePoint.AfterDocumentWriteBeforeCommit;

        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("r2", "replay after uncommitted write")]));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        await fixture.RestartAsync();
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "uncommitted write", 0, 10)).ContentItemIds);

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("r2", "replay after uncommitted write")]));
        var results = await fixture.Search.SearchAsync(fixture.Profile, "uncommitted write", 0, 10);
        Assert.Equal(1, results.TotalCount);
        Assert.Equal("r2", Assert.Single(results.ContentItemIds));
    }

    [Fact]
    public async Task FailureAfterSchemaPublicationLeavesReplayableIndex()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var article = Article("schema-replay", "new field value");
        article.Set("NewField", "first value", DocumentIndexOptions.None);

        fixture.Failures.Point = LeanCorpusFailurePoint.AfterSchemaPublishBeforeCommit;
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [article]));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "first", 0, 10)).ContentItemIds);
        await fixture.RestartAsync();

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [article]));
        Assert.Equal("schema-replay", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "first", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task DeleteFailureAfterCommitCanBeSafelyReplayed()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("delete-replay", "delete me") ]));

        fixture.Failures.Point = LeanCorpusFailurePoint.AfterDeleteCommitBeforeCursor;
        Assert.False(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, ["delete-replay"]));
        Assert.Empty((await fixture.Search.SearchAsync(fixture.Profile, "delete", 0, 10)).ContentItemIds);
        await fixture.RestartAsync();
        Assert.True(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, ["delete-replay"]));
    }

    [Fact]
    public async Task R6CursorPublicationFailureIsSafeOnlyAfterDurableDocumentCommit()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("r6", "durable before cursor publication")]));

        // At the moment the cursor is published, the files of the index already have the document.
        var committed = new List<int>();
        string index = fixture.Paths.Resolve(fixture.Profile.IndexFullName).IndexDirectory;
        fixture.Failures.Reached = point =>
        {
            if (point != LeanCorpusFailurePoint.AfterCursorPublish)
                return;
            string copy = index + ".copy";
            Directory.CreateDirectory(copy);
            foreach (string file in Directory.GetFiles(index).Where(static file => !file.EndsWith(".lock", StringComparison.Ordinal)))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
            using var directory = new MMapDirectory(copy);
            using var searcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(directory);
            committed.Add(searcher.Count(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery()));
        };
        fixture.Failures.Point = LeanCorpusFailurePoint.AfterCursorPublish;
        await Assert.ThrowsAsync<IOException>(() => fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 22));
        Assert.Equal([1], committed);
        Assert.Equal(22, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.Equal("r6", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "durable cursor", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task CorruptCursorBlocksEveryMutationUntilRebuildResetsState()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("safe", "preserve existing document")]));
        await File.WriteAllTextAsync(fixture.Paths.Resolve(fixture.Profile.IndexFullName).StatePath, "{",
            TestContext.Current.CancellationToken);

        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("unsafe", "must not be written")]));
        Assert.False(await fixture.Documents.DeleteDocumentsAsync(fixture.Profile, ["safe"]));
        Assert.False(await fixture.Documents.DeleteAllDocumentsAsync(fixture.Profile));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Documents.SetLastTaskIdAsync(fixture.Profile, 5));
        Assert.Equal("{", await File.ReadAllTextAsync(fixture.Paths.Resolve(fixture.Profile.IndexFullName).StatePath, TestContext.Current.CancellationToken));
        Assert.Equal("safe", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "preserve existing", 0, 10)).ContentItemIds));

        Assert.True(await fixture.Indexes.RebuildAsync(fixture.Profile));
        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("unsafe", "repaired replay")]));
        Assert.Equal("unsafe", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "repaired replay", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task MissingCursorRestartsAtZeroAndAcceptsReplay()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        string cursorPath = fixture.Paths.Resolve(fixture.Profile.IndexFullName).StatePath;
        File.Delete(cursorPath);

        Assert.Equal(0, await fixture.Documents.GetLastTaskIdAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("missing-cursor", "replay from initial task") ]));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("missing-cursor", "replay from initial task") ]));
        Assert.Equal(1, (await fixture.Search.SearchAsync(fixture.Profile, "initial task", 0, 10)).TotalCount);
        // One document in the index too, not two that the search shows as one.
        Assert.Equal(["missing-cursor"], await fixture.SearchCompiledAsync(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery(), 10));
    }

    [Fact]
    public async Task MissingSchemaAndExternallyRemovedIndexFailSafe()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("stored", "schema required for safe search")]));

        LeanCorpusIndexPaths paths = fixture.Paths.Resolve(fixture.Profile.IndexFullName);
        File.Delete(paths.SchemaPath);
        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.False((await fixture.Search.SearchAsync(fixture.Profile, "schema required", 0, 10)).Success);
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("new", "cannot infer schema")]));

        Assert.True(await fixture.Indexes.RebuildAsync(fixture.Profile));
        await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("stored", "external index removal")]);
        await fixture.RestartAsync();
        Directory.Delete(paths.IndexDirectory, recursive: true);
        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.False((await fixture.Search.SearchAsync(fixture.Profile, "external index removal", 0, 10)).Success);
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("new", "must not recreate on write")]));
    }

    [Fact]
    public async Task CorruptPhysicalIndexCannotBeReportedOrOpenedAsUsable()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("corrupt", "index corruption must fail safe")]));
        string indexDirectory = fixture.Paths.Resolve(fixture.Profile.IndexFullName).IndexDirectory;
        await fixture.RestartAsync();

        string commitFile = Directory.EnumerateFiles(indexDirectory, "segments_*").Single();
        await File.WriteAllTextAsync(commitFile, "not a LeanCorpus commit", TestContext.Current.CancellationToken);

        Assert.False(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.False((await fixture.Search.SearchAsync(fixture.Profile, "corruption", 0, 10)).Success);
        Assert.False(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Article("new", "do not write into a corrupt index")]));
    }

    [Fact]
    public async Task RebuildReturnsFalseWhenOrchardDistributedLockIsUnavailable()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("kept", "not rebuilt")]));
        var distributedLock = new RefusingDistributedLock();
        var indexes = new LeanCorpusIndexManager(fixture.Paths, fixture.Handles, fixture.Schemas, fixture.Failures,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusIndexManager>.Instance, distributedLock);

        Assert.False(await indexes.RebuildAsync(fixture.Profile));
        Assert.Equal($"LeanCorpusRebuild-{fixture.Profile.Id}", distributedLock.LastKey);
        Assert.True(await fixture.Indexes.ExistsAsync(fixture.Profile.IndexFullName));
        Assert.Equal("kept", Assert.Single((await fixture.Search.SearchAsync(fixture.Profile, "rebuilt", 0, 10)).ContentItemIds));
    }

    [Fact]
    public async Task SearchUsesUnicodeAndStablePagination()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var documents = Enumerable.Range(0, 300)
            .Select(index => Article($"paged-{index:D3}", "orchard Crème brûlée 東京 🚀 𐐷 e\u0301"))
            .Append(Article("c", "orchard Crème brûlée 東京 🚀 𐐷 e\u0301"))
            .Append(Article("a", "orchard Crème brûlée 東京 🚀 𐐷 e\u0301"))
            .Append(Article("b", "orchard Crème brûlée 東京 🚀 𐐷 e\u0301"))
            .ToArray();
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, documents));

        var first = await fixture.Search.SearchAsync(fixture.Profile, "東京", 0, 10);
        Assert.Equal(303, first.TotalCount);
        Assert.Equal(new[] { "a", "b" }, first.ContentItemIds.Take(2));
        var punctuated = await fixture.Search.SearchAsync(fixture.Profile, "東京!!!", 0, 10);
        Assert.Equal(303, punctuated.TotalCount);
        var page = await fixture.Search.SearchAsync(fixture.Profile, "東京", 300, 3);
        Assert.Equal(303, page.TotalCount);
        Assert.Equal(new[] { "paged-297", "paged-298", "paged-299" }, page.ContentItemIds);
    }

    [Fact]
    public async Task SearchCountsAndRanksEachContentItemOnce()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var random = new Random(20261226); // NOSONAR: S2245, a fixed seed gives the same documents in every run.
        var versions = new List<DocumentIndex>();
        for (int i = 0; i < 1_500; i++)
        {
            var version = new ContentItemDocumentIndex($"item-{random.Next(500):D3}", $"version-{i:D4}");
            version.Set("Title", string.Join(' ', Enumerable.Repeat("harbour", random.Next(1, 4)).Append("moors")), DocumentIndexOptions.Store);
            versions.Add(version);
        }

        foreach (DocumentIndex[] batch in versions.Chunk(400))
            Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, batch));
        // The first document of an item in the ranking of all documents stands for the item.
        string[] ranked = await fixture.SearchCompiledAsync(new Rowles.LeanCorpus.Search.Queries.TermQuery("Title", "harbour"), 1_500, byDocumentId: true);
        string[] expected = [.. ranked.Distinct(StringComparer.Ordinal)];
        Assert.InRange(expected.Length, 400, 500);

        foreach (int start in new[] { 0, 7, 250, expected.Length - 3, expected.Length })
        {
            var page = await fixture.Search.SearchAsync(fixture.Profile, "harbour", start, 10);
            Assert.True(page.Success);
            Assert.Equal(expected.Length, page.TotalCount);
            Assert.Equal(expected.Skip(start).Take(10), page.ContentItemIds);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchingWithChangedSettingsWritesNothing(bool empty)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        if (!empty)
            Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("a", "harbour")]));
        string schemaPath = fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath;
        string before = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        Guid runtime = Assert.Single(fixture.Handles.GetDiagnostics().RuntimeIds);

        fixture.Profile.Put(LeanCorpusIndexProfileMetadataExtensions.EntityName, empty
            ? new LeanCorpusIndexMetadata { DefaultAnalyser = "keyword" }
            : new LeanCorpusIndexMetadata { SearchFields = ["Title"] });
        var result = await fixture.Search.SearchAsync(fixture.Profile, "harbour", 0, 10);

        Assert.True(result.Success);
        Assert.Equal(empty ? 0 : 1, result.TotalCount);
        Assert.Equal(before, await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken));
        Assert.Equal(runtime, Assert.Single(fixture.Handles.GetDiagnostics().RuntimeIds));
        // The next write stores the settings.
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [Article("b", "harbour")]));
        Assert.NotEqual(before, await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken));
        Assert.True((await fixture.Search.SearchAsync(fixture.Profile, "harbour", 0, 10)).TotalCount > 0);
    }

    private static DocumentIndex Article(string id, string title)
    {
        var document = new DocumentIndex(id);
        document.Set("Title", title, DocumentIndexOptions.Store);
        return document;
    }

    private sealed class RefusingDistributedLock : IDistributedLock
    {
        public string? LastKey { get; private set; }

        public Task<ILocker> AcquireLockAsync(string key, TimeSpan? expiration = null)
            => throw new NotSupportedException();

        public Task<(ILocker, bool)> TryAcquireLockAsync(string key, TimeSpan timeout, TimeSpan? expiration = null)
        {
            LastKey = key;
            return Task.FromResult<(ILocker, bool)>((null!, false));
        }

        public Task<bool> IsLockAcquiredAsync(string key) => Task.FromResult(false);
    }
}
