using System.Collections.Immutable;
using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

internal sealed partial class BenchmarkCommandService
{
    internal static string? ValidateResults(string project, string projectDirectory)
    {
        var resultsDirectory = Path.Combine(projectDirectory, "_runner", "results");
        if (!Directory.Exists(resultsDirectory))
            return $"BenchmarkDotNet did not create a results directory for project '{project}'.";
        var resultFiles = Directory.EnumerateFiles(resultsDirectory, "*", SearchOption.TopDirectoryOnly)
            .Where(static path => Path.GetExtension(path) is ".md" or ".csv" or ".json")
            .Where(static path => new FileInfo(path).Length > 0)
            .ToArray();
        if (resultFiles.Length == 0)
            return $"BenchmarkDotNet produced no non-empty result files for project '{project}'.";
        foreach (var resultJson in resultFiles.Where(static path => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var parsedResult = JsonDocument.Parse(File.ReadAllBytes(resultJson));
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                return $"BenchmarkDotNet result file '{Path.GetFileName(resultJson)}' is truncated or invalid: {exception.Message}";
            }
        }
        return BenchmarkCanonicalReports.IsCanonical(project) ? ValidateCanonicalReport(project, projectDirectory) : null;
    }

    private static string? ValidateCanonicalReport(string project, string projectDirectory)
    {
        var reportPath = Path.Combine(projectDirectory, "report.json");
        if (!File.Exists(reportPath))
            return $"The {project} benchmark runner did not produce its required report.json.";
        try
        {
            using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            var root = report.RootElement;
            if (root.GetProperty("schemaVersion").GetInt32() != BenchmarkRunIdentityValidator.QualifiableCoreReportSchemaVersion ||
                root.GetProperty("totalBenchmarkCount").GetInt32() < 1)
                return "The core benchmark report is incomplete or uses an unsupported schema.";
            foreach (var suite in root.GetProperty("suites").EnumerateArray())
            {
                if (suite.GetProperty("failedBenchmarkCount").GetInt32() != 0 ||
                    suite.GetProperty("intermediateBenchmarkCount").GetInt32() != 0 ||
                    suite.GetProperty("missingBenchmarkCount").GetInt32() != 0)
                    return "The core benchmark report contains failed, intermediate or missing benchmark results.";
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return $"The core benchmark report is invalid: {exception.Message}";
        }
        return null;
    }

    private async Task<BenchmarkRunIdentityEvidence> WriteReportsAsync(
        string runDirectory,
        RunManifest manifest,
        BenchmarkHostIdentity hostIdentity,
        BenchmarkExecutionPlan plan,
        IReadOnlyList<BenchmarkCaseConfiguration> caseFamilies,
        IReadOnlyList<BenchmarkProjectResult> results,
        OutcomeKind terminalOutcome,
        IReadOnlyDictionary<string, object?>? datasetIdentity,
        ICollection<string> artifacts,
        CancellationToken cancellationToken,
        string? timeoutSource)
    {
        CollectRawBenchmarkResults(runDirectory, plan, artifacts);
        var coverage = BenchmarkCaseCoverage.Create(runDirectory, plan, results, terminalOutcome, timeoutSource);
        var coveragePath = Path.Combine(runDirectory, "coverage.json");
        await WriteAtomicAsync(coveragePath, JsonSerializer.Serialize(coverage, JsonOptions), cancellationToken).ConfigureAwait(false);
        if (!artifacts.Contains("coverage.json", StringComparer.Ordinal))
            artifacts.Add("coverage.json");
        var coreReports = ReadCoreReportIdentities(runDirectory, plan);
        var expectedCanonicalReportCounts = plan.Invocations
            .Where(static invocation => BenchmarkCanonicalReports.IsCanonical(invocation.ProjectKey))
            .GroupBy(static invocation => invocation.ProjectKey, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.Ordinal);
        var assessment = BenchmarkRunIdentityValidator.Assess(new BenchmarkRunIdentityInput(
            manifest.SourceCommit,
            manifest.SourceDirty,
            hostIdentity,
            coreReports,
            expectedCanonicalReportCounts));
        var comparisonAssessment = BenchmarkComparisonAssessor.Assess(new BenchmarkComparisonEvidence(
            manifest.SourceCommit ?? string.Empty,
            manifest.SourceDirty,
            hostIdentity,
            caseFamilies,
            coreReports.Select(static report => BenchmarkComparisonSourceReport.Read(report.ReportPath)).ToArray()));
        var execution = BuildExecutionSummary(runDirectory, plan, results, terminalOutcome, timeoutSource, coverage);
        var qualification = BenchmarkQualificationFinaliser.Finalise(assessment, comparisonAssessment, execution.Classification);
        var report = new
        {
            schemaVersion = 1,
            runId = manifest.RunId,
            status = results.All(static result => result.Status == "Passed") && results.Count == plan.Invocations.Count ? "Passed" : "Failed",
            framework = plan.Framework,
            strategy = plan.Strategy,
            sourceIdentity = new
            {
                commit = manifest.SourceCommit,
                branch = manifest.SourceBranch,
                dirty = manifest.SourceDirty
            },
            hostIdentity,
            dataset = new
            {
                mode = plan.Dataset,
                referenceIdentity = datasetIdentity,
                coreReports = coreReports.Select(coreReport => new
                {
                    project = coreReport.Project,
                    path = Relative(runDirectory, coreReport.ReportPath),
                    schemaVersion = coreReport.SchemaVersion,
                    generatedAtUtc = coreReport.GeneratedAtUtc,
                    dataFingerprintSha256 = coreReport.DatasetFingerprintSha256,
                    identities = coreReport.Datasets
                })
            },
            identityAssessment = new
            {
                identityStatus = assessment.IdentityStatus,
                reasonCodes = assessment.ReasonCodes
            },
            semanticComparisonAssessment = comparisonAssessment,
            qualification = new
            {
                identityStatus = qualification.IdentityStatus,
                state = qualification.State,
                eligibleForRatio = qualification.EligibleForRatio,
                comparable = qualification.Comparable,
                scope = qualification.Scope,
                assessedPairCount = qualification.AssessedPairCount,
                qualifiedPairCount = qualification.QualifiedPairCount,
                directionalPairCount = qualification.DirectionalPairCount,
                reasonCodes = qualification.ReasonCodes,
                pairs = qualification.Pairs
            },
            selectionScope = coverage.SelectionScope,
            coverage = new
            {
                path = "coverage.json",
                completeInventoryKnown = coverage.CompleteInventoryKnown,
                selectionScope = coverage.SelectionScope,
                projects = coverage.Projects,
                excludedWorkloadCount = coverage.ExcludedWorkloads.Count
            },
            execution,
            comparable = qualification.Comparable,
            affectedSelection = plan.Suite == "affected" ? new { paths = plan.AffectedPaths, groups = plan.AffectedGroups } : null,
            coreReportIdentities = coreReports.Select(coreReport => new
            {
                project = coreReport.Project,
                path = Relative(runDirectory, coreReport.ReportPath),
                schemaVersion = coreReport.SchemaVersion,
                generatedAtUtc = coreReport.GeneratedAtUtc,
                sourceCommit = coreReport.SourceCommit,
                sourceDirty = coreReport.SourceDirty,
                hostMachineName = coreReport.HostMachineName,
                osDescription = coreReport.OsDescription,
                runtimeIdentifier = coreReport.RuntimeIdentifier,
                processArchitecture = coreReport.ProcessArchitecture,
                runtimeFramework = coreReport.RuntimeFramework,
                benchmarkDotNetVersion = coreReport.BenchmarkDotNetVersion,
                dataFingerprintSha256 = coreReport.DatasetFingerprintSha256,
                datasetIdentityComplete = coreReport.HasDatasetIdentity,
                readFailure = coreReport.ReadFailure
            }),
            projects = results
        };
        await WriteAtomicAsync(Path.Combine(runDirectory, "run-report.json"), JsonSerializer.Serialize(report, JsonOptions), cancellationToken).ConfigureAwait(false);
        var markdown = new List<string>
        {
            string.Concat("# Benchmark run ", manifest.RunId.ToString("D")),
            string.Empty,
            // Execution, identity and qualification are separate decisions (ADR047): a run can execute
            // fully and still be unqualified, and each line names its own reasons.
            string.Concat("Execution: ", execution.Classification, " (status ", report.status,
                "); cases completed/interrupted/failed/never-started/unidentified: ",
                execution.TerminalCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture), "/",
                execution.IntermediateCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture), "/",
                execution.FailedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture), "/",
                execution.MissingCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture), "/",
                execution.UnenumeratedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            string.Concat("Identity: ", assessment.IdentityStatus, "; reasons: ", FormatReasons(assessment.ReasonCodes)),
            string.Concat("Qualification: ", qualification.State, ", scope ", qualification.Scope,
                "; qualified pairs ", qualification.QualifiedPairCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                " of ", qualification.AssessedPairCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ", directional ", qualification.DirectionalPairCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "; reasons: ", FormatReasons(qualification.ReasonCodes)),
            string.Concat("Semantic comparisons: ", comparisonAssessment.QualificationState,
                " (", comparisonAssessment.Comparisons.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), " pairs; ratio eligible: ",
                comparisonAssessment.EligibleForRatio.ToString(), ")"),
            string.Concat("Comparable: ", qualification.Comparable.ToString()),
            string.Concat("Planned case count known: ", execution.PlannedCaseCountKnown.ToString(),
                "; invocations with unknown case inventory: ", execution.UnenumeratedInvocationCount.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            string.Concat("Selection scope: ", coverage.SelectionScope),
            "Case-by-case coverage: coverage.json",
            string.Empty,
            "## Project case coverage",
            string.Empty,
            "| Project | State | Inventory | Planned | Identified | Completed | Interrupted | Failed | Never started | Unenumerated | Build | Run |",
            "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"
        };
        markdown.AddRange(coverage.Projects.Select(project => string.Concat(
            "| ", FormatBenchmarkProjectName(project.ProjectKey),
            " | ", project.State,
            " | ", project.CompleteInventoryKnown ? "known" : "incomplete",
            " | ", FormatNullableCount(project.PlannedCaseCount),
            " | ", project.IdentifiedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", project.CompletedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", project.InterruptedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", project.FailedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", project.NeverStartedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", project.UnenumeratedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " | ", FormatDuration(project.BuildDuration),
            " | ", FormatDuration(project.RunDuration), " |")));
        markdown.Add(string.Empty);
        AddComparisonSection(markdown, comparisonAssessment, qualification);
        markdown.Add(string.Empty);
        markdown.Add("## Excluded workload suites");
        markdown.Add(string.Empty);
        if (coverage.ExcludedWorkloads.Count == 0)
        {
            markdown.Add("No workload suites are excluded by this selector.");
        }
        else
        {
            // Case counts are only known for workloads that ran; an excluded workload's count is not
            // enumerated, so it is reported as unknown rather than guessed.
            markdown.Add("| Suite | Project | State | Reason | Benchmark classes | Cases | Rerun selector |");
            markdown.Add("| --- | --- | --- | --- | --- | ---: | --- |");
            markdown.AddRange(coverage.ExcludedWorkloads.Select(workload => string.Concat(
                "| ", workload.SuiteId,
                " | ", FormatBenchmarkProjectName(workload.ProjectKey),
                " | ", workload.State,
                " | ", workload.Reason,
                " | ", workload.BenchmarkClasses.Count == 0 ? "unknown" : string.Join(", ", workload.BenchmarkClasses),
                " | ", workload.CaseCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown",
                " | `--suite ", workload.RerunSuite, "` |")));
        }
        markdown.Add(string.Empty);
        markdown.Add("| Project invocation | Status | Path | Build | Run |");
        markdown.Add("| --- | --- | --- | ---: | ---: |");
        markdown.AddRange(results.Select(result => string.Concat(
            "| ", result.Project,
            " | ", result.Status,
            " | ", result.Path,
            " | ", FormatDuration(result.BuildDuration),
            " | ", FormatDuration(result.RunDuration), " |")));
        await WriteAtomicAsync(Path.Combine(runDirectory, "report.md"), string.Join(Environment.NewLine, markdown) + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        return new BenchmarkRunIdentityEvidence(hostIdentity, coreReports, assessment, comparisonAssessment, execution, qualification);
    }

    /// <summary>
    /// Lists every assessed pair case with its samples, variability and failing gates, and explains
    /// reviewed groups that produced no pair. The 30-sample and 5% limits are reported, not changed.
    /// </summary>
    private static void AddComparisonSection(
        List<string> markdown,
        BenchmarkComparisonAssessment comparison,
        BenchmarkFinalQualification qualification)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        markdown.Add("## Comparison pairs");
        markdown.Add(string.Empty);
        if (comparison.Comparisons.Count == 0)
        {
            markdown.Add(string.Concat("No reviewed pair was assessed (", string.Join(", ", comparison.ReasonCodes), ")."));
        }
        else
        {
            markdown.Add("| Group | Parameters | Pair state | Case | Engine | Samples | CV % | Failing gates | Diagnostic flags |");
            markdown.Add("| --- | --- | --- | --- | --- | ---: | ---: | --- | --- |");
            foreach (BenchmarkComparisonPairAssessment pair in comparison.Comparisons)
            {
                string state = qualification.Pairs.FirstOrDefault(final =>
                    final.ComparisonGroup == pair.ComparisonGroup && final.ParameterKey == pair.ParameterKey)?.State ?? pair.QualificationState;
                if (pair.Cases.Count == 0)
                {
                    markdown.Add(string.Concat("| ", pair.ComparisonGroup, " | `", pair.ParameterKey, "` | ", state,
                        " | none | none | | | ", string.Join(", ", pair.ReasonCodes), " | |"));
                    continue;
                }
                foreach (BenchmarkComparisonCaseSummary item in pair.Cases)
                {
                    markdown.Add(string.Concat(
                        "| ", pair.ComparisonGroup,
                        " | `", pair.ParameterKey,
                        "` | ", state,
                        " | ", item.MethodName,
                        " | ", item.EngineId,
                        " | ", item.SampleCount?.ToString(culture) ?? "unknown",
                        " | ", item.CoefficientOfVariationPercent?.ToString("0.00", culture) ?? "unknown",
                        " | ", item.FailingGates.Count == 0 ? "none" : string.Join(", ", item.FailingGates),
                        " | ", item.DiagnosticFlags.Count == 0 ? "none" : string.Join(", ", item.DiagnosticFlags), " |"));
                }
            }
        }

        if (comparison.Diagnostics.Count == 0)
            return;
        markdown.Add(string.Empty);
        markdown.Add("## Comparison diagnostics");
        markdown.Add(string.Empty);
        markdown.Add("| Group | Diagnostic | Candidate families | Parameter mismatches |");
        markdown.Add("| --- | --- | --- | --- |");
        markdown.AddRange(comparison.Diagnostics.Select(diagnostic => string.Concat(
            "| ", diagnostic.ComparisonGroup,
            " | ", diagnostic.Code,
            " | ", string.Join(", ", diagnostic.CandidateFamilies),
            " | ", diagnostic.ParameterMismatches.Count == 0 ? "none" : string.Join("; ", diagnostic.ParameterMismatches), " |")));
    }

    private static IReadOnlyList<BenchmarkCoreReportIdentity> ReadCoreReportIdentities(
        string runDirectory,
        BenchmarkExecutionPlan plan)
        => plan.Invocations
            .Select((invocation, index) => (invocation, index))
            .Where(static pair => BenchmarkCanonicalReports.IsCanonical(pair.invocation.ProjectKey))
            .Select(pair => BenchmarkCoreReportIdentity.Read(
                pair.invocation.ProjectKey,
                Path.Combine(runDirectory, pair.invocation.ProjectKey,
                    pair.index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                    "report.json")))
            .ToArray();

    private static void AddCoreReportArtifacts(
        string runDirectory,
        BenchmarkRunIdentityEvidence evidence,
        ICollection<string> artifacts)
    {
        foreach (var report in evidence.CoreReports)
        {
            if (File.Exists(report.ReportPath))
                artifacts.Add(Relative(runDirectory, report.ReportPath));
        }
    }

    private static void CollectRawBenchmarkResults(
        string runDirectory,
        BenchmarkExecutionPlan plan,
        ICollection<string> artifacts)
    {
        for (int index = 0; index < plan.Invocations.Count; index++)
        {
            string projectDirectory = Path.Combine(runDirectory, plan.Invocations[index].ProjectKey,
                index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
            string resultsDirectory = Path.Combine(projectDirectory, "_runner", "results");
            if (!Directory.Exists(resultsDirectory))
                continue;
            foreach (string path in Directory.EnumerateFiles(resultsDirectory, "*", SearchOption.AllDirectories)
                         .OrderBy(static path => path, StringComparer.Ordinal))
            {
                string relative = Relative(runDirectory, path);
                if (!artifacts.Contains(relative, StringComparer.Ordinal))
                    artifacts.Add(relative);
            }
        }
    }

    private static BenchmarkExecutionSummary BuildExecutionSummary(
        string runDirectory,
        BenchmarkExecutionPlan plan,
        IReadOnlyList<BenchmarkProjectResult> results,
        OutcomeKind terminalOutcome,
        string? timeoutSource,
        BenchmarkCaseCoverageReport coverage)
    {
        int discoveredCaseCount = 0;
        int terminalCaseCount = 0;
        int failedCaseCount = 0;
        int intermediateCaseCount = 0;
        int missingCaseCount = 0;
        int rawResultFileCount = 0;
        for (int index = 0; index < plan.Invocations.Count; index++)
        {
            string projectDirectory = Path.Combine(runDirectory, plan.Invocations[index].ProjectKey,
                index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
            string reportPath = Path.Combine(projectDirectory, "report.json");
            if (File.Exists(reportPath))
            {
                try
                {
                    using var report = JsonDocument.Parse(File.ReadAllBytes(reportPath));
                    JsonElement root = report.RootElement;
                    if (root.TryGetProperty("suites", out JsonElement suites) && suites.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement suite in suites.EnumerateArray())
                        {
                            int registered = ReadInt32(suite, "registeredBenchmarkCount") ?? 0;
                            int terminal = ReadInt32(suite, "measuredBenchmarkCount") ?? 0;
                            int failed = ReadInt32(suite, "failedBenchmarkCount") ?? 0;
                            int intermediate = ReadInt32(suite, "intermediateBenchmarkCount") ?? 0;
                            int missing = ReadInt32(suite, "missingBenchmarkCount") ?? 0;
                            discoveredCaseCount += registered;
                            terminalCaseCount += terminal;
                            failedCaseCount += failed;
                            intermediateCaseCount += intermediate;
                            missingCaseCount += missing;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
                {
                    // Keep counting raw files even if the summary is unreadable.
                }
            }

            string resultsDirectory = Path.Combine(projectDirectory, "_runner", "results");
            if (Directory.Exists(resultsDirectory))
                rawResultFileCount += Directory.EnumerateFiles(resultsDirectory, "*", SearchOption.AllDirectories).Count();
        }

        int terminalInvocations = results.Count(static result => result.Status == "Passed");
        int partialInvocations = Math.Max(0, plan.Invocations.Count - terminalInvocations);
        bool noOutput = results.Any(static result => result.Failure is { } failure &&
            (failure.Contains("did not create a results directory", StringComparison.OrdinalIgnoreCase) ||
             failure.Contains("no non-empty result files", StringComparison.OrdinalIgnoreCase)));
        int plannedCaseCount;
        if (coverage.PlannedCaseCount > 0 || coverage.CompleteInventoryKnown)
        {
            plannedCaseCount = coverage.PlannedCaseCount;
            terminalCaseCount = coverage.CompletedCaseCount;
            failedCaseCount = coverage.FailedCaseCount;
            intermediateCaseCount = coverage.InterruptedCaseCount;
            missingCaseCount = coverage.NeverStartedCaseCount;
        }
        else if (plan.SelectedCaseCount > 0)
            plannedCaseCount = plan.SelectedCaseCount;
        else if (discoveredCaseCount > 0)
            plannedCaseCount = discoveredCaseCount;
        else
            plannedCaseCount = terminalCaseCount + failedCaseCount + intermediateCaseCount + missingCaseCount;
        bool failedPair = failedCaseCount > 0 || results.Any(static result => result.Failure is { } failure &&
            failure.Contains("contains failed, intermediate or missing benchmark results", StringComparison.OrdinalIgnoreCase));
        string classification = terminalOutcome switch
        {
            OutcomeKind.Timeout => "TimedOut",
            OutcomeKind.Cancelled => "Cancelled",
            _ when noOutput => "NoOutput",
            _ when failedPair => "FailedPair",
            _ when terminalOutcome != OutcomeKind.Success => "Failed",
            _ when terminalInvocations == plan.Invocations.Count && results.Count == plan.Invocations.Count => "Completed",
            _ when results.Any(static result => result.Status is "Incomplete" or "Interrupted") || results.Count < plan.Invocations.Count => "Partial",
            _ => "Failed"
        };

        return new BenchmarkExecutionSummary(classification, plan.Invocations.Count, terminalInvocations,
            partialInvocations, plannedCaseCount, terminalCaseCount, failedCaseCount, intermediateCaseCount,
            missingCaseCount, rawResultFileCount, coverage.UnenumeratedCaseCount, coverage.CompleteInventoryKnown,
            coverage.UnenumeratedInvocationCount, plan.TimeoutBudget, timeoutSource);
    }

    private static string FormatReasons(IReadOnlyList<string> reasons)
        => reasons.Count == 0 ? "none" : string.Join(", ", reasons);

    private static string FormatTimeoutBudget(BenchmarkTimeoutBudget budget)
        => $"Resolved timeouts: aggregate {budget.AggregateTimeoutMinutes} minutes ({budget.AggregateTimeoutSource}); " +
           $"build {budget.BuildTimeoutMinutes} minutes per build; project {budget.ProjectTimeoutMinutes} minutes per benchmark child.";

    private static string FormatBenchmarkProjectName(string projectKey)
        => projectKey switch
        {
            "compression" => "Compression",
            "core" => "Core",
            "text" => "Text",
            _ => projectKey
        };

    private static string FormatNullableCount(int? count)
        => count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";

    private static string FormatDuration(TimeSpan? duration)
        => duration?.ToString("c", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";

    private static int? ReadInt32(JsonElement value, string propertyName)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(propertyName, out JsonElement property) &&
           property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int result)
            ? result
            : null;

    private static IReadOnlyDictionary<string, string> BuildIdentityRunInputs(
        string runDirectory,
        BenchmarkRunIdentityEvidence evidence)
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["identityStatus"] = evidence.Assessment.IdentityStatus,
            ["identityReasonCodes"] = JsonSerializer.Serialize(evidence.Assessment.ReasonCodes),
            ["qualificationState"] = evidence.Qualification.State,
            ["qualificationScope"] = evidence.Qualification.Scope,
            ["eligibleForRatio"] = evidence.Qualification.EligibleForRatio.ToString().ToLowerInvariant(),
            ["comparable"] = evidence.Qualification.Comparable.ToString().ToLowerInvariant(),
            ["qualificationReasonCodes"] = JsonSerializer.Serialize(evidence.Qualification.ReasonCodes),
            ["qualifiedPairCount"] = evidence.Qualification.QualifiedPairCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["timeoutSource"] = evidence.Execution.TimeoutSource ?? "none",
            ["comparisonQualificationState"] = evidence.ComparisonAssessment.QualificationState,
            ["comparisonEligibleForRatio"] = evidence.ComparisonAssessment.EligibleForRatio.ToString().ToLowerInvariant(),
            ["comparisonReasonCodes"] = JsonSerializer.Serialize(evidence.ComparisonAssessment.ReasonCodes),
            ["comparisonPairCount"] = evidence.ComparisonAssessment.Comparisons.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["executionClassification"] = evidence.Execution.Classification,
            ["plannedInvocationCount"] = evidence.Execution.PlannedInvocationCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["terminalInvocationCount"] = evidence.Execution.TerminalInvocationCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["partialInvocationCount"] = evidence.Execution.PartialInvocationCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["plannedCaseCount"] = evidence.Execution.PlannedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["terminalCaseCount"] = evidence.Execution.TerminalCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["failedCaseCount"] = evidence.Execution.FailedCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["intermediateCaseCount"] = evidence.Execution.IntermediateCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["missingCaseCount"] = evidence.Execution.MissingCaseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["rawResultFileCount"] = evidence.Execution.RawResultFileCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["coreReportIdentities"] = JsonSerializer.Serialize(evidence.CoreReports.Select(report => new
            {
                project = report.Project,
                path = Relative(runDirectory, report.ReportPath),
                schemaVersion = report.SchemaVersion,
                generatedAtUtc = report.GeneratedAtUtc,
                sourceCommit = report.SourceCommit,
                sourceDirty = report.SourceDirty,
                hostMachineName = report.HostMachineName,
                osDescription = report.OsDescription,
                runtimeIdentifier = report.RuntimeIdentifier,
                processArchitecture = report.ProcessArchitecture,
                runtimeFramework = report.RuntimeFramework,
                benchmarkDotNetVersion = report.BenchmarkDotNetVersion,
                dataFingerprintSha256 = report.DatasetFingerprintSha256,
                datasetIdentityComplete = report.HasDatasetIdentity,
                readFailure = report.ReadFailure,
                datasets = report.Datasets
            }))
        };

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, content, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Keep the original write failure if cleanup also fails.
            }
        }
    }
}
