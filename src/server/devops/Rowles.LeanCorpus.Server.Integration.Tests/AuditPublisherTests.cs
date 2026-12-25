using System.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class AuditPublisherTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecordsThatCannotBeWrittenAreKeptAndWrittenOnceTheLogRecovers()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root };
            await using JsonlAuditPublisher publisher = new(options);
            await publisher.StartAsync(Ct);
            // A directory where the active file belongs makes every append fail, on every platform.
            string active = Path.Combine(root, "audit", "audit.jsonl");
            Directory.CreateDirectory(active);

            for (int i = 0; i < 3; i++)
                await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", $"attempt {i}", Ct);
            await WaitUntilAsync(() => publisher.Status is { PendingRecords: 3, LastFailure: not null });
            Assert.Equal(0, publisher.Status.LostRecords);

            Directory.Delete(active);
            await WaitUntilAsync(() => publisher.Status.PendingRecords == 0);
            Assert.True(publisher.Status.IsComplete);
            await publisher.StopAsync(Ct);
            string[] lines = await File.ReadAllLinesAsync(active, Ct);
            Assert.Equal(3, lines.Length);
            Assert.Contains("attempt 2", lines[^1], StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AFullSpoolDropsTheOldestRecordsAndCountsThem()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            LeanCorpusSecurityOptions options = new() { SystemRoot = root, MaximumPendingAuditRecords = 2 };
            await using JsonlAuditPublisher publisher = new(options);
            await publisher.StartAsync(Ct);
            Directory.CreateDirectory(Path.Combine(root, "audit", "audit.jsonl"));

            for (int i = 0; i < 5; i++)
                await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", null, Ct);
            await WaitUntilAsync(() => publisher.Status.PendingRecords + publisher.Status.LostRecords == 5);
            Assert.Equal((2L, 3L), (publisher.Status.PendingRecords, publisher.Status.LostRecords));
            Assert.False(publisher.Status.IsComplete);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WithoutTheWriterAFailedWriteIsCountedInsteadOfFailingTheCaller()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "audit-");
        try
        {
            // Never started, as in a host that does not run hosted services: records are written inline.
            LeanCorpusSecurityOptions options = new() { SystemRoot = root };
            await using JsonlAuditPublisher publisher = new(options);
            Directory.CreateDirectory(Path.Combine(root, "audit", "audit.jsonl"));

            await publisher.PublishSecurityEventAsync(OperationKind.SignIn, CallerIdentity.Anonymous, false, "invalid_credentials", null, Ct);

            Assert.Equal(1, publisher.Status.LostRecords);
            Assert.NotNull(publisher.Status.LastFailure);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < Deadline, "The audit writer did not reach the expected state in time.");
            await Task.Delay(20, Ct);
        }
    }
}
