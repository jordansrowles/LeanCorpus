using System.Collections.Concurrent;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Core.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>A caller learns that something failed, and the server's log learns why.</summary>
public sealed class FailureDiagnosticsTests
{
    private const string Secret = "/srv/secret/indices/books";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string> Causes => new()
    {
        { "io", "storage_error", "storage operation failed" },
        { "full", "storage_error", "storage is full" },
        { "access", "storage_error", "may not read or write" },
        { "data", "storage_error", "cannot read" },
        { "other", "operation_failed", "failed unexpectedly" },
    };

    [Theory]
    [MemberData(nameof(Causes))]
    public async Task FailedOperation_ReportsTheCauseOnlyToTheLog(string cause, string code, string message)
    {
        Exception exception = cause switch
        {
            "io" => new IOException(Secret),
            "full" => new IOException(Secret, OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
            "access" => new UnauthorizedAccessException(Secret),
            "data" => new InvalidDataException(Secret),
            _ => new InvalidOperationException(Secret),
        };
        await using IndexScope scope = await IndexScope.OpenAsync([new("title", IndexFieldType.Text, Indexed: true, Stored: true)]);
        ConcurrentQueue<ServerFault> faults = new();
        scope.Server.Faulted += faults.Enqueue;
        scope.Server.Faulted += static _ => throw new InvalidOperationException("A handler that fails changes nothing.");
        OperationContext context = new("request-of-the-test", OperationKind.ManageOperations, CallerIdentity.Anonymous, DateTimeOffset.UtcNow);

        OperationStatus started = await scope.Server.OperationsForTesting.StartAsync(OperationType.Backup, "books", ["index:books"], context, (_, _) => throw exception);
        OperationStatus ended = started;
        await foreach (OperationStatus status in scope.Server.OperationsForTesting.Watch(started.OperationId, Ct)!)
            ended = status;

        Assert.Equal((OperationState.Failed, code), (ended.State, ended.Failure!.Code));
        Assert.Contains(message, ended.Failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", ended.Failure.Message, StringComparison.OrdinalIgnoreCase);
        ServerFault fault = Assert.Single(faults);
        Assert.Equal(("request-of-the-test", started.OperationId, OperationKind.ManageOperations), (fault.RequestId, fault.OperationId, fault.Operation));
        Assert.Same(exception, fault.Exception);
    }
}
