using System.Text;
using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Benchmarks;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Labs;

internal sealed record LabChildRecord(int Ordinal, string Lab, string Scenario, string Profile, string? Label,
    string Execution, string Configuration, string Measurement, int? ExitCode = null, double? WallMilliseconds = null,
    string? Failure = null, LabEvidence? Evidence = null);
internal sealed record LabCommandResult(CommandResult CommandResult, string? RunDirectory = null);

internal sealed class LabCommandService(ArtifactPaths paths, IProcessRunner processes, TextWriter output,
    Func<string, CancellationToken, Task<LabSource>>? sourceReader = null)
{
    private readonly AtomicFileWriter writer = new();
    private readonly Func<string, CancellationToken, Task<LabSource>> captureSource = sourceReader ?? LabSource.CaptureAsync;

    public async Task<LabCommandResult> ExecuteAsync(CheckoutIdentity checkout, string action, string playlistPath, bool dryRun, CancellationToken token)
    {
        LabPlan plan;
        Dictionary<string, string?> environment;
        try
        {
            var source = await captureSource(checkout.RepositoryRoot, token);
            plan = LabPlanner.Resolve(checkout.RepositoryRoot, playlistPath, source.Commit, source.Dirty, source.Fingerprint);
            environment = LabRuntimePolicy.EnvironmentOverrides();
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException or IOException)
        {
            return new(new(OutcomeKind.ValidationFailure, ex.Message));
        }
        if (action == "validate" || dryRun)
        {
            output.WriteLine($"Lab '{plan.Name}': {plan.Runs.Length} children; maximum child budget {plan.MaximumChildSeconds}s (publication and preparation excluded).");
            foreach (var run in plan.Runs)
                output.WriteLine($"{run.Ordinal:D4}: {run.Lab}/{run.Scenario}/{run.Profile} {run.Label}; publish {run.Workload.Project} ({run.Workload.Framework}); timeout {run.TimeoutSeconds}s; runtimeConfig={JsonSerializer.Serialize(run.RuntimeConfig)} parameters={JsonSerializer.Serialize(run.Parameters)}");
            output.WriteLine($"Inherited runtime override keys removed for children: {string.Join(", ", environment.Keys.Order(StringComparer.Ordinal))}");
            return new(new(OutcomeKind.Success, "Lab plan is valid. No workload was published or launched."));
        }

        var store = new ArtifactRunStore(paths, runCategory: "lab");
        RunManifest? manifest = null;
        string? directory = null;
        var records = plan.Runs.Select(r => new LabChildRecord(r.Ordinal, r.Lab, r.Scenario, r.Profile, r.Label, "not-run", "not-assessed", "not-assessed")).ToArray();
        var outcome = OutcomeKind.Success;
        string? failure = null;
        try
        {
            await using var hostLease = await ExecutionLease.AcquireExclusiveAsync(BenchmarkCommandService.BenchmarkHostLeaseRoot, TimeSpan.FromSeconds(30), token, output.WriteLine);
            _ = LabPlanner.OwnedPath(checkout.RepositoryRoot, "artifacts/lab/runs");
            manifest = await store.StartAsync("lab run", new Dictionary<string, string> { ["playlist"] = Path.GetFullPath(playlistPath), ["sourceFingerprint"] = plan.SourceFingerprint },
                sourceCommit: plan.SourceCommit, sourceDirty: plan.SourceDirty, cancellationToken: token);
            directory = paths.GetRunRoot("lab") + Path.DirectorySeparatorChar + manifest.RunId.ToString("D");
            var host = BenchmarkHostIdentity.Capture();
            manifest = await store.UpdateRunningAsync(manifest, plan.SourceCommit, null, plan.SourceDirty, additionalInputs: host.ToRunInputs(), cancellationToken: token);
            var planBytes = JsonSerializer.SerializeToUtf8Bytes(plan, LabProtocol.Json);
            var planHash = LabProtocol.Hash(planBytes);
            await writer.WriteReplaceAsync(Path.Combine(directory, "plan.resolved.json"), planBytes, token);
            await Write(Path.Combine(directory, "host.json"), host, token);
            await Write(Path.Combine(directory, "environment.removed.json"), environment.Keys.Order(StringComparer.Ordinal).ToArray(), token);
            var dotnet = LabRuntimePolicy.DotNetHost();
            var runtimes = await processes.RunAsync(new ProcessRequest
            {
                ExecutablePath = dotnet, Arguments = ["--list-runtimes"], WorkingDirectory = checkout.RepositoryRoot,
                StandardOutputLogPath = Path.Combine(directory, "runtimes.stdout.log"), StandardErrorLogPath = Path.Combine(directory, "runtimes.stderr.log"), Timeout = TimeSpan.FromSeconds(30)
            }, token);
            LabPlanner.Require(runtimes.Outcome == OutcomeKind.Success, "Could not enumerate target runtimes.");
            var targets = new Dictionary<LabWorkload, (string Directory, string Runtime)>();
            var publishService = new DotNetPublishService(paths, new ArtifactRunStore(paths), processes, new DotNetSdkResolver(processes), new GitRepositoryProvenanceReader(processes), dotnet);
            var publications = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var workload in plan.Runs.Select(r => r.Workload).Distinct())
            {
                token.ThrowIfCancellationRequested();
                var versionPrefix = workload.Framework[3..] + ".";
                var version = File.ReadLines(runtimes.StandardOutputLogPath).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    .Where(parts => parts.Length >= 3 && parts[0] == "Microsoft.NETCore.App" && parts[1].StartsWith(versionPrefix, StringComparison.Ordinal) && Version.TryParse(parts[1], out _))
                    .Select(parts => parts[1]).OrderByDescending(Version.Parse).FirstOrDefault();
                LabPlanner.Require(version is not null, $"No stable {workload.Framework} runtime is installed.");
                // A project/framework is published once, even if referenced by several definitions.
                var key = workload.Project + "|" + workload.Framework;
                if (!publications.TryGetValue(key, out var publishDirectory))
                {
                    publishDirectory = LabPlanner.OwnedPath(directory, $"preparation/{publications.Count + 1:D4}");
                    var result = await publishService.PublishAsync(new DotNetPublishRequest
                    {
                        Checkout = checkout, ProjectPath = workload.Project, Framework = workload.Framework,
                        OutputPath = publishDirectory, RestoreLockedMode = true
                    }, token);
                    await Write(Path.Combine(directory, $"publish-{publications.Count + 1:D4}.json"), result, CancellationToken.None);
                    if (result.CommandResult.Outcome != OutcomeKind.Success)
                    {
                        outcome = result.CommandResult.Outcome;
                        throw new IOException($"Workload preparation failed: {result.CommandResult.Message} {result.CommandResult.Details}; evidence {result.RunDirectory}");
                    }
                    publications[key] = publishDirectory;
                }
                var stem = Path.GetFileNameWithoutExtension(workload.Entrypoint);
                foreach (var name in new[] { workload.Entrypoint, stem + ".deps.json", stem + ".runtimeconfig.json" })
                    LabPlanner.Require(File.Exists(LabPlanner.OwnedPath(publishDirectory, name)), $"Missing published workload file: {name}");
                LabPlanner.Require(!Directory.EnumerateFiles(publishDirectory, "*.runtimeconfig.dev.json", SearchOption.AllDirectories).Any(), "Development runtimeconfig files are unsupported.");
                targets[workload] = (publishDirectory, version!);
            }
            var publicationHashes = publications.Values.SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                .ToDictionary(p => p, LabPlanner.HashFile, StringComparer.Ordinal);
            await Write(Path.Combine(directory, "preparation.json"), new { dotnet, targets = targets.Select(t => new { workload = t.Key, t.Value.Directory, t.Value.Runtime }), hashes = publicationHashes }, token);
            // Publication takes the shared repository lease internally. Acquire exclusive only afterwards.
            await using var repositoryLease = await ExecutionLease.AcquireExclusiveAsync(checkout.RepositoryRoot, TimeSpan.FromSeconds(30), token, output.WriteLine);
            await CheckUnchanged(checkout.RepositoryRoot, plan, publicationHashes, token);
            var groups = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var child in plan.Runs)
            {
                token.ThrowIfCancellationRequested();
                await CheckUnchanged(checkout.RepositoryRoot, plan, publicationHashes, token);
                var target = targets[child.Workload];
                var childDirectory = LabPlanner.OwnedPath(directory, $"runs/{child.Ordinal:D4}");
                Directory.CreateDirectory(childDirectory);
                var input = new LabInput
                {
                    SchemaVersion = 1, RunId = $"{child.Ordinal:D4}", Scenario = child.Scenario, Profile = child.Profile,
                    SourceCommit = plan.SourceCommit, PlanSha256 = planHash, OutputDirectory = childDirectory,
                    RuntimeVersion = target.Runtime, Parameters = child.Parameters, RuntimeConfig = child.RuntimeConfig, Fixtures = child.Fixtures
                };
                var inputBytes = JsonSerializer.SerializeToUtf8Bytes(input, LabProtocol.Json);
                await writer.WriteReplaceAsync(Path.Combine(childDirectory, "input.json"), inputBytes, token);
                var stem = Path.GetFileNameWithoutExtension(child.Workload.Entrypoint);
                var configBytes = LabRuntimePolicy.PrivateConfiguration(Path.Combine(target.Directory, stem + ".runtimeconfig.json"), child.Workload.Framework, target.Runtime, child.RuntimeConfig);
                await writer.WriteReplaceAsync(Path.Combine(childDirectory, "runtimeconfig.json"), configBytes, token);
                var record = records[child.Ordinal - 1] with { Execution = "running" };
                await Write(Path.Combine(childDirectory, "result.json"), record, token);
                records[child.Ordinal - 1] = record;
                output.WriteLine($"Lab {child.Ordinal}/{plan.Runs.Length}: {child.Lab}/{child.Scenario}/{child.Profile} {child.Label}");
                var result = await processes.RunAsync(new ProcessRequest
                {
                    ExecutablePath = dotnet,
                    Arguments = ["exec", "--fx-version", target.Runtime, "--roll-forward", "Disable", "--runtimeconfig", Path.Combine(childDirectory, "runtimeconfig.json"),
                        "--depsfile", Path.Combine(target.Directory, stem + ".deps.json"), Path.Combine(target.Directory, child.Workload.Entrypoint), Path.Combine(childDirectory, "input.json"), Path.Combine(childDirectory, "results.json")],
                    WorkingDirectory = checkout.RepositoryRoot, EnvironmentVariables = environment,
                    StandardOutputLogPath = Path.Combine(childDirectory, "stdout.log"), StandardErrorLogPath = Path.Combine(childDirectory, "stderr.log"), Timeout = TimeSpan.FromSeconds(child.TimeoutSeconds)
                }, token);
                LabPlanner.Require(LabPlanner.HashFile(Path.Combine(childDirectory, "input.json")) == LabProtocol.Hash(inputBytes) &&
                    LabPlanner.HashFile(Path.Combine(childDirectory, "runtimeconfig.json")) == LabProtocol.Hash(configBytes), "Child input/runtimeconfig changed during execution.");
                _ = LabPlanner.OwnedPath(directory, $"runs/{child.Ordinal:D4}/results.json");
                record = Assess(record, input, LabProtocol.Hash(inputBytes), result, Path.Combine(childDirectory, "results.json"));
                if (record.Measurement == "valid" && record.Evidence!.Correctness.ComparisonGroup is { Length: > 0 } group)
                {
                    var checksum = record.Evidence.Correctness.WorkChecksum;
                    if (groups.TryGetValue(group, out var expected) && expected != checksum)
                        record = record with { Measurement = "invalid", Failure = "Semantic checksum differs within the declared comparison group." };
                    else groups[group] = checksum;
                }
                records[child.Ordinal - 1] = record;
                await Write(Path.Combine(childDirectory, "result.json"), record, CancellationToken.None);
                if (record.Measurement != "valid") outcome = OutcomeKind.CommandFailure;
                if (result.Outcome == OutcomeKind.Cancelled) { outcome = OutcomeKind.Cancelled; break; }
                if (result.Outcome is OutcomeKind.InfrastructureFailure or OutcomeKind.ValidationFailure)
                {
                    outcome = OutcomeKind.InfrastructureFailure;
                    throw new IOException("Child isolation/termination could not be established. No successor will start.");
                }
            }
            await CheckUnchanged(checkout.RepositoryRoot, plan, publicationHashes, CancellationToken.None);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { outcome = OutcomeKind.Cancelled; failure = "Lab cancelled."; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            if (outcome == OutcomeKind.Success) outcome = OutcomeKind.InfrastructureFailure;
            failure = ex.Message;
        }
        finally
        {
            if (manifest is not null && directory is not null)
            {
                try
                {
                    await Write(Path.Combine(directory, "review", "summary.json"), new
                    {
                        schemaVersion = 1, plan.Name, outcome = outcome.ToString(), failure,
                        comparisonGrade = false, qualification = "Execution evidence; research interpretation and clean pinned provenance require separate review.",
                        planned = records.Length, completed = records.Count(r => r.Execution is not "not-run" and not "running"),
                        valid = records.Count(r => r.Measurement == "valid"), failed = records.Count(r => r.Measurement == "invalid"),
                        skipped = records.Count(r => r.Execution == "not-run"), runs = records
                    }, CancellationToken.None);
                    var markdown = new StringBuilder($"# Lab {plan.Name}\n\nOutcome: {outcome}. {failure}\n\nSource: {plan.SourceCommit}; dirty: {plan.SourceDirty}. Execution evidence only; no automatic performance qualification.\n\n| Run | Lab/scenario/profile | Execution | Configuration | Measurement |\n| --- | --- | --- | --- | --- |\n");
                    foreach (var record in records) markdown.AppendLine($"| {record.Ordinal:D4} | {record.Lab}/{record.Scenario}/{record.Profile} | {record.Execution} | {record.Configuration} | {record.Measurement} |");
                    await writer.WriteReplaceAsync(Path.Combine(directory, "review", "SUMMARY.md"), Encoding.UTF8.GetBytes(markdown.ToString()), CancellationToken.None);
                    var state = outcome switch
                    {
                        OutcomeKind.Success => RunState.Succeeded,
                        OutcomeKind.Cancelled => RunState.Cancelled,
                        _ => RunState.Failed
                    };
                    await store.FinishAsync(manifest, state, artifacts: ["plan.resolved.json", "preparation.json", "host.json", "review/summary.json", "review/SUMMARY.md"],
                        failure: failure, cancellationToken: CancellationToken.None, childExitCodes: records.Where(r => r.ExitCode.HasValue).Select(r => r.ExitCode!.Value));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { outcome = OutcomeKind.InfrastructureFailure; failure = $"Could not finalise lab evidence: {ex.Message}"; }
            }
        }
        return new(new(outcome, $"Lab {outcome}. Evidence: {directory}", Details: failure), directory);
    }

    internal static LabChildRecord Assess(LabChildRecord record, LabInput input, string inputHash, ProcessResult process, string evidencePath)
    {
        record = record with { Execution = process.Outcome.ToString().ToLowerInvariant(), ExitCode = process.RawExitCode, WallMilliseconds = process.Duration.TotalMilliseconds, Measurement = "invalid", Failure = process.Failure };
        try
        {
            var evidence = LabProtocol.Read<LabEvidence>(evidencePath);
            record = record with { Evidence = evidence, Configuration = evidence.Configuration.Status };
            LabPlanner.Require(process.Outcome == OutcomeKind.Success && process.RawExitCode == 0, "Child did not succeed.");
            LabPlanner.Require(evidence.SchemaVersion == 1 && evidence.RunId == input.RunId && evidence.Scenario == input.Scenario && evidence.Profile == input.Profile && evidence.InputSha256 == inputHash, "Mismatched terminal identity or input hash.");
            LabPlanner.Require(evidence.Runtime.Version == input.RuntimeVersion && evidence.Runtime.ProcessId > 0 && !string.IsNullOrWhiteSpace(evidence.Runtime.FrameworkDescription), "Mismatched runtime identity.");
            LabPlanner.Require(evidence.Correctness.Status == "passed" && IsHash(evidence.Correctness.WorkChecksum), "Missing correctness attestation/checksum.");
            LabPlanner.Require(evidence.Configuration.Status == "verified", "Required configuration is unverified or mismatched.");
            foreach (var setting in input.RuntimeConfig)
                LabPlanner.Require(evidence.Configuration.Observed.TryGetValue(setting.Key, out var actual) && actual.GetRawText() == setting.Value.GetRawText(), $"Missing/mismatched observation: {setting.Key}");
            LabPlanner.Require(evidence.Metrics.Count > 0 && evidence.Metrics.All(p => double.IsFinite(p.Value)), "Missing or non-finite metrics.");
            return record with { Measurement = "valid", Failure = null };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or InvalidOperationException or NullReferenceException or ArgumentException)
        { return record with { Failure = ex.Message }; }
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private Task Write<T>(string path, T value, CancellationToken token) => writer.WriteReplaceAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, LabProtocol.Json), token);
    private async Task CheckUnchanged(string root, LabPlan plan, Dictionary<string, string> publicationHashes, CancellationToken token)
    {
        var current = await captureSource(root, token);
        LabPlanner.Require(current.Commit == plan.SourceCommit && current.Dirty == plan.SourceDirty && current.Fingerprint == plan.SourceFingerprint, "Source changed during the lab batch; comparisons are invalid.");
        foreach (var pair in plan.Inputs.Concat(publicationHashes))
            LabPlanner.Require(File.Exists(pair.Key) && LabPlanner.HashFile(pair.Key) == pair.Value, $"Input/publication changed during the batch: {pair.Key}");
    }
}
