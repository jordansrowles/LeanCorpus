using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>A scan nobody closes gives back its snapshot and its place, and does not keep the server open.</summary>
public sealed class AbandonedScanTests
{
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Closing_EndsOpenScans()
    {
        await using IndexScope scope = await OpenAsync(static _ => { });
        IScanCursor cursor = (await scope.Server.OpenScanAsync("fields", Request, Ct)).Value!;
        Assert.NotNull(await cursor.ReadNextAsync(Ct));

        await Task.Run(scope.Server.Dispose, Ct).WaitAsync(s_deadline, Ct);

        // A caller that resumes with its cursor learns from the next request that the server is stopping.
        ScanExpiredException ended = await Assert.ThrowsAsync<ScanExpiredException>(async () => await cursor.ReadNextAsync(Ct));
        Assert.Contains("stopping", ended.Message, StringComparison.Ordinal);
        await cursor.DisposeAsync();
    }

    [Fact]
    public async Task Closing_WaitsForABatchThatIsBeingRead()
    {
        await using IndexScope scope = await OpenAsync(static _ => { });
        int batches = 0;
        // Scans follow each other, so one is nearly always being read when the server closes.
        Task reading = Task.Run(async () =>
        {
            while ((await scope.Server.OpenScanAsync("fields", Request, Ct)).Value is { } cursor)
            {
                await using IScanCursor scan = cursor;
                while (await scan.ReadNextAsync(Ct) is not null)
                    Interlocked.Increment(ref batches);
            }
        }, Ct);
        while (Volatile.Read(ref batches) < 20)
            await Task.Delay(1, Ct);

        await Task.Run(scope.Server.Dispose, Ct).WaitAsync(s_deadline, Ct);

        // The reader sees the end of the scan, never a snapshot closed underneath it.
        if (await Record.ExceptionAsync(() => reading) is { } ended)
            Assert.IsType<ScanExpiredException>(ended);
    }

    [Fact]
    public async Task RunningOutOfTime_GivesBackThePlace()
    {
        await using IndexScope scope = await OpenAsync(static options =>
        {
            options.MaximumConcurrentScans = 1;
            options.MaximumScanDuration = TimeSpan.FromMilliseconds(200);
        });
        IScanCursor abandoned = (await scope.Server.OpenScanAsync("fields", Request, Ct)).Value!;

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(s_deadline);
        ServiceResult<IScanCursor> next;
        while ((next = await scope.Server.OpenScanAsync("fields", Request, deadline.Token)).Failure is { } refused)
        {
            Assert.Equal("scan_limit_reached", refused.Code);
            await Task.Delay(20, deadline.Token);
        }
        await next.Value!.DisposeAsync();
        await Assert.ThrowsAsync<ScanExpiredException>(async () => await abandoned.ReadNextAsync(Ct));
        // Closing it late must not give the place back twice.
        await abandoned.DisposeAsync();
        await using IScanCursor held = (await scope.Server.OpenScanAsync("fields", Request, Ct)).Value!;
        Assert.Equal("scan_limit_reached", (await scope.Server.OpenScanAsync("fields", Request, Ct)).Failure?.Code);
    }

    private static ScanRequest Request { get; } = new(new MatchAllQueryDefinition(), BatchSize: 1);

    private static async Task<IndexScope> OpenAsync(Action<Configuration.ServerCoreOptions> configure)
    {
        IndexScope scope = await IndexScope.OpenAsync([new("title", IndexFieldType.Text, Indexed: true, Stored: true)], configure);
        await scope.IndexAsync(("1", """{"title":"The Mousetrap"}"""), ("2", """{"title":"An Inspector Calls"}"""), ("3", """{"title":"Pygmalion"}"""));
        return scope;
    }
}
