using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class OperationRegistryTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    #region Backup and restore

    [Fact]
    public async Task BackupThenRestoreRecreatesTheIndexWithItsSchemaAndDocuments()
    {
        await using IndexScope scope = await OpenAsync();

        OperationStatus backup = await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "nightly")));
        Assert.Equal(OperationState.Succeeded, backup.State);
        BackupResult backed = backup.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.BackupResult)!;
        Assert.Equal((IndexScope.IndexName, (string?)null), (backed.Backup.IndexName, backed.Backup.ParentBackupName));
        Assert.True(backed.CopiedFileCount > 0);

        OperationStatus restore = await RunAsync(scope.Server, await scope.Server.StartRestoreAsync(new StartRestoreRequest("nightly", "copy")));
        Assert.Equal(OperationState.Succeeded, restore.State);
        Assert.Equal("copy", restore.Target);
        var schema = await scope.Server.GetSchemaAsync("copy");
        Assert.Equal(["brand", "price"], schema.Value!.Schema.Fields.Select(field => field.Name));
        var counted = await scope.Server.CountAsync("copy", new CountRequest(new MatchAllQueryDefinition()));
        Assert.Equal(3, counted.Value!.Count);
        var search = await scope.Server.SearchAsync("copy", new SearchRequest(new TermQueryDefinition("brand", "peak")));
        Assert.Equal(2, search.Value!.Hits.Count);

        Assert.Equal("backup_exists", (await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "nightly"))).Failure?.Code);
        Assert.Equal("index_exists", (await scope.Server.StartRestoreAsync(new StartRestoreRequest("nightly", "copy"))).Failure?.Code);
        Assert.Equal("backup_not_found", (await scope.Server.StartRestoreAsync(new StartRestoreRequest("missing", "other"))).Failure?.Code);
        Assert.Equal("invalid_backup_name", (await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "../escape"))).Failure?.Code);
    }

    [Fact]
    public async Task IncrementalBackupsRestoreThroughTheirParentChainAndAreListed()
    {
        await using IndexScope scope = await OpenAsync();
        await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "full")));
        await scope.IndexAsync(("d", """{"brand":"swift","price":10}"""));

        OperationStatus incremental = await RunAsync(scope.Server, await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "delta", "full")));
        Assert.Equal(OperationState.Succeeded, incremental.State);
        Assert.Equal("full", incremental.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.BackupResult)!.Backup.ParentBackupName);

        IReadOnlyList<BackupSummary> backups = (await scope.Server.ListBackupsAsync()).Value!;
        Assert.Equal(["delta", "full"], backups.Select(backup => backup.Name).Order(StringComparer.Ordinal));

        await RunAsync(scope.Server, await scope.Server.StartRestoreAsync(new StartRestoreRequest("delta", "restored")));
        Assert.Equal(4, (await scope.Server.CountAsync("restored", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);

        Assert.Equal("backup_not_found", (await scope.Server.StartBackupAsync(new StartBackupRequest(IndexScope.IndexName, "orphan", "missing"))).Failure?.Code);
    }

    #endregion

    #region Maintenance and reindex

    [Fact]
    public async Task ForceMergeAndCodecMigrationRunAsOperations()
    {
        await using IndexScope scope = await OpenAsync();
        await scope.IndexAsync(("d", """{"brand":"swift","price":10}"""));

        OperationStatus merged = await RunAsync(scope.Server, await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName)));
        Assert.Equal(OperationState.Succeeded, merged.State);
        Assert.Equal(1, merged.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.IndexMaintenanceResponse)!.SegmentsAfter);

        OperationStatus planned = await RunAsync(scope.Server, await scope.Server.StartCodecMigrationAsync(new StartCodecMigrationRequest(IndexScope.IndexName)));
        Assert.Equal(OperationState.Succeeded, planned.State);
        Assert.True(planned.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.CodecMigrationResult)!.DryRun);

        OperationStatus migrated = await RunAsync(scope.Server, await scope.Server.StartCodecMigrationAsync(new StartCodecMigrationRequest(IndexScope.IndexName, DryRun: false)));
        Assert.Equal(OperationState.Succeeded, migrated.State);
        // The index is back online with its documents after the offline step.
        Assert.Equal(4, (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);

        Assert.Equal("invalid_operation", (await scope.Server.StartForceMergeAsync(new StartForceMergeRequest(IndexScope.IndexName, 0))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.StartCodecMigrationAsync(new StartCodecMigrationRequest("missing"))).Failure?.Code);
    }

    [Fact]
    public async Task ReindexCopiesMatchingDocumentsAndReportsRefusals()
    {
        await using IndexScope scope = await OpenAsync();
        Assert.True((await scope.Server.CreateAsync(new CreateIndexRequest(
            "target",
            new IndexSchema([new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true), new IndexFieldDefinition("price", IndexFieldType.Int64, true, true)], new Dictionary<string, AnalysisDefinition>()),
            new IndexTopologySettings(1, 0),
            new MutableIndexSettings(null, null, null, null)))).IsSuccess);
        await scope.IndexAsync(("d", """{"brand":"peak","price":12.5}"""));

        OperationStatus copied = await RunAsync(scope.Server, await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "target", new TermQueryDefinition("brand", "peak"), BatchSize: 1)));
        Assert.Equal(OperationState.Succeeded, copied.State);
        Assert.Equal("completed", copied.Progress?.Stage);
        ReindexResult result = copied.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.ReindexResult)!;
        // price 12.5 does not fit the destination's Int64 field.
        Assert.Equal((2L, 1L), (result.Copied, result.Failed));
        Assert.Equal("d", Assert.Single(result.FirstFailures).DocumentId);
        Assert.Equal(3L, copied.Progress!.Completed);
        Assert.Equal(2, (await scope.Server.CountAsync("target", new CountRequest(new MatchAllQueryDefinition()))).Value!.Count);

        Assert.Equal("invalid_reindex_request", (await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, IndexScope.IndexName))).Failure?.Code);
        Assert.Equal("invalid_reindex_request", (await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "target", BatchSize: 0))).Failure?.Code);
    }

    #endregion

    #region Lifecycle

    [Fact]
    public async Task QueuedOperationsCanBeCancelledAndWatchReplaysEveryStateChange()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumConcurrentOperations = 1);
        OperationRegistry registry = scope.Server.OperationsForTesting;
        OperationContext context = new("request", OperationKind.ManageOperations, new CallerIdentity("tester", null, [], true), DateTimeOffset.UtcNow);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first operation holds the only slot until released, so the second stays queued.
        OperationStatus first = await registry.StartAsync(OperationType.ForceMerge, "target", context, async (run, token) =>
        {
            run.Report(1, 2, "holding");
            holding.SetResult();
            await release.Task.WaitAsync(token);
            return null;
        });
        await holding.Task.WaitAsync(Deadline);
        OperationStatus second = await registry.StartAsync(OperationType.ForceMerge, "target", context, (_, _) => Task.FromResult<JsonElement?>(null));
        Assert.Equal(OperationState.Queued, registry.Find(second.OperationId)!.State);

        Assert.Equal(OperationState.Cancelling, (await scope.Server.CancelOperationAsync(second.OperationId)).Value!.State);
        List<OperationStatus> watched = await WatchAsync(scope.Server, second.OperationId);
        Assert.Equal([OperationState.Queued, OperationState.Cancelling, OperationState.Cancelled], watched.Select(status => status.State).Distinct());

        release.SetResult();
        List<OperationStatus> firstStates = await WatchAsync(scope.Server, first.OperationId);
        Assert.Equal([OperationState.Queued, OperationState.Running, OperationState.Succeeded], firstStates.Select(status => status.State).Distinct());
        Assert.Equal("holding", firstStates[^1].Progress?.Stage);
        Assert.Equal(OperationState.Succeeded, (await scope.Server.CancelOperationAsync(first.OperationId)).Value!.State);

        IReadOnlyList<OperationStatus> listed = (await scope.Server.ListOperationsAsync()).Value!;
        Assert.Equal([second.OperationId, first.OperationId], listed.Take(2).Select(status => status.OperationId));
        Assert.Equal("operation_not_found", (await scope.Server.GetOperationAsync("missing")).Failure?.Code);
        Assert.Equal("operation_not_found", (await scope.Server.WatchOperationAsync("missing")).Failure?.Code);
    }

    [Fact]
    public async Task ARestartReportsUnfinishedOperationsAsInterrupted()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-operations-");
        try
        {
            Directory.CreateDirectory(root);
            OperationStatus running = new("0123456789abcdef0123456789abcdef", OperationType.Backup, "books", "admin", OperationState.Running, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            OperationStatus done = new("fedcba9876543210fedcba9876543210", OperationType.ForceMerge, "books", "admin", OperationState.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-1), CompletedUtc: DateTimeOffset.UtcNow);
            await File.WriteAllTextAsync(Path.Combine(root, "operations.json"),
                $$"""{"formatVersion":1,"operations":[{{JsonSerializer.Serialize(running, ServerJsonSerialiserContext.Default.OperationStatus)}},{{JsonSerializer.Serialize(done, ServerJsonSerialiserContext.Default.OperationStatus)}}]}""");

            using (LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root }))
            {
                OperationStatus interrupted = (await server.GetOperationAsync(running.OperationId)).Value!;
                Assert.Equal((OperationState.Failed, "operation_interrupted"), (interrupted.State, interrupted.Failure?.Code));
                Assert.Equal(OperationState.Succeeded, (await server.GetOperationAsync(done.OperationId)).Value!.State);
            }

            using LocalServerCore reopened = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.Equal(OperationState.Failed, (await reopened.GetOperationAsync(running.OperationId)).Value!.State);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    #endregion

    private static async Task<OperationStatus> RunAsync(LocalServerCore server, ServiceResult<OperationStatus> started)
    {
        Assert.True(started.IsSuccess, started.Failure?.Code + ": " + started.Failure?.Message);
        List<OperationStatus> states = await WatchAsync(server, started.Value!.OperationId);
        OperationStatus final = states[^1];
        Assert.True(final.IsTerminal);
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
}
