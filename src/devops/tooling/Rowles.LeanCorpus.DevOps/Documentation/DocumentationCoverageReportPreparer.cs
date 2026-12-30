using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Documentation;

internal sealed record DocumentationCoverageResult(string? SourceRunId, int CoverageFileCount, string? ReportDirectory);

internal sealed class DocumentationCoverageReportPreparer(IProcessRunner processRunner)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>
    /// Gets the suites collected by <c>coverage --suite all</c>, using the same resolver so that
    /// explicit-only suites are not required from a complete run.
    /// </summary>
    internal static string[] GetRequiredSuites(IReadOnlyDictionary<string, TestSuiteConfiguration> suites, string framework)
        => new TestTargetResolver(suites).Resolve(new TestTargetRequest
            {
                Suites = ["all"],
                Framework = framework,
                FrameworkExplicit = true,
                CollectCoverage = true
            })
            .Select(target => target.Suite).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public async Task<DocumentationCoverageResult> PrepareAsync(
        string repositoryRoot,
        string? sourceCommit,
        bool sourceDirty,
        string outputDirectory,
        string runDirectory,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? requiredSuites = null,
        string framework = "net10.0",
        Guid? previewRunId = null)
    {
        var repoRoot = Path.GetFullPath(repositoryRoot);
        var outputRoot = Path.GetFullPath(outputDirectory);
        EnsureOwnedDirectory(repoRoot, outputRoot);
        ResetDirectory(outputRoot);
        var runsRoot = Path.Combine(repoRoot, "artifacts", "coverage", "runs");
        requiredSuites ??= ["core", "sourcegen"];
        var selected = previewRunId is { } retainedId
            ? ReadRun(runsRoot, retainedId, allowDirty: true)
            : sourceDirty || string.IsNullOrWhiteSpace(sourceCommit)
                ? null : FindLatestSuccessfulRun(runsRoot, sourceCommit, framework, requiredSuites);
        if (previewRunId is not null && (selected is null ||
            Input(selected.Manifest, "framework") != framework || Input(selected.Manifest, "suite") != "all" ||
            Input(selected.Manifest, "technique").Length != 0 || Input(selected.Manifest, "includePerformance") != "false" ||
            Input(selected.Manifest, "filter") != "Coverage!=Skip" ||
            !Input(selected.Manifest, "suites").Split(',').Order(StringComparer.Ordinal).SequenceEqual(requiredSuites.Order(StringComparer.Ordinal))))
            throw new InvalidDataException("The selected preview coverage run is not a successful complete collection for the required framework and suites.");
        var reports = new List<CoverageReport>();
        if (selected is not null)
        {
            reports.Add(new CoverageReport("Complete report", "complete", selected));
            foreach (var technique in Input(selected.Manifest, "techniques").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!technique.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetter(technique[0]) ||
                    !Guid.TryParse(Input(selected.Manifest, $"technique.{technique}"), out var id))
                    throw new InvalidDataException("Coverage technique evidence has an invalid identity.");
                var child = ReadRun(runsRoot, id, allowDirty: previewRunId is not null);
                if (child is null || child.Manifest.ParentRunId != selected.Manifest.RunId ||
                    child.Manifest.SourceCommit != selected.Manifest.SourceCommit ||
                    child.Manifest.SourceDirty != selected.Manifest.SourceDirty ||
                    Input(child.Manifest, "framework") != framework || Input(child.Manifest, "technique") != technique ||
                    Input(child.Manifest, "includePerformance") != Input(selected.Manifest, "includePerformance") ||
                    Input(child.Manifest, "filter") != TestFilterBuilder.Build(techniques: [technique], filter: "Coverage!=Skip") ||
                    !Input(child.Manifest, "suites").Split(',').All(suite => requiredSuites.Contains(suite, StringComparer.Ordinal)))
                    throw new InvalidDataException($"{technique} coverage evidence is missing, incomplete or does not match the complete report.");
                reports.Add(new CoverageReport(technique, $"techniques/{technique}", child));
            }
        }

        var fileCount = 0;
        var metrics = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var report in reports)
        {
            var destination = Path.Combine(outputRoot, report.RelativeDirectory.Replace('/', Path.DirectorySeparatorChar));
            var files = SharedSourceCoverage.Attribute(report.Run.Files,
                Path.Combine(runDirectory, $"coverage-{report.Title.Replace(' ', '-')}"));
            var result = await processRunner.RunAsync(new ProcessRequest
            {
                ExecutablePath = "dotnet",
                Arguments = ["tool", "run", "reportgenerator", "--",
                    $"-reports:{string.Join(';', files)}", $"-targetdir:{destination}",
                    "-reporttypes:Html;JsonSummary", $"-title:LeanCorpus Coverage - {report.Title}",
                    $"-sourcedirs:{repoRoot}", "-assemblyfilters:+Rowles.*;+leancorpus-cli", "-filefilters:-**/obj/**/*.cs"],
                WorkingDirectory = repoRoot,
                StandardOutputLogPath = Path.Combine(runDirectory, $"reportgenerator-{report.Title.Replace(' ', '-')}.stdout.log"),
                StandardErrorLogPath = Path.Combine(runDirectory, $"reportgenerator-{report.Title.Replace(' ', '-')}.stderr.log"),
                Timeout = TimeSpan.FromMinutes(20)
            }, cancellationToken).ConfigureAwait(false);
            if (result.Outcome != OutcomeKind.Success || !File.Exists(Path.Combine(destination, "index.html")))
                throw new InvalidDataException($"ReportGenerator did not produce the {report.Title} coverage report: {result.Failure}");
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(destination, "Summary.json"), cancellationToken).ConfigureAwait(false));
            metrics[report.RelativeDirectory] = json.RootElement.GetProperty("summary").Clone();
            fileCount += report.Run.Files.Length;
        }

        foreach (var path in new[] { "complete", "techniques/PropertyBased", "techniques/StateMachine", "techniques/Metamorphic" })
        {
            if (metrics.ContainsKey(path)) continue;
            var destination = Path.Combine(outputRoot, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(destination);
            var indexLink = Path.GetRelativePath(destination, Path.Combine(outputRoot, "index.html")).Replace('\\', '/');
            await File.WriteAllTextAsync(Path.Combine(destination, "index.html"),
                "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                "<title>Coverage unavailable</title></head><body><h1>Coverage unavailable</h1>" +
                "<p>This build has no eligible evidence for the selected report.</p>" +
                $"<p><a href=\"{indexLink}\">Coverage report availability and scope</a></p></body></html>", cancellationToken).ConfigureAwait(false);
        }

        var summary = new
        {
            schemaVersion = 1, status = selected is null ? "unavailable" : "available",
            sourceCommit = selected?.Manifest.SourceCommit ?? sourceCommit,
            sourceDirty = selected?.Manifest.SourceDirty ?? sourceDirty,
            preview = previewRunId is not null, framework, suites = requiredSuites,
            reports = reports.Select(report => new
            {
                report.Title, path = report.RelativeDirectory + "/index.html",
                sourceRunId = report.Run.Manifest.RunId, completedUtc = report.Run.Manifest.CompletedUtc,
                suites = Input(report.Run.Manifest, "suites").Split(','),
                filter = Input(report.Run.Manifest, "filter"),
                metrics = metrics[report.RelativeDirectory],
                jsonPath = report.RelativeDirectory + "/Summary.json"
            }).ToArray()
        };
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }), cancellationToken).ConfigureAwait(false);
        var badges = Path.Combine(outputRoot, "badges");
        Directory.CreateDirectory(badges);
        foreach (var (key, path) in new[] { ("complete", "complete"), ("Metamorphic", "techniques/Metamorphic"),
            ("PropertyBased", "techniques/PropertyBased"), ("StateMachine", "techniques/StateMachine") })
        {
            foreach (var (kind, property) in new[] { ("lines", "linecoverage"), ("branches", "branchcoverage") })
            {
                var available = metrics.TryGetValue(path, out var values) && values.TryGetProperty(property, out var percentage) &&
                    percentage.ValueKind == JsonValueKind.Number;
                var message = available
                    ? values.GetProperty(property).GetDecimal().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%"
                    : "unavailable";
                var badge = new
                {
                    schemaVersion = 1,
                    label = $"{key} {kind}" + (previewRunId is null ? string.Empty : " (preview)"),
                    message, color = available ? "3F3F5B" : "lightgrey", isError = !available
                };
                await File.WriteAllTextAsync(Path.Combine(badges, $"{key}-{kind}.json"),
                    JsonSerializer.Serialize(badge, JsonOptions), cancellationToken).ConfigureAwait(false);
                var labelWidth = badge.label.Length * 7 + 12;
                var valueWidth = message.Length * 7 + 12;
                var width = labelWidth + valueWidth;
                var label = WebUtility.HtmlEncode(badge.label);
                var value = WebUtility.HtmlEncode(message);
                var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"20\" viewBox=\"0 0 {width} 20\" role=\"img\" aria-label=\"{label}: {value}\">" +
                    $"<title>{label}: {value}</title><rect width=\"{width}\" height=\"20\" fill=\"#555\"/>" +
                    $"<rect x=\"{labelWidth}\" width=\"{valueWidth}\" height=\"20\" fill=\"{(available ? "#3F3F5B" : "#777")}\"/>" +
                    "<g fill=\"#fff\" text-anchor=\"middle\" font-family=\"Verdana,DejaVu Sans,sans-serif\" font-size=\"11\">" +
                    $"<text x=\"{(labelWidth / 2m).ToString(System.Globalization.CultureInfo.InvariantCulture)}\" y=\"14\">{label}</text><text x=\"{(labelWidth + valueWidth / 2m).ToString(System.Globalization.CultureInfo.InvariantCulture)}\" y=\"14\">{value}</text></g></svg>";
                await File.WriteAllTextAsync(Path.Combine(badges, $"{key}-{kind}.svg"), svg, cancellationToken).ConfigureAwait(false);
                var compactMessage = message + (previewRunId is null || !available ? string.Empty : "*");
                var compactWidth = compactMessage.Length * 8 + 16;
                var compactSvg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{compactWidth}\" height=\"26\" viewBox=\"0 0 {compactWidth} 26\" role=\"img\" aria-label=\"{label}: {value}\">" +
                    $"<title>{label}: {value}</title><rect width=\"{compactWidth}\" height=\"26\" rx=\"5\" fill=\"{(available ? "#3F3F5B" : "#777")}\"/>" +
                    $"<text x=\"{compactWidth / 2}\" y=\"17\" fill=\"#fff\" text-anchor=\"middle\" font-family=\"Verdana,DejaVu Sans,sans-serif\" font-size=\"12\">{WebUtility.HtmlEncode(compactMessage)}</text></svg>";
                await File.WriteAllTextAsync(Path.Combine(badges, $"{key}-{kind}-value.svg"), compactSvg, cancellationToken).ConfigureAwait(false);
            }
        }
        var entries = string.Join("", reports.Select(report =>
            $"<li><a href=\"{report.RelativeDirectory}/index.html\">{WebUtility.HtmlEncode(report.Title)}</a>" +
            $"<p>Suites: {WebUtility.HtmlEncode(Input(report.Run.Manifest, "suites"))}. Filter: <code>{WebUtility.HtmlEncode(Input(report.Run.Manifest, "filter"))}</code>. " +
            $"Source run: <code>{report.Run.Manifest.RunId}</code>. <a href=\"{report.RelativeDirectory}/Summary.json\">Coverage JSON</a>.</p></li>"));
        var previewNotice = previewRunId is null ? string.Empty :
            "<p><strong>Preview evidence from a selected retained run.</strong> This is not a clean CI coverage result for the current site build. " +
            $"Collected with uncommitted source changes: {selected!.Manifest.SourceDirty}. Completed: {selected.Manifest.CompletedUtc:O}.</p>";
        var html = $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>LeanCorpus coverage reports</title><style>body{font:1rem/1.6 system-ui,sans-serif;max-width:65rem;margin:3rem auto;padding:0 1rem}li{margin:1.5rem 0}code{overflow-wrap:anywhere}a{color:#3f3f5b}</style></head>
            <body><a href="../index.html">LeanCorpus documentation</a><h1>Coverage reports</h1>
            {{previewNotice}}
            <p>Framework: <strong>{{WebUtility.HtmlEncode(framework)}}</strong>. Coverage-enabled suites: <strong>{{WebUtility.HtmlEncode(string.Join(", ", requiredSuites))}}</strong>.</p>
            <p>The complete report includes every eligible test in those suites, except tests marked Coverage=Skip and explicit tests. It is not whole-repository coverage.</p>
            <p>Technique reports measure code reached by tagged tests. Tags can overlap, so their percentages are not additive and do not measure assertion quality.</p>
            {{(selected is null ? "<p>Coverage is unavailable for this build. No successful, clean, complete coverage run matches this source revision and framework.</p>" : $"<p>Source revision: <code>{WebUtility.HtmlEncode(selected.Manifest.SourceCommit)}</code>.</p><ul>{entries}</ul>")}}
            <p><a href="summary.json">Coverage metrics and provenance (JSON)</a></p></body></html>
            """;
        await File.WriteAllTextAsync(Path.Combine(outputRoot, "index.html"), html, cancellationToken).ConfigureAwait(false);
        return new DocumentationCoverageResult(selected?.Manifest.RunId.ToString("D"), fileCount, selected is null ? null : outputRoot);
    }

    private static CoverageRun? FindLatestSuccessfulRun(string root, string commit, string framework, IReadOnlyList<string> suites)
    {
        if (!Directory.Exists(root)) return null;
        return Directory.EnumerateDirectories(root)
            .Select(path => Guid.TryParse(Path.GetFileName(path), out var id) ? ReadRun(root, id) : null)
            .Where(run => run is not null && run.Manifest.SourceCommit == commit &&
                Input(run.Manifest, "framework") == framework && Input(run.Manifest, "suite") == "all" &&
                Input(run.Manifest, "technique").Length == 0 && Input(run.Manifest, "includePerformance") == "false" &&
                Input(run.Manifest, "filter") == "Coverage!=Skip" &&
                Input(run.Manifest, "suites").Split(',').Order(StringComparer.Ordinal).SequenceEqual(suites.Order(StringComparer.Ordinal)))
            .OrderByDescending(run => run!.Manifest.CompletedUtc).FirstOrDefault();
    }

    private static CoverageRun? ReadRun(string root, Guid id, bool allowDirty = false)
    {
        try
        {
            var directory = Path.Combine(root, id.ToString("D"));
            var manifest = JsonSerializer.Deserialize<RunManifest>(File.ReadAllText(Path.Combine(directory, "run.json")), JsonOptions);
            if (manifest is null || manifest.SchemaVersion != RunManifest.CurrentSchemaVersion || manifest.RunId != id ||
                manifest.Inputs is null || manifest.ChildExitCodes is null || manifest.Command != "coverage" || manifest.State != RunState.Succeeded || (!allowDirty && manifest.SourceDirty) ||
                manifest.CompletedUtc is null || manifest.ChildExitCodes.Any(code => code != 0)) return null;
            var raw = Path.Combine(directory, "raw");
            var files = Directory.Exists(raw) ? Directory.GetFiles(raw, "*.coverage.cobertura.*.xml", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).ToArray() : [];
            return files.Length < Math.Max(1, Input(manifest, "suites").Split(',', StringSplitOptions.RemoveEmptyEntries).Length)
                ? null : new CoverageRun(manifest, files);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private static string Input(RunManifest manifest, string key)
        => manifest.Inputs.TryGetValue(key, out var value) ? value : string.Empty;

    private static void EnsureOwnedDirectory(string repositoryRoot, string outputDirectory)
    {
        var artifactRoot = Path.GetFullPath(Path.Combine(repositoryRoot, "artifacts"));
        var output = Path.GetFullPath(outputDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!output.StartsWith(Path.TrimEndingDirectorySeparator(artifactRoot) + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidDataException($"Documentation coverage output must remain inside the repository artefact tree: {output}");
        }
    }

    private static void ResetDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException($"Documentation coverage refuses to reset a linked directory: {path}");
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException($"Documentation coverage refuses to remove a linked path: {entry}");
                }
                if ((attributes & FileAttributes.Directory) != 0) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private sealed record CoverageRun(RunManifest Manifest, string[] Files);
    private sealed record CoverageReport(string Title, string RelativeDirectory, CoverageRun Run);
}
