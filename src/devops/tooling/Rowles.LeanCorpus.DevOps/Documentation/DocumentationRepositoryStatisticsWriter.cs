using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rowles.LeanCorpus.DevOps.Documentation;

internal sealed class DocumentationRepositoryStatisticsWriter
{
    private const string Marker = "<!-- REPOSITORY_STATISTICS -->";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public void Write(string contentDirectory, JsonObject? report, string sourceCommit, bool sourceDirty)
    {
        var page = Path.Combine(contentDirectory, "about", "repository-statistics.md");
        var source = File.ReadAllText(page);
        if (!source.Contains(Marker, StringComparison.Ordinal))
            throw new InvalidDataException("The repository statistics page has no generation marker.");
        var document = Project(report, sourceCommit, sourceDirty);
        File.WriteAllText(Path.ChangeExtension(page, ".json"), document.ToJsonString(JsonOptions));
        var body = document["available"]!.GetValue<bool>() ? Render(document) :
            "Repository statistics were skipped for this build. No earlier statistics are retained.\n";
        File.WriteAllText(page, source.Replace(Marker, body, StringComparison.Ordinal));
    }

    internal static JsonObject Project(JsonObject? report, string sourceCommit, bool sourceDirty)
    {
        var output = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["available"] = report is not null,
            ["sourceIdentity"] = new JsonObject { ["commit"] = sourceCommit, ["dirty"] = sourceDirty }
        };
        if (report is null) return output;
        if (report["contractVersion"]?.GetValue<int>() != 1 || report["command"]?.GetValue<string>() != "report" ||
            report["state"]?.GetValue<string>() != "succeeded" || report["outcome"]?.GetValue<string>() != "Success" ||
            report["requestSummary"]?["group"]?.GetValue<string>() != "all" || report["requestSummary"]?["path"] is not null ||
            report["sourceIdentity"]?["commit"]?.GetValue<string>() != sourceCommit ||
            report["sourceIdentity"]?["dirty"]?.GetValue<bool>() != sourceDirty ||
            !Guid.TryParse(report["runId"]?.GetValue<string>(), out var runId))
            throw new InvalidDataException("Repository statistics require a successful unfiltered report from the current source revision.");
        var git = report["report"]?["Git"] ?? throw new InvalidDataException("The repository report has no Git metrics.");
        var code = report["report"]?["Code"] ?? throw new InvalidDataException("The repository report has no code metrics.");
        output["reportRunId"] = runId.ToString("D");
        output["generatedUtc"] = report["endedUtc"]?.DeepClone() ?? throw new InvalidDataException("The repository report has no completion time.");
        output["historyComplete"] = git["Overview"]?["HistoryComplete"]?.GetValue<bool>() ??
            throw new InvalidDataException("The repository report has no history completeness indicator.");
        output["scope"] = "Project and syntax counts cover the current tracked checkout; churn covers src/ over the available Git history.";
        output["metrics"] = new JsonObject
        {
            ["projects"] = Count(code["Dependencies"], "ProjectCount"),
            ["trackedProjects"] = Count(code["Dependencies"], "TrackedProjectCount"),
            ["csharpFiles"] = Count(code["Syntax"], "FileCount"),
            ["types"] = Count(code["Syntax"], "TypeCount"),
            ["methods"] = Count(code["Syntax"], "MethodCount"),
            ["commits"] = Count(git["Overview"], "Commits"),
            ["sourceLinesAdded"] = Count(git["Churn"], "TotalAdded"),
            ["sourceLinesDeleted"] = Count(git["Churn"], "TotalDeleted")
        };
        return output;
    }

    private static long Count(JsonNode? section, string name)
    {
        var count = section?[name]?.GetValue<long>() ?? throw new InvalidDataException($"The repository report has no {name} metric.");
        if (count < 0) throw new InvalidDataException($"The repository report has a negative {name} metric.");
        return count;
    }

    private static string Render(JsonObject document)
    {
        var metrics = document["metrics"]!;
        var rows = new (string Label, string Key)[]
        {
            ("Evaluated projects (solution and tracked projects)", "projects"), ("Tracked project files", "trackedProjects"),
            ("Tracked C# files", "csharpFiles"), ("Type declarations", "types"), ("Method declarations", "methods"),
            ("Commits in available history", "commits"), ("Source lines added across history", "sourceLinesAdded"),
            ("Source lines deleted across history", "sourceLinesDeleted")
        };
        var table = "| Metric | Count |\n| --- | ---: |\n" + string.Join('\n', rows.Select(row =>
            $"| {row.Label} | {metrics[row.Key]!.GetValue<long>().ToString("N0", CultureInfo.InvariantCulture)} |"));
        var commit = document["sourceIdentity"]!["commit"]!.GetValue<string>();
        var preview = document["sourceIdentity"]!["dirty"]!.GetValue<bool>() ? " **Uncommitted preview.**" : "";
        var history = document["historyComplete"]!.GetValue<bool>()
            ? "The checkout has complete Git history."
            : "**History is incomplete because this checkout is shallow.** Commit and churn totals cover only the available history.";
        return $"{table}\n\n{history}\n\nSource revision: `{commit}`.{preview}\n\n" +
            $"Report run: `{document["reportRunId"]!.GetValue<string>()}`. Generated: {document["generatedUtc"]!.GetValue<string>()}.\n";
    }
}
