using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed record BuildCommandOptions(string Configuration, string? Project, string? Framework, string? RepositoryPath = null);

internal sealed record CleanCommandOptions(string Target, string? RepositoryPath = null);

internal sealed record DocsCommandOptions(
    string Action,
    bool SkipBenchmarks,
    bool SkipCoverage,
    string Framework = "net10.0",
    bool NoRestore = false,
    string? RepositoryPath = null,
    Guid? CoverageRun = null,
    bool SkipStatistics = false);

internal sealed record ServerStartCommandOptions(
    string Framework,
    string Configuration,
    bool NoBuild,
    bool NoRestore,
    bool External,
    IReadOnlyList<string> ApplicationArguments,
    string? RepositoryPath = null);

internal sealed record ReportCommandOptions(string Group, int Top, string? Path, bool Strict, bool Json, string? RepositoryPath = null);

internal sealed record CoverageCommandOptions(
    string Framework,
    string Configuration,
    string Suite,
    bool Clean,
    bool IncludePerformance,
    bool GenerateReport,
    string? RepositoryPath = null,
    bool ByTechnique = false);

internal sealed record PackCommandOptions(
    string Configuration,
    bool CompressionOnly,
    bool NoBuild,
    bool Clean,
    bool ValidatePackages,
    bool ValidateCompression,
    string? RepositoryPath = null);

internal sealed record DistributeCommandOptions(
    string RuntimeIdentifier,
    string Configuration,
    bool SelfContained,
    string? RepositoryPath = null);

internal sealed record DataCommandOptions(
    string Dataset,
    int BookCount,
    string? OutputDirectory,
    string PackageSource,
    string? RepositoryPath = null,
    bool LegacyRoute = false);

internal sealed record HistoricalFixturesCommandOptions(
    string? Version,
    string? Scenario,
    bool List,
    string PackageSource,
    string? OutputDirectory,
    string? RepositoryPath = null,
    bool LegacyRoute = false);

internal sealed record DataForgeCommandOptions(
    IReadOnlyList<string> Arguments,
    string? RepositoryPath = null);

internal sealed record DiagnosticsCommandOptions(
    IReadOnlyList<string> Arguments,
    string? RepositoryPath = null);

internal sealed record BenchmarkCommandOptions(
    string Suite,
    string Strategy,
    string Framework,
    int DocumentCount,
    string Dataset,
    string? ReferencePath,
    string? Area,
    string? Group,
    string? SourceCommit,
    string? SourceRef,
    string? SourceManifest,
    bool Controlled,
    bool CorpusOnly,
    bool GcDump,
    bool PrepareData,
    int BookCount,
    bool Dry,
    bool List,
    IReadOnlyList<string> Arguments,
    string? RepositoryPath = null,
    BenchmarkWorkloadOptions? Workload = null)
{
    public string? Profile { get; init; }

    public string? Case { get; init; }

    public string? Engine { get; init; }

    public string? WorkloadId { get; init; }

    public int MaxCases { get; init; } = 16;

    public int? TimeoutMinutes { get; init; }

    public static BenchmarkCommandOptions ForWorkload(BenchmarkWorkloadOptions workload, string? repositoryPath)
        => new("all", "default", workload.Framework, workload.DocumentCount, workload.Dataset,
            null, null, null, null, null, null, false, false, false, false, 200,
            workload.Dry, workload.List, [], repositoryPath, workload);
}

internal sealed record BenchmarkWorkloadOptions(
    string Scenario,
    string Engine,
    string Framework,
    string Dataset,
    ulong Seed,
    int DocumentCount,
    int SearchOperations,
    int Concurrency,
    int QueueCapacity,
    int RefreshEveryDocuments,
    int DurationSeconds,
    int MemoryBudgetMiB,
    string Durability,
    bool NoRestore,
    bool Dry,
    bool List);

internal sealed record BenchmarkRemoteCommandOptions(
    string Action,
    string? Host,
    string? RemotePath,
    string? Branch,
    string? SessionName,
    Guid? RunId,
    IReadOnlyList<string> BenchmarkArguments,
    string? RepositoryPath = null);

internal sealed record BenchmarkQualificationSummaryCommandOptions(
    string ReportsPath,
    string OutputPath,
    bool PlanOnly,
    int? ExpectedRunCount,
    string? RepositoryPath = null);

internal sealed record UiCommandOptions(string? RepositoryPath = null);

internal sealed record ConfigValidateCommandOptions(string? RepositoryPath = null, bool Deep = false, bool SolutionInventory = false);

internal sealed record ConfigSummaryCommandOptions(string? RepositoryPath = null);

internal sealed record TestCommandOptions(
    TestRunOptions RunOptions,
    string? RepositoryPath = null,
    bool List = false,
    bool ExplainAffected = false);

/// <summary>Options for <c>snowball generate|verify|fetch-data</c>.</summary>
internal sealed record SnowballCommandOptions(
    string Action,
    IReadOnlyList<string> Equivalent,
    string? Reason,
    IReadOnlyList<string> Rebaseline,
    IReadOnlyList<string> Bump,
    bool AcceptFingerprints,
    string? RepositoryPath = null,
    bool CodeOnly = false);

/// <summary>Options for <c>lexicon build</c>.</summary>
internal sealed record LexiconCommandOptions(
    string Action,
    IReadOnlyList<string> Packs,
    string? RepositoryPath = null);

internal sealed record BackupRestoreMatrixCommandOptions(BackupRestoreMatrixOptions MatrixOptions, string? RepositoryPath = null);

internal sealed record ReleaseBenchmarkCommandOptions(
    string Versions,
    string? Scenarios,
    string? CorpusPath,
    string? WorkPath,
    Guid? ResumeRunId,
    bool Smoke,
    bool Dry,
    string? RepositoryPath = null);

internal sealed record LabCommandOptions(string Action, string Playlist, bool DryRun, string? RepositoryPath = null);
