using System.Collections.Immutable;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

internal sealed record BenchmarkInvocation(
    string ProjectKey,
    string ProjectPath,
    IReadOnlyList<string> Arguments,
    string? BenchmarkClass = null,
    string? BenchmarkFilter = null)
{
    public IReadOnlyDictionary<string, ImmutableArray<string>>? ParameterValues { get; init; }

    public int? DocumentCount { get; init; }

    internal string GetDisplayName()
    {
        if (BenchmarkClass is null)
            return ProjectKey;
        var name = $"{ProjectKey}/{BenchmarkClass}";
        return BenchmarkFilter is null ? name : $"{name} {BenchmarkFilter}";
    }
}

internal sealed record BenchmarkExcludedWorkload(
    string SuiteId,
    string ProjectKey,
    IReadOnlyList<string> BenchmarkClasses,
    string State,
    string Reason,
    string RerunSuite)
{
    /// <summary>The workload's case count when known; excluded workloads are not enumerated.</summary>
    public int? CaseCount { get; init; }
}

internal sealed record BenchmarkExecutionPlan(
    string Suite,
    string Strategy,
    string Framework,
    string Dataset,
    int DocumentCount,
    bool CorpusOnly,
    string? ReferencePath,
    IReadOnlyList<BenchmarkInvocation> Invocations,
    IReadOnlyList<string> AffectedPaths,
    IReadOnlyList<string> AffectedGroups)
{
    public BenchmarkTimeoutBudget TimeoutBudget { get; init; } = new(360, 30, 360, "strategy");

    public IReadOnlyList<string> BenchmarkDotNetArguments { get; init; } = [];

    public IReadOnlyList<string> SelectedCaseIds { get; init; } = [];

    public int SelectedCaseCount { get; init; }

    public int CaseBudget { get; init; }

    public IReadOnlyList<BenchmarkExcludedWorkload> ExcludedWorkloads { get; init; } = [];
}

internal sealed record BenchmarkTimeoutBudget(
    int AggregateTimeoutMinutes,
    int BuildTimeoutMinutes,
    int ProjectTimeoutMinutes,
    string AggregateTimeoutSource);

internal sealed record BenchmarkProjectResult(
    string Project,
    string Status,
    int? ExitCode,
    string Path,
    string? Failure,
    TimeSpan? BuildDuration = null,
    TimeSpan? RunDuration = null,
    string? TimeoutSource = null);

internal sealed record BenchmarkCommandResult(CommandResult CommandResult, Guid? RunId, string? RunDirectory);

internal sealed record BenchmarkCommandRequest(CheckoutIdentity Checkout, BenchmarkCommandOptions Options);
