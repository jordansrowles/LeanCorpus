using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Labs;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Tests.Labs;

public sealed class LabExecutionTests
{
    [Fact]
    public async Task PublishesOnceContinuesNormalFailuresAndRetainsEveryAttempt()
    {
        using var fixture = new Fixture();
        var runner = new Runner();
        var service = new LabCommandService(fixture.Paths, runner, TextWriter.Null, (_, _) => Task.FromResult(new LabSource(new('a', 40), false, new('b', 64))));
        var result = await service.ExecuteAsync(fixture.Checkout, "run", fixture.Playlist, false, TestContext.Current.CancellationToken);
        Assert.True(result.CommandResult.Outcome == OutcomeKind.CommandFailure, JsonSerializer.Serialize(result));
        Assert.Equal(1, runner.Publications);
        Assert.Equal(7, runner.Measurements);
        Assert.Equal(1, runner.PeakChildren);
        var manifest = await new ArtifactRunStore(fixture.Paths, runCategory: "lab").ReadAllAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Failed, Assert.Single(manifest).State);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.RunDirectory!, "review/summary.json")));
        Assert.Equal(7, summary.RootElement.GetProperty("planned").GetInt32());
        Assert.Equal(3, summary.RootElement.GetProperty("valid").GetInt32());
        Assert.Equal(4, summary.RootElement.GetProperty("failed").GetInt32());
        Assert.Equal(0, summary.RootElement.GetProperty("skipped").GetInt32());
        // The file of each run says what the summary says about it.
        var runs = summary.RootElement.GetProperty("runs").EnumerateArray().ToArray();
        Assert.Equal(["valid", "invalid", "invalid", "invalid", "invalid", "valid", "valid"],
            runs.Select(static run => run.GetProperty("measurement").GetString()));
        foreach (var ordinal in Enumerable.Range(1, 7))
        {
            using var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.RunDirectory!, $"runs/{ordinal:D4}/result.json")));
            Assert.Equal(ordinal, record.RootElement.GetProperty("ordinal").GetInt32());
            Assert.True(JsonElement.DeepEquals(runs[ordinal - 1], record.RootElement), $"Run {ordinal} differs from the summary.");
        }
    }

    [Fact]
    public async Task PreparationFailureLeavesAllChildrenNotRun()
    {
        using var fixture = new Fixture();
        var runner = new Runner { FailPreparation = true };
        var result = await new LabCommandService(fixture.Paths, runner, TextWriter.Null, (_, _) => Task.FromResult(new LabSource(new('a', 40), false, new('b', 64))))
            .ExecuteAsync(fixture.Checkout, "run", fixture.Playlist, false, TestContext.Current.CancellationToken);
        Assert.NotEqual(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal(0, runner.Measurements);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.RunDirectory!, "review/summary.json")));
        Assert.Equal(7, summary.RootElement.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task IsolationFailureStopsSuccessorsAndRetainsEarlierEvidence()
    {
        using var fixture = new Fixture();
        var runner = new Runner { IsolationFailureAt = 2 };
        var result = await new LabCommandService(fixture.Paths, runner, TextWriter.Null, (_, _) => Task.FromResult(new LabSource(new('a', 40), false, new('b', 64))))
            .ExecuteAsync(fixture.Checkout, "run", fixture.Playlist, false, TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.InfrastructureFailure, result.CommandResult.Outcome);
        Assert.Equal(2, runner.Measurements);
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.RunDirectory!, "review/summary.json")));
        Assert.Equal(5, summary.RootElement.GetProperty("skipped").GetInt32());
        var evidence = LabProtocol.Read<LabEvidence>(Path.Combine(result.RunDirectory!, "runs/0001/results.json"));
        Assert.Equal(("pass", "baseline", "passed"), (evidence.Scenario, evidence.Profile, evidence.Correctness.Status));
    }

    [Fact]
    public async Task DryRunDoesNotPublishLaunchOrCreateRunEvidence()
    {
        using var fixture = new Fixture();
        var runner = new Runner();
        var result = await new LabCommandService(fixture.Paths, runner, TextWriter.Null, (_, _) => Task.FromResult(new LabSource(new('a', 40), false, new('b', 64))))
            .ExecuteAsync(fixture.Checkout, "run", fixture.Playlist, true, TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.Success, result.CommandResult.Outcome);
        Assert.Equal(0, runner.Calls);
        Assert.False(Directory.Exists(fixture.Paths.GetRunRoot("lab")));
    }

    private sealed class Runner : IProcessRunner
    {
        public int Calls, Publications, Measurements, PeakChildren;
        public bool FailPreparation;
        public int IsolationFailureAt;
        private int active;
        public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Directory.CreateDirectory(Path.GetDirectoryName(request.StandardOutputLogPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(request.StandardErrorLogPath)!);
            File.WriteAllText(request.StandardOutputLogPath, ""); File.WriteAllText(request.StandardErrorLogPath, "");
            string[] stdout = [];
            var outcome = OutcomeKind.Success;
            int? exit = 0;
            if (request.Arguments[0] == "publish")
            {
                Publications++;
                // This acquisition would time out if the lab held its exclusive checkout lease while publishing.
                await using var shared = await ExecutionLease.AcquireSharedAsync(request.WorkingDirectory, TimeSpan.FromSeconds(1), cancellationToken);
                if (FailPreparation) { outcome = OutcomeKind.CommandFailure; exit = 9; }
                else
                {
                    var args = request.Arguments.ToList();
                    var directory = args[args.IndexOf("-o") + 1];
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(Path.Combine(directory, "worker.dll"), "published-dll");
                    File.WriteAllText(Path.Combine(directory, "worker.deps.json"), "{}");
                    File.WriteAllText(Path.Combine(directory, "worker.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""");
                }
            }
            else if (request.Arguments[0] == "exec")
            {
                Measurements++;
                PeakChildren = Math.Max(PeakChildren, Interlocked.Increment(ref active));
                var input = LabProtocol.Read<LabInput>(request.Arguments[^2]);
                var mode = input.Parameters["mode"].GetString();
                Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "artifacts/devops/leases/promotion.lock")));
                if (Measurements == IsolationFailureAt) { outcome = OutcomeKind.InfrastructureFailure; exit = null; }
                else if (mode == "exit") { outcome = OutcomeKind.CommandFailure; exit = 23; }
                else if (mode == "timeout") { outcome = OutcomeKind.Timeout; exit = null; }
                else if (mode == "malformed") File.WriteAllText(request.Arguments[^1], "{broken");
                else if (mode != "missing")
                {
                    var evidence = new LabEvidence
                    {
                        SchemaVersion = 1, RunId = input.RunId, Scenario = input.Scenario, Profile = input.Profile,
                        InputSha256 = LabProtocol.Hash(File.ReadAllBytes(request.Arguments[^2])),
                        Correctness = new("passed", new('a', 64), "matched-control"), Configuration = new("verified", input.RuntimeConfig),
                        Runtime = new(".NET 10.0.14", "10.0.14", 1234 + Measurements), Metrics = new() { ["operations"] = 1 }
                    };
                    File.WriteAllBytes(request.Arguments[^1], JsonSerializer.SerializeToUtf8Bytes(evidence, LabProtocol.Json));
                }
                Interlocked.Decrement(ref active);
            }
            else if (request.Arguments.Contains("--list-runtimes")) stdout = ["Microsoft.NETCore.App 10.0.14 [/runtime]"];
            else if (request.Arguments.Contains("--list-sdks"))
            {
                var sdk = Path.Combine(request.WorkingDirectory, "sdk");
                Directory.CreateDirectory(Path.Combine(sdk, "11.0.100"));
                File.WriteAllText(Path.Combine(sdk, "11.0.100", "MSBuild.dll"), "fixture");
                stdout = [$"11.0.100 [{sdk}]"];
            }
            else if (request.Arguments.Contains("--version")) stdout = ["11.0.100"];
            else if (request.ExecutablePath == "git") stdout = request.Arguments.Contains("HEAD") ? [new string('a', 40)] : [];
            File.WriteAllLines(request.StandardOutputLogPath, stdout);
            return new(outcome, exit, stdout, [], stdout.Length, 0, TimeSpan.FromMilliseconds(1), request.StandardOutputLogPath, request.StandardErrorLogPath, null);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = RepositoryTemporaryStorage.NewPath("devops-tests", "lab-execution-");
        public ArtifactPaths Paths { get; }
        public CheckoutIdentity Checkout { get; }
        public string Playlist { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "worker.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(Root, "global.json"), """{"sdk":{"version":"11.0.100","rollForward":"latestPatch"}}""");
            Paths = new(Root);
            Checkout = new(Root, null, null);
            Playlist = Path.Combine(Root, "playlist.json");
            File.WriteAllText(Playlist, """{"schemaVersion":1,"name":"execution","labs":[{"definition":"lab.json"}]}""");
            var scenarios = new[] { "pass", "exit", "missing", "malformed", "timeout", "pass2", "pass3" }.Select(mode => new
            { id = mode, timeoutSeconds = 2, parameters = new { mode = mode.StartsWith("pass", StringComparison.Ordinal) ? "pass" : mode } }).ToArray();
            File.WriteAllBytes(Path.Combine(Root, "lab.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1, name = "execution", workload = new { project = "worker.csproj", framework = "net10.0", entrypoint = "worker.dll" },
                scenarios, profiles = new[] { new { id = "baseline" } }, repeatBlocks = 1,
                sequence = scenarios.Select(s => new { scenario = s.id, profile = "baseline" }).ToArray()
            }, LabProtocol.Json));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
