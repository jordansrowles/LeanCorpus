using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class DocumentationRepositoryStatisticsWriterTests
{
    private const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void ProjectsOnlyAggregateMetricsWithSourceIdentityAndHistoryLimits()
    {
        var report = Report();
        var output = DocumentationRepositoryStatisticsWriter.Project(report, Commit, true);
        Assert.Equal(ExpectedMetrics, MetricsOf(output));
        Assert.Equal(Commit, output["sourceIdentity"]!["commit"]!.GetValue<string>());
        Assert.False(output["historyComplete"]!.GetValue<bool>());
        Assert.True(output["sourceIdentity"]!["dirty"]!.GetValue<bool>());
        Assert.DoesNotContain("private@example.com", output.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("/private/checkout", output.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("state")]
    [InlineData("commit")]
    [InlineData("dirty")]
    [InlineData("path")]
    [InlineData("group")]
    [InlineData("negative")]
    [InlineData("count")]
    [InlineData("history")]
    public void RejectsFailedMismatchedScopedOrIncompleteReports(string fault)
    {
        var report = Report();
        switch (fault)
        {
            case "state": report["state"] = "failed"; break;
            case "commit": report["sourceIdentity"]!["commit"] = "other"; break;
            case "dirty": report["sourceIdentity"]!["dirty"] = false; break;
            case "path": report["requestSummary"]!["path"] = "src/core/**"; break;
            case "group": report["requestSummary"]!["group"] = "code"; break;
            case "negative": report["report"]!["Git"]!["Churn"]!["TotalDeleted"] = -1L; break;
            case "count": report["report"]!["Code"]!["Dependencies"]!.AsObject().Remove("ProjectCount"); break;
            case "history": report["report"]!["Git"]!["Overview"]!.AsObject().Remove("HistoryComplete"); break;
        }
        Assert.Throws<InvalidDataException>(() => DocumentationRepositoryStatisticsWriter.Project(report, Commit, true));
    }

    [Fact]
    public void WritesPageAndJsonThenReplacesPreviousMetricsWhenSkipped()
    {
        var root = RepositoryTemporaryStorage.NewPath("devops-tests", "statistics-");
        Directory.CreateDirectory(Path.Combine(root, "about"));
        try
        {
            var page = Path.Combine(root, "about", "repository-statistics.md");
            File.WriteAllText(page, "# Statistics\n\n<!-- REPOSITORY_STATISTICS -->\n");
            var writer = new DocumentationRepositoryStatisticsWriter();
            writer.Write(root, Report(), Commit, true);
            var markdown = File.ReadAllText(page);
            Assert.Contains("| Tracked project files | 11 |", markdown, StringComparison.Ordinal);
            Assert.Contains("History is incomplete", markdown, StringComparison.Ordinal);
            Assert.Contains("Uncommitted preview", markdown, StringComparison.Ordinal);
            Assert.Contains("| Source lines added across history | 12,345 |", markdown, StringComparison.Ordinal);
            Assert.Equal(ExpectedMetrics, MetricsOf(JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(page, ".json")))!));
            // Canonical staging restores the source page on each preparation.
            File.WriteAllText(page, "# Statistics\n\n<!-- REPOSITORY_STATISTICS -->\n");
            writer.Write(root, null, Commit, false);
            Assert.Contains("were skipped", File.ReadAllText(page), StringComparison.Ordinal);
            var output = JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(page, ".json")))!;
            Assert.False(output["available"]!.GetValue<bool>());
            Assert.Null(output["metrics"]);
        }
        finally { Directory.Delete(root, true); }
    }

    private static readonly string[] ExpectedMetrics =
    [
        "projects=12", "trackedProjects=11", "csharpFiles=100", "types=120", "methods=500",
        "commits=22", "sourceLinesAdded=12345", "sourceLinesDeleted=345",
    ];

    private static IEnumerable<string> MetricsOf(JsonNode output)
        => output["metrics"]!.AsObject().Select(static metric => $"{metric.Key}={metric.Value!.GetValue<long>()}");

    private static JsonObject Report() => JsonNode.Parse($$"""
        {
          "contractVersion": 1, "command": "report", "state": "succeeded", "outcome": "Success",
          "runId": "11111111-1111-1111-1111-111111111111", "endedUtc": "2026-12-11T00:00:00Z",
          "requestSummary": { "group": "all", "path": null },
          "sourceIdentity": { "commit": "{{Commit}}", "dirty": true },
          "logRefs": ["/private/checkout"],
          "report": {
            "Git": { "Overview": { "Commits": 22, "HistoryComplete": false },
              "Churn": { "TotalAdded": 12345, "TotalDeleted": 345 },
              "Contributors": [{ "Email": "private@example.com" }] },
            "Code": { "Dependencies": { "ProjectCount": 12, "TrackedProjectCount": 11 },
              "Syntax": { "FileCount": 100, "TypeCount": 120, "MethodCount": 500 } }
          }
        }
        """)!.AsObject();
}
