using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Benchmarks;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Tests.Benchmarks;

public sealed class ReleaseBenchmarkCommandServiceTests
{
    [Fact]
    public async Task Crashed_cell_fails_the_run_without_stopping_it_and_resume_repeats_only_that_cell()
    {
        var root = RepositoryTemporaryStorage.NewPath("devops-tests", "release-benchmark-");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var matrixPath = Path.Combine(root, ReleaseMatrix.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(matrixPath)!);
        await File.WriteAllTextAsync(matrixPath,
            """{"schemaVersion":1,"leancorpus":[{"version":"4.1.0","latestMinor":true}],"rowlesText":[],"luceneNet":"4.8.0"}""",
            TestContext.Current.CancellationToken);
        var checkout = new CheckoutIdentity(root, Path.Combine(root, ".git"), CheckoutGitMarkerKind.Directory);
        var options = new ReleaseBenchmarkCommandOptions("latest-minors", null, null, null, null, Smoke: true, Dry: false);
        try
        {
            var crashing = new HarnessProcessRunner { Crash = "leancorpus/term" };
            var first = await CreateService(root, crashing).RunAsync(checkout, options, TestContext.Current.CancellationToken);

            Assert.Equal(OutcomeKind.ValidationFailure, first.CommandResult.Outcome);
            Assert.Equal(6, crashing.Cells.Count);
            using (var results = Read(first.RunDirectory!))
                Assert.False(results.RootElement.GetProperty("complete").GetBoolean());

            // The crashed scenario reads the index that ingest builds, so ingest repeats for that version only.
            var healthy = new HarnessProcessRunner();
            var second = await CreateService(root, healthy).RunAsync(checkout, options with { ResumeRunId = first.RunId }, TestContext.Current.CancellationToken);

            Assert.Equal(OutcomeKind.Success, second.CommandResult.Outcome);
            Assert.Equal(["leancorpus/ingest", "leancorpus/term"], healthy.Cells);
            using (var results = Read(second.RunDirectory!))
                Assert.True(results.RootElement.GetProperty("complete").GetBoolean());

            var changedCorpus = new HarnessProcessRunner { Records = "changed" };
            var rejected = await CreateService(root, changedCorpus).RunAsync(checkout, options with { ResumeRunId = first.RunId }, TestContext.Current.CancellationToken);

            Assert.Equal(OutcomeKind.ValidationFailure, rejected.CommandResult.Outcome);
            Assert.Empty(changedCorpus.Cells);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static JsonDocument Read(string runDirectory) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(runDirectory, "release-results.json")));

    private static ReleaseBenchmarkCommandService CreateService(string root, IProcessRunner runner)
    {
        var paths = new ArtifactPaths(root);
        return new(paths, new ArtifactRunStore(paths, runCategory: "benchmark"), runner, new SdkResolver(), new ProvenanceReader(), null, "dotnet");
    }

    private sealed class HarnessProcessRunner : IProcessRunner
    {
        public string? Crash { get; init; }
        public string Records { get; init; } = "records";
        public List<string> Cells { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request.StandardOutputLogPath)!);
            string[] output = [];
            var exitCode = 0;
            switch (request.Arguments[1])
            {
                case "list":
                    output = ["ingest", "term"];
                    break;
                case "smoke-corpus":
                    File.WriteAllText(request.Arguments[2], Records);
                    break;
                case "queries":
                    File.WriteAllText(request.Arguments[3], "{}");
                    break;
                case "run":
                    exitCode = RunCell(request.Arguments[2], request.Arguments[3]);
                    break;
            }
            return Task.FromResult(new ProcessResult(exitCode == 0 ? OutcomeKind.Success : OutcomeKind.ValidationFailure, exitCode, output, [],
                output.Length, 0, TimeSpan.FromMilliseconds(1), request.StandardOutputLogPath, request.StandardErrorLogPath, null));
        }

        private int RunCell(string requestPath, string resultPath)
        {
            using var request = JsonDocument.Parse(File.ReadAllBytes(requestPath));
            var scenario = request.RootElement.GetProperty("scenario").GetString();
            var cell = $"{request.RootElement.GetProperty("engine").GetString()}/{scenario}";
            Cells.Add(cell);
            if (cell == Crash)
                return 134;
            if (scenario == "ingest")
                Directory.CreateDirectory(Path.Combine(request.RootElement.GetProperty("workDirectory").GetString()!, "index"));
            File.WriteAllText(resultPath, """{"status":"completed","measurements":[],"answers":{}}""");
            return 0;
        }
    }

    private sealed class SdkResolver : IDotNetSdkResolver
    {
        public Task<SdkResolution> ResolveAsync(CheckoutIdentity checkout, string runDirectory, CancellationToken cancellationToken)
            => Task.FromResult(new SdkResolution(OutcomeKind.Success, "11.0.0", "11.0.0", "latestPatch", null));
    }

    private sealed class ProvenanceReader : IRepositoryProvenanceReader
    {
        public Task<GitProvenance> ReadAsync(CheckoutIdentity checkout, string runDirectory, CancellationToken cancellationToken)
            => Task.FromResult(new GitProvenance(OutcomeKind.Success, new string('a', 40), "branch", false, null));
    }
}
