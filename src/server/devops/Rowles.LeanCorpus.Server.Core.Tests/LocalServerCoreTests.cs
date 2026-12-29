using System.Diagnostics;
using System.Reflection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class LocalServerCoreTests
{
    [Fact]
    public async Task FailedRegistryOpenReleasesIndexesOpenedBeforeTheFailure()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-partial-open-");
        bool completed = false;
        try
        {
            var options = new ServerCoreOptions { DataRoot = root };
            string firstId, secondId;
            using (var server = await LocalServerCore.OpenAsync(options, cancellationToken: TestContext.Current.CancellationToken))
            {
                firstId = (await server.CreateAsync(CreateRequest("first"), TestContext.Current.CancellationToken)).Value!.IndexId;
                secondId = (await server.CreateAsync(CreateRequest("second"), TestContext.Current.CancellationToken)).Value!.IndexId;
            }
            string firstLock = Path.Combine(root, "indices", firstId, "write.lock");
            string secondLock = Path.Combine(root, "indices", secondId, "write.lock");
            using (File.Open(secondLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await Assert.ThrowsAnyAsync<IOException>(async () =>
                {
                    using var unexpected = await LocalServerCore.OpenAsync(options, cancellationToken: TestContext.Current.CancellationToken);
                });
                using (File.Open(firstLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            }
            using (var recovered = await LocalServerCore.OpenAsync(options, cancellationToken: TestContext.Current.CancellationToken))
                Assert.Equal(2, (await recovered.ListAsync(TestContext.Current.CancellationToken)).Value!.Count);
            completed = true;
        }
        finally
        {
            if (completed) Directory.Delete(root, recursive: true);
            else Console.WriteLine($"Partial-open characterisation root retained at {root}");
        }
    }

    [Fact]
    public async Task HealthyAfterCleanStartup()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-health-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);

            ServiceResult<HealthResponse> health = await scope.Server.GetHealthAsync();
            Assert.True(health.IsSuccess);
            Assert.True(health.Value!.IsHealthy);
            Assert.Equal("healthy", health.Value.Status);
            IndexHealthSummary index = Assert.Single(health.Value.Indices!);
            Assert.Equal("books", index.IndexName);
            Assert.Equal("ReadWrite", index.Mode);
            Assert.True(index.IsUsable);
            Assert.False(index.IsDegraded);

            ServiceResult<ReadinessResponse> readiness = await scope.Server.GetReadinessAsync();
            Assert.True(readiness.IsSuccess);
            Assert.True(readiness.Value!.IsReady);
            Assert.Equal("ready", readiness.Value.Status);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ObserverFailureMakesHealthDegradedWithoutCountingAsCommitFailure()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-health-failure-");
        ToggleCommitObserver observer = new();
        try
        {
            ServerCoreOptions options = new() { DataRoot = root, CommitObserver = observer };
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            await WriteDocument(scope.Server, "one", "first", refresh: true);

            observer.ThrowOnCommit = true;
            await WriteDocument(scope.Server, "two", "second", refresh: true);

            ServiceResult<HealthResponse> health = await scope.Server.GetHealthAsync();
            Assert.False(health.Value!.IsHealthy);
            Assert.Equal("degraded", health.Value.Status);
            IndexHealthSummary index = Assert.Single(health.Value.Indices!);
            Assert.Equal(0, index.ConsecutiveCommitFailures);
            Assert.Null(index.LastCommitError);
            Assert.True(index.IsDegraded);

            ServiceResult<ReadinessResponse> readiness = await scope.Server.GetReadinessAsync();
            Assert.True(readiness.Value!.IsReady);
            Assert.Equal("ready", readiness.Value.Status);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SuccessfulCommitClearsDegradedStateAfterObserverFailure()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-health-recovery-");
        ToggleCommitObserver observer = new();
        try
        {
            ServerCoreOptions options = new() { DataRoot = root, CommitObserver = observer };
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            await WriteDocument(scope.Server, "one", "first", refresh: true);

            observer.ThrowOnCommit = true;
            await WriteDocument(scope.Server, "two", "second", refresh: true);
            observer.ThrowOnCommit = false;
            await WriteDocument(scope.Server, "three", "third", refresh: true);

            ServiceResult<HealthResponse> health = await scope.Server.GetHealthAsync();
            Assert.True(health.Value!.IsHealthy);
            Assert.Equal("healthy", health.Value.Status);
            IndexHealthSummary index = Assert.Single(health.Value.Indices!);
            Assert.Equal(0, index.ConsecutiveCommitFailures);
            Assert.Null(index.LastCommitError);
            Assert.NotNull(index.LastSuccessfulCommitUtc);
            Assert.False(index.IsDegraded);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ShutdownTimeoutRetainsPhysicalOwnershipUntilTheAdmittedRequestFinishes()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-timeout-");
        BlockingAuthorisation authorisation = new();
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root, ShutdownTimeout = TimeSpan.FromMilliseconds(50) },
            ServerPortSet.Community with { Authorisation = authorisation }, TestContext.Current.CancellationToken);
        Task<ServiceResult<SearchResponse>>? pending = null;
        try
        {
            Assert.True((await server.CreateAsync(CreateRequest("books"), TestContext.Current.CancellationToken)).IsSuccess);
            string lockPath = Assert.Single(Directory.EnumerateFiles(root, "write.lock", SearchOption.AllDirectories));
            authorisation.Block();
            pending = server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "value")),
                TestContext.Current.CancellationToken).AsTask();
            await authorisation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<TimeoutException>(() => Task.Run(server.Dispose, TestContext.Current.CancellationToken));
            Assert.Equal("draining", (await server.GetReadinessAsync(TestContext.Current.CancellationToken)).Value!.Status);
            Assert.Equal("draining", (await server.GetHealthAsync(TestContext.Current.CancellationToken)).Value!.Status);
            Assert.Throws<IOException>(() => File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None).Dispose());
            authorisation.Release();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            server.Dispose();
            using (File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
            server.Dispose();
        }
        finally
        {
            authorisation.Release();
            if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            server.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadinessFalseWhileDraining()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-draining-");
        BlockingAuthorisation authorisation = new();
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root, ShutdownTimeout = TimeSpan.FromSeconds(5) },
            ServerPortSet.Community with { Authorisation = authorisation });
        Task<ServiceResult<SearchResponse>>? pending = null;
        Task? stopping = null;
        Exception? testFailure = null;
        try
        {
            authorisation.Block();
            pending = server.SearchAsync("missing", new SearchRequest(new TermQueryDefinition("content", "value"))).AsTask();
            await authorisation.Entered.Task;
            stopping = Task.Factory.StartNew(
                server.Dispose,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            ReadinessResponse? readiness = null;
            Stopwatch readinessWait = Stopwatch.StartNew();
            while (readiness?.Status != "draining" && readinessWait.Elapsed < TimeSpan.FromSeconds(5))
            {
                readiness = (await server.GetReadinessAsync(TestContext.Current.CancellationToken)).Value;
                if (readiness?.Status != "draining")
                    await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken);
            }

            Assert.NotNull(readiness);
            Assert.False(readiness!.IsReady);
            Assert.Equal("draining", readiness.Status);
            Assert.Equal("draining", (await server.GetHealthAsync(TestContext.Current.CancellationToken)).Value!.Status);
            authorisation.Release();
            await pending.WaitAsync(TestContext.Current.CancellationToken);
            await stopping.WaitAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            authorisation.Release();
            Exception? cleanupFailure = null;
            try
            {
                const int cleanupTimeoutSeconds = 10;
                TimeSpan cleanupTimeout = TimeSpan.FromSeconds(cleanupTimeoutSeconds);
                bool stoppingFinished;
                if (stopping is null)
                {
                    server.Dispose();
                    stoppingFinished = true;
                }
                else
                {
                    stoppingFinished = WaitForTaskCompletion(stopping, cleanupTimeout);
                    if (!stoppingFinished)
                    {
                        // Dispose is idempotent and the started task owns the first
                        // shutdown attempt. Wait again after the direct fallback.
                        server.Dispose();
                        stoppingFinished = WaitForTaskCompletion(stopping, cleanupTimeout);
                    }
                }

                bool pendingFinished = WaitForTaskCompletion(pending, cleanupTimeout);
                if (!stoppingFinished)
                    cleanupFailure = new TimeoutException("The server shutdown task did not finish during cleanup.");
                else if (!pendingFinished)
                    cleanupFailure = new TimeoutException("The blocked server operation did not finish during cleanup.");
                else if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }

            if (cleanupFailure is not null && testFailure is null)
                throw cleanupFailure;
        }
    }

    [Fact]
    public async Task HealthInspectionOverlappingShutdown_DrainsBeforeRegistryClose() =>
        await AssertHealthReadDrainsBeforeRegistryCloseAsync(server => server.GetHealthAsync().AsTask());

    [Fact]
    public async Task ReadinessInspectionOverlappingShutdown_DrainsBeforeRegistryClose() =>
        await AssertHealthReadDrainsBeforeRegistryCloseAsync(server => server.GetReadinessAsync().AsTask());

    [Fact]
    public async Task HealthAuthenticationFailureDoesNotLeakOperationAdmission()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-health-auth-failure-");
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root },
            ServerPortSet.Community with { Authentication = new ThrowingAuthenticationProvider() });
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.GetHealthAsync().AsTask());
            Assert.Equal(0, GetPrivateInt(server, "_activeOperations"));
        }
        finally
        {
            server.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ReadinessAuthenticationCancellationDoesNotLeakOperationAdmission()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-readiness-auth-cancel-");
        var authentication = new BlockingAuthenticationProvider();
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root },
            ServerPortSet.Community with { Authentication = authentication });
        using var cancellation = new CancellationTokenSource();
        try
        {
            Task<ServiceResult<ReadinessResponse>> readiness = server.GetReadinessAsync(cancellation.Token).AsTask();
            await authentication.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readiness);
            Assert.Equal(0, GetPrivateInt(server, "_activeOperations"));
        }
        finally
        {
            authentication.Release();
            server.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static bool WaitForTaskCompletion(Task? task, TimeSpan timeout)
    {
        if (task is null)
            return true;

        try
        {
            _ = task.Wait(timeout);
        }
        catch (Exception)
        {
            // Observe task failures while allowing cleanup to continue. The original
            // test assertion, when present, remains the failure reported by xUnit.
        }

        return task.IsCompleted;
    }

    [Fact]
    public async Task DisposedOrStoppedIsNotReady()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-stopped-");
        LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
        try
        {
            server.Dispose();
            ServiceResult<ReadinessResponse> readiness = await server.GetReadinessAsync();
            Assert.False(readiness.Value!.IsReady);
            Assert.Equal("unhealthy", readiness.Value.Status);
        }
        finally
        {
            server.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LocalFsyncReturnsVersionedWriteTokenAndSupportsReadYourWrites()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-token-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"durable proof\"}");
            ServiceResult<BulkDocumentsResponse> write = await scope.Server.BulkAsync(new BulkDocumentsRequest(
                "books",
                [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())],
                Refresh: false,
                Durability: RequestedWriteDurability.LocalFsync));

            Assert.True(write.IsSuccess);
            Assert.NotNull(write.Value!.WriteToken);
            Assert.NotNull(write.Value.CommitGeneration);
            Assert.True(write.Value.CommitGeneration > 0);
            ServiceResult<SearchResponse> search = await scope.Server.SearchAsync("books", new SearchRequest(
                new TermQueryDefinition("content", "durable"),
                Consistency: RequestedConsistency.ReadYourWrites,
                ReadToken: write.Value.WriteToken));
            Assert.True(search.IsSuccess);
            Assert.Equal("one", Assert.Single(search.Value!.Hits).DocumentId);

            // It is on the disk: a second server that starts there finds it.
            await scope.DisposeAsync();
            await using LocalServerCoreScope restarted = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            ServiceResult<SearchResponse> after = await restarted.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "durable")));
            Assert.Equal("one", Assert.Single(after.Value!.Hits).DocumentId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CommunityRejectsDurabilityThatRequiresReplication()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-durability-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"quorum\"}");
            ServiceResult<BulkDocumentsResponse> write = await scope.Server.BulkAsync(new BulkDocumentsRequest(
                "books", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Durability: RequestedWriteDurability.Quorum));
            Assert.False(write.IsSuccess);
            Assert.Equal("durability_not_supported", write.Failure?.Code);
            Assert.Equal(0, Assert.Single((await scope.Server.ListAsync()).Value!).DocumentCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CommunityRejectsUnknownDurabilityValues()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-invalid-durability-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"kept\"}");
            Assert.True((await scope.Server.BulkAsync(new BulkDocumentsRequest(
                "books", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true))).IsSuccess);
            ServiceResult<BulkDocumentsResponse> write = await scope.Server.BulkAsync(new BulkDocumentsRequest(
                "books", [new BulkDocumentOperation(DocumentOperationKind.Delete, "one")], Refresh: true, Durability: (RequestedWriteDurability)99));
            Assert.Equal("invalid_durability", write.Failure?.Code);
            var kept = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "kept")));
            Assert.Equal("one", Assert.Single(kept.Value!.Hits).DocumentId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ReadYourWritesRejectsForeignTokensAndBoundsUnreachableWaits()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-token-bounds-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root, MaximumConsistencyWait = TimeSpan.FromMilliseconds(25) });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            ServiceResult<SearchResponse> foreign = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "missing"), Consistency: RequestedConsistency.ReadYourWrites, ReadToken: new WriteToken(1, "other-index", 1, null, null)));
            Assert.Equal("invalid_write_token", foreign.Failure?.Code);

            string physicalId = (await scope.Server.ListAsync()).Value![0].IndexId;
            ServiceResult<SearchResponse> future = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "missing"), Consistency: RequestedConsistency.ReadYourWrites, ReadToken: new WriteToken(1, physicalId, 999, null, null)));
            Assert.Equal("consistency_wait_timeout", future.Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
    [Fact]
    public async Task CreateListAndReopenIndexPreservesRegistration()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            ServerCoreOptions options = new() { DataRoot = root };
            LocalServerCoreScope first = await LocalServerCoreScope.OpenAsync(options);
            var created = await first.Server.CreateAsync(CreateRequest("books"));
            Assert.True(created.IsSuccess);
            Assert.Single((await first.Server.ListAsync()).Value!);

            await first.DisposeAsync();
            await using LocalServerCoreScope second = await LocalServerCoreScope.OpenAsync(options);
            var indices = await second.Server.ListAsync();
            Assert.Single(indices.Value!);
            Assert.Equal("books", indices.Value![0].IndexName);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CommunityTopologyPolicyIsSeparateFromGenericSchemaValidation()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-topology-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            ServiceResult<IndexSummary> multipleShards = await scope.Server.CreateAsync(CreateRequest("distributed", new IndexTopologySettings(2, 0)));
            Assert.False(multipleShards.IsSuccess);
            Assert.Equal("invalid_topology", multipleShards.Failure?.Code);

            ServiceResult<IndexSummary> zeroShards = await scope.Server.CreateAsync(CreateRequest("zero", new IndexTopologySettings(0, 0)));
            Assert.False(zeroShards.IsSuccess);
            Assert.Equal("invalid_schema", zeroShards.Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task UnknownIndexDoesNotCreateStorage()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            string[] before = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories);
            var schema = await scope.Server.GetSchemaAsync("missing");
            Assert.False(schema.IsSuccess);
            Assert.Equal(before, Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories));
            Assert.Empty((await scope.Server.ListAsync()).Value!);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task IndexedDocumentIsSearchableAfterRefresh()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"practical search\"}");
            var indexed = await scope.Server.BulkAsync(new BulkDocumentsRequest("books", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true));

            Assert.True(indexed.IsSuccess);
            var search = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("_id", "one")));
            Assert.True(search.IsSuccess);
            Assert.Single(search.Value!.Hits);
            Assert.Equal("one", search.Value.Hits[0].DocumentId);
            foreach (string word in new[] { "practical", "search" })
            {
                var byContent = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", word)));
                Assert.Equal("one", Assert.Single(byContent.Value!.Hits).DocumentId);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SchemaTypesAreMappedAndUnknownFieldsAreRejected()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "typed",
                new IndexSchema(
                [
                    new IndexFieldDefinition("title", IndexFieldType.Text, true, true),
                    new IndexFieldDefinition("tag", IndexFieldType.Keyword, true, true),
                    new IndexFieldDefinition("number", IndexFieldType.Int64, true, true),
                    new IndexFieldDefinition("ratio", IndexFieldType.Double, true, true),
                    new IndexFieldDefinition("enabled", IndexFieldType.Boolean, true, true),
                    new IndexFieldDefinition("when", IndexFieldType.DateTime, true, true),
                    new IndexFieldDefinition("payload", IndexFieldType.Binary, false, true),
                    new IndexFieldDefinition("embedding", IndexFieldType.Vector, true, true, VectorDimensions: 3)
                ], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, "title", null));
            Assert.True((await scope.Server.CreateAsync(request)).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"title\":\"quick fox\",\"tag\":\"animal\",\"number\":42,\"ratio\":1.5,\"enabled\":true,\"when\":\"2026-01-01T00:00:00Z\",\"payload\":\"AQI=\",\"embedding\":[0.1,0.2,0.3]}");
            var result = await scope.Server.BulkAsync(new BulkDocumentsRequest("typed", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true));
            Assert.True(result.IsSuccess);
            Assert.True(result.Value!.Items[0].Accepted);

            var search = await scope.Server.SearchAsync("typed", new SearchRequest(new TermQueryDefinition("tag", "animal")));
            Assert.True(search.IsSuccess);
            JsonElement returned = Assert.Single(search.Value!.Hits).Document!.Value;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
                Assert.True(JsonElement.DeepEquals(property.Value, returned.GetProperty(property.Name)), $"{property.Name}: {returned}");

            using JsonDocument unknown = JsonDocument.Parse("{\"unknown\":true}");
            var invalid = await scope.Server.BulkAsync(new BulkDocumentsRequest("typed", [new BulkDocumentOperation(DocumentOperationKind.Index, "two", unknown.RootElement.Clone())]));
            Assert.True(invalid.IsSuccess);
            Assert.Equal("unknown_field", invalid.Value!.Items[0].Failure!.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AdvertisedQueryDefinitionsExecuteThroughTheSameSearchPath()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "queries",
                new IndexSchema(
                [
                    new IndexFieldDefinition("content", IndexFieldType.Text, true, true),
                    new IndexFieldDefinition("embedding", IndexFieldType.Vector, true, true, VectorDimensions: 3)
                ], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, "content", null));
            Assert.True((await scope.Server.CreateAsync(request)).IsSuccess);
            using JsonDocument first = JsonDocument.Parse("{\"content\":\"quick brown fox\",\"embedding\":[1,0,0]}");
            using JsonDocument second = JsonDocument.Parse("{\"content\":\"slow red fox\",\"embedding\":[0,1,0]}");
            // Holds the words of the phrase and the span, but in the other order.
            using JsonDocument third = JsonDocument.Parse("{\"content\":\"brown and quick hare\",\"embedding\":[0,0,1]}");
            Assert.True((await scope.Server.BulkAsync(new BulkDocumentsRequest("queries", [
                new BulkDocumentOperation(DocumentOperationKind.Index, "three", third.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "one", first.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "two", second.RootElement.Clone())], Refresh: true))).IsSuccess);

            (QueryDefinition Definition, string[] Expected)[] definitions =
            [
                (new QueryStringDefinition("quick"), ["one", "three"]),
                (new TermQueryDefinition("content", "quick"), ["one", "three"]),
                (new BooleanQueryDefinition(Must: [new TermQueryDefinition("content", "fox")]), ["one", "two"]),
                (new PhraseQueryDefinition("content", ["quick", "brown"]), ["one"]),
                (new PrefixQueryDefinition("content", "bro"), ["one", "three"]),
                (new WildcardQueryDefinition("content", "?low"), ["two"]),
                (new RegexpQueryDefinition("content", "r.d"), ["two"]),
                (new SpanNearQueryDefinition([new TermQueryDefinition("content", "quick"), new TermQueryDefinition("content", "brown")], 1, true), ["one"]),
                (new VectorQueryDefinition("embedding", [0, 1, 0], 1), ["two"])
            ];
            foreach (var (definition, expected) in definitions)
            {
                var search = await scope.Server.SearchAsync("queries", new SearchRequest(definition, IncludeDocuments: false));
                Assert.True(search.IsSuccess, search.Failure?.Message);
                Assert.Equal(expected, search.Value!.Hits.Select(static hit => hit.DocumentId).Order(StringComparer.Ordinal));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task IdempotencyReplaysEquivalentResultsAndRejectsDifferentPayloads()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"idempotent\"}");
            BulkDocumentsRequest request = new("books", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true, IdempotencyKey: "request-1");

            ServiceResult<BulkDocumentsResponse> first = await scope.Server.BulkAsync(request);
            ServiceResult<BulkDocumentsResponse> replay = await scope.Server.BulkAsync(request);
            Assert.True(first.IsSuccess);
            Assert.True(replay.IsSuccess);
            Assert.Equal(first.Value, replay.Value);

            // The replay only gives the answer again. Another request in between shows that nothing was written twice.
            using JsonDocument later = JsonDocument.Parse("{\"content\":\"later\"}");
            Assert.True((await scope.Server.BulkAsync(new BulkDocumentsRequest("books",
                [new BulkDocumentOperation(DocumentOperationKind.Index, "one", later.RootElement.Clone())], Refresh: true))).IsSuccess);
            Assert.Equal(first.Value, (await scope.Server.BulkAsync(request)).Value);
            ServiceResult<SearchResponse> kept = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "later")));
            Assert.Equal("one", Assert.Single(kept.Value!.Hits).DocumentId);

            using JsonDocument changed = JsonDocument.Parse("{\"content\":\"different\"}");
            ServiceResult<BulkDocumentsResponse> conflict = await scope.Server.BulkAsync(request with
            {
                Operations = [new BulkDocumentOperation(DocumentOperationKind.Index, "one", changed.RootElement.Clone())]
            });
            Assert.False(conflict.IsSuccess);
            Assert.Equal("idempotency_conflict", conflict.Failure!.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConcurrentIdempotentWritesExecuteOnceAndConflictsFailBeforeWriting()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        PausingAcknowledgement acknowledgement = new();
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root },
            ServerPortSet.Community with { WriteAcknowledgements = acknowledgement }, TestContext.Current.CancellationToken);
        try
        {
            Assert.True((await server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument document = JsonDocument.Parse("{\"content\":\"idempotent\"}");
            using JsonDocument changed = JsonDocument.Parse("{\"content\":\"different\"}");
            BulkDocumentsRequest request = new("books", [new BulkDocumentOperation(DocumentOperationKind.Index, "one", document.RootElement.Clone())], Refresh: true, IdempotencyKey: "request-1");
            BulkDocumentsRequest conflicting = request with { Operations = [new BulkDocumentOperation(DocumentOperationKind.Index, "two", changed.RootElement.Clone())] };

            // The first request has written and is waiting to be acknowledged when the others arrive.
            Task<ServiceResult<BulkDocumentsResponse>> first = server.BulkAsync(request).AsTask();
            await acknowledgement.Paused.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Task<ServiceResult<BulkDocumentsResponse>> identical = server.BulkAsync(request).AsTask();
            ServiceResult<BulkDocumentsResponse> conflict = await server.BulkAsync(conflicting);
            Assert.Equal("idempotency_conflict", conflict.Failure?.Code);
            Assert.False(identical.IsCompleted);

            acknowledgement.Release.SetResult();
            ServiceResult<BulkDocumentsResponse> executed = await first;
            ServiceResult<BulkDocumentsResponse> replayed = await identical;
            Assert.True(executed.IsSuccess && replayed.IsSuccess);
            Assert.Same(executed.Value, replayed.Value);
            Assert.Equal(1, acknowledgement.Calls);
            Assert.Equal("document_not_found", (await server.GetAsync("books", "two")).Failure?.Code);
        }
        finally
        {
            acknowledgement.Release.TrySetResult();
            server.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    private sealed class PausingAcknowledgement : IWriteAcknowledgementPolicy
    {
        private int _calls;

        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Calls => Volatile.Read(ref _calls);

        public async ValueTask<WriteAcknowledgement> AcknowledgeAsync(WriteCommitState state, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            Paused.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new WriteAcknowledgement(true, WriteDurability.Memory);
        }
    }

    [Fact]
    public async Task DestructiveOperationsRequireOperationSpecificConfirmation()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);

            ServiceResult<bool> missing = await scope.Server.DeleteAsync(new DeleteIndexRequest("books", string.Empty));
            Assert.False(missing.IsSuccess);
            Assert.Equal("confirmation_required", missing.Failure!.Code);
            foreach (string wrong in new[] { ConfirmationTokens.Create("delete-index", "films"), ConfirmationTokens.Create("close-index", "books") })
                Assert.Equal("confirmation_required", (await scope.Server.DeleteAsync(new DeleteIndexRequest("books", wrong))).Failure?.Code);
            Assert.Single((await scope.Server.ListAsync()).Value!);

            // The refusal carries the token that confirms this change, so the caller repeats the request with it.
            string token = missing.Failure.Details!["confirmationToken"];
            Assert.Equal(ConfirmationTokens.Create("delete-index", "books"), token);
            ServiceResult<bool> deleted = await scope.Server.DeleteAsync(new DeleteIndexRequest("books", token));
            Assert.True(deleted.IsSuccess);
            ServiceResult<IReadOnlyList<IndexSummary>> remaining = await scope.Server.ListAsync();
            Assert.Empty(remaining.Value!);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task InspectionHonoursTheConfiguredBound()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-");
        try
        {
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(new ServerCoreOptions { DataRoot = root, MaximumInspectionItems = 1 });
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            using JsonDocument first = JsonDocument.Parse("{\"content\":\"one\"}");
            using JsonDocument second = JsonDocument.Parse("{\"content\":\"two\"}");
            Assert.True((await scope.Server.BulkAsync(new BulkDocumentsRequest("books", [
                new BulkDocumentOperation(DocumentOperationKind.Index, "one", first.RootElement.Clone()),
                new BulkDocumentOperation(DocumentOperationKind.Index, "two", second.RootElement.Clone())], Refresh: true))).IsSuccess);

            ServiceResult<InspectionResponse> inspection = await scope.Server.InspectAsync("books", new InspectionRequest(InspectionResource.Documents, 1));
            Assert.True(inspection.IsSuccess);
            Assert.True(inspection.Value!.IsTruncated);
            Assert.Equal(1, inspection.Value.Data.GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task MultiTermExecutionLimitsRejectStructuredAndTextQueriesWithoutPartialResults()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-expansions-");
        try
        {
            var options = new ServerCoreOptions { DataRoot = root, MaximumWildcardExpansions = 8, MaximumRegexpExpansions = 8 };
            await using var scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest("books"))).IsSuccess);
            await WriteDocument(scope.Server, "one", string.Join(' ', Enumerable.Range(0, 2048).Select(i => $"word{i:D4}")), true);
            QueryDefinition[] definitions =
            [
                new WildcardQueryDefinition("content", "*"),
                new WildcardQueryDefinition("content", "word*"),
                new RegexpQueryDefinition("content", ".*"),
                new RegexpQueryDefinition("content", "word.*"),
                new RegexpQueryDefinition("content", ".*word.*"),
                new QueryStringDefinition("w*"),
                new QueryStringDefinition("w?rd*"),
                new QueryStringDefinition("/.*/"),
                new QueryStringDefinition("word*^=2")
            ];
            foreach (QueryDefinition definition in definitions)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var result = await scope.Server.SearchAsync("books", new SearchRequest(definition));
                    Assert.False(result.IsSuccess);
                    Assert.Null(result.Value);
                    Assert.Equal("query_too_complex", result.Failure?.Code);
                }
                var success = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "word0000")));
                Assert.True(success.IsSuccess, success.Failure?.Code);
                Assert.Equal(1, success.Value!.TotalHits);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static CreateIndexRequest CreateRequest(string name) => new(
        name,
        new IndexSchema([new IndexFieldDefinition("content", IndexFieldType.Text, true, true)], new Dictionary<string, AnalysisDefinition>()),
        new IndexTopologySettings(1, 0),
        new MutableIndexSettings(null, null, "content", null));

    private static CreateIndexRequest CreateRequest(string name, IndexTopologySettings topology) => new(
        name,
        new IndexSchema([new IndexFieldDefinition("content", IndexFieldType.Text, true, true)], new Dictionary<string, AnalysisDefinition>()),
        topology,
        new MutableIndexSettings(null, null, "content", null));

    private static async Task AssertHealthReadDrainsBeforeRegistryCloseAsync(Func<LocalServerCore, Task> inspect)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-health-read-drain-");
        LocalServerCore server = await LocalServerCore.OpenAsync(
            new ServerCoreOptions { DataRoot = root, ShutdownTimeout = TimeSpan.FromSeconds(5) });
        object entriesLock = GetPrivateField(GetPrivateField(server, "_registry"), "_entries");
        Task? inspection = null;
        Task? stopping = null;
        Monitor.Enter(entriesLock);
        try
        {
            inspection = Task.Factory.StartNew(
                () => inspect(server),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            Assert.True(SpinWait.SpinUntil(
                () => GetPrivateInt(server, "_activeOperations") > 0,
                TimeSpan.FromSeconds(5)),
                "The health/readiness registry read was not admitted as an operation.");

            stopping = Task.Factory.StartNew(
                server.Dispose,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(
                () => GetPrivateInt(server, "_draining") != 0,
                TimeSpan.FromSeconds(5)),
                "Shutdown did not close operation admission.");
            Assert.False(stopping.IsCompleted,
                "Shutdown completed while a health/readiness registry read was still admitted.");
        }
        finally
        {
            Monitor.Exit(entriesLock);
            if (inspection is not null)
                await inspection.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            if (stopping is not null)
                await stopping.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            server.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static object GetPrivateField(object instance, string fieldName) =>
        instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static int GetPrivateInt(object instance, string fieldName) =>
        (int)GetPrivateField(instance, fieldName);

    private static async Task WriteDocument(LocalServerCore server, string id, string content, bool refresh)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new { content }));
        ServiceResult<BulkDocumentsResponse> result = await server.BulkAsync(new BulkDocumentsRequest(
            "books",
            [new BulkDocumentOperation(DocumentOperationKind.Index, id, document.RootElement.Clone())],
            Refresh: refresh));
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    private sealed class ToggleCommitObserver : ILocalCommitObserver
    {
        internal bool ThrowOnCommit { get; set; }

        public ValueTask OnCommittedAsync(LocalIndexDescriptor index, LocalCommitReceipt receipt, CancellationToken cancellationToken = default) =>
            ThrowOnCommit ? throw new InvalidOperationException("commit observer failure") : ValueTask.CompletedTask;
    }

    private sealed class BlockingAuthorisation : IAuthorisationService
    {
        private TaskCompletionSource _release = NewCompletion();
        private int _blocked;

        internal TaskCompletionSource Entered { get; } = NewCompletion();

        internal void Block()
        {
            _release = NewCompletion();
            Volatile.Write(ref _blocked, 1);
        }

        internal void Release()
        {
            Volatile.Write(ref _blocked, 0);
            _release.TrySetResult();
        }

        public async ValueTask<AuthorisationDecision> AuthoriseAsync(OperationPermission permission, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _blocked) != 0)
            {
                Entered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }
            return new AuthorisationDecision(true);
        }

        private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ThrowingAuthenticationProvider : IAuthenticationProvider
    {
        public ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected authentication failure");
    }

    private sealed class BlockingAuthenticationProvider : IAuthenticationProvider
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => _release.TrySetResult();

        public async ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationRequest request, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new AuthenticationResult(CallerIdentity.Anonymous, false);
        }
    }
}
