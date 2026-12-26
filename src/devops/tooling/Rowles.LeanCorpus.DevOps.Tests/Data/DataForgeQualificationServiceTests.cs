using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Data;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Tests.Data;

public sealed class DataForgeQualificationServiceTests
{
    [Fact]
    public async Task DryRunPrintsTheManagedPlanWithoutCreatingRunsOrResolvingTools()
    {
        using var checkout = new TemporaryCheckout();
        var output = new List<string>();
        var runner = new RecordingStepRunner();
        var provenance = new RecordingProvenanceReader();
        var sdk = new RecordingSdkResolver();
        var paths = new ArtifactPaths(checkout.Identity.RepositoryRoot);
        var service = new DataForgeQualificationService(paths, new AtomicFileWriter(), runner, LoadConfiguration(), provenance, sdk, output.Add);

        var result = await service.RunAsync(checkout.Identity, new DataForgeQualificationOptions("/reference/wikipedia", Dry: true), TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Null(result.QualificationDirectory);
        Assert.Equal(24, output.Count);
        Assert.Equal(["DataForge release qualification dry run", "Wikipedia reference: /reference/wikipedia"], output.Take(2));
        // Every other line names its group and the whole command, and no two steps are the same.
        Assert.All(output.Skip(2), static line => Assert.Matches(@"^\[[a-z0-9-]+\] \S+ \S+", line));
        Assert.Equal(22, output.Skip(2).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(output, static line => line.StartsWith("[wikipedia-benchmarks] ", StringComparison.Ordinal)
            && line.Contains("/reference/wikipedia", StringComparison.Ordinal));
        Assert.Contains(output, line => line.Contains("[wikipedia-reference]", StringComparison.Ordinal));
        Assert.Empty(runner.Steps);
        Assert.Equal(0, provenance.Calls);
        Assert.Equal(0, sdk.Calls);
        Assert.False(Directory.Exists(paths.ArtifactRoot));
    }

    [Fact]
    public async Task MissingReferenceIsBlockedAndWikipediaRunsAreSkipped()
    {
        using var checkout = new TemporaryCheckout();
        var paths = new ArtifactPaths(checkout.Identity.RepositoryRoot);
        var runner = new SuccessfulStepRunner();
        var service = new DataForgeQualificationService(paths, new AtomicFileWriter(), runner, LoadConfiguration(),
            new RecordingProvenanceReader(), new RecordingSdkResolver());

        var result = await service.RunAsync(checkout.Identity,
            new DataForgeQualificationOptions(Path.Combine(checkout.Identity.RepositoryRoot, "missing-reference"), Dry: false), TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.CommandFailure, result.CommandResult.Outcome);
        Assert.NotNull(result.QualificationDirectory);
        using var summary = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(result.QualificationDirectory!, "qualification.json"), TestContext.Current.CancellationToken));
        Assert.Equal("Failed", summary.RootElement.GetProperty("status").GetString());
        Assert.False(summary.RootElement.GetProperty("wikipedia").GetProperty("verified").GetBoolean());
        Assert.DoesNotContain(runner.Executed, step => step.Group.StartsWith("wikipedia-", StringComparison.Ordinal));
        var commands = summary.RootElement.GetProperty("commands").EnumerateArray().ToArray();
        Assert.Contains(commands, command => command.GetProperty("status").GetString() == "Blocked");
        var wikipedia = commands.Where(command => command.GetProperty("group").GetString() is "wikipedia-smoke" or "wikipedia-benchmarks").ToArray();
        Assert.Equal(12, wikipedia.Length);
        Assert.All(wikipedia, command => Assert.Equal("Skipped", command.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task ExistingReferenceRunsItsVerifierBeforeWikipediaBenchmarks()
    {
        using var checkout = new TemporaryCheckout();
        var referencePath = Path.Combine(checkout.Identity.RepositoryRoot, "reference");
        Directory.CreateDirectory(referencePath);
        await File.WriteAllTextAsync(Path.Combine(referencePath, "manifest.json"), $$"""
            {
              "sourceKind": "Imported",
              "source": { "datasetId": "leancorpus-wikipedia-en", "datasetVersion": "1", "dumpDate": "20260901", "primarySha1": "primary", "indexSha1": "index" },
              "recordCount": 20000,
              "logicalByteCount": 123,
              "contentSha256": "{{new string('a', 64)}}",
              "artefactSha256": "{{new string('b', 64)}}"
            }
            """, TestContext.Current.CancellationToken);
        var paths = new ArtifactPaths(checkout.Identity.RepositoryRoot);
        var runner = new SuccessfulStepRunner();
        var service = new DataForgeQualificationService(paths, new AtomicFileWriter(), runner, LoadConfiguration(),
            new RecordingProvenanceReader(), new RecordingSdkResolver());

        var result = await service.RunAsync(checkout.Identity, new DataForgeQualificationOptions(referencePath, Dry: false),
            TestContext.Current.CancellationToken);

        Assert.Contains(runner.Executed, step => step.Kind == DataForgeQualificationStepKind.ReferenceVerification);
        Assert.Contains(runner.Executed, step => step.Group == "wikipedia-smoke");
        using var summary = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(result.QualificationDirectory!, "qualification.json"), TestContext.Current.CancellationToken));
        Assert.Contains(summary.RootElement.GetProperty("commands").EnumerateArray(),
            command => command.GetProperty("group").GetString() == "wikipedia-reference" &&
                       command.GetProperty("status").GetString() == "Passed");
        int verified = runner.Executed.FindIndex(static step => step.Kind == DataForgeQualificationStepKind.ReferenceVerification);
        int smoke = runner.Executed.FindIndex(static step => step.Group == "wikipedia-smoke");
        Assert.InRange(verified, 0, smoke - 1);
        // The fake smoke run leaves no report, so the benchmarks are only listed, after both.
        List<string?> listed = summary.RootElement.GetProperty("commands").EnumerateArray()
            .Select(static command => command.GetProperty("group").GetString()).ToList();
        Assert.True(listed.LastIndexOf("wikipedia-reference") < listed.IndexOf("wikipedia-smoke"));
        Assert.True(listed.LastIndexOf("wikipedia-smoke") < listed.IndexOf("wikipedia-benchmarks"));
    }

    [Fact]
    public async Task MissingRequiredProfileFailsPreflightAndSkipsQualificationWorkloads()
    {
        using var checkout = new TemporaryCheckout();
        var paths = new ArtifactPaths(checkout.Identity.RepositoryRoot);
        var profiles = new[]
        {
            new DataForgeAvailableProfile("leancorpus-search", 1),
            new DataForgeAvailableProfile("leancorpus-vector", 1),
            new DataForgeAvailableProfile("rowles-text-multilingual", 1)
        };
        var runner = new SuccessfulStepRunner(profiles);
        var service = new DataForgeQualificationService(paths, new AtomicFileWriter(), runner, LoadConfiguration(),
            new RecordingProvenanceReader(), new RecordingSdkResolver());

        var result = await service.RunAsync(checkout.Identity,
            new DataForgeQualificationOptions(Path.Combine(checkout.Identity.RepositoryRoot, "missing-reference"), Dry: false),
            TestContext.Current.CancellationToken);

        Assert.Equal(OutcomeKind.CommandFailure, result.CommandResult.Outcome);
        Assert.DoesNotContain(runner.Executed, step => step.Kind is DataForgeQualificationStepKind.ReferenceVerification or
            DataForgeQualificationStepKind.Test or DataForgeQualificationStepKind.Benchmark);
        using var summary = JsonDocument.Parse(await File.ReadAllBytesAsync(
            Path.Combine(result.QualificationDirectory!, "qualification.json"), TestContext.Current.CancellationToken));
        Assert.Contains(summary.RootElement.GetProperty("blockers").EnumerateArray(),
            blocker => blocker.GetString()!.Contains("leancorpus-hybrid", StringComparison.Ordinal));
        // The workloads belong to the plan and are recorded as not run.
        var groups = summary.RootElement.GetProperty("commands").EnumerateArray()
            .ToLookup(static command => command.GetProperty("group").GetString()!, static command => command.GetProperty("status").GetString());
        Assert.NotEmpty(groups["wikipedia-benchmarks"]);
        Assert.DoesNotContain("Passed", groups["wikipedia-benchmarks"]);
        Assert.NotEmpty(groups["wikipedia-smoke"]);
        Assert.DoesNotContain("Passed", groups["wikipedia-smoke"]);
    }

    private static DevOpsConfiguration LoadConfiguration()
    {
        var checkout = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        return new ConfigurationLoader(checkout.RepositoryRoot).Load();
    }

    private sealed class RecordingStepRunner : IDataForgeQualificationStepRunner
    {
        public List<DataForgeQualificationStep> Steps { get; } = [];

        public Task<DataForgeQualificationStepResult> ExecuteAsync(CheckoutIdentity checkout, DataForgeQualificationStep step,
            string qualificationDirectory, CancellationToken cancellationToken)
        {
            Steps.Add(step);
            return Task.FromResult(new DataForgeQualificationStepResult("Passed", 0, 0));
        }
    }

    private sealed class SuccessfulStepRunner(IReadOnlyList<DataForgeAvailableProfile>? profiles = null) : IDataForgeQualificationStepRunner
    {
        public List<DataForgeQualificationStep> Executed { get; } = [];

        public Task<DataForgeQualificationStepResult> ExecuteAsync(CheckoutIdentity checkout, DataForgeQualificationStep step,
            string qualificationDirectory, CancellationToken cancellationToken)
        {
            Executed.Add(step);
            if (step.Kind == DataForgeQualificationStepKind.ProfileVerification)
            {
                Directory.CreateDirectory(qualificationDirectory);
                var catalog = profiles ??
                [
                    new DataForgeAvailableProfile("leancorpus-hybrid", 1),
                    new DataForgeAvailableProfile("leancorpus-search", 1),
                    new DataForgeAvailableProfile("leancorpus-vector", 1),
                    new DataForgeAvailableProfile("rowles-text-multilingual", 1)
                ];
                File.WriteAllText(Path.Combine(qualificationDirectory, "process.stdout.log"),
                    JsonSerializer.Serialize(catalog.Select(profile => new { profileId = profile.ProfileId, profileVersion = profile.ProfileVersion })));
            }
            var kind = step.Kind switch
            {
                DataForgeQualificationStepKind.Build => "build",
                DataForgeQualificationStepKind.ProfileVerification => "dataforge",
                DataForgeQualificationStepKind.ReferenceVerification => "dataforge",
                DataForgeQualificationStepKind.Test => "test",
                DataForgeQualificationStepKind.Benchmark => "benchmark",
                _ => string.Empty
            };
            return Task.FromResult(new DataForgeQualificationStepResult("Passed", 0, 0, Guid.NewGuid(), kind,
                "artifacts/fake-run", qualificationDirectory));
        }
    }

    private sealed class RecordingProvenanceReader : IRepositoryProvenanceReader
    {
        public int Calls { get; private set; }

        public Task<GitProvenance> ReadAsync(CheckoutIdentity checkout, string runDirectory, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new GitProvenance(OutcomeKind.Success, "commit", "branch", false, null));
        }
    }

    private sealed class RecordingSdkResolver : IDotNetSdkResolver
    {
        public int Calls { get; private set; }

        public Task<SdkResolution> ResolveAsync(CheckoutIdentity checkout, string runDirectory, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new SdkResolution(OutcomeKind.Success, "11.0.0", "11.0.0", "latestPatch", null));
        }
    }

    private sealed class TemporaryCheckout : IDisposable
    {
        public TemporaryCheckout()
        {
            var root = RepositoryTemporaryStorage.NewPath("devops-tests", "LeanCorpus qualification ");
            Directory.CreateDirectory(root);
            var gitPath = Path.Combine(root, ".git");
            Directory.CreateDirectory(gitPath);
            var dataForgeProject = RepositoryProjectCatalog.GetProjectPath(root, RepositoryProjectRole.DataForgeTool);
            Directory.CreateDirectory(Path.GetDirectoryName(dataForgeProject)!);
            File.WriteAllText(dataForgeProject, "<Project />");
            Identity = new CheckoutIdentity(root, gitPath, CheckoutGitMarkerKind.Directory);
        }

        public CheckoutIdentity Identity { get; }

        public void Dispose() => Directory.Delete(Identity.RepositoryRoot, recursive: true);
    }
}
