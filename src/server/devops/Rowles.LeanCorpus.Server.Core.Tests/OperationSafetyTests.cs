using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>Failure schedules for background operations, restore publication and alias persistence.</summary>
[Area(TestArea.Server)]
public sealed class OperationSafetyTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly OperationContext Tester = new("request", OperationKind.ManageOperations, new CallerIdentity("tester", null, [], true), DateTimeOffset.UtcNow);

    #region Scheduling

    [Fact]
    public async Task OperationsOnOneIndexRunInArrivalOrderWhileOtherIndexesProgress()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumConcurrentOperations = 2);
        await CreateAsync(scope.Server, "other");
        OperationRegistry registry = scope.Server.OperationsForTesting;
        string fields = Key(scope, IndexScope.IndexName);
        using Gate held = await HoldAsync(registry, fields);

        List<int> order = [];
        OperationStatus[] waiting = new OperationStatus[3];
        for (int i = 0; i < waiting.Length; i++)
        {
            int position = i;
            waiting[i] = await registry.StartAsync(OperationType.ForceMerge, "fields", [fields], Tester, (_, _) =>
            {
                lock (order)
                    order.Add(position);
                return Task.FromResult<JsonElement?>(null);
            });
        }

        // The waiting operations hold no worker, so the second slot serves another index straight away.
        OperationStatus other = await RunAsync(scope.Server, await scope.Server.StartForceMergeAsync(new StartForceMergeRequest("other")));
        Assert.Equal(OperationState.Succeeded, other.State);
        Assert.All(waiting, status => Assert.Equal(OperationState.Queued, registry.Find(status.OperationId)!.State));

        held.Release();
        foreach (OperationStatus status in waiting)
            await WatchAsync(scope.Server, status.OperationId);
        Assert.Equal([0, 1, 2], order);
    }

    [Fact]
    public async Task AnAliasAndItsIndexShareOneOperationQueue()
    {
        await using IndexScope scope = await OpenAsync();
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "live", IndexScope.IndexName)]))).IsSuccess);
        OperationRegistry registry = scope.Server.OperationsForTesting;
        using Gate held = await HoldAsync(registry, Key(scope, IndexScope.IndexName));

        ServiceResult<OperationStatus> throughAlias = await scope.Server.StartForceMergeAsync(new StartForceMergeRequest("live"));
        Assert.True(throughAlias.IsSuccess, throughAlias.Failure?.Message);
        Assert.Equal(1, registry.QueuedCount);
        Assert.Equal(OperationState.Queued, registry.Find(throughAlias.Value!.OperationId)!.State);

        held.Release();
        Assert.Equal(OperationState.Succeeded, (await RunAsync(scope.Server, throughAlias)).State);
    }

    [Fact]
    public async Task AFullQueueRefusesNewOperationsAsRetryable()
    {
        await using IndexScope scope = await OpenAsync(options =>
        {
            options.MaximumConcurrentOperations = 1;
            options.MaximumQueuedOperationsPerIndex = 1;
        });
        OperationRegistry registry = scope.Server.OperationsForTesting;
        using Gate held = await HoldAsync(registry, Key(scope, IndexScope.IndexName));

        Assert.True((await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName))).IsSuccess);
        ApiFailure? refused = (await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName))).Failure;
        Assert.Equal(("operation_queue_full", true), (refused?.Code, refused?.Retryable));
        Assert.Equal(1, registry.QueuedCount);

        // Cancelling a queued operation frees its place at once.
        OperationStatus queued = registry.List().First(status => status.State == OperationState.Queued);
        Assert.True((await scope.Server.CancelOperationAsync(queued.OperationId)).IsSuccess);
        Assert.Equal(0, registry.QueuedCount);
        Assert.True((await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName))).IsSuccess);
        held.Release();
    }

    [Fact]
    public async Task AShutdownTimeoutKeepsTheIndexesAndARetryWaitsForTheSameWork()
    {
        IndexScope scope = await OpenAsync(options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(200));
        try
        {
            OperationRegistry registry = scope.Server.OperationsForTesting;
            TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Work at an offline step does not observe cancellation until it reaches a safe point.
            OperationStatus stubborn = await registry.StartAsync(OperationType.CodecMigration, "fields", [Key(scope, IndexScope.IndexName)], Tester, async (_, _) =>
            {
                running.SetResult();
                await release.Task;
                return null;
            });
            await running.Task.WaitAsync(Deadline);

            Assert.Throws<TimeoutException>(scope.Server.Dispose);
            IndexRuntimeEntry entry = Assert.Single(scope.Server.RegistryForTesting.List());
            using (var lease = entry.Runtime.Searchers.AcquireLease())
                Assert.Equal(3, lease.Searcher.Search(new Rowles.LeanCorpus.Search.Queries.MatchAllDocsQuery(), 10, TestContext.Current.CancellationToken).TotalHits);
            Assert.Throws<TimeoutException>(scope.Server.Dispose);

            release.SetResult();
            // The server no longer admits requests, so the operation is followed through the registry itself.
            await foreach (OperationStatus _ in registry.Watch(stubborn.OperationId, TestContext.Current.CancellationToken)!.WithCancellation(TestContext.Current.CancellationToken))
            {
            }
            scope.Server.Dispose();
            Assert.Equal("unhealthy", (await scope.Server.GetHealthAsync()).Value!.Status);
        }
        finally
        {
            await scope.DisposeAsync();
        }
    }

    [Fact]
    public async Task AnOperationTheStoreCannotRecordIsRefusedAndNeverRuns()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumConcurrentOperations = 1);
        OperationRegistry registry = scope.Server.OperationsForTesting;

        registry.FailNextPersistForTesting = new IOException("The disk is full.");
        ServiceResult<OperationStatus> refused = await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName));
        Assert.Equal(("operation_store_unavailable", true), (refused.Failure?.Code, refused.Failure?.Retryable));
        Assert.Empty((await scope.Server.ListOperationsAsync()).Value!);

        // A refused operation must not be started later by another operation's dispatch.
        int refusedRuns = 0;
        registry.FailNextPersistForTesting = new IOException("The disk is full.");
        LocalExecutionException failure = await Assert.ThrowsAsync<LocalExecutionException>(async () =>
            await registry.StartAsync(OperationType.ForceMerge, "refused", Tester, (_, _) =>
            {
                Interlocked.Increment(ref refusedRuns);
                return Task.FromResult<JsonElement?>(null);
            }));
        Assert.Equal("operation_store_unavailable", failure.Failure.Code);
        OperationStatus later = await registry.StartAsync(OperationType.ForceMerge, "later", Tester, (_, _) => Task.FromResult<JsonElement?>(null));
        Assert.Equal(OperationState.Succeeded, (await WatchAsync(scope.Server, later.OperationId))[^1].State);
        Assert.Equal(0, Volatile.Read(ref refusedRuns));
        Assert.Equal([later.OperationId], (await scope.Server.ListOperationsAsync()).Value!.Select(status => status.OperationId));
    }

    [Fact]
    public async Task AnOperationWorkerDoesNotInheritItsStartersCallerScope()
    {
        await using IndexScope scope = await OpenAsync();
        OperationRegistry registry = scope.Server.OperationsForTesting;
        TaskCompletionSource<InvocationCaller?> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (InvocationCallerScope.Begin(new InvocationCaller(new CallerIdentity("studio-user", null, [], true), "studio")))
        {
            await registry.StartAsync(OperationType.ForceMerge, "target", Tester, (_, _) =>
            {
                seen.SetResult(InvocationCallerScope.Current);
                return Task.FromResult<JsonElement?>(null);
            });
        }
        Assert.Null(await seen.Task.WaitAsync(Deadline));
    }

    [Fact]
    public async Task CancellingARunningOperationStopsItEvenWhenTheStoreCannotBeWritten()
    {
        await using IndexScope scope = await OpenAsync();
        OperationRegistry registry = scope.Server.OperationsForTesting;
        TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationStatus started = await registry.StartAsync(OperationType.ForceMerge, "target", Tester, async (_, token) =>
        {
            running.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });
        await running.Task.WaitAsync(Deadline);

        registry.FailNextPersistForTesting = new IOException("The disk is full.");
        Assert.Equal(OperationState.Cancelling, (await scope.Server.CancelOperationAsync(started.OperationId)).Value!.State);
        Assert.Equal(OperationState.Cancelled, (await WatchAsync(scope.Server, started.OperationId))[^1].State);
    }

    #endregion

    #region Reindex

    [Fact]
    public async Task ReindexWithRefusedDocumentsDoesNotMoveItsAlias()
    {
        await using IndexScope scope = await OpenAsync();
        await CreateAsync(scope.Server, "target", IndexFieldType.Int64);
        await scope.IndexAsync(("d", """{"brand":"peak","price":12.5}"""));
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "live", IndexScope.IndexName)]))).IsSuccess);

        ServiceResult<OperationStatus> started = await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "target", SwapAlias: "live"));
        Assert.True(started.IsSuccess, started.Failure?.Message);
        OperationStatus final = (await WatchAsync(scope.Server, started.Value!.OperationId))[^1];

        Assert.Equal((OperationState.Failed, "reindex_incomplete"), (final.State, final.Failure?.Code));
        ReindexResult partial = final.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.ReindexResult)!;
        Assert.Equal((3L, 1L, (string?)null), (partial.Copied, partial.Failed, partial.SwappedAlias));
        Assert.Equal(IndexScope.IndexName, Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases).IndexName);
    }

    [Fact]
    public async Task AQueuedReindexKeepsTheIndexesItResolvedWhenItStarted()
    {
        await using IndexScope scope = await OpenAsync();
        await CreateAsync(scope.Server, "empty");
        await CreateAsync(scope.Server, "target");
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "source", IndexScope.IndexName)]))).IsSuccess);
        OperationRegistry registry = scope.Server.OperationsForTesting;
        using Gate held = await HoldAsync(registry, Key(scope, IndexScope.IndexName));

        ServiceResult<OperationStatus> started = await scope.Server.StartReindexAsync(new StartReindexRequest("source", "target"));
        Assert.True(started.IsSuccess, started.Failure?.Message);
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest(
        [
            new AliasAction(AliasActionKind.Remove, "source", IndexScope.IndexName),
            new AliasAction(AliasActionKind.Add, "source", "empty"),
        ]))).IsSuccess);

        held.Release();
        OperationStatus final = await RunAsync(scope.Server, started);
        Assert.Equal(3L, final.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.ReindexResult)!.Copied);
        Assert.Equal(3, (await scope.Server.CountAsync("target", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);
    }

    [Fact]
    public async Task AReindexWhoseScansEndBeforeTheirFirstBatchFails()
    {
        await using IndexScope scope = await OpenAsync(static options => options.MaximumScanDuration = TimeSpan.FromTicks(1));
        await CreateAsync(scope.Server, "target");
        ServiceResult<OperationStatus> started = await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "target"));
        Assert.True(started.IsSuccess, started.Failure?.Message);
        OperationStatus final = (await WatchAsync(scope.Server, started.Value!.OperationId).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken))[^1];
        Assert.Equal((OperationState.Failed, "scan_expired"), (final.State, final.Failure?.Code));
    }

    #endregion

    #region Restore and aliases

    [Fact]
    public async Task ABackupThatCouldNotBeRestoredIsRefused()
    {
        await using IndexScope scope = await OpenAsync();
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "b0")));
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "b1", "b0")));

        // The check reads only the descriptions of the backups, so the other 62 are copies of the second one.
        string second = Directory.GetDirectories(scope.Root, "b1", SearchOption.AllDirectories).Single();
        string description = Directory.GetFiles(second).Single();
        for (int i = 2; i < 64; i++)
        {
            string copy = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(second)!, $"b{i}")).FullName;
            string text = await File.ReadAllTextAsync(description, TestContext.Current.CancellationToken);
            text = text.Replace("\"b0\"", $"\"b{i - 1}\"", StringComparison.Ordinal);
            int name = text.IndexOf("\"b1\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(copy, Path.GetFileName(description)), text[..name] + $"\"b{i}\"" + text[(name + 4)..], TestContext.Current.CancellationToken);
        }

        Assert.Equal("invalid_backup_chain", (await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "last", "b63"))).Failure?.Code);
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "third", "b1")));
    }

    [Fact]
    public async Task ARestoringIndexStaysUnreachableUntilItIsPublished()
    {
        await using IndexScope scope = await OpenAsync();
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "nightly")));
        var owner = scope.Server.RegistryForTesting;
        await using var schedule = new DeterministicSchedule<ServerSyncPoint>(owner, Deadline);
        schedule.Pause(new(ServerSyncPoint.Reserved));
        using var observer = owner.RegisterSyncSink(context =>
            context.Name == "copy" ? schedule.HitAsync(context.Owner, context.Point) : ValueTask.CompletedTask);

        ServiceResult<OperationStatus> started = await scope.Server.StartRestoreAsync(new StartRestoreRequest("nightly", "copy"));
        Assert.True(started.IsSuccess, started.Failure?.Message);
        await schedule.WaitAsync(new(ServerSyncPoint.Reserved), TestContext.Current.CancellationToken);

        // The storage exists but is not published: the name is held, yet nothing can read, write or alias it.
        Assert.Equal("index_not_found", (await scope.Server.CountAsync("copy", new CountRequest(new MatchAllQueryDefinition()))).Failure?.Code);
        Assert.Equal("index_exists", (await scope.Server.CreateAsync(Request("copy"))).Failure?.Code);
        Assert.Equal("alias_conflict", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "copy", IndexScope.IndexName)]))).Failure?.Code);

        schedule.Resume(new(ServerSyncPoint.Reserved));
        await RunAsync(scope.Server, started);
        Assert.Equal(3, (await scope.Server.CountAsync("copy", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedRestoreRemovesOnlyItsOwnStorageAndReleasesTheName(bool failAfterReservation)
    {
        await using IndexScope scope = await OpenAsync();
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "nightly")));
        string indices = Path.Combine(scope.Root, "indices");
        int directories = Directory.GetDirectories(indices).Length;
        using var observer = failAfterReservation
            ? scope.Server.RegistryForTesting.RegisterSyncSink(_ => ValueTask.FromException(new TimeoutException()))
            : scope.Server.RegistryForTesting.StoreForTesting.RegisterSyncSink(context =>
                context.Registry!.Indices.Any(index => index.Name == "copy") ? throw new IOException("disk full") : ValueTask.CompletedTask);

        ServiceResult<OperationStatus> started = await scope.Server.StartRestoreAsync(new StartRestoreRequest("nightly", "copy"));
        OperationStatus final = (await WatchAsync(scope.Server, started.Value!.OperationId))[^1];
        Assert.Equal(OperationState.Failed, final.State);
        Assert.Equal(directories, Directory.GetDirectories(indices).Length);
        Assert.Equal(3, (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);

        observer.Dispose();
        await RunAsync(scope.Server, await scope.Server.StartRestoreAsync(new StartRestoreRequest("nightly", "copy")));
    }

    [Fact]
    public async Task AnAliasChangeIsInvisibleUntilItIsPersistedAndAFailedSaveKeepsTheOldTarget()
    {
        await using IndexScope scope = await OpenAsync();
        await CreateAsync(scope.Server, "next");
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([new AliasAction(AliasActionKind.Add, "live", IndexScope.IndexName)]))).IsSuccess);
        var owner = scope.Server.RegistryForTesting.StoreForTesting;
        await using var schedule = new DeterministicSchedule<ServerSyncPoint>(owner, Deadline);
        schedule.Pause(new(ServerSyncPoint.BeforeSave));
        using var observer = owner.RegisterSyncSink(async context =>
        {
            if (context.Registry!.Aliases?.GetValueOrDefault("live") == "next")
            {
                await schedule.HitAsync(context.Owner, context.Point);
                throw new IOException("disk full");
            }
        });

        Task<ServiceResult<AliasesResponse>> swap = scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest(
        [
            new AliasAction(AliasActionKind.Remove, "live", IndexScope.IndexName),
            new AliasAction(AliasActionKind.Add, "live", "next"),
        ])).AsTask();
        await schedule.WaitAsync(new(ServerSyncPoint.BeforeSave), TestContext.Current.CancellationToken);
        Assert.Equal(3, (await scope.Server.CountAsync("live", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);

        schedule.Resume(new(ServerSyncPoint.BeforeSave));
        try
        {
            Assert.False((await swap).IsSuccess);
        }
        catch (IOException)
        {
            // Reported as an exception rather than a failure result; either way nothing changed.
        }
        Assert.Equal(IndexScope.IndexName, Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases).IndexName);
        Assert.Equal(3, (await scope.Server.CountAsync("live", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);
    }

    #endregion

    #region Helpers

    private static string Key(IndexScope scope, string indexName)
    {
        Assert.True(scope.Server.RegistryForTesting.TryGet(indexName, out IndexRuntimeEntry? entry));
        return "index:" + entry!.Registration.Id;
    }

    /// <summary>Starts an operation that holds <paramref name="key"/> until the returned gate is released.</summary>
    private static async Task<Gate> HoldAsync(OperationRegistry registry, string key)
    {
        Gate gate = new();
        TaskCompletionSource holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await registry.StartAsync(OperationType.ForceMerge, "held", [key], Tester, async (_, token) =>
        {
            holding.SetResult();
            await gate.Released.WaitAsync(token);
            return null;
        });
        await holding.Task.WaitAsync(Deadline);
        return gate;
    }

    private sealed class Gate : IDisposable
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Released => _released.Task;

        internal void Release() => _released.TrySetResult();

        public void Dispose() => Release();
    }

    private static async Task<OperationStatus> RunAsync(LocalServerCore server, ServiceResult<OperationStatus> started)
    {
        Assert.True(started.IsSuccess, started.Failure?.Code + ": " + started.Failure?.Message);
        OperationStatus final = (await WatchAsync(server, started.Value!.OperationId))[^1];
        Assert.True(final.State == OperationState.Succeeded, final.Failure?.Code + ": " + final.Failure?.Message);
        return final;
    }

    private static async Task<List<OperationStatus>> WatchAsync(LocalServerCore server, string operationId)
    {
        using CancellationTokenSource timeout = new(Deadline);
        ServiceResult<IAsyncEnumerable<OperationStatus>> watch = await server.WatchOperationAsync(operationId, timeout.Token);
        List<OperationStatus> states = [];
        await foreach (OperationStatus status in watch.Value!.WithCancellation(timeout.Token))
            states.Add(status);
        return states;
    }

    private static CreateIndexRequest Request(string name, IndexFieldType price = IndexFieldType.Double) => new(
        name,
        new IndexSchema([new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true), new IndexFieldDefinition("price", price, true, true)], new Dictionary<string, AnalysisDefinition>()),
        new IndexTopologySettings(1, 0),
        new MutableIndexSettings(null, null, null, null));

    private static async Task CreateAsync(LocalServerCore server, string name, IndexFieldType price = IndexFieldType.Double)
    {
        ServiceResult<IndexSummary> created = await server.CreateAsync(Request(name, price));
        Assert.True(created.IsSuccess, created.Failure?.Message);
    }

    private static async Task<IndexScope> OpenAsync(Action<ServerCoreOptions>? configure = null)
    {
        IndexScope scope = await IndexScope.OpenAsync(
        [
            new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true),
            new IndexFieldDefinition("price", IndexFieldType.Double, true, true),
        ], configure);
        await scope.IndexAsync(
            ("a", """{"brand":"swift","price":60}"""),
            ("b", """{"brand":"peak","price":90}"""),
            ("c", """{"brand":"peak","price":120}"""));
        return scope;
    }

    #endregion
}
