using WriterSyncContext = Rowles.LeanCorpus.Index.Indexer.WriterSyncContext;
using WriterSyncPoint = Rowles.LeanCorpus.Index.Indexer.WriterSyncPoint;
using System.Collections.Concurrent;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>Regressions for commit, force merge and scan lifetimes on the Core service boundary.</summary>
[Area(TestArea.Server)]
public sealed class MaintenanceAndScanLifecycleTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FailedCommitsAreReportedAndAuditedAsStorageFailures()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-commit-failure-");
        RecordingAudit audit = new();
        try
        {
            ServerCoreOptions options = new() { DataRoot = root };
            await using LocalServerCoreScope scope = new(await LocalServerCore.OpenAsync(options, ServerPortSet.Community with { Audit = audit }, Ct));
            Assert.True((await scope.Server.CreateAsync(CreateRequest(), Ct)).IsSuccess);
            await WriteAsync(scope.Server, "one", "pending words", refresh: false);
            LocalIndexHandle handle = scope.Server.GetHandleForTesting("books")!;
            var writer = handle.Runtime.Writer;
            var registration = writer.RegisterSyncSink((in WriterSyncContext context) =>
            {
                if (context.Point == WriterSyncPoint.CommitBeforePublication)
                    throw new IOException("controlled recoverable commit failure");
            });
            try
            {
                ServiceResult<IndexMaintenanceResponse> commit = await scope.Server.CommitAsync("books", Ct);
                Assert.False(commit.IsSuccess);
                Assert.Equal("storage_error", commit.Failure?.Code);
                Assert.Equal("storage_error", audit.Last(OperationKind.CommitIndex).FailureCode);

                ServiceResult<RefreshIndexResponse> refresh = await scope.Server.RefreshAsync(new RefreshIndexRequest("books"), Ct);
                Assert.False(refresh.IsSuccess);
                Assert.Equal("storage_error", refresh.Failure?.Code);
                Assert.Equal("storage_error", audit.Last(OperationKind.RefreshIndex).FailureCode);

                ServiceResult<IndexMaintenanceResponse> merge = await scope.Server.ForceMergeAsync("books", 1, Ct);
                Assert.False(merge.IsSuccess);
                Assert.Equal("storage_error", merge.Failure?.Code);
                Assert.Equal("storage_error", audit.Last(OperationKind.ForceMergeIndex).FailureCode);

                // The write is still pending: nothing claimed it was committed.
                Assert.Equal(1, handle.Health.PendingOperations);
            }
            finally
            {
                registration.Dispose();
            }

            ServiceResult<IndexMaintenanceResponse> retried = await scope.Server.CommitAsync("books", Ct);
            Assert.True(retried.IsSuccess, retried.Failure?.Code);
            Assert.True(audit.Last(OperationKind.CommitIndex).IsSuccessful);
            Assert.Equal(0, handle.Health.PendingOperations);
            Assert.Equal(1, (await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "pending")), Ct)).Value!.TotalHits);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ForceMergePublishesTheReceiptForPendingWrites()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-merge-receipt-");
        RecordingObserver observer = new();
        try
        {
            ServerCoreOptions options = new() { DataRoot = root, CommitObserver = observer, CommitInterval = TimeSpan.FromHours(1) };
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest(), Ct)).IsSuccess);
            await WriteAsync(scope.Server, "one", "first segment", refresh: true);
            await WriteAsync(scope.Server, "two", "second segment", refresh: false);
            LocalIndexHandle handle = scope.Server.GetHandleForTesting("books")!;
            long sequence = handle.Runtime.CurrentServerSequence;
            int receiptsBefore = observer.Receipts.Count;
            Task<LocalCommitReceipt> waiter = handle.WaitUntilCommittedAsync(sequence, Ct).AsTask();
            Assert.False(waiter.IsCompleted);

            ServiceResult<IndexMaintenanceResponse> merged = await scope.Server.ForceMergeAsync("books", 1, Ct);
            Assert.True(merged.IsSuccess, merged.Failure?.Code);

            LocalCommitReceipt receipt = await waiter.WaitAsync(Bound, Ct);
            Assert.True(receipt.IsDurable);
            Assert.True(receipt.LastSequenceNumber >= sequence);
            Assert.Contains(observer.Receipts.Skip(receiptsBefore), published => published.LastSequenceNumber >= sequence);
            Assert.Equal(0, handle.Health.PendingOperations);
            Assert.Equal(2, (await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "segment")), Ct)).Value!.TotalHits);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AnOpenScanCursorDoesNotBlockSearchesWritesOrOtherScans()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-scan-admission-");
        try
        {
            ServerCoreOptions options = new() { DataRoot = root };
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest(), Ct)).IsSuccess);
            for (int i = 0; i < 5; i++)
                await WriteAsync(scope.Server, $"doc-{i}", "scanned words", refresh: i == 4);

            IScanCursor cursor = Assert.IsAssignableFrom<IScanCursor>((await scope.Server.OpenScanAsync("books", ScanAll(), Ct)).Value);
            await using (cursor)
            {
                // The cursor is open and unread, as when a stream waits on back-pressure.
                ServiceResult<SearchResponse> search = await scope.Server.SearchAsync("books", new SearchRequest(new TermQueryDefinition("content", "scanned")), Ct).AsTask().WaitAsync(Bound, Ct);
                Assert.Equal(5, search.Value!.TotalHits);
                await WriteAsync(scope.Server, "late", "scanned later", refresh: true).WaitAsync(Bound, Ct);
                ServiceResult<IScanCursor> second = await scope.Server.OpenScanAsync("books", ScanAll(), Ct).AsTask().WaitAsync(Bound, Ct);
                await using (second.Value!)
                    Assert.Equal(6, second.Value!.TotalHits);

                // The open cursor still reads its own snapshot.
                Assert.Equal(5, cursor.TotalHits);
                int read = 0;
                while (await cursor.ReadNextAsync(Ct) is { } batch)
                    read += batch.Hits.Count;
                Assert.Equal(5, read);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AScanThatFailsWhileOpeningReleasesItsSearcherLeaseAndSlot()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-scan-open-failure-");
        try
        {
            ServerCoreOptions options = new() { DataRoot = root, MaximumWildcardExpansions = 8, MaximumConcurrentScans = 1 };
            await using LocalServerCoreScope scope = await LocalServerCoreScope.OpenAsync(options);
            Assert.True((await scope.Server.CreateAsync(CreateRequest(), Ct)).IsSuccess);
            await WriteAsync(scope.Server, "one", string.Join(' ', Enumerable.Range(0, 64).Select(i => $"word{i:D4}")), refresh: true);
            LocalIndexHandle handle = scope.Server.GetHandleForTesting("books")!;

            // The wildcard translates, then exceeds its expansion limit when the cursor counts its matches.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ServiceResult<IScanCursor> failed = await scope.Server.OpenScanAsync("books", new ScanRequest(new WildcardQueryDefinition("content", "word*")), Ct);
                Assert.False(failed.IsSuccess);
                Assert.Equal("query_too_complex", failed.Failure?.Code);
                Assert.Equal(0, handle.GetLifecycleDiagnostics().Physical.ActiveSearcherLeases);
                Assert.Equal(0, handle.GetLifecycleDiagnostics().Physical.ActiveOperations);
            }

            // The single scan slot was returned.
            ServiceResult<IScanCursor> opened = await scope.Server.OpenScanAsync("books", new ScanRequest(new TermQueryDefinition("content", "word0000")), Ct);
            Assert.True(opened.IsSuccess, opened.Failure?.Code);
            await opened.Value!.DisposeAsync();
            Assert.Equal(0, handle.GetLifecycleDiagnostics().Physical.ActiveSearcherLeases);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AScanCancelledWhileItIsAuditedReleasesItsSearcherLeaseAndSlot()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-scan-audit-");
        try
        {
            ServerCoreOptions options = new() { DataRoot = root, MaximumConcurrentScans = 1 };
            BlockingScanAudit audit = new();
            await using LocalServerCoreScope scope = new(await LocalServerCore.OpenAsync(options, ServerPortSet.Community with { Audit = audit }, Ct));
            Assert.True((await scope.Server.CreateAsync(CreateRequest(), Ct)).IsSuccess);
            await WriteAsync(scope.Server, "one", "scanned words", refresh: true);
            LocalIndexHandle handle = scope.Server.GetHandleForTesting("books")!;

            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            Task<ServiceResult<IScanCursor>> scan = scope.Server.OpenScanAsync("books", ScanAll(), stop.Token).AsTask();
            await audit.Reached.Task.WaitAsync(Bound, Ct);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
            Assert.Equal(0, handle.GetLifecycleDiagnostics().Physical.ActiveSearcherLeases);

            audit.Blocks = false;
            ServiceResult<IScanCursor> next = await scope.Server.OpenScanAsync("books", ScanAll(), Ct);
            Assert.True(next.IsSuccess, next.Failure?.Code);
            await next.Value!.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static ScanRequest ScanAll() => new(new TermQueryDefinition("content", "scanned"), BatchSize: 2);

    private static CreateIndexRequest CreateRequest() => new(
        "books",
        new IndexSchema([new IndexFieldDefinition("content", IndexFieldType.Text, true, true)], new Dictionary<string, AnalysisDefinition>()),
        new IndexTopologySettings(1, 0),
        new MutableIndexSettings(null, null, "content", null));

    private static async Task WriteAsync(LocalServerCore server, string id, string content, bool refresh)
    {
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new { content }));
        ServiceResult<BulkDocumentsResponse> result = await server.BulkAsync(new BulkDocumentsRequest(
            "books",
            [new BulkDocumentOperation(DocumentOperationKind.Index, id, document.RootElement.Clone())],
            Refresh: refresh), Ct);
        Assert.True(result.IsSuccess, result.Failure?.Code);
    }

    /// <summary>Waits when a scan is recorded, as a full queue does.</summary>
    private sealed class BlockingScanAudit : IAuditPublisher
    {
        internal TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal volatile bool Blocks = true;

        public async ValueTask PublishAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (!Blocks || auditEvent.Context.Operation != OperationKind.Scan)
                return;
            Reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class RecordingAudit : IAuditPublisher
    {
        private readonly ConcurrentQueue<AuditEvent> _events = new();

        internal AuditEvent Last(OperationKind operation) => _events.Last(audit => audit.Context.Operation == operation);

        public ValueTask PublishAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            _events.Enqueue(auditEvent);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingObserver : ILocalCommitObserver
    {
        internal ConcurrentQueue<LocalCommitReceipt> Receipts { get; } = new();

        public ValueTask OnCommittedAsync(LocalIndexDescriptor index, LocalCommitReceipt receipt, CancellationToken cancellationToken = default)
        {
            Receipts.Enqueue(receipt);
            return ValueTask.CompletedTask;
        }
    }
}
