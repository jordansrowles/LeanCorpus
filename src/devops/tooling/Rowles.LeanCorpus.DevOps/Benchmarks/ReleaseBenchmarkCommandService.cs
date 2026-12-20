using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

/// <summary>
/// Runs the same scenarios against each published package. Every (pass, scenario) cell is a fresh process with
/// its own terminal result, so an interrupted run resumes at the first cell without one.
/// </summary>
internal sealed class ReleaseBenchmarkCommandService(
    ArtifactPaths artifactPaths,
    ArtifactRunStore runStore,
    IProcessRunner processRunner,
    IDotNetSdkResolver sdkResolver,
    IRepositoryProvenanceReader provenanceReader,
    Action<string>? progress,
    string dotnetExecutable)
{
    internal const string HarnessProject = "src/devops/benchmarks/Rowles.LeanCorpus.ReleaseBenchmarks/Rowles.LeanCorpus.ReleaseBenchmarks.csproj";
    internal const string TextHarnessProject = "src/devops/benchmarks/Rowles.Text.ReleaseBenchmarks/Rowles.Text.ReleaseBenchmarks.csproj";
    private const string IngestScenario = ReleaseBenchmarkPlan.IngestScenario;
    private const string KnownFailureStatus = "known-failure";
    private const string TextScenario = "analysis";
    private const int SmokeDocuments = 5_000;
    private static readonly TimeSpan LeaseWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SmokeCellLimit = TimeSpan.FromMinutes(10);
    /// <summary>Healthy cells take about 12 minutes at most on 500k articles. The slowest faulty one that still finished took 30.</summary>
    private static readonly TimeSpan MeasuredCellLimit = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<BenchmarkCommandResult> RunAsync(
        CheckoutIdentity checkout, ReleaseBenchmarkCommandOptions options, CancellationToken cancellationToken)
    {
        var passes = ReleaseBenchmarkPlan.Create(ReleaseMatrix.Load(artifactPaths.RepositoryRoot), options.Versions);
        var corpus = Path.GetFullPath(options.CorpusPath ??
            Path.Combine("artifacts", "dataforge", "reference", "leancorpus-wikipedia-en-500k-v1"), artifactPaths.RepositoryRoot);
        var workRoot = Path.GetFullPath(options.WorkPath ?? Path.Combine("artifacts", "benchmark", "release-work"), artifactPaths.RepositoryRoot);
        if (options.Dry)
        {
            progress?.Invoke($"Corpus: {(options.Smoke ? $"{SmokeDocuments} generated smoke documents" : corpus)}");
            progress?.Invoke($"Index directory: {workRoot}");
            foreach (var pass in passes)
            {
                progress?.Invoke($"{pass.Label}: {pass.Engine} {pass.EngineVersion}, {(pass.IsText ? TextScenario : options.Scenarios ?? "all scenarios")}");
                if (!options.Smoke)
                    foreach (var known in pass.KnownFailures ?? [])
                        progress?.Invoke($"{pass.Label} {known.Scenario}: skipped as a known failure. {Describe(known)}");
            }
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.Success, $"Release benchmark plan has {passes.Count} passes."), null, null);
        }

        var inputs = BenchmarkHostIdentity.Capture().ToRunInputs().ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        inputs["versions"] = options.Versions;
        inputs["scenarios"] = options.Scenarios ?? "all";
        inputs["smoke"] = options.Smoke.ToString().ToLowerInvariant();
        inputs["cpuGovernor"] = ReadSetting("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor");
        inputs["cpuTurboDisabled"] = ReadSetting("/sys/devices/system/cpu/intel_pstate/no_turbo");
        if (options.ResumeRunId is { } resumed)
            inputs["resumedFrom"] = resumed.ToString("D");
        var manifest = await runStore.StartAsync("benchmark release", inputs, cancellationToken: cancellationToken).ConfigureAwait(false);
        var run = new RunContext(artifactPaths.GetRunDirectory("benchmark", manifest.RunId), Path.GetFullPath(workRoot), options.Smoke);
        var outcome = OutcomeKind.Success;
        string? failure = null;
        try
        {
            if (inputs["cpuGovernor"] != "performance" && !options.Smoke)
                progress?.Invoke($"Warning: the CPU governor is '{inputs["cpuGovernor"]}', not 'performance'. Timings will vary more.");
            var provenance = await provenanceReader.ReadAsync(checkout, run.Directory, cancellationToken).ConfigureAwait(false);
            if (provenance.Outcome != OutcomeKind.Success || provenance.Commit is not { Length: 40 } commit)
                throw new IOException(provenance.Failure ?? "The harness source commit could not be identified.");
            if (provenance.Dirty && !options.Smoke)
                throw new InvalidDataException("A measured release run needs a clean checkout, so its harness commit identifies exactly what ran.");
            manifest = await runStore.UpdateRunningAsync(manifest, commit, provenance.Branch, provenance.Dirty, cancellationToken: cancellationToken).ConfigureAwait(false);
            var sdk = await sdkResolver.ResolveAsync(checkout, run.Directory, cancellationToken).ConfigureAwait(false);
            if (sdk.Outcome != OutcomeKind.Success)
                throw new IOException(sdk.Failure ?? "The .NET SDK could not be resolved.");
            Directory.CreateDirectory(run.WorkRoot);
            await EnvironmentEvidence.Capture(manifest.RunId, commit, provenance.Branch, provenance.Dirty, sdk.SelectedVersion, "net10.0", run.WorkRoot)
                .WriteAsync(run.Directory, cancellationToken).ConfigureAwait(false);
            run.Artifacts.Add(EnvironmentEvidence.FileName);

            progress?.Invoke("Waiting for the exclusive benchmark host and repository leases.");
            await using var hostLease = await ExecutionLease.AcquireExclusiveAsync(BenchmarkCommandService.BenchmarkHostLeaseRoot, LeaseWait, cancellationToken).ConfigureAwait(false);
            await using var repositoryLease = await ExecutionLease.AcquireExclusiveAsync(artifactPaths.RepositoryRoot, LeaseWait, cancellationToken).ConfigureAwait(false);

            // Every version is built before anything is measured, so a package that no longer restores fails early.
            foreach (var pass in passes.DistinctBy(static pass => pass.BuildKey))
                await BuildAsync(run, pass, cancellationToken).ConfigureAwait(false);
            var scenarios = await ListScenariosAsync(run, passes, options.Scenarios, cancellationToken).ConfigureAwait(false);
            var dataset = await PrepareCorpusAsync(run, passes[0], corpus, cancellationToken).ConfigureAwait(false);
            var identity = new JsonObject
            {
                ["harnessCommit"] = commit,
                ["recordsSha256"] = dataset.Sha256,
                ["queriesSha256"] = await HashAsync(run.QueriesPath, cancellationToken).ConfigureAwait(false),
                ["smoke"] = options.Smoke
            };
            await File.WriteAllTextAsync(run.IdentityPath, identity.ToJsonString(Json), cancellationToken).ConfigureAwait(false);
            if (options.ResumeRunId is { } previous)
                ImportCompletedCells(run, artifactPaths.GetRunDirectory("benchmark", previous), identity);

            foreach (var pass in passes)
                await RunPassAsync(run, pass, pass.IsText ? [TextScenario] : scenarios, cancellationToken).ConfigureAwait(false);

            var summary = Summarise(run, passes, scenarios, identity, dataset, inputs);
            await File.WriteAllTextAsync(Path.Combine(run.Directory, "release-results.json"), summary.Document.ToJsonString(Json), cancellationToken).ConfigureAwait(false);
            run.Artifacts.Add("release-results.json");
            if (summary.Unfinished > 0)
            {
                outcome = OutcomeKind.ValidationFailure;
                failure = $"{summary.Unfinished} of {summary.Cells} cells did not complete. The matrix is incomplete and must not be published.";
            }
            progress?.Invoke(summary.Drift.Count == 0
                ? "Lucene.NET control: no measurement moved by more than 5% between the first and last pass."
                : $"Lucene.NET control: {summary.Drift.Count} measurements moved by more than 5%; the largest is {summary.Drift[0].Measurement} at " +
                  $"{summary.Drift[0].RelativeChange.ToString("+0.0%;-0.0%", CultureInfo.InvariantCulture)}.");
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            (outcome, failure) = (OutcomeKind.Cancelled, exception.Message);
        }
        catch (InvalidDataException exception)
        {
            (outcome, failure) = (OutcomeKind.ValidationFailure, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            (outcome, failure) = (OutcomeKind.InfrastructureFailure, exception.Message);
        }

        var state = outcome switch
        {
            OutcomeKind.Success => RunState.Succeeded,
            OutcomeKind.Cancelled => RunState.Cancelled,
            _ => RunState.Failed
        };
        var finished = await runStore.FinishAsync(manifest, state, artifacts: run.Artifacts, failure: failure,
            cancellationToken: CancellationToken.None, childExitCodes: run.ExitCodes).ConfigureAwait(false);
        return new BenchmarkCommandResult(new CommandResult(outcome, failure is null
            ? $"Release benchmark completed {passes.Count} passes."
            : $"Release benchmark {state.ToString().ToLowerInvariant()}: {failure} Resume it with --resume {manifest.RunId:D}.",
            Details: run.Directory), finished.RunId, run.Directory);
    }

    private async Task BuildAsync(RunContext run, ReleaseBenchmarkPass pass, CancellationToken cancellationToken)
    {
        progress?.Invoke($"Building the harness against {pass.BuildKey}.");
        var project = pass.IsText ? TextHarnessProject : HarnessProject;
        var result = await RunProcessAsync(run,
        [
            "build", Path.Combine(artifactPaths.RepositoryRoot, project), "-c", "Release",
            $"-p:{(pass.IsText ? "RowlesTextVersion" : "LeanCorpusVersion")}={pass.BuildVersion}",
            // Each version needs its own intermediate and output directories, or restores overwrite each other.
            $"-p:ArtifactsPath={BuildRoot(pass)}",
            "-p:RestoreLockedMode=true", "--disable-build-servers", "--tl:off"
        ], "build-" + pass.BuildKey, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        if (result.Outcome != OutcomeKind.Success)
            throw new IOException($"The harness does not build against {pass.BuildKey}. See build-{pass.BuildKey}.stdout.log.");
    }

    private async Task<IReadOnlyList<string>> ListScenariosAsync(
        RunContext run, IReadOnlyList<ReleaseBenchmarkPass> passes, string? selection, CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync(run, [HarnessPath(passes[0]), "list"], "scenarios", TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var known = result.StandardOutputTail.Select(static line => line.Trim()).Where(static line => line.Length > 0).ToArray();
        if (result.Outcome != OutcomeKind.Success || known.Length == 0)
            throw new IOException("The harness did not list its scenarios.");
        // A misspelt entry would otherwise skip nothing and leave the broken cell to run until its time limit.
        var misspelt = passes.SelectMany(static pass => pass.KnownFailures ?? []).Select(static failure => failure.Scenario).Except(known, StringComparer.Ordinal).ToArray();
        if (misspelt.Length > 0)
            throw new InvalidDataException($"{ReleaseMatrix.RelativePath} lists a known failure of unknown scenario {string.Join(", ", misspelt)}.");
        if (selection is null)
            return known;
        var requested = selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var unknown = requested.Except(known, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"Unknown scenario {string.Join(", ", unknown)}. Valid scenarios are {string.Join(", ", known)}.");
        // Later scenarios read the index that single-producer ingest builds.
        requested.Add(IngestScenario);
        return [.. known.Where(requested.Contains)];
    }

    private async Task<CorpusIdentity> PrepareCorpusAsync(RunContext run, ReleaseBenchmarkPass pass, string corpus, CancellationToken cancellationToken)
    {
        CorpusIdentity identity;
        if (run.Smoke)
        {
            run.RecordsPath = Path.Combine(run.Directory, "smoke-records.ndjson");
            await RunHarnessAsync(["smoke-corpus", run.RecordsPath, SmokeDocuments.ToString(CultureInfo.InvariantCulture)], "smoke-corpus").ConfigureAwait(false);
            identity = new CorpusIdentity("smoke", "1", await HashAsync(run.RecordsPath, cancellationToken).ConfigureAwait(false));
        }
        else
        {
            run.RecordsPath = Path.Combine(corpus, "records.ndjson");
            var manifestPath = Path.Combine(corpus, "manifest.json");
            if (!File.Exists(manifestPath) || !File.Exists(run.RecordsPath))
                throw new InvalidDataException($"No DataForge reference at '{corpus}'. Build it with './devops dataforge reference build -Tier 500k'.");
            progress?.Invoke("Checking the corpus against its DataForge manifest.");
            using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false));
            var expected = manifest.RootElement.GetProperty("contentSha256").GetString();
            var source = manifest.RootElement.GetProperty("source");
            identity = new CorpusIdentity(source.GetProperty("datasetId").GetString()!, source.GetProperty("datasetVersion").GetString()!,
                await HashAsync(run.RecordsPath, cancellationToken).ConfigureAwait(false));
            if (identity.Sha256 != expected)
                throw new InvalidDataException("The corpus records do not match their DataForge manifest.");
        }
        progress?.Invoke("Deriving the frozen queries.");
        await RunHarnessAsync(["queries", run.RecordsPath, run.QueriesPath], "queries").ConfigureAwait(false);
        run.Artifacts.Add("queries.json");
        return identity;

        async Task RunHarnessAsync(string[] arguments, string name)
        {
            var result = await RunProcessAsync(run, [HarnessPath(pass), .. arguments], name, TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
            if (result.Outcome != OutcomeKind.Success)
                throw new IOException($"The harness could not prepare {name}. See {name}.stderr.log.");
        }
    }

    private async Task RunPassAsync(RunContext run, ReleaseBenchmarkPass pass, IReadOnlyList<string> scenarios, CancellationToken cancellationToken)
    {
        if (scenarios.All(scenario => IsFinished(run, pass, scenario)))
        {
            progress?.Invoke($"{pass.Label}: already complete.");
            return;
        }
        var work = Path.Combine(run.WorkRoot, pass.Label);
        var index = Path.Combine(work, "index");
        if (!IsFinished(run, pass, IngestScenario) && Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        foreach (var scenario in scenarios)
        {
            // A resumed pass whose index is gone must build it again before the remaining scenarios can read it.
            var rebuild = scenario == IngestScenario && !Directory.Exists(index);
            if (IsFinished(run, pass, scenario) && !rebuild)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            var directory = run.CellDirectory(pass, scenario);
            Directory.CreateDirectory(directory);
            var requestPath = Path.Combine(directory, "request.json");
            var resultPath = Path.Combine(directory, "result.json");
            // The defects only show at full size, so a smoke run still starts these cells.
            if (!run.Smoke && pass.FindKnownFailure(scenario) is { } known)
            {
                await WriteKnownFailureAsync(pass, known, resultPath, cancellationToken).ConfigureAwait(false);
                run.Artifacts.Add(Path.GetRelativePath(run.Directory, resultPath).Replace('\\', '/'));
                progress?.Invoke($"{pass.Label} {scenario}: {KnownFailureStatus}. {Describe(known)}");
                continue;
            }
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                engine = pass.Engine,
                engineVersion = pass.EngineVersion,
                scenario,
                recordsPath = run.RecordsPath,
                queriesPath = run.QueriesPath,
                workDirectory = work,
                artifactsDirectory = Path.Combine(directory, "bdn"),
                smoke = run.Smoke
            }, Json), cancellationToken).ConfigureAwait(false);
            var started = DateTimeOffset.UtcNow;
            var result = await RunProcessAsync(run, [HarnessPath(pass), "run", requestPath, resultPath], $"cells/{pass.Label}/{scenario}/child",
                run.Smoke ? SmokeCellLimit : MeasuredCellLimit, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(resultPath))
                run.Artifacts.Add(Path.GetRelativePath(run.Directory, resultPath).Replace('\\', '/'));
            // One broken cell must not cost the rest of a long run, so it is recorded and the run moves on.
            progress?.Invoke($"{pass.Label} {scenario}: {ReadStatus(resultPath) ?? result.Outcome.ToString()} in {DateTimeOffset.UtcNow - started:hh\\:mm\\:ss}.");
        }
        Directory.Delete(work, recursive: true);
    }

    private static string Describe(ReleaseKnownFailure failure) =>
        $"{failure.Reason} {(failure.FixedIn is null ? "Not fixed in a release yet." : $"Fixed in {failure.FixedIn}.")}";

    /// <summary>Gives a skipped cell the same shape as a measured one, so results show why it has no timing.</summary>
    private static Task WriteKnownFailureAsync(ReleaseBenchmarkPass pass, ReleaseKnownFailure failure, string resultPath, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(resultPath, new JsonObject
        {
            ["schemaVersion"] = 1,
            ["engine"] = pass.Engine,
            ["engineVersion"] = pass.EngineVersion,
            ["scenario"] = failure.Scenario,
            ["status"] = KnownFailureStatus,
            ["failure"] = failure.Reason,
            ["fixedIn"] = failure.FixedIn,
            ["measurements"] = new JsonArray(),
            ["metrics"] = new JsonObject(),
            ["answers"] = new JsonObject()
        }.ToJsonString(Json), cancellationToken);

    /// <summary>Reuses finished cells only when the harness, corpus and queries are exactly the same.</summary>
    private void ImportCompletedCells(RunContext run, string previousDirectory, JsonObject identity)
    {
        var previousIdentity = Path.Combine(previousDirectory, RunContext.IdentityFile);
        if (!File.Exists(previousIdentity) || !JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(previousIdentity)), identity))
            throw new InvalidDataException("The run to resume used a different harness commit, corpus or query set, so its cells cannot be reused.");
        var imported = 0;
        var cells = Path.Combine(previousDirectory, "cells");
        foreach (var resultPath in Directory.Exists(cells) ? Directory.GetFiles(cells, "result.json", SearchOption.AllDirectories) : [])
        {
            if (!IsFinishedStatus(ReadStatus(resultPath)))
                continue;
            var source = Path.GetDirectoryName(resultPath)!;
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(run.Directory, Path.GetRelativePath(previousDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            run.Artifacts.Add(Path.GetRelativePath(previousDirectory, resultPath).Replace('\\', '/'));
            imported++;
        }
        progress?.Invoke($"Resumed with {imported} finished cells.");
    }

    private static (JsonObject Document, int Cells, int Unfinished, IReadOnlyList<ReleaseDrift> Drift) Summarise(
        RunContext run, IReadOnlyList<ReleaseBenchmarkPass> passes, IReadOnlyList<string> scenarios, JsonObject identity,
        CorpusIdentity dataset, IReadOnlyDictionary<string, string> host)
    {
        int cells = 0, unfinished = 0;
        var passNodes = new JsonArray();
        var means = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        foreach (var pass in passes)
        {
            var cellNodes = new JsonArray();
            var passMeans = means[pass.Label] = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var scenario in pass.IsText ? [TextScenario] : scenarios)
            {
                cells++;
                var path = Path.Combine(run.CellDirectory(pass, scenario), "result.json");
                if (!IsFinishedStatus(ReadStatus(path)))
                    unfinished++;
                if (!File.Exists(path))
                {
                    cellNodes.Add(new JsonObject { ["scenario"] = scenario, ["status"] = "missing" });
                    continue;
                }
                var cell = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
                // Full result lists stay in the cell evidence. The curated file needs only their identity.
                foreach (var answer in cell["answers"]!.AsObject())
                    answer.Value!.AsObject().Remove("results");
                foreach (var measurement in cell["measurements"]!.AsArray())
                    passMeans[$"{scenario}/{measurement!["name"]}"] = measurement["meanNanoseconds"]!.GetValue<double>();
                cellNodes.Add(cell);
            }
            passNodes.Add(new JsonObject { ["label"] = pass.Label, ["engine"] = pass.Engine, ["engineVersion"] = pass.EngineVersion, ["cells"] = cellNodes });
        }
        var drift = ReleaseBenchmarkPlan.FindDrift(means[ReleaseBenchmarkPlan.FirstControl], means[ReleaseBenchmarkPlan.LastControl]);
        return (new JsonObject
        {
            ["schemaVersion"] = 1,
            ["complete"] = unfinished == 0,
            ["identity"] = identity.DeepClone(),
            ["dataset"] = JsonSerializer.SerializeToNode(dataset, Json),
            ["host"] = JsonSerializer.SerializeToNode(host, Json),
            ["controlDrift"] = JsonSerializer.SerializeToNode(drift, Json),
            ["passes"] = passNodes
        }, cells, unfinished, drift);
    }

    private static bool IsFinished(RunContext run, ReleaseBenchmarkPass pass, string scenario) =>
        IsFinishedStatus(ReadStatus(Path.Combine(run.CellDirectory(pass, scenario), "result.json")));

    private static bool IsFinishedStatus(string? status) => status is "completed" or "not-supported" or KnownFailureStatus;

    private static string? ReadStatus(string resultPath)
    {
        if (!File.Exists(resultPath))
            return null;
        using var document = JsonDocument.Parse(File.ReadAllBytes(resultPath));
        return document.RootElement.GetProperty("status").GetString();
    }

    private async Task<ProcessResult> RunProcessAsync(RunContext run, IReadOnlyList<string> arguments, string name, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await processRunner.RunAsync(new ProcessRequest
        {
            ExecutablePath = dotnetExecutable,
            Arguments = arguments,
            WorkingDirectory = artifactPaths.RepositoryRoot,
            StandardOutputLogPath = Path.Combine(run.Directory, name + ".stdout.log"),
            StandardErrorLogPath = Path.Combine(run.Directory, name + ".stderr.log"),
            Timeout = timeout
        }, cancellationToken).ConfigureAwait(false);
        run.Artifacts.Add(name + ".stdout.log");
        run.Artifacts.Add(name + ".stderr.log");
        if (result.RawExitCode is { } exitCode)
            run.ExitCodes.Add(exitCode);
        return result;
    }

    private string BuildRoot(ReleaseBenchmarkPass pass) =>
        Path.Combine(artifactPaths.RepositoryRoot, "artifacts", "release-benchmarks", pass.BuildKey);

    private string HarnessPath(ReleaseBenchmarkPass pass)
    {
        var name = Path.GetFileNameWithoutExtension(pass.IsText ? TextHarnessProject : HarnessProject);
        return Path.Combine(BuildRoot(pass), "bin", name, "release", name + ".dll");
    }

    private static string ReadSetting(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return "unknown"; }
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private sealed record CorpusIdentity(string DatasetId, string DatasetVersion, string Sha256);

    private sealed class RunContext(string directory, string workRoot, bool smoke)
    {
        public const string IdentityFile = "release-identity.json";

        public string Directory { get; } = directory;
        public string WorkRoot { get; } = workRoot;
        public bool Smoke { get; } = smoke;
        public string RecordsPath { get; set; } = string.Empty;
        public string QueriesPath { get; } = Path.Combine(directory, "queries.json");
        public string IdentityPath { get; } = Path.Combine(directory, IdentityFile);
        public List<string> Artifacts { get; } = [IdentityFile];
        public List<int> ExitCodes { get; } = [];

        public string CellDirectory(ReleaseBenchmarkPass pass, string scenario) => Path.Combine(Directory, "cells", pass.Label, scenario);
    }
}
