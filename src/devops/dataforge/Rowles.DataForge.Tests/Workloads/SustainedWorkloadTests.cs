using Rowles.DataForge;
using Rowles.DataForge.Workloads;
using Rowles.LeanCorpus.Benchmark.Workloads;

namespace Rowles.DataForge.Tests.Workloads;

public sealed class SustainedWorkloadTests
{
    [Fact]
    public void Workload_engine_can_be_disposed_twice()
    {
        var request = Request("lucenenet", "ingest-throughput");
        try
        {
            var engine = new LuceneWorkloadEngine(request);
            engine.Dispose();
            Assert.Null(Record.Exception(engine.Dispose));
        }
        finally { Remove(request.IndexPath); }
    }

    [Theory]
    [InlineData("ingest-throughput")]
    [InlineData("search-readonly")]
    [InlineData("ingest-search-refresh")]
    public async Task Both_engines_complete_the_same_bounded_logical_work(string scenario)
    {
        var expected = new LeanCorpusSearchProfile()
            .Generate(new DataForgeGenerationOptions(42, 32, new Dictionary<string, string>()))
            .Select(static record => record.Id).Order(StringComparer.Ordinal).ToArray();
        var results = new List<WorkloadResult>();
        foreach (var engine in WorkloadProtocol.Engines)
        {
            var request = Request(engine, scenario);
            try
            {
                var result = await new WorkloadRunner().RunAsync(request, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal("Completed", result.Outcome);
                Assert.Equal(expected, result.VerifiedLogicalIds);
                Assert.Equal(expected, result.CommittedLogicalIds);
                Assert.Equal(request.SearchOperations, result.CompletedSearches);
                Assert.Equal(32 - result.PreloadedDocuments, result.CommittedDocuments);
                Assert.Equal(result.AdmittedDocuments, result.CommittedDocuments);
                Assert.Equal(0, result.FailedOperations);
                Assert.Equal(0, result.CancelledOperations);
                Assert.InRange(result.Counters["maxObservedQueueDepth"], 0, request.QueueCapacity);
                Assert.NotEmpty(result.Samples);
                Assert.Equal("Unqualified", result.Classification);
                results.Add(result);
            }
            finally { Remove(request.IndexPath); }
        }
        Assert.True(WorkloadProtocol.HasMatchedCompletedWork(results[0], results[1]));
        Assert.True(WorkloadProtocol.HasMatchedCompletedWork(results[0], results[1] with
        {
            Request = results[1].Request with { SourceDirty = true }
        }));
        Assert.False(WorkloadProtocol.HasMatchedCompletedWork(results[0], results[1] with { FailedOperations = 1 }));
        Assert.False(WorkloadProtocol.HasMatchedCompletedWork(results[0], results[1] with { VerifiedLogicalIds = [] }));
        Assert.False(WorkloadProtocol.HasMatchedCompletedWork(results[0], results[0]));
    }

    [Fact]
    public async Task Incorrect_search_result_fails_the_worker()
    {
        var request = Request("lucenenet", "search-readonly");
        try
        {
            var result = await new WorkloadRunner(value => new EngineWrapper(new LuceneWorkloadEngine(value), wrongSearchResult: true))
                .RunAsync(request, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("Failed", result.Outcome);
            Assert.True(result.FailedOperations > 0);
            Assert.Equal(0, result.CompletedSearches);
            Assert.Equal(31, result.CancelledOperations);
            Assert.Contains("incorrect logical ID", result.Failure, StringComparison.Ordinal);
        }
        finally { Remove(request.IndexPath); }
    }

    [Fact]
    public async Task Cancellation_retains_committed_partial_evidence_without_claiming_completion()
    {
        var request = Request("lucenenet", "ingest-throughput") with
        {
            Concurrency = 1, RefreshEveryDocuments = 4
        };
        var partial = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("dataforge"), "workload-partial-" + Guid.NewGuid().ToString("N") + ".json");
        using var cancellation = new CancellationTokenSource();
        try
        {
            var result = await new WorkloadRunner(value => new EngineWrapper(new LuceneWorkloadEngine(value),
                onAdd: count => { if (count == 9) cancellation.Cancel(); }))
                .RunAsync(request, partial, cancellation.Token);
            Assert.Equal("Cancelled", result.Outcome);
            Assert.Equal(8, result.CommittedDocuments);
            string[] first = [.. Enumerable.Range(0, 8).Select(static i => $"search-{i:D8}")];
            Assert.Equal(first, result.CommittedLogicalIds.Order(StringComparer.Ordinal));
            Assert.NotEqual(request.DocumentCount, result.VisibleDocuments);
            Assert.True(result.CancelledOperations > 0);
            Assert.Equal(24, result.CancelledOperations);
            Assert.True(File.Exists(partial));
            var checkpoint = System.Text.Json.JsonSerializer.Deserialize<WorkloadResult>(
                await File.ReadAllBytesAsync(partial, TestContext.Current.CancellationToken), WorkloadProtocol.JsonOptions)!;
            Assert.Equal("Running", checkpoint.Outcome);
            Assert.Equal(8, checkpoint.CommittedDocuments);
            Assert.Equal(first, checkpoint.CommittedLogicalIds.Order(StringComparer.Ordinal));
        }
        finally
        {
            Remove(request.IndexPath);
            File.Delete(partial);
        }
    }

    [Fact]
    public async Task Deadline_returns_timed_out_partial_evidence()
    {
        var request = Request("lucenenet", "ingest-throughput") with
        {
            Concurrency = 1, RefreshEveryDocuments = 1
        };
        var time = new MovedClock();
        try
        {
            var result = await new WorkloadRunner(value => new EngineWrapper(new LuceneWorkloadEngine(value),
                onAdd: count => { if (count == 5) time.Move(TimeSpan.FromMilliseconds(request.DurationMilliseconds)); }), time)
                .RunAsync(request, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("TimedOut", result.Outcome);
            // The time allowed for the whole run passes while the fifth document is added.
            Assert.Equal(4, result.CommittedDocuments);
            Assert.Equal(Enumerable.Range(0, result.CommittedDocuments).Select(static i => $"search-{i:D8}"), result.CommittedLogicalIds.Order(StringComparer.Ordinal));
            Assert.True(result.CancelledOperations > 0);
            Assert.Empty(result.VerifiedLogicalIds);
        }
        finally { Remove(request.IndexPath); }
    }

    [Fact]
    public async Task Existing_index_data_is_never_reused_or_deleted()
    {
        var request = Request("lucenenet", "ingest-throughput");
        try
        {
            // An index of the same engine, one file that belongs to nobody, and an empty folder in it.
            Assert.Equal("Completed", (await new WorkloadRunner().RunAsync(request, cancellationToken: TestContext.Current.CancellationToken)).Outcome);
            await File.WriteAllTextAsync(Path.Combine(request.IndexPath, "sentinel.txt"), "preserve", TestContext.Current.CancellationToken);
            Directory.CreateDirectory(Path.Combine(request.IndexPath, "empty"));
            string[] before = Contents();
            Assert.True(before.Length > 3);

            await Assert.ThrowsAsync<InvalidDataException>(() => new WorkloadRunner().RunAsync(request, cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(before, Contents());
            Assert.True(Directory.Exists(Path.Combine(request.IndexPath, "empty")));
        }
        finally { Remove(request.IndexPath); }

        string[] Contents() => [.. Directory.GetFiles(request.IndexPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(static file => $"{file} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))}")];
    }

    [Fact]
    public void Request_validation_rejects_mismatched_schema_and_budgets()
    {
        var request = Request("lucenenet", "ingest-throughput");
        WorkloadProtocol.Validate(request);
        WorkloadRequest[] refused =
        [
            request with { SchemaVersion = 0 }, request with { SchemaVersion = 2 },
            request with { Scenario = "unknown" }, request with { Engine = "unknown" }, request with { Dataset = "unknown" }, request with { DatasetVersion = 2 },
            request with { DocumentCount = 1 }, request with { DocumentCount = 100_001 },
            request with { Concurrency = 0 }, request with { Concurrency = 33 },
            request with { SearchArrivalRatePerSecond = -1 }, request with { SearchArrivalRatePerSecond = 100_001 },
            request with { QueueCapacity = 0 }, request with { QueueCapacity = 4097 },
            request with { RefreshEveryDocuments = 0 },
            request with { DurationMilliseconds = 0 }, request with { DurationMilliseconds = 3_600_001 },
            request with { MemoryBudgetMiB = 127 }, request with { MemoryBudgetMiB = 65_537 },
            request with { SearchOperations = 1 }, request with { Scenario = "search-readonly" },
            request with { Scenario = "search-readonly", SearchOperations = 1_000_001 },
            request with { Durability = "none" },
            request with { SourceCommit = "dirty" }, request with { SourceCommit = new string('g', 40) }, request with { SourceCommit = new string('a', 41) },
            request with { IndexPath = "relative" },
        ];
        Assert.All(refused, static bad => Assert.Throws<InvalidDataException>(() => WorkloadProtocol.Validate(bad)));

        WorkloadRequest[] accepted =
        [
            request with { DocumentCount = 2 }, request with { DocumentCount = 100_000 },
            request with { Concurrency = 1 }, request with { Concurrency = 32 },
            request with { QueueCapacity = 4096 }, request with { DurationMilliseconds = 1 }, request with { DurationMilliseconds = 3_600_000 },
            request with { MemoryBudgetMiB = 128 }, request with { MemoryBudgetMiB = 65_536 },
            request with { Scenario = "search-readonly", SearchOperations = 1_000_000, SearchArrivalRatePerSecond = 100_000 },
        ];
        Assert.All(accepted, WorkloadProtocol.Validate);
    }

    private static WorkloadRequest Request(string engine, string scenario) => new()
    {
        Engine = engine, Scenario = scenario, DocumentCount = 32,
        SearchOperations = scenario == "ingest-throughput" ? 0 : 32,
        SourceCommit = new string('a', 40),
        IndexPath = RepositoryTemporaryStorage.NewPath("dataforge", "workload-"),
        QueueCapacity = 1, Concurrency = 4, RefreshEveryDocuments = 8,
        MemoryBudgetMiB = 4096, DurationMilliseconds = 30_000
    };

    /// <summary>The system's clock, moved forward by the test.</summary>
    private sealed class MovedClock : TimeProvider
    {
        private long _moved;

        public void Move(TimeSpan time) => Interlocked.Add(ref _moved, (long)(time.TotalSeconds * TimestampFrequency));

        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref _moved);
    }

    private static void Remove(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class EngineWrapper(IWorkloadEngine inner, Action<int>? onAdd = null,
        bool wrongSearchResult = false) : IWorkloadEngine
    {
        private int added;
        public void Add(WorkloadDocument document)
        {
            inner.Add(document);
            onAdd?.Invoke(Interlocked.Increment(ref added));
        }
        public void Commit() => inner.Commit();
        public void Refresh() => inner.Refresh();
        public string? Find(string id) => wrongSearchResult ? "wrong" : inner.Find(id);
        public string[] ReadIds(int maximum) => inner.ReadIds(maximum);
        public int SegmentCount => inner.SegmentCount;
        public void Dispose() => inner.Dispose();
    }
}
