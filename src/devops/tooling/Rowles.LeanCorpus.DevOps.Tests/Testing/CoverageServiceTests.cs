using System.Collections.Immutable;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Testing;

public sealed class CoverageServiceTests
{
    [Theory]
    [InlineData(false, "Coverage!=Skip")]
    [InlineData(true, "")]
    public async Task UsesRegisteredCoverageSuitesAndPreservesPerformanceExclusion(bool includePerformance, string expectedFilter)
    {
        using var checkout = new TemporaryCheckout();
        var executor = new RecordingTestExecutor(checkout.Root);
        var service = CreateService(checkout, executor, new RecordingProcessRunner());

        var result = await service.RunAsync(Request(checkout, suite: "all", includePerformance: includePerformance),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal(2, result.CoverageFileCount);
        Assert.NotNull(result.Manifest);
        Assert.Equal(RunState.Succeeded, result.Manifest.State);
        Assert.Equal(result.Manifest.RunId, executor.Request!.ParentRunId);
        Assert.Equal(new[] { "core/net10.0", "sourcegen/net10.0" }, executor.Request.Targets.Select(target => target.Key));
        Assert.All(executor.Request.Targets, target =>
        {
            Assert.True(target.CoverageEligible);
            Assert.Equal(expectedFilter, target.Filter);
        });

        var copiedReports = Directory.GetFiles(Path.Combine(result.RunDirectory!, "raw"), "*.coverage.cobertura.*.xml", SearchOption.AllDirectories);
        Assert.Equal(2, copiedReports.Length);
        Assert.Equal("00000000-0000-0000-0000-000000000001", result.Manifest.Inputs["testRunId"]);
    }

    [Fact]
    public async Task CoverageUsesRequestedFrameworkEvenWhenTheSuiteDefaultsToAnother()
    {
        using var checkout = new TemporaryCheckout();
        var executor = new RecordingTestExecutor(checkout.Root);
        var service = CreateService(checkout, executor, new RecordingProcessRunner());
        var result = await service.RunAsync(Request(checkout, "server-orchard-functional"),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal("server-orchard-functional/net10.0", Assert.Single(executor.Request!.Targets).Key);
    }

    [Fact]
    public async Task TechniquesRetainTheCompleteReportAndSeparateFilteredChildren()
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest();
        var executor = new RecordingTestExecutor(checkout.Root);
        var service = CreateService(checkout, executor, new RecordingProcessRunner { CreateHtml = true });
        var result = await service.RunAsync(Request(checkout, "all", generateReport: true) with { ByTechnique = true }, TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal(4, executor.Requests.Count);
        Assert.Equal(2, executor.Requests[0].Targets.Count);
        Assert.All(executor.Requests[0].Targets, target => Assert.Equal("Coverage!=Skip", target.Filter));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(result.RunDirectory!, "raw"), "*.xml", SearchOption.AllDirectories).Length);
        var store = new ArtifactRunStore(new ArtifactPaths(checkout.Root), runCategory: "coverage");
        foreach (var name in new[] { "PropertyBased", "StateMachine", "Metamorphic" })
        {
            var child = await store.ReadAsync(Guid.Parse(result.Manifest!.Inputs[$"technique.{name}"]), TestContext.Current.CancellationToken);
            Assert.NotNull(child);
            Assert.Equal(result.Manifest.RunId, child.ParentRunId);
            Assert.Equal(RunState.Succeeded, child.State);
            Assert.Equal(name, child.Inputs["technique"]);
            Assert.Equal("core", child.Inputs["suites"]);
            var selected = Assert.Single(executor.Requests.Single(request => request.ParentRunId == child.RunId).Targets);
            Assert.Contains($"Technique={name}", selected.Filter, StringComparison.Ordinal);
            Assert.Contains("Coverage!=Skip", selected.Filter, StringComparison.Ordinal);
        }
        string index = await File.ReadAllTextAsync(Path.Combine(result.RunDirectory!, "index.html"), TestContext.Current.CancellationToken);
        Assert.Contains("<a href=\"html/index.html\">Complete report</a>", index, StringComparison.Ordinal);
        foreach (var name in new[] { "PropertyBased", "StateMachine", "Metamorphic" })
            Assert.Contains($"<a href=\"../{result.Manifest!.Inputs[$"technique.{name}"]}/html/index.html\">{name}</a>", index, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingCoverageForOneOfTheSelectedSuitesFailsTheCompleteReport(bool anotherSuiteReportsTwice)
    {
        using var checkout = new TemporaryCheckout();
        var result = await CreateService(checkout, new RecordingTestExecutor(checkout.Root) { OmitLastCoverage = true, FirstReportsTwice = anotherSuiteReportsTwice },
            new RecordingProcessRunner()).RunAsync(Request(checkout, "all"), TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Contains("missing", result.CommandResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedTechniqueFailsTheCollectionWithoutDiscardingCompleteCoverage()
    {
        using var checkout = new TemporaryCheckout();
        var executor = new RecordingTestExecutor(checkout.Root) { FailTechnique = "Metamorphic" };
        var result = await CreateService(checkout, executor, new RecordingProcessRunner()).RunAsync(
            Request(checkout, "all") with { ByTechnique = true }, TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.CommandFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Equal(2, executor.Requests.Count);
        Assert.Equal(2, result.CoverageFileCount);
        Assert.Contains("Metamorphic", result.CommandResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateReportUsesPinnedLocalToolAndRetainsHtmlOutput()
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest();
        var executor = new RecordingTestExecutor(checkout.Root);
        var process = new RecordingProcessRunner { CreateHtml = true };
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal(RunState.Succeeded, result.Manifest!.State);
        Assert.Equal("5.5.11", result.Manifest.ToolVersions["ReportGenerator"]);
        // "dotnet tool run" finds the pinned manifest from the working directory.
        Assert.Equal(checkout.Root, process.Request!.WorkingDirectory);
        Assert.Contains("dotnet", process.Request!.ExecutablePath, StringComparison.Ordinal);
        Assert.Equal(new[] { "tool", "run", "reportgenerator", "--" }, process.Request.Arguments.Take(4));
        Assert.Contains("-reporttypes:Html", process.Request.Arguments);
        Assert.Contains("-assemblyfilters:+Rowles.*;+leancorpus-cli", process.Request.Arguments);
        Assert.Contains("-filefilters:-**/obj/**/*.cs", process.Request.Arguments);
        Assert.True(File.Exists(Path.Combine(result.RunDirectory!, "html", "index.html")));
        Assert.Contains("html", result.Manifest.Artifacts);
    }

    [Fact]
    public async Task MissingPinnedReportGeneratorFailsWithoutUsingAnUnpinnedCommand()
    {
        using var checkout = new TemporaryCheckout();
        var executor = new RecordingTestExecutor(checkout.Root);
        var process = new RecordingProcessRunner();
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Null(process.Request);
        Assert.Contains("tool manifest", result.CommandResult.Details, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ReportGenerator", result.CommandResult.Details, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"version":1,"isRoot":true,"tools":[]}""")]
    public async Task InvalidPinnedToolManifestFailsTheRunWithoutAnUnpinnedInvocation(string manifest)
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest(manifest);
        var executor = new RecordingTestExecutor(checkout.Root);
        var process = new RecordingProcessRunner();
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Null(process.Request);
        Assert.Contains("manifest", result.CommandResult.Details, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReportGeneratorSuccessWithoutAnIndexFailsTheCoverageRun()
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest();
        var executor = new RecordingTestExecutor(checkout.Root);
        var process = new RecordingProcessRunner();
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.DoesNotContain("html", result.Manifest.Artifacts);
        Assert.Contains("did not create html/index.html", result.CommandResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuccessfulTestsWithoutCoberturaReportsFailTheCoverageRun()
    {
        using var checkout = new TemporaryCheckout();
        var executor = new RecordingTestExecutor(checkout.Root) { WriteCoverage = false };
        var service = CreateService(checkout, executor, new RecordingProcessRunner());

        var result = await service.RunAsync(Request(checkout, suite: "core"), TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Contains("without producing Cobertura", result.CommandResult.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanRemovesOnlyPriorCoverageOutput()
    {
        using var checkout = new TemporaryCheckout();
        var oldCoverage = Path.Combine(checkout.Root, "artifacts", "coverage", "old-run", "report.html");
        var testOutput = Path.Combine(checkout.Root, "artifacts", "test", "retained.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(oldCoverage)!);
        Directory.CreateDirectory(Path.GetDirectoryName(testOutput)!);
        await File.WriteAllTextAsync(oldCoverage, "old report", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(testOutput, "test output", TestContext.Current.CancellationToken);

        var service = CreateService(checkout, new RecordingTestExecutor(checkout.Root), new RecordingProcessRunner());
        var result = await service.RunAsync(Request(checkout, suite: "core", clean: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.False(File.Exists(oldCoverage));
        Assert.True(File.Exists(testOutput));
        Assert.True(File.Exists(Path.Combine(result.RunDirectory!, "run.json")));
    }

    [Fact]
    public async Task ReportGeneratorFailureLeavesCoverageRunFailed()
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest();
        var executor = new RecordingTestExecutor(checkout.Root);
        var process = new RecordingProcessRunner { Outcome = OutcomeKind.CommandFailure, ExitCode = 5 };
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.CommandFailure, result.CommandResult.Outcome);
        Assert.Equal(RunState.Failed, result.Manifest!.State);
        Assert.Equal(5, Assert.Single(result.Manifest.ChildExitCodes));
        Assert.DoesNotContain("html", result.Manifest.Artifacts);
    }

    [Theory]
    [InlineData((int)OutcomeKind.CommandFailure)]
    [InlineData((int)OutcomeKind.Cancelled)]
    [InlineData((int)OutcomeKind.Timeout)]
    public async Task FailedTestsRetainRawCoverageWithoutStartingAnHtmlReport(int outcomeValue)
    {
        using var checkout = new TemporaryCheckout();
        checkout.WriteToolManifest();
        var outcome = (OutcomeKind)outcomeValue;
        var executor = new RecordingTestExecutor(checkout.Root) { Outcome = outcome };
        var process = new RecordingProcessRunner { Outcome = OutcomeKind.InfrastructureFailure, ExitCode = 9 };
        var service = CreateService(checkout, executor, process);

        var result = await service.RunAsync(Request(checkout, suite: "core", generateReport: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(outcome, result.CommandResult.Outcome);
        Assert.Equal("Test outcome retained.", result.CommandResult.Message);
        Assert.True(result.CoverageFileCount > 0);
        Assert.Null(process.Request);
        Assert.Equal(outcome switch
        {
            OutcomeKind.Cancelled => RunState.Cancelled,
            OutcomeKind.Timeout => RunState.TimedOut,
            _ => RunState.Failed
        }, result.Manifest!.State);
        Assert.Contains(result.Manifest.Inputs.Keys, key => key == "testRunId");
    }

    private static CoverageService CreateService(
        TemporaryCheckout checkout,
        IManagedTestExecutor executor,
        IProcessRunner processes)
    {
        var paths = new ArtifactPaths(checkout.Root);
        var configuration = CreateConfiguration();
        return new CoverageService(paths,
            new ArtifactRunStore(paths, runCategory: "coverage"),
            new CleanService(paths, new ArtifactRunStore(paths)),
            new TestRunPlanner(configuration, new AffectedSelectionService(new RejectProcessRunner())),
            executor,
            processes);
    }

    private static CoverageRequest Request(
        TemporaryCheckout checkout,
        string suite,
        bool clean = false,
        bool includePerformance = false,
        bool generateReport = false)
        => new(checkout.Identity, suite, "net10.0", "Release", clean, includePerformance, generateReport,
            "./devops coverage");

    private static DevOpsConfiguration CreateConfiguration()
    {
        var suites = ImmutableDictionary.Create<string, TestSuiteConfiguration>(StringComparer.OrdinalIgnoreCase)
            .Add("core", Suite("Core", true) with { CoverageTechniques = ["PropertyBased", "StateMachine", "Metamorphic"] })
            .Add("text", Suite("Text", false))
            .Add("sourcegen", Suite("SourceGen", true))
            .Add("server-orchard-functional", Suite("Orchard", true) with { DefaultFramework = "net11.0", IncludeInAll = false });
        return new DevOpsConfiguration(
            suites,
            ImmutableDictionary.Create<string, CodeAreaConfiguration>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, BenchmarkProjectConfiguration>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, BenchmarkSuiteConfiguration>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, BenchmarkStrategyConfiguration>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase),
            ImmutableDictionary.Create<string, BenchmarkGroupConfiguration>(StringComparer.OrdinalIgnoreCase));
    }

    private static TestSuiteConfiguration Suite(string name, bool coverage)
        => new(name, $"tests/{name}.csproj", "Mtp", ["net10.0", "net11.0"], null, coverage,
            ["Trx"], null, null, null);

    private sealed class RecordingTestExecutor(string repositoryRoot) : IManagedTestExecutor
    {
        public TestExecutorRequest? Request { get; private set; }
        public List<TestExecutorRequest> Requests { get; } = [];
        public string? FailTechnique { get; init; }
        public bool WriteCoverage { get; init; } = true;
        public bool OmitLastCoverage { get; init; }
        public bool FirstReportsTwice { get; init; }
        public OutcomeKind Outcome { get; init; } = OutcomeKind.Success;

        public Task<TestExecutorResult> RunAsync(TestExecutorRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            Requests.Add(request);
            var outcome = FailTechnique is not null && request.Targets.Any(target => target.Filter.Contains($"Technique={FailTechnique}", StringComparison.Ordinal))
                ? OutcomeKind.CommandFailure : Outcome;
            var runId = Guid.Parse($"00000000-0000-0000-0000-{Requests.Count:D12}");
            var runDirectory = Path.Combine(repositoryRoot, "artifacts", "test", "runs", runId.ToString("D"));
            Directory.CreateDirectory(runDirectory);
            if (WriteCoverage)
            {
                foreach (var target in OmitLastCoverage ? request.Targets.Take(request.Targets.Count - 1) : request.Targets)
                {
                    var targetDirectory = Path.Combine(runDirectory, target.Key.Replace('/', Path.DirectorySeparatorChar), "1");
                    Directory.CreateDirectory(targetDirectory);
                    File.WriteAllText(Path.Combine(targetDirectory,
                        $"{target.Suite}-{target.Framework}.coverage.cobertura.1.xml"), "<coverage />");
                    if (FirstReportsTwice && ReferenceEquals(target, request.Targets[0]))
                        File.WriteAllText(Path.Combine(targetDirectory, $"{target.Suite}-{target.Framework}.coverage.cobertura.2.xml"), "<coverage />");
                }
            }

            var manifest = new RunManifest
            {
                SchemaVersion = RunManifest.CurrentSchemaVersion,
                RunId = runId,
                ParentRunId = request.ParentRunId,
                Command = "test",
                State = outcome switch
                {
                    OutcomeKind.Success => RunState.Succeeded,
                    OutcomeKind.Cancelled => RunState.Cancelled,
                    OutcomeKind.Timeout => RunState.TimedOut,
                    _ => RunState.Failed
                },
                StartedUtc = DateTimeOffset.UtcNow,
                CompletedUtc = DateTimeOffset.UtcNow,
                SourceCommit = new string('a', 40),
                SourceBranch = "issue-97",
                SourceDirty = false,
                Platform = "test",
                Inputs = new Dictionary<string, string>(),
                ChildExitCodes = [],
                Artifacts = []
            };
            return Task.FromResult(new TestExecutorResult(
                new CommandResult(outcome, outcome == OutcomeKind.Success ? "Tests passed." : "Test outcome retained."), runDirectory, null, manifest));
        }
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        public ProcessRequest? Request { get; private set; }
        public OutcomeKind Outcome { get; init; } = OutcomeKind.Success;
        public int ExitCode { get; init; }
        public bool CreateHtml { get; init; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            if (Outcome == OutcomeKind.Success && CreateHtml)
            {
                var target = request.Arguments.Single(argument => argument.StartsWith("-targetdir:", StringComparison.Ordinal))[11..];
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "index.html"), "coverage report");
            }
            return Task.FromResult(new ProcessResult(Outcome, ExitCode, [], [], 0, 0, TimeSpan.Zero,
                request.StandardOutputLogPath, request.StandardErrorLogPath,
                Outcome == OutcomeKind.Success ? null : "ReportGenerator failed."));
        }
    }

    private sealed class RejectProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Coverage suite planning should not launch a child process.");
    }

    private sealed class TemporaryCheckout : IDisposable
    {
        public TemporaryCheckout()
        {
            Root = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-coverage-");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Path.Combine(Root, ".git"));
        }

        public string Root { get; }
        public CheckoutIdentity Identity => new(Root, Path.Combine(Root, ".git"), CheckoutGitMarkerKind.Directory);

        public void WriteToolManifest(string contents = """
            {"version":1,"isRoot":true,"tools":{"dotnet-reportgenerator-globaltool":{"version":"5.5.11","commands":["reportgenerator"]}}}
            """)
        {
            var config = Path.Combine(Root, ".config");
            Directory.CreateDirectory(config);
            File.WriteAllText(Path.Combine(config, "dotnet-tools.json"), contents);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
