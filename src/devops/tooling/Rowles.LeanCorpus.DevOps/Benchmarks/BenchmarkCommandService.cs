using System.Text.Json;
using LibGit2Sharp;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Data;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

internal sealed partial class BenchmarkCommandService(
    ArtifactPaths artifactPaths,
    ArtifactRunStore runStore,
    IProcessRunner processRunner,
    IDotNetSdkResolver sdkResolver,
    IRepositoryProvenanceReader provenanceReader,
    Action<string>? progress = null,
    Action<string>? errorOutput = null,
    string dotnetExecutable = "dotnet")
{
    internal static readonly string BenchmarkHostLeaseRoot = Path.Combine(Path.GetTempPath(), "LeanCorpus.DevOps.BenchmarkHost");
    private static readonly TimeSpan BenchmarkLeaseWait = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public async Task<BenchmarkCommandResult> RunAsync(BenchmarkCommandRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Options.Workload is not null)
            return await new BenchmarkWorkloadCommandService(artifactPaths, runStore, processRunner,
                sdkResolver, provenanceReader, progress, errorOutput, dotnetExecutable)
                .RunAsync(request, cancellationToken).ConfigureAwait(false);
        var configuration = new ConfigurationLoader(artifactPaths.RepositoryRoot).Load();
        if (request.Options.List)
        {
            var suites = configuration.BenchmarkProjects.Keys
                .Concat(configuration.BenchmarkSuites.Keys)
                .Append("all")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase);
            progress?.Invoke("Available benchmark suites: " + string.Join(", ", suites));
            progress?.Invoke("Available strategies: " + string.Join(", ", configuration.BenchmarkStrategies.Keys.OrderBy(static value => value, StringComparer.Ordinal)));
            progress?.Invoke("Datasets: " + string.Join(", ", new[] { configuration.DefaultBenchmarkDataset }
                .Concat(configuration.BenchmarkDatasets.Keys)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static value => value, StringComparer.Ordinal)));
            progress?.Invoke("Benchmark projects: " + string.Join(", ", configuration.BenchmarkProjects
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => $"{pair.Key} ({pair.Value.DisplayName})")));
            progress?.Invoke("Profiles: " + string.Join(", ", configuration.BenchmarkCases.Select(static item => item.DatasetProfile)
                .Distinct(StringComparer.Ordinal).OrderBy(static value => value, StringComparer.Ordinal)));
            progress?.Invoke("Engines: " + string.Join(", ", configuration.BenchmarkCases.Select(static item => item.EngineId)
                .Distinct(StringComparer.Ordinal).OrderBy(static value => value, StringComparer.Ordinal)));
            progress?.Invoke("Workloads: " + string.Join(", ", configuration.BenchmarkCases.Select(static item => item.WorkloadId)
                .Distinct(StringComparer.Ordinal).OrderBy(static value => value, StringComparer.Ordinal)));
            progress?.Invoke("Cases: " + string.Join(", ", configuration.BenchmarkCases.Select(static item => item.Id)
                .OrderBy(static value => value, StringComparer.Ordinal)));
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.Success, "Benchmark options listed."), null, null);
        }

        BenchmarkExecutionPlan plan;
        try
        {
            var changedPaths = request.Options.Suite.Equals("affected", StringComparison.OrdinalIgnoreCase)
                ? ReadChangedPaths(request.Checkout.RepositoryRoot)
                : null;
            plan = BenchmarkCommandPlanner.Create(request.Options, configuration, artifactPaths.RepositoryRoot, changedPaths);
        }
        catch (InvalidOperationException exception)
        {
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), null, null);
        }

        if (request.Options.PrepareData)
        {
            using var httpClient = new HttpClient();
            var download = await new GutenbergDownloadService(httpClient, progress).DownloadAsync(new GutenbergDownloadRequest
            {
                RepositoryRoot = artifactPaths.RepositoryRoot,
                BookCount = request.Options.BookCount
            }, cancellationToken).ConfigureAwait(false);
            if (download.CommandResult.Outcome != OutcomeKind.Success)
                return new BenchmarkCommandResult(download.CommandResult, null, null);
        }

        if (request.Options.Dry)
        {
            progress?.Invoke(FormatTimeoutBudget(plan.TimeoutBudget));
            if (plan.SelectedCaseCount > 0)
                progress?.Invoke($"Bounded manifest selection: {plan.SelectedCaseCount} cases across {plan.SelectedCaseIds.Count} families; budget {plan.CaseBudget}. Cases: {string.Join(", ", plan.SelectedCaseIds)}.");
            foreach (var invocation in plan.Invocations)
            {
                if (invocation.ParameterValues is { Count: > 0 } parameterValues)
                    progress?.Invoke($"Benchmark parameter selection for {invocation.ProjectKey}/{invocation.BenchmarkClass}: {JsonSerializer.Serialize(parameterValues)}; documentCount={invocation.DocumentCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "from parameters"}.");
                progress?.Invoke("dotnet " + string.Join(" ", QuoteArguments(BuildDotNetBuildArguments(invocation, plan))));
                progress?.Invoke("dotnet " + string.Join(" ", QuoteArguments(BuildDotNetArguments(invocation, plan))));
            }
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.Success, "Benchmark dry run completed; no benchmark targets were executed."), null, null);
        }

        if (plan.SelectedCaseCount > 0)
            progress?.Invoke($"Bounded manifest selection: {plan.SelectedCaseCount} cases across {plan.SelectedCaseIds.Count} families; budget {plan.CaseBudget}. Cases: {string.Join(", ", plan.SelectedCaseIds)}.");
        progress?.Invoke(FormatTimeoutBudget(plan.TimeoutBudget));

        if (request.Options.SourceManifest is { } sourceManifest && !File.Exists(ResolvePath(sourceManifest, artifactPaths.RepositoryRoot)))
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.ValidationFailure, $"Source manifest '{sourceManifest}' does not exist."), null, null);
        if (request.Options.GcDump && !await IsDotNetToolAvailableAsync(request.Checkout, cancellationToken).ConfigureAwait(false))
            return new BenchmarkCommandResult(new CommandResult(OutcomeKind.ValidationFailure, "The dotnet-gcdump tool is required for --gc-dump."), null, null);

        var hostIdentity = BenchmarkHostIdentity.Capture();
        var runInputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["suite"] = plan.Suite,
            ["strategy"] = plan.Strategy,
            ["tieredPgo"] = TieredPgoValue,
            ["framework"] = plan.Framework,
            ["dataset"] = plan.Dataset,
            ["documentCount"] = plan.DocumentCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["projectKeys"] = string.Join(",", plan.Invocations.Select(static invocation => invocation.ProjectKey).Distinct(StringComparer.Ordinal)),
            ["aggregateTimeoutMinutes"] = plan.TimeoutBudget.AggregateTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["aggregateTimeoutSource"] = plan.TimeoutBudget.AggregateTimeoutSource,
            ["buildTimeoutMinutes"] = plan.TimeoutBudget.BuildTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["projectTimeoutMinutes"] = plan.TimeoutBudget.ProjectTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["selectedCaseIds"] = JsonSerializer.Serialize(plan.SelectedCaseIds),
            ["selectedCaseInvocations"] = JsonSerializer.Serialize(plan.Invocations
                .Where(static invocation => invocation.ParameterValues is not null)
                .Select(static invocation => new
                {
                    invocation.ProjectKey,
                    invocation.BenchmarkClass,
                    invocation.BenchmarkFilter,
                    invocation.ParameterValues,
                    invocation.DocumentCount
                })),
            ["arguments"] = JsonSerializer.Serialize(request.Options.Arguments),
            ["referencePath"] = plan.ReferencePath ?? string.Empty,
            ["sourceCommit"] = request.Options.SourceCommit ?? string.Empty,
            ["sourceRef"] = request.Options.SourceRef ?? string.Empty,
            ["sourceManifest"] = request.Options.SourceManifest is null ? string.Empty : ResolvePath(request.Options.SourceManifest, artifactPaths.RepositoryRoot),
            ["controlled"] = request.Options.Controlled.ToString().ToLowerInvariant(),
            ["corpusOnly"] = plan.CorpusOnly.ToString().ToLowerInvariant(),
            ["gcDump"] = request.Options.GcDump.ToString().ToLowerInvariant(),
            ["benchmarkLock"] = "host-exclusive"
        };
        foreach (var (name, value) in hostIdentity.ToRunInputs())
            runInputs[name] = value;
        runInputs["identityStatus"] = "Pending";
        runInputs["qualificationState"] = "Unqualified";
        runInputs["eligibleForRatio"] = "false";
        runInputs["comparable"] = "false";
        runInputs["qualificationReasonCodes"] = JsonSerializer.Serialize(new[] { "IdentityValidationPending" });
        if (plan.Suite == "affected")
        {
            runInputs["affectedPaths"] = JsonSerializer.Serialize(plan.AffectedPaths);
            runInputs["affectedGroups"] = JsonSerializer.Serialize(plan.AffectedGroups);
        }
        var manifest = await runStore.StartAsync("benchmark", runInputs, cancellationToken: cancellationToken).ConfigureAwait(false);
        var runDirectory = artifactPaths.GetRunDirectory("benchmark", manifest.RunId);
        var childExitCodes = new List<int>();
        var artifacts = new List<string>();
        var results = new List<BenchmarkProjectResult>();
        var failure = (OutcomeKind?)null;
        string? failureDetails = null;
        using var runTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(plan.TimeoutBudget.AggregateTimeoutMinutes));
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runTimeout.Token);
        var runToken = runCancellation.Token;
        var runStartedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        string? timeoutSource = null;

        try
        {
            var provenance = await provenanceReader.ReadAsync(request.Checkout, runDirectory, runToken).ConfigureAwait(false);
            if (provenance.Outcome != OutcomeKind.Success)
                return await FinishAsync(manifest, runDirectory, OutcomeKind.InfrastructureFailure, provenance.Failure, childExitCodes, artifacts, results).ConfigureAwait(false);
            manifest = await runStore.UpdateRunningAsync(manifest, provenance.Commit, provenance.Branch, provenance.Dirty,
                cancellationToken: runToken).ConfigureAwait(false);

            var sdk = await sdkResolver.ResolveAsync(request.Checkout, runDirectory, runToken).ConfigureAwait(false);
            if (sdk.Outcome != OutcomeKind.Success)
                return await FinishAsync(manifest, runDirectory, sdk.Outcome, sdk.Failure, childExitCodes, artifacts, results).ConfigureAwait(false);
            manifest = await runStore.UpdateRunningAsync(manifest, provenance.Commit, provenance.Branch, provenance.Dirty,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["dotnet-sdk-requested"] = sdk.RequestedVersion ?? string.Empty,
                    ["dotnet-sdk-selected"] = sdk.SelectedVersion ?? string.Empty,
                    ["dotnet-sdk-roll-forward"] = sdk.RollForward ?? "default"
                }, runToken).ConfigureAwait(false);

            // Environment evidence (ADR055): what machine and storage stack produced these results.
            var environment = EnvironmentEvidence.Capture(manifest.RunId, provenance.Commit, provenance.Branch, provenance.Dirty,
                sdk.SelectedVersion, plan.Framework, artifactPaths.RepositoryRoot);
            await environment.WriteAsync(runDirectory, runToken).ConfigureAwait(false);
            artifacts.Add(EnvironmentEvidence.FileName);
            _environmentInstanceId = environment.EnvironmentInstanceId;

            var referenceIdentity = plan.Dataset == "wikipedia"
                ? await VerifyWikipediaReferenceAsync(request.Checkout, plan, runDirectory, artifacts, childExitCodes, runToken).ConfigureAwait(false)
                : null;
            if (plan.Dataset == "wikipedia" && referenceIdentity is null)
                return await FinishAsync(manifest, runDirectory, OutcomeKind.InfrastructureFailure,
                    "The frozen Wikipedia reference could not be verified.", childExitCodes, artifacts, results).ConfigureAwait(false);

            progress?.Invoke("Waiting for the exclusive benchmark host lease.");
            await using var hostLease = await ExecutionLease.AcquireExclusiveAsync(
                BenchmarkHostLeaseRoot, BenchmarkLeaseWait, runToken).ConfigureAwait(false);
            progress?.Invoke("Benchmark host lease acquired; waiting for the exclusive repository lease.");
            await using var repositoryLease = await ExecutionLease.AcquireExclusiveAsync(
                artifactPaths.RepositoryRoot, BenchmarkLeaseWait, runToken).ConfigureAwait(false);
            progress?.Invoke("Exclusive benchmark host and repository leases acquired.");

            foreach (var (invocation, index) in plan.Invocations.Select((value, index) => (value, index)))
            {
                runToken.ThrowIfCancellationRequested();
                var projectDirectory = Path.Combine(runDirectory, invocation.ProjectKey, index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(projectDirectory);
                var buildStdout = Path.Combine(projectDirectory, "build.stdout.log");
                var buildStderr = Path.Combine(projectDirectory, "build.stderr.log");
                var stdout = Path.Combine(projectDirectory, "process.stdout.log");
                var stderr = Path.Combine(projectDirectory, "process.stderr.log");
                var invocationName = invocation.BenchmarkClass is null
                    ? invocation.ProjectKey
                    : $"{invocation.ProjectKey}/{invocation.BenchmarkClass}" +
                      (invocation.BenchmarkFilter is null ? string.Empty : $" {invocation.BenchmarkFilter}");
                progress?.Invoke($"Building benchmark target {invocationName} ({index + 1}/{plan.Invocations.Count}; build deadline {plan.TimeoutBudget.BuildTimeoutMinutes} min; aggregate remaining {RemainingMinutes(plan.TimeoutBudget.AggregateTimeoutMinutes, runStartedTimestamp)} min).");
                var build = await processRunner.RunAsync(new ProcessRequest
                {
                    ExecutablePath = dotnetExecutable,
                    Arguments = BuildDotNetBuildArguments(invocation, plan),
                    WorkingDirectory = artifactPaths.RepositoryRoot,
                    StandardOutputLogPath = buildStdout,
                    StandardErrorLogPath = buildStderr,
                    EnvironmentVariables = BuildEnvironment(manifest, projectDirectory, request.Options, plan, invocation),
                    Timeout = TimeSpan.FromMinutes(plan.TimeoutBudget.BuildTimeoutMinutes),
                    ProgressInterval = TimeSpan.FromSeconds(60),
                    Progress = value => progress?.Invoke(
                        $"Benchmark build target {invocationName} is still running " +
                        $"({value.Elapsed:hh\\:mm\\:ss} elapsed; {RemainingMinutes(plan.TimeoutBudget.BuildTimeoutMinutes, value.Elapsed)} min build budget and {RemainingMinutes(plan.TimeoutBudget.AggregateTimeoutMinutes, runStartedTimestamp)} min aggregate budget remain; {index}/{plan.Invocations.Count} invocations completed; " +
                        $"{value.StandardOutputLineCount} stdout and {value.StandardErrorLineCount} stderr lines; " +
                        $"last stdout: {value.LastStandardOutputLine ?? "<none>"}; " +
                        $"last stderr: {value.LastStandardErrorLine ?? "<none>"}).")
                }, runToken).ConfigureAwait(false);
                if (build.RawExitCode is int buildExitCode)
                    childExitCodes.Add(buildExitCode);
                artifacts.Add(Relative(runDirectory, buildStdout));
                artifacts.Add(Relative(runDirectory, buildStderr));
                foreach (var line in build.StandardOutputTail)
                    progress?.Invoke(line);
                foreach (var line in build.StandardErrorTail)
                    errorOutput?.Invoke(line);

                if (build.Outcome != OutcomeKind.Success)
                {
                    if (build.Outcome == OutcomeKind.Cancelled && runToken.IsCancellationRequested)
                    {
                        timeoutSource = runTimeout.IsCancellationRequested ? "aggregate" : "external-cancellation";
                        results.Add(new BenchmarkProjectResult(invocationName, "Interrupted", build.RawExitCode,
                            Relative(runDirectory, projectDirectory), build.Failure, BuildDuration: build.Duration,
                            TimeoutSource: timeoutSource));
                        runToken.ThrowIfCancellationRequested();
                    }
                    var buildTimeoutSource = build.Outcome == OutcomeKind.Timeout ? "build" : null;
                    if (buildTimeoutSource is not null)
                        timeoutSource = buildTimeoutSource;
                    results.Add(new BenchmarkProjectResult(invocationName,
                        build.Outcome == OutcomeKind.Timeout ? "Interrupted" : "Failed", build.RawExitCode,
                        Relative(runDirectory, projectDirectory), build.Failure, BuildDuration: build.Duration,
                        TimeoutSource: buildTimeoutSource));
                    failure = build.Outcome;
                    failureDetails = build.Failure ?? $"Building benchmark target '{invocationName}' exited with code {build.RawExitCode}.";
                    break;
                }

                progress?.Invoke($"Running benchmark target {invocationName} ({index + 1}/{plan.Invocations.Count}; project deadline {plan.TimeoutBudget.ProjectTimeoutMinutes} min; aggregate remaining {RemainingMinutes(plan.TimeoutBudget.AggregateTimeoutMinutes, runStartedTimestamp)} min).");
                var process = await processRunner.RunAsync(new ProcessRequest
                {
                    ExecutablePath = dotnetExecutable,
                    Arguments = BuildDotNetArguments(invocation, plan),
                    WorkingDirectory = artifactPaths.RepositoryRoot,
                    StandardOutputLogPath = stdout,
                    StandardErrorLogPath = stderr,
                    EnvironmentVariables = BuildEnvironment(manifest, projectDirectory, request.Options, plan, invocation),
                    Timeout = TimeSpan.FromMinutes(plan.TimeoutBudget.ProjectTimeoutMinutes),
                    ProgressInterval = TimeSpan.FromSeconds(60),
                    Progress = value => progress?.Invoke(
                        $"Benchmark target {invocationName} is still running " +
                        $"({value.Elapsed:hh\\:mm\\:ss} elapsed; {RemainingMinutes(plan.TimeoutBudget.ProjectTimeoutMinutes, value.Elapsed)} min project budget and {RemainingMinutes(plan.TimeoutBudget.AggregateTimeoutMinutes, runStartedTimestamp)} min aggregate budget remain; {index}/{plan.Invocations.Count} invocations completed; " +
                        $"{value.StandardOutputLineCount} stdout and {value.StandardErrorLineCount} stderr lines; " +
                        $"last stdout: {value.LastStandardOutputLine ?? "<none>"}; " +
                        $"last stderr: {value.LastStandardErrorLine ?? "<none>"}).")
                }, runToken).ConfigureAwait(false);
                if (process.RawExitCode is int exitCode)
                    childExitCodes.Add(exitCode);
                artifacts.Add(Relative(runDirectory, stdout));
                artifacts.Add(Relative(runDirectory, stderr));
                foreach (var line in process.StandardOutputTail)
                    progress?.Invoke(line);
                foreach (var line in process.StandardErrorTail)
                    errorOutput?.Invoke(line);

                if (process.Outcome != OutcomeKind.Success)
                {
                    if (process.Outcome == OutcomeKind.Cancelled && runToken.IsCancellationRequested)
                    {
                        timeoutSource = runTimeout.IsCancellationRequested ? "aggregate" : "external-cancellation";
                        results.Add(new BenchmarkProjectResult(invocationName, "Interrupted", process.RawExitCode,
                            Relative(runDirectory, projectDirectory), process.Failure, BuildDuration: build.Duration,
                            RunDuration: process.Duration, TimeoutSource: timeoutSource));
                        runToken.ThrowIfCancellationRequested();
                    }
                    var projectTimeoutSource = process.Outcome == OutcomeKind.Timeout ? "project" : null;
                    if (projectTimeoutSource is not null)
                        timeoutSource = projectTimeoutSource;
                    results.Add(new BenchmarkProjectResult(invocationName,
                        process.Outcome == OutcomeKind.Timeout ? "Interrupted" : "Failed", process.RawExitCode,
                        Relative(runDirectory, projectDirectory), process.Failure, BuildDuration: build.Duration,
                        RunDuration: process.Duration, TimeoutSource: projectTimeoutSource));
                    var childFailureDetails = process.Failure ?? $"Benchmark target '{invocationName}' exited with code {process.RawExitCode}.";
                    if (!ContinuesCampaignAfterChildFailure(process.Outcome))
                    {
                        // A stopping failure is the more severe outcome, so it replaces an earlier case failure.
                        failure = process.Outcome;
                        failureDetails = childFailureDetails;
                        break;
                    }

                    failure ??= process.Outcome;
                    failureDetails ??= childFailureDetails;
                    progress?.Invoke($"Benchmark target {invocationName} failed; continuing with the remaining targets. The run will report a failure.");
                    continue;
                }

                var resultError = ValidateResults(invocation.ProjectKey, projectDirectory)
                    ?? StoreEvidenceFiles.Collect(runDirectory, projectDirectory, artifacts);
                if (resultError is not null)
                {
                    results.Add(new BenchmarkProjectResult(invocationName, "Incomplete", process.RawExitCode,
                        Relative(runDirectory, projectDirectory), resultError, BuildDuration: build.Duration,
                        RunDuration: process.Duration));
                    failure = OutcomeKind.InfrastructureFailure;
                    failureDetails = resultError;
                    break;
                }
                results.Add(new BenchmarkProjectResult(invocationName, "Passed", process.RawExitCode,
                    Relative(runDirectory, projectDirectory), null, BuildDuration: build.Duration,
                    RunDuration: process.Duration));
            }

            var identityEvidence = await WriteReportsAsync(runDirectory, manifest, hostIdentity, plan, configuration.BenchmarkCases, results,
                failure ?? OutcomeKind.Success, referenceIdentity, artifacts, runToken, timeoutSource).ConfigureAwait(false);
            AddCoreReportArtifacts(runDirectory, identityEvidence, artifacts);
            artifacts.Add("run-report.json");
            artifacts.Add("report.md");
            if (failure is null)
                return await FinishAsync(manifest, runDirectory, OutcomeKind.Success, null, childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
            return await FinishAsync(manifest, runDirectory, failure.Value, failureDetails, childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (runTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            timeoutSource = "aggregate";
            var identityEvidence = await WriteReportsAsync(runDirectory, manifest, hostIdentity, plan, configuration.BenchmarkCases, results,
                OutcomeKind.Timeout, null, artifacts, CancellationToken.None, timeoutSource).ConfigureAwait(false);
            AddCoreReportArtifacts(runDirectory, identityEvidence, artifacts);
            artifacts.AddRange(["run-report.json", "report.md"]);
            return await FinishAsync(manifest, runDirectory, OutcomeKind.Timeout,
                $"Benchmark run exceeded its {plan.TimeoutBudget.AggregateTimeoutMinutes}-minute aggregate budget. {exception.Message}", childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            timeoutSource = "external-cancellation";
            var identityEvidence = await WriteReportsAsync(runDirectory, manifest, hostIdentity, plan, configuration.BenchmarkCases, results,
                OutcomeKind.Cancelled, null, artifacts, CancellationToken.None, timeoutSource).ConfigureAwait(false);
            AddCoreReportArtifacts(runDirectory, identityEvidence, artifacts);
            artifacts.AddRange(["run-report.json", "report.md"]);
            return await FinishAsync(manifest, runDirectory, OutcomeKind.Cancelled, exception.Message, childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            timeoutSource = "lease";
            var identityEvidence = await WriteReportsAsync(runDirectory, manifest, hostIdentity, plan, configuration.BenchmarkCases, results,
                OutcomeKind.Timeout, null, artifacts, CancellationToken.None, timeoutSource).ConfigureAwait(false);
            AddCoreReportArtifacts(runDirectory, identityEvidence, artifacts);
            artifacts.AddRange(["run-report.json", "report.md"]);
            return await FinishAsync(manifest, runDirectory, OutcomeKind.Timeout,
                $"Benchmark execution could not acquire its exclusive lease within {BenchmarkLeaseWait.TotalMinutes:0} minutes. {exception.Message}", childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            var identityEvidence = await WriteReportsAsync(runDirectory, manifest, hostIdentity, plan, configuration.BenchmarkCases, results,
                OutcomeKind.InfrastructureFailure, null, artifacts, CancellationToken.None, timeoutSource).ConfigureAwait(false);
            AddCoreReportArtifacts(runDirectory, identityEvidence, artifacts);
            artifacts.AddRange(["run-report.json", "report.md"]);
            return await FinishAsync(manifest, runDirectory, OutcomeKind.InfrastructureFailure, exception.Message, childExitCodes, artifacts, results, identityEvidence).ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<string, object?>?> VerifyWikipediaReferenceAsync(
        CheckoutIdentity checkout,
        BenchmarkExecutionPlan plan,
        string runDirectory,
        List<string> artifacts,
        List<int> childExitCodes,
        CancellationToken cancellationToken)
    {
        var toolProject = RepositoryProjectCatalog.GetExistingProjectPath(artifactPaths.RepositoryRoot, RepositoryProjectRole.DataForgeTool);
        var stdout = Path.Combine(runDirectory, "wikipedia-reference.stdout.log");
        var stderr = Path.Combine(runDirectory, "wikipedia-reference.stderr.log");
        var result = await processRunner.RunAsync(new ProcessRequest
        {
            ExecutablePath = dotnetExecutable,
            Arguments = ["run", "--project", toolProject, "--framework", "net10.0", "--configuration", "Release", "--", "reference", "verify", "-ReferencePath", plan.ReferencePath!],
            WorkingDirectory = checkout.RepositoryRoot,
            StandardOutputLogPath = stdout,
            StandardErrorLogPath = stderr,
            Timeout = TimeSpan.FromMinutes(10),
            ProgressInterval = TimeSpan.FromSeconds(30),
            Progress = value => progress?.Invoke($"Verifying the frozen Wikipedia reference ({value.Elapsed:hh\\:mm\\:ss}).")
        }, cancellationToken).ConfigureAwait(false);
        if (result.RawExitCode is int exitCode)
            childExitCodes.Add(exitCode);
        artifacts.Add(Relative(runDirectory, stdout));
        artifacts.Add(Relative(runDirectory, stderr));
        if (result.Outcome != OutcomeKind.Success)
            return null;

        var referenceIdentity = DataForgeQualificationEvidence.ReadReferenceIdentity(plan.ReferencePath!, out var failure);
        if (referenceIdentity is null)
            throw new InvalidDataException(failure ?? "The verified artefact manifest does not identify the required Wikipedia reference.");
        var identity = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sourceKind"] = referenceIdentity.SourceKind,
            ["datasetId"] = referenceIdentity.DatasetId,
            ["datasetVersion"] = referenceIdentity.DatasetVersion,
            ["recordCount"] = referenceIdentity.RecordCount,
            ["logicalByteCount"] = referenceIdentity.LogicalByteCount,
            ["contentSha256"] = referenceIdentity.ContentSha256,
            ["artefactSha256"] = referenceIdentity.ArtefactSha256,
            ["dumpDate"] = referenceIdentity.DumpDate,
            ["primarySha1"] = referenceIdentity.PrimarySha1,
            ["indexSha1"] = referenceIdentity.IndexSha1
        };
        return identity;
    }

    /// <summary>
    /// Whether the campaign carries on after a benchmark child ends unsuccessfully. Only an ordinary
    /// non-zero exit continues. Timeouts, cancellation and infrastructure problems stop the campaign,
    /// and continuing never changes the overall failure.
    /// </summary>
    internal static bool ContinuesCampaignAfterChildFailure(OutcomeKind outcome)
        => outcome == OutcomeKind.CommandFailure;

    /// <summary>The runtime tiered PGO variable that every benchmark child receives.</summary>
    internal const string TieredPgoVariable = "DOTNET_TieredPGO";

    /// <summary>Tiered PGO is enabled for benchmark children, matching the runtime default.</summary>
    internal const string TieredPgoValue = "1";

    internal IReadOnlyDictionary<string, string?> BuildEnvironment(
        RunManifest manifest,
        string artifactDirectory,
        BenchmarkCommandOptions options,
        BenchmarkExecutionPlan plan,
        BenchmarkInvocation invocation)
    {
        var sourceManifest = options.SourceManifest is null ? string.Empty : ResolvePath(options.SourceManifest, artifactPaths.RepositoryRoot);
        string documentCount = invocation.ParameterValues is not null &&
            invocation.ParameterValues.TryGetValue("DocumentCount", out var selectedDocumentCounts)
                ? selectedDocumentCounts.Length == 1 ? selectedDocumentCounts[0] : string.Empty
                : invocation.DocumentCount is > 0
                    ? invocation.DocumentCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : plan.DocumentCount > 0
                        ? plan.DocumentCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : string.Empty;
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["LEANCORPUS_RUN_ID"] = manifest.RunId.ToString("D"),
            ["LEANCORPUS_ARTIFACT_DIR"] = artifactDirectory,
            ["BENCH_DATASET_MODE"] = plan.Dataset,
            ["BENCH_REFERENCE_PATH"] = plan.ReferencePath ?? string.Empty,
            ["BENCH_DOC_COUNT"] = documentCount,
            ["LEANCORPUS_BENCHMARK_PARAMETER_FILTER"] = invocation.ParameterValues is { Count: > 0 } parameterValues
                ? JsonSerializer.Serialize(parameterValues)
                : string.Empty,
            ["BENCH_SOURCE_COMMIT"] = manifest.SourceCommit ?? options.SourceCommit ?? string.Empty,
            ["BENCH_SOURCE_REF"] = options.SourceRef ?? manifest.SourceBranch ?? string.Empty,
            ["BENCH_SOURCE_MANIFEST"] = sourceManifest,
            [TieredPgoVariable] = TieredPgoValue,
            [EnvironmentEvidence.InstanceOverrideVariable] = _environmentInstanceId ?? string.Empty
        };
    }

    // Set once the run's environment evidence is captured, so children record the same instance.
    private string? _environmentInstanceId;

    private static IReadOnlyList<string> BuildDotNetBuildArguments(BenchmarkInvocation invocation, BenchmarkExecutionPlan plan)
        => ["build", invocation.ProjectPath, "-c", "Release", "-f", plan.Framework, "--disable-build-servers", "-m:1", "-p:UseSharedCompilation=false", "--tl:off"];

    private static IReadOnlyList<string> BuildDotNetArguments(BenchmarkInvocation invocation, BenchmarkExecutionPlan plan)
        => ["run", "--no-build", "--disable-build-servers", "--configuration", "Release", "--framework", plan.Framework, "--project", invocation.ProjectPath, "--", .. invocation.Arguments];

    private static IReadOnlyList<string> ReadChangedPaths(string repositoryRoot)
    {
        using var repository = new LibGit2Sharp.Repository(repositoryRoot);
        var status = repository.RetrieveStatus(new StatusOptions
        {
            IncludeUntracked = true,
            IncludeIgnored = false,
            RecurseUntrackedDirs = true,
            DetectRenamesInIndex = true,
            DetectRenamesInWorkDir = true
        });
        return status
            .SelectMany(entry => new[]
            {
                entry.FilePath,
                entry.HeadToIndexRenameDetails?.OldFilePath,
                entry.IndexToWorkDirRenameDetails?.OldFilePath
            })
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static int RemainingMinutes(int timeoutMinutes, long startedTimestamp)
        => RemainingMinutes(timeoutMinutes, System.Diagnostics.Stopwatch.GetElapsedTime(startedTimestamp));

    private static int RemainingMinutes(int timeoutMinutes, TimeSpan elapsed)
        => Math.Max(0, (int)Math.Ceiling(timeoutMinutes - elapsed.TotalMinutes));

    private async Task<BenchmarkCommandResult> FinishAsync(
        RunManifest manifest,
        string runDirectory,
        OutcomeKind outcome,
        string? failure,
        IReadOnlyList<int> childExitCodes,
        IReadOnlyList<string> artifacts,
        IReadOnlyList<BenchmarkProjectResult> results,
        BenchmarkRunIdentityEvidence? identityEvidence = null)
    {
        var state = outcome switch
        {
            OutcomeKind.Success => RunState.Succeeded,
            OutcomeKind.Cancelled => RunState.Cancelled,
            OutcomeKind.Timeout => RunState.TimedOut,
            _ => RunState.Failed
        };
        var finished = await runStore.FinishAsync(manifest, state, artifacts: artifacts, failure: failure,
            cancellationToken: CancellationToken.None, childExitCodes: childExitCodes,
            additionalInputs: identityEvidence is null ? null : BuildIdentityRunInputs(runDirectory, identityEvidence)).ConfigureAwait(false);
        var commandResult = new CommandResult(outcome, outcome == OutcomeKind.Success
            ? $"Benchmark run succeeded with {results.Count} project invocations."
            : $"Benchmark run {state.ToString().ToLowerInvariant()}: {failure}",
            Details: runDirectory);
        return new BenchmarkCommandResult(commandResult, finished.RunId, runDirectory);
    }

    private async Task<bool> IsDotNetToolAvailableAsync(CheckoutIdentity checkout, CancellationToken cancellationToken)
    {
        var probeDirectory = Path.Combine(artifactPaths.ArtifactRoot, "temp", "benchmark-gcdump-probe", Guid.NewGuid().ToString("N"));
        var result = await processRunner.RunAsync(new ProcessRequest
        {
            ExecutablePath = dotnetExecutable,
            Arguments = ["gcdump", "--version"],
            WorkingDirectory = checkout.RepositoryRoot,
            StandardOutputLogPath = Path.Combine(probeDirectory, "stdout.log"),
            StandardErrorLogPath = Path.Combine(probeDirectory, "stderr.log"),
            Timeout = TimeSpan.FromSeconds(30)
        }, cancellationToken).ConfigureAwait(false);
        return result.Outcome == OutcomeKind.Success;
    }

    private static string Relative(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string ResolvePath(string path, string repositoryRoot)
        => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(repositoryRoot, path));

    private static string QuoteArguments(IEnumerable<string> arguments)
        => string.Join(" ", arguments.Select(argument => argument.Any(char.IsWhiteSpace) ? $"\"{argument.Replace("\"", "\\\"")}\"" : argument));
}
