using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Data;

namespace Rowles.LeanCorpus.DevOps.Tests.Data;

public sealed class DataForgeQualificationEvidenceTests
{
    [Fact]
    public void MtpTestEvidenceRequiresCompletedTrxAndZeroFailures()
    {
        using var directory = new TemporaryDirectory();
        var trxPath = Path.Combine(directory.Path, "results.trx");
        File.WriteAllText(trxPath, Trx("Completed", total: 2, failed: 0));

        var passed = DataForgeQualificationEvidence.ReadMtpTestTrx(trxPath);
        File.WriteAllText(trxPath, Trx("Completed", total: 2, failed: 1));
        var failed = DataForgeQualificationEvidence.ReadMtpTestTrx(trxPath);
        var missing = DataForgeQualificationEvidence.ReadMtpTestTrx(Path.Combine(directory.Path, "missing.trx"));

        File.WriteAllText(trxPath, Trx("Aborted", total: 2, failed: 0));
        var aborted = DataForgeQualificationEvidence.ReadMtpTestTrx(trxPath);
        File.WriteAllText(trxPath, Trx("Completed", total: 0, failed: 0));
        var empty = DataForgeQualificationEvidence.ReadMtpTestTrx(trxPath);

        Assert.False(aborted.Passed);
        Assert.Contains("not Completed", aborted.Failure, StringComparison.Ordinal);
        Assert.False(empty.Passed);
        Assert.Contains("no executed tests", empty.Failure, StringComparison.Ordinal);
        Assert.Contains("records 1 failed", failed.Failure, StringComparison.Ordinal);
        Assert.True(passed.Passed, passed.Failure);
        Assert.Equal(2, passed.TotalTests);
        Assert.False(failed.Passed);
        Assert.False(missing.Passed);
        Assert.Contains("missing", missing.Failure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReferenceIdentityRequiresThePinnedImportedWikipediaV1Manifest()
    {
        using var directory = new TemporaryDirectory();
        WriteReferenceManifest(directory.Path, datasetVersion: 1);

        var identity = DataForgeQualificationEvidence.ReadReferenceIdentity(directory.Path, out var failure);

        Assert.NotNull(identity);
        Assert.Null(failure);
        Assert.Equal("leancorpus-wikipedia-en", identity.DatasetId);
        Assert.Equal(20_000, identity.RecordCount);
        WriteReferenceManifest(directory.Path, datasetVersion: 2);
        Assert.Null(DataForgeQualificationEvidence.ReadReferenceIdentity(directory.Path, out failure));
        Assert.Contains("required 20,000-record", failure, StringComparison.Ordinal);
        string path = Path.Combine(directory.Path, "manifest.json");
        WriteReferenceManifest(directory.Path, datasetVersion: 1);
        string pinned = File.ReadAllText(path);
        foreach (var (field, other) in new (string, string)[]
        {
            ("\"Imported\"", "\"Synthetic\""), ("\"leancorpus-wikipedia-en\"", "\"leancorpus-wikipedia-de\""),
            ("\"20260901\"", "\"20260801\""), ("20000", "19999"),
            ($"\"{new string('a', 64)}\"", "\"abc\""), ($"\"{new string('b', 64)}\"", "\"abc\""),
        })
        {
            string changed = pinned.Replace(field, other, StringComparison.Ordinal);
            Assert.NotEqual(pinned, changed);
            File.WriteAllText(path, changed);
            Assert.Null(DataForgeQualificationEvidence.ReadReferenceIdentity(directory.Path, out failure));
            Assert.Contains("required 20,000-record", failure, StringComparison.Ordinal);
        }

        // Unreadable values are reported too, not thrown.
        foreach (string version in new[] { "{}", "99999999999", "\"99999999999\"" })
        {
            File.WriteAllText(path, pinned.Replace("\"datasetVersion\": \"1\"", $"\"datasetVersion\": {version}", StringComparison.Ordinal));
            Assert.Null(DataForgeQualificationEvidence.ReadReferenceIdentity(directory.Path, out failure));
            Assert.Contains("identity validation failed", failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WikipediaReportMustMatchTheVerifiedReferenceIdentity()
    {
        using var directory = new TemporaryDirectory();
        var core000 = Directory.CreateDirectory(Path.Combine(directory.Path, "core", "000")).FullName;
        var core001 = Directory.CreateDirectory(Path.Combine(directory.Path, "core", "001")).FullName;
        var identity = new DataForgeWikipediaIdentity(
            "Imported", "leancorpus-wikipedia-en", 1, 20_000, 123, "a".PadRight(64, 'a'),
            "b".PadRight(64, 'b'), "20260901", "primary", "index");
        File.WriteAllText(Path.Combine(core000, "report.json"), BuildReport(identity.DatasetId));
        File.WriteAllText(Path.Combine(core001, "report.json"), BuildReport(identity.DatasetId));

        Assert.Null(DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, identity));

        File.WriteAllText(Path.Combine(core000, "report.json"), BuildReport(identity.DatasetId, schemaVersion: 4));
        Assert.Contains("schema v5 or v6 is required", DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, identity), StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(core000, "report.json"), BuildReport(identity.DatasetId));

        File.WriteAllText(Path.Combine(core001, "report.json"), BuildReport("other-dataset"));
        Assert.Contains("does not match", DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, identity), StringComparison.Ordinal);
        foreach (var different in new[]
        {
            identity with { DatasetVersion = 2 }, identity with { RecordCount = 19_999 }, identity with { ContentSha256 = new string('c', 64) },
        })
        {
            File.WriteAllText(Path.Combine(core001, "report.json"), BuildReport(identity.DatasetId));
            Assert.Null(DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, identity));
            Assert.Contains("does not match", DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, different), StringComparison.Ordinal);
        }
        foreach (var (field, other) in new[] { ("\"Imported\"", "\"Synthetic\""), ("\"dataForgeVersion\":1", "\"dataForgeVersion\":2") })
        {
            string report = BuildReport(identity.DatasetId);
            string changed = report.Replace(field, other, StringComparison.Ordinal);
            Assert.NotEqual(report, changed);
            File.WriteAllText(Path.Combine(core001, "report.json"), changed);
            Assert.Contains("does not match", DataForgeQualificationEvidence.ReadWikipediaReportError(directory.Path, identity), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CorruptSyntheticIdentityIsAQualificationFailure()
    {
        using var directory = new TemporaryDirectory();
        var dataForge = Directory.CreateDirectory(Path.Combine(directory.Path, "core", "dataforge")).FullName;
        File.WriteAllText(Path.Combine(dataForge, "identity.json"), """
            { "sourceKind": "Generated", "dataForgeVersion": 1, "profileId": "leancorpus-search", "profileVersion": 1,
              "seed": 42, "recordCount": 100, "parameters": {}, "contentSha256": "short" }
            """);

        var result = DataForgeQualificationEvidence.ReadSyntheticIdentities(directory.Path, "benchmark-run");

        Assert.Empty(result.Identities);
        Assert.Single(result.Failures);
    }

    private static void WriteReferenceManifest(string path, int datasetVersion)
    {
        File.WriteAllText(Path.Combine(path, "manifest.json"), $$"""
            {
              "sourceKind": "Imported",
              "source": { "datasetId": "leancorpus-wikipedia-en", "datasetVersion": "{{datasetVersion}}", "dumpDate": "20260901", "primarySha1": "primary", "indexSha1": "index" },
              "recordCount": 20000,
              "logicalByteCount": 123,
              "contentSha256": "{{new string('a', 64)}}",
              "artefactSha256": "{{new string('b', 64)}}"
            }
            """);
    }

    private static string BuildReport(string datasetId, int schemaVersion = 5)
        => JsonSerializer.Serialize(new
        {
            schemaVersion,
            provenance = new
            {
                datasets = new[]
                {
                    new { sourceKind = "Imported", dataForgeVersion = 1, datasetId, datasetVersion = 1, recordCount = 20_000, contentSha256 = new string('a', 64) }
                }
            }
        });

    private static string Trx(string outcome, int total, int failed)
        => $"""<TestRun><ResultSummary outcome="{outcome}"><Counters total="{total}" executed="{total}" passed="{total - failed}" failed="{failed}" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" /></ResultSummary></TestRun>""";

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = RepositoryTemporaryStorage.NewPath("devops-tests", "LeanCorpus DataForge qualification ");
            Directory.CreateDirectory(Path);
        }
        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
