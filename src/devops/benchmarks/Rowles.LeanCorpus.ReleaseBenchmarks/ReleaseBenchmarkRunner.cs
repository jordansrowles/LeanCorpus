using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Perfolizer.Mathematics.OutlierDetection;
using Rowles.LeanCorpus.ReleaseBenchmarks.Protocol;
using Rowles.LeanCorpus.ReleaseBenchmarks.Scenarios;

namespace Rowles.LeanCorpus.ReleaseBenchmarks;

/// <summary>
/// Runs one scenario class through BenchmarkDotNet inside this process. The process was built against one
/// package version, so the in-process toolchain is what guarantees the measured bits are that version's.
/// </summary>
internal static class ReleaseBenchmarkRunner
{
    public static IReadOnlyList<ReleaseMeasurement> Run(Type benchmarkType, MeasurementPlan plan, bool smoke, string artifactsDirectory)
    {
        var config = ManualConfig.CreateEmpty()
            .AddJob(CreateJob(plan, smoke))
            .AddLogger(ConsoleLogger.Default)
            .AddColumnProvider(DefaultColumnProviders.Instance)
            .AddExporter(JsonExporter.Full)
            .AddExporter(MarkdownExporter.GitHub)
            .WithArtifactsPath(artifactsDirectory);
        if (plan == MeasurementPlan.Throughput)
            config.AddDiagnoser(MemoryDiagnoser.Default);

        var summary = BenchmarkRunner.Run(benchmarkType, config);
        if (summary.HasCriticalValidationErrors || summary.Reports.IsEmpty)
            throw new InvalidOperationException("BenchmarkDotNet rejected the scenario: " +
                string.Join(" ", summary.ValidationErrors.Select(static error => error.Message)));
        var failed = summary.Reports.Where(static report => !report.Success || report.ResultStatistics is null)
            .Select(static report => report.BenchmarkCase.Descriptor.WorkloadMethod.Name).ToArray();
        if (failed.Length > 0)
            throw new InvalidOperationException($"BenchmarkDotNet produced no valid result for {string.Join(", ", failed)}.");

        return [.. summary.Reports.Select(static report =>
        {
            var statistics = report.ResultStatistics!;
            var descriptor = report.BenchmarkCase.Descriptor;
            return new ReleaseMeasurement(
                descriptor.WorkloadMethod.Name,
                descriptor.OperationsPerInvoke,
                statistics.N,
                statistics.Mean,
                statistics.Median,
                statistics.StandardError,
                statistics.StandardDeviation,
                statistics.Min,
                statistics.Max,
                report.GcStats.GetBytesAllocatedPerOperation(report.BenchmarkCase),
                [.. report.GetResultRuns().Select(static run => run.GetAverageTime().Nanoseconds)]);
        })];
    }

    private static Job CreateJob(MeasurementPlan plan, bool smoke)
    {
        var job = Job.Default.WithToolchain(InProcessEmitToolchain.Default);
        return plan switch
        {
            MeasurementPlan.Throughput when smoke => job.WithStrategy(RunStrategy.Throughput).WithWarmupCount(1).WithIterationCount(3),
            // Slow families would otherwise run to BenchmarkDotNet's 100-iteration ceiling.
            MeasurementPlan.Throughput => job.WithStrategy(RunStrategy.Throughput).WithMaxIterationCount(30),
            MeasurementPlan.WholeIndex => Single(job).WithWarmupCount(0).WithIterationCount(smoke ? 1 : 3),
            MeasurementPlan.ColdOpen => Single(job).WithWarmupCount(1).WithIterationCount(smoke ? 3 : 10),
            _ => throw new ArgumentOutOfRangeException(nameof(plan), plan, "The scenario does not run through BenchmarkDotNet.")
        };
    }

    private static Job Single(Job job) => job.WithStrategy(RunStrategy.Monitoring)
        .WithInvocationCount(1).WithUnrollFactor(1).WithOutlierMode(OutlierMode.DontRemove);
}
