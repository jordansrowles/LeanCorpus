using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Rowles.LeanCorpus.Tests.Shared.Diagnostics;
using Xunit;

namespace Rowles.LeanCorpus.Tests.Core.Diagnostics.Unit;

[Category(TestCategory.Unit)]
[Area(TestArea.Diagnostics)]
public sealed class TelemetryExecutionStoreTests
{
    [Fact]
    public void SummaryModeDoesNotPersistCleanPassingTest()
    {
        string directory = NewDirectory();
        try
        {
            using (var store = new TelemetryExecutionStore(directory, "summary", TelemetryStreamLimits.Default))
            {
                TelemetryTestSession session = store.StartTest("clean-test", "CleanTest");
                Assert.Null(store.FinishTest(session, TestResult.Passed, []));
            }

            string telemetryDirectory = Path.Combine(directory, "telemetry");
            Assert.Equal(["summary.json"], Directory.GetFiles(telemetryDirectory).Select(Path.GetFileName).ToArray());
            Assert.True(File.Exists(Path.Combine(telemetryDirectory, "summary.json")));
            Assert.False(File.Exists(Path.Combine(telemetryDirectory, "tests.ndjson")));
            Assert.Empty(Directory.EnumerateDirectories(telemetryDirectory, "*", SearchOption.AllDirectories));

            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(telemetryDirectory, "summary.json")));
            Assert.Equal(1, summary.RootElement.GetProperty("testsStarted").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("testsFinished").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("testsPassed").GetInt64());
            Assert.Equal(0, summary.RootElement.GetProperty("retainedTestSummaries").GetInt64());
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void SummaryModeRetainsFailedWarningAndTelemetryAnomalyTests()
    {
        string directory = NewDirectory();
        try
        {
            string? failedAttachment;
            var attachments = new List<string?>();
            using (var store = new TelemetryExecutionStore(directory, "summary", TelemetryStreamLimits.Default))
            {
                failedAttachment = store.FinishTest(store.StartTest("failed", "Failed"), TestResult.Failed, []);
                Assert.NotNull(failedAttachment);
                attachments.Add(store.FinishTest(store.StartTest("warning", "Warning"), TestResult.Passed, ["warning text"]));

                TelemetryTestSession error = store.StartTest("telemetry-error", "TelemetryError");
                error.RecordTelemetryError(new InvalidOperationException("sample telemetry error"));
                attachments.Add(store.FinishTest(error, TestResult.Passed, []));

                TelemetryTestSession swallowed = store.StartTest("swallowed", "Swallowed");
                using (Activity activity = new("operation"))
                {
                    activity.Start();
                    activity.AddEvent(new ActivityEvent("exception.swallowed"));
                    activity.Stop();
                    swallowed.RecordActivity(activity);
                }
                attachments.Add(store.FinishTest(swallowed, TestResult.Passed, []));

                TelemetryTestSession orphaned = store.StartTest("orphaned", "Orphaned");
                orphaned.MarkOrphaned();
                attachments.Add(store.FinishTest(orphaned, TestResult.Passed, []));
            }

            string telemetryDirectory = Path.Combine(directory, "telemetry");
            string[] lines = File.ReadAllLines(Path.Combine(telemetryDirectory, "tests.ndjson"));
            // Each test has its own line, which is also what is attached to it.
            Assert.Equal([failedAttachment, .. attachments], lines);
            Assert.Equal(["failed", "warning", "telemetry-error", "swallowed", "orphaned"],
                lines.Select(static line => JsonElement.Parse(line).GetProperty("testId").GetString()));
            Assert.Contains("warning text", lines[1], StringComparison.Ordinal);
            Assert.Equal(["failed"], lines.Where(static line => JsonElement.Parse(line).GetProperty("result").GetString() == "Failed")
                .Select(static line => JsonElement.Parse(line).GetProperty("testId").GetString()));
            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(telemetryDirectory, "summary.json")));
            Assert.Equal(5, summary.RootElement.GetProperty("retainedTestSummaries").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("testsFailed").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("swallowedExceptions").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("orphanedActivities").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("telemetryErrors").GetInt64());
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void FullModeWritesSharedStreamsAndDoesNotAttachCleanPassingTests()
    {
        string directory = NewDirectory();
        try
        {
            using (var store = new TelemetryExecutionStore(directory, "full", TelemetryStreamLimits.Default))
            using (var meter = new Meter("telemetry-test"))
            {
                Counter<long> counter = meter.CreateCounter<long>("test.counter");
                TelemetryTestSession session = store.StartTest("full-test", "FullTest");
                using Activity activity = new("operation");
                activity.Start();
                activity.Stop();
                session.RecordActivity(activity);
                session.RecordMeasurement(counter, 3L, ReadOnlySpan<KeyValuePair<string, object?>>.Empty);
                store.RecordRuntimeSnapshot(new { value = 42 });
                Assert.Null(store.FinishTest(session, TestResult.Passed, []));
            }

            string telemetryDirectory = Path.Combine(directory, "telemetry");
            string[] names = Directory.GetFiles(telemetryDirectory).Select(Path.GetFileName).Order().ToArray()!;
            Assert.Equal(["activities.ndjson", "metrics.ndjson", "summary.json", "tests.ndjson"], names);
            Assert.True(File.Exists(Path.Combine(directory, "runtime", "counters.ndjson")));
            Assert.Single(File.ReadAllLines(Path.Combine(telemetryDirectory, "activities.ndjson")));
            Assert.Single(File.ReadAllLines(Path.Combine(telemetryDirectory, "metrics.ndjson")));
            Assert.Single(File.ReadAllLines(Path.Combine(telemetryDirectory, "tests.ndjson")));
            JsonElement recorded = Only("activities.ndjson"), measured = Only("metrics.ndjson"), finished = Only("tests.ndjson");
            Assert.Equal(("full-test", "operation"), (recorded.GetProperty("testId").GetString(), recorded.GetProperty("operation").GetString()));
            Assert.Equal(("full-test", "test.counter", "3"),
                (measured.GetProperty("testId").GetString(), measured.GetProperty("instrument").GetString(), measured.GetProperty("value").GetString()));
            Assert.Equal(("full-test", "FullTest", "Passed"),
                (finished.GetProperty("testId").GetString(), finished.GetProperty("testName").GetString(), finished.GetProperty("result").GetString()));
            JsonElement snapshot = JsonElement.Parse(Assert.Single(File.ReadAllLines(Path.Combine(directory, "runtime", "counters.ndjson"))));
            Assert.Equal(42, snapshot.GetProperty("data").GetProperty("value").GetInt32());

            JsonElement Only(string file) => JsonElement.Parse(Assert.Single(File.ReadAllLines(Path.Combine(telemetryDirectory, file))));
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void BoundedStreamCountsDroppedRecordsAndNeverExceedsItsLimit()
    {
        string directory = NewDirectory();
        try
        {
            string path = Path.Combine(directory, "bounded.ndjson");
            using (var stream = new BoundedNdjsonStream(path, maximumBytes: 8, eager: false))
            {
                Assert.Null(stream.TryAppend("{\"x\":1}"));
                Assert.Null(stream.TryAppend("{\"x\":1}"));
                Assert.Null(stream.TryAppend("{\"x\":1}"));
                TelemetryStreamStatistics statistics = stream.Snapshot();
                Assert.Equal(1, statistics.RecordsWritten);
                Assert.Equal(2, statistics.RecordsDropped);
                Assert.Equal(8, statistics.BytesWritten);
                Assert.True(statistics.Truncated);
            }
            Assert.Equal(8, new FileInfo(path).Length);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void FullSummaryReportsStreamTruncationWithoutFailingRecording()
    {
        string directory = NewDirectory();
        try
        {
            var limits = new TelemetryStreamLimits(ActivitiesBytes: 0, MetricsBytes: 0, RuntimeBytes: 0, TestsBytes: 4096);
            using (var store = new TelemetryExecutionStore(directory, "full", limits))
            using (var meter = new Meter("telemetry-test"))
            {
                Counter<long> counter = meter.CreateCounter<long>("test.counter");
                TelemetryTestSession session = store.StartTest("bounded-test", "BoundedTest");
                using Activity activity = new("operation");
                activity.Start();
                activity.Stop();
                session.RecordActivity(activity);
                session.RecordMeasurement(counter, 1L, ReadOnlySpan<KeyValuePair<string, object?>>.Empty);
                store.RecordRuntimeSnapshot(new { value = 1 });
                Assert.Null(store.FinishTest(session, TestResult.Passed, []));
            }

            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "telemetry", "summary.json")));
            JsonElement streams = summary.RootElement.GetProperty("streams");
            foreach (string name in new[] { "activities", "metrics", "runtimeCounters" })
            {
                JsonElement stream = streams.GetProperty(name);
                Assert.True(stream.GetProperty("truncated").GetBoolean());
                Assert.True(stream.GetProperty("recordsDropped").GetInt64() > 0);
                Assert.Equal(0, stream.GetProperty("bytesWritten").GetInt64());
            }
            Assert.Equal(1, summary.RootElement.GetProperty("activities").GetInt64());
            Assert.Equal(1, summary.RootElement.GetProperty("metrics").GetInt64());
            Assert.Equal(128L * 1024 * 1024, TelemetryStreamLimits.Default.MaximumTotalBytes);
        }
        finally { DeleteDirectory(directory); }
    }

    [Fact]
    public void ConcurrentTestWritersKeepSharedNdjsonValidAndCountersAccurate()
    {
        const int testCount = 64;
        string directory = NewDirectory();
        try
        {
            using (var store = new TelemetryExecutionStore(directory, "full", TelemetryStreamLimits.Default))
            using (var meter = new Meter("telemetry-test"))
            {
                Counter<long> counter = meter.CreateCounter<long>("test.counter");
                Parallel.For(0, testCount, index =>
                {
                    TelemetryTestSession session = store.StartTest($"test-{index}", $"Test{index}");
                    using Activity activity = new("operation");
                    activity.Start();
                    activity.Stop();
                    session.RecordActivity(activity);
                    session.RecordMeasurement(counter, 1L, ReadOnlySpan<KeyValuePair<string, object?>>.Empty);
                    Assert.Null(store.FinishTest(session, TestResult.Passed, []));
                });
            }

            string telemetryDirectory = Path.Combine(directory, "telemetry");
            foreach (string file in new[] { "activities.ndjson", "metrics.ndjson", "tests.ndjson" })
            {
                string[] lines = File.ReadAllLines(Path.Combine(telemetryDirectory, file));
                Assert.Equal(testCount, lines.Length);
                Assert.Equal(Enumerable.Range(0, testCount).Select(static i => $"test-{i}").Order(StringComparer.Ordinal),
                    lines.Select(static line => JsonElement.Parse(line).GetProperty("testId").GetString()!).Order(StringComparer.Ordinal));
            }

            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(telemetryDirectory, "summary.json")));
            Assert.Equal(testCount, summary.RootElement.GetProperty("testsStarted").GetInt64());
            Assert.Equal(testCount, summary.RootElement.GetProperty("testsFinished").GetInt64());
            Assert.Equal(testCount, summary.RootElement.GetProperty("testsPassed").GetInt64());
            foreach (string none in new[] { "testsFailed", "testsSkipped", "swallowedExceptions", "orphanedActivities", "telemetryErrors" })
                Assert.Equal(0, summary.RootElement.GetProperty(none).GetInt64());
            Assert.Equal(testCount, summary.RootElement.GetProperty("activities").GetInt64());
            Assert.Equal(testCount, summary.RootElement.GetProperty("metrics").GetInt64());
            Assert.Equal(testCount, summary.RootElement.GetProperty("retainedTestSummaries").GetInt64());
        }
        finally { DeleteDirectory(directory); }
    }

    private static string NewDirectory()
    {
        string path = RepositoryTemporaryStorage.NewPath("tests", "leancorpus-telemetry-");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}
