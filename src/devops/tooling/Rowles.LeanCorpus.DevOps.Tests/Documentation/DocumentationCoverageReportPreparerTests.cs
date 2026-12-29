using System.Text.Json;
using System.Text.Json.Serialization;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Documentation;

public sealed class DocumentationCoverageReportPreparerTests
{
    private const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task CompleteAndTechniqueReportsKeepTheirOwnInputsAndPublicProvenance()
    {
        using var fixture = new Fixture();
        var complete = fixture.WriteRun();
        var child = fixture.WriteRun(parent: complete.RunId, technique: "PropertyBased", suites: "core");
        fixture.Save(complete with { Inputs = new Dictionary<string, string>(complete.Inputs)
        {
            ["techniques"] = "PropertyBased", ["technique.PropertyBased"] = child.RunId.ToString("D")
        } });
        var result = await fixture.Prepare();
        Assert.Equal(complete.RunId.ToString("D"), result.SourceRunId);
        Assert.Equal(3, result.CoverageFileCount);
        Assert.Equal(2, fixture.Process.Requests.Count);
        Assert.Contains("/complete", fixture.Process.Requests[0].Arguments.Single(arg => arg.StartsWith("-targetdir:", StringComparison.Ordinal)).Replace('\\', '/'), StringComparison.Ordinal);
        Assert.DoesNotContain(child.RunId.ToString("D"), fixture.Process.Requests[0].Arguments.Single(arg => arg.StartsWith("-reports:", StringComparison.Ordinal)), StringComparison.Ordinal);
        var summary = await File.ReadAllTextAsync(Path.Combine(fixture.Output, "summary.json"), TestContext.Current.CancellationToken);
        Assert.Contains(child.RunId.ToString("D"), summary, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Root, summary, StringComparison.Ordinal);
        using var data = JsonDocument.Parse(summary);
        Assert.Equal(82.4m, data.RootElement.GetProperty("reports")[0].GetProperty("metrics").GetProperty("linecoverage").GetDecimal());
        using var badge = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "badges", "complete-lines.json"), TestContext.Current.CancellationToken));
        Assert.Equal("82.4%", badge.RootElement.GetProperty("message").GetString());
        Assert.False(badge.RootElement.GetProperty("isError").GetBoolean());
        var svg = System.Xml.Linq.XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "badges", "complete-lines.svg"), TestContext.Current.CancellationToken));
        Assert.Equal("complete lines: 82.4%", svg.Root!.Attribute("aria-label")!.Value);
        Assert.Contains("Technique reports", await File.ReadAllTextAsync(Path.Combine(fixture.Output, "index.html"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        string[] InputsOf(int request) => fixture.Process.Requests[request].Arguments
            .Single(static arg => arg.StartsWith("-reports:", StringComparison.Ordinal))["-reports:".Length..].Split(';');
        Assert.Equal(2, InputsOf(0).Length);
        Assert.All(InputsOf(0), file => Assert.Contains(complete.RunId.ToString("D"), file, StringComparison.Ordinal));
        Assert.Contains(child.RunId.ToString("D"), Assert.Single(InputsOf(1)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisteredExplicitOnlyCoverageSuitesDoNotRejectTheCompleteRun()
    {
        var checkout = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        var suites = new ConfigurationLoader(checkout.RepositoryRoot).Load().TestSuites;
        Assert.Contains(suites, pair => pair.Value is { Coverage: true, IncludeInAll: false });
        var collected = suites.Where(pair => pair.Value.Coverage && pair.Value.IncludeInAll != false)
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();

        var required = DocumentationCoverageReportPreparer.GetRequiredSuites(suites, "net10.0");

        Assert.Equal(collected, required);
        using var fixture = new Fixture();
        var complete = fixture.WriteRun(suites: string.Join(',', collected));
        Assert.Equal(complete.RunId.ToString("D"), (await fixture.Prepare(requiredSuites: required)).SourceRunId);
    }

    [Fact]
    public async Task ANewerPartialRunCannotReplaceTheCompleteRun()
    {
        using var fixture = new Fixture();
        var complete = fixture.WriteRun();
        fixture.WriteRun(suites: "core", suite: "core");
        Assert.Equal(complete.RunId.ToString("D"), (await fixture.Prepare()).SourceRunId);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("dirty")]
    [InlineData("framework")]
    [InlineData("commit")]
    [InlineData("filter")]
    [InlineData("scope")]
    [InlineData("exit")]
    public async Task IneligibleEvidenceProducesUnavailableInsteadOfAPercentage(string reason)
    {
        using var fixture = new Fixture();
        var run = fixture.WriteRun();
        var inputs = new Dictionary<string, string>(run.Inputs);
        run = reason switch
        {
            "failed" => run with { State = RunState.Failed },
            "dirty" => run with { SourceDirty = true },
            "commit" => run with { SourceCommit = new string('b', 40) },
            "exit" => run with { ChildExitCodes = [1] },
            _ => run
        };
        if (reason == "framework") inputs["framework"] = "net11.0";
        if (reason == "filter") inputs["filter"] = "Technique=PropertyBased";
        if (reason == "scope") inputs["suites"] = "sourcegen";
        fixture.Save(run with { Inputs = inputs });
        Assert.Null((await fixture.Prepare()).SourceRunId);
        Assert.Empty(fixture.Process.Requests);
        Assert.Contains("unavailable", await File.ReadAllTextAsync(Path.Combine(fixture.Output, "summary.json"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        using var badge = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "badges", "complete-lines.json"), TestContext.Current.CancellationToken));
        Assert.Equal("unavailable", badge.RootElement.GetProperty("message").GetString());
        Assert.True(badge.RootElement.GetProperty("isError").GetBoolean());
        string page = await File.ReadAllTextAsync(Path.Combine(fixture.Output, "complete", "index.html"), TestContext.Current.CancellationToken);
        Assert.Contains("Coverage unavailable", page, StringComparison.Ordinal);
        Assert.DoesNotContain("82.4", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingTechniqueEvidenceFailsInsteadOfPublishingAPartialCollection()
    {
        using var fixture = new Fixture();
        var run = fixture.WriteRun();
        fixture.Save(run with { Inputs = new Dictionary<string, string>(run.Inputs)
        {
            ["techniques"] = "StateMachine", ["technique.StateMachine"] = Guid.NewGuid().ToString("D")
        } });
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Prepare());
        Assert.StartsWith("StateMachine coverage evidence is missing", exception.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Process.Requests);
        Assert.False(Directory.Exists(fixture.Output) && Directory.EnumerateFiles(fixture.Output, "*", SearchOption.AllDirectories).Any());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirtyOrUnidentifiedBuildRemovesPreviousReports(bool dirty)
    {
        using var fixture = new Fixture();
        fixture.WriteRun();
        Assert.NotNull((await fixture.Prepare()).SourceRunId);
        Assert.Null((await fixture.Prepare(dirty, commit: dirty ? Commit : null)).SourceRunId);
        Assert.False(File.Exists(Path.Combine(fixture.Output, "complete", "Summary.json")));
        foreach (var report in new[] { "complete", "techniques/PropertyBased", "techniques/StateMachine", "techniques/Metamorphic" })
            Assert.Contains("Coverage unavailable", await File.ReadAllTextAsync(Path.Combine(fixture.Output, report, "index.html"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        using var badge = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "badges", "complete-lines.json"), TestContext.Current.CancellationToken));
        Assert.Equal("unavailable", badge.RootElement.GetProperty("message").GetString());
        Assert.True(badge.RootElement.GetProperty("isError").GetBoolean());
        Assert.Equal("unavailable", JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "summary.json"), TestContext.Current.CancellationToken)).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ExplicitPreviewRetainsDirtyCollectionAndLabelsItsOriginalProvenance()
    {
        using var fixture = new Fixture();
        var complete = fixture.WriteRun() with { SourceDirty = true, SourceCommit = new string('b', 40) };
        var child = fixture.WriteRun(parent: complete.RunId, technique: "StateMachine", suites: "core")
            with { SourceDirty = true, SourceCommit = complete.SourceCommit };
        fixture.Save(child);
        fixture.Save(complete with { Inputs = new Dictionary<string, string>(complete.Inputs)
        {
            ["techniques"] = "StateMachine", ["technique.StateMachine"] = child.RunId.ToString("D")
        } });
        Assert.Equal(complete.RunId.ToString("D"), (await fixture.Prepare(dirty: true, preview: complete.RunId)).SourceRunId);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "summary.json"), TestContext.Current.CancellationToken));
        Assert.True(summary.RootElement.GetProperty("preview").GetBoolean());
        Assert.True(summary.RootElement.GetProperty("sourceDirty").GetBoolean());
        Assert.Equal(complete.SourceCommit, summary.RootElement.GetProperty("sourceCommit").GetString());
        Assert.Contains("Preview evidence", await File.ReadAllTextAsync(Path.Combine(fixture.Output, "index.html"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var compact = System.Xml.Linq.XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Output, "badges", "complete-lines-value.svg"), TestContext.Current.CancellationToken));
        Assert.Contains("preview", compact.Root!.Attribute("aria-label")!.Value, StringComparison.Ordinal);
        Assert.Equal("82.4%*", compact.Root.Element(System.Xml.Linq.XName.Get("text", "http://www.w3.org/2000/svg"))!.Value);
        Assert.Null((await fixture.Prepare()).SourceRunId);
    }

    [Fact]
    public async Task ExplicitPreviewStillRejectsFailedOrPartialCollections()
    {
        using var fixture = new Fixture();
        var failed = fixture.WriteRun() with { State = RunState.Failed };
        fixture.Save(failed);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Prepare(preview: failed.RunId));
        var partial = fixture.WriteRun(suite: "core", suites: "core");
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Prepare(preview: partial.RunId));
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
        public string Root { get; } = RepositoryTemporaryStorage.NewPath("devops-tests", "coverage-site-");
        public string Output => Path.Combine(Root, "artifacts", "docs", "coverage");
        public Process Process { get; } = new();
        public RunManifest WriteRun(Guid? parent = null, string technique = "", string suites = "core,sourcegen", string suite = "all")
        {
            var run = new RunManifest
            {
                SchemaVersion = 1, RunId = Guid.NewGuid(), ParentRunId = parent, Command = "coverage",
                State = RunState.Succeeded, StartedUtc = DateTimeOffset.UtcNow, CompletedUtc = DateTimeOffset.UtcNow,
                SourceCommit = new string('a', 40), SourceDirty = false, Platform = "test", ChildExitCodes = [0], Artifacts = ["raw"],
                Inputs = new Dictionary<string, string>
                {
                    ["suite"] = suite, ["suites"] = suites, ["framework"] = "net10.0",
                    ["technique"] = technique, ["techniques"] = "", ["filter"] = technique.Length == 0 ? "Coverage!=Skip" : TestFilterBuilder.Build(techniques: [technique], filter: "Coverage!=Skip"),
                    ["includePerformance"] = "false"
                }
            };
            Save(run);
            var raw = Path.Combine(Root, "artifacts", "coverage", "runs", run.RunId.ToString("D"), "raw");
            Directory.CreateDirectory(raw);
            foreach (var selectedSuite in suites.Split(','))
                File.WriteAllText(Path.Combine(raw, $"{selectedSuite}.coverage.cobertura.1.xml"), "<coverage />");
            return run;
        }
        public void Save(RunManifest run)
        {
            var directory = Path.Combine(Root, "artifacts", "coverage", "runs", run.RunId.ToString("D"));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "run.json"), JsonSerializer.Serialize(run, Options));
        }
        public Task<DocumentationCoverageResult> Prepare(bool dirty = false, Guid? preview = null, IReadOnlyList<string>? requiredSuites = null, string? commit = Commit)
            => new DocumentationCoverageReportPreparer(Process).PrepareAsync(Root, commit, dirty,
                Output, Path.Combine(Root, "artifacts", "docs", "runs"), TestContext.Current.CancellationToken, requiredSuites, previewRunId: preview);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }

    private sealed class Process : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var destination = request.Arguments.Single(arg => arg.StartsWith("-targetdir:", StringComparison.Ordinal))[11..];
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "index.html"), "<html>Coverage report</html>");
            File.WriteAllText(Path.Combine(destination, "Summary.json"), """{"summary":{"linecoverage":82.4,"branchcoverage":71.3,"coveredlines":824,"coverablelines":1000}}""");
            return Task.FromResult(new ProcessResult(OutcomeKind.Success, 0, [], [], 0, 0, TimeSpan.Zero, request.StandardOutputLogPath, request.StandardErrorLogPath, null));
        }
    }
}
