using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using System.Text.Json;
using Rowles.LeanCorpus.Benchmarks.Infrastructure;
using Rowles.LeanCorpus.Benchmarks.Compression;

namespace Rowles.LeanCorpus.Benchmarks.Compression;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0].Equals("--devops-manifest", StringComparison.Ordinal))
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                project = "compression",
                benchmarkClasses = BenchmarkTypes.Select(static type => new { type = type.FullName }),
                discoveredBenchmarkClasses = BenchmarkTypes.Select(static type => new { type = type.FullName })
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }

        // Register every codec in the parent process so the size columns can compress payloads
        // during report generation. Child processes register their own in [GlobalSetup].
        ExperimentalCodecs.RegisterAll();

        var artifactsPath = Environment.GetEnvironmentVariable("LEANCORPUS_ARTIFACT_DIR")
            ?? Path.Combine(FindRepositoryRoot(), "artifacts", "benchmark", "runs", "direct", "compression");
        Directory.CreateDirectory(artifactsPath);
        var config = BenchmarkParameterSelectionFilter.Apply(
            DefaultConfig.Instance.WithArtifactsPath(Path.Combine(artifactsPath, "_runner")));
        if (!args.Contains("--filter", StringComparer.OrdinalIgnoreCase)
            && !args.Contains("-f", StringComparer.OrdinalIgnoreCase))
            args = [.. args, "--filter", "*"];
        var summaries = BenchmarkSwitcher.FromTypes(BenchmarkTypes).Run(args, config).ToArray();
        if (args.Any(static argument => argument.Equals("--list", StringComparison.OrdinalIgnoreCase) ||
            argument.StartsWith("--list=", StringComparison.OrdinalIgnoreCase)))
            return 0;
        return summaries.Length == 0 || summaries.Any(HasInvalidResults) ? 1 : 0;
    }

    /// <summary>The synthetic codec benchmark and the stored-field benchmarks B1 to B4.</summary>
    private static Type[] BenchmarkTypes { get; } =
    [
        typeof(CompressionBenchmarks),
        typeof(RealBlockCodecBenchmarks),
        typeof(StoredFieldIndexingBenchmarks),
        typeof(StoredFieldRetrievalBenchmarks),
        typeof(StoredFieldMergeBenchmarks),
    ];

    private static string FindRepositoryRoot()
    {
        foreach (string startPath in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? directory = new(startPath); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "global.json")) &&
                    File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")) &&
                    File.Exists(Path.Combine(directory.FullName, "src", "Rowles.LeanCorpus.slnx")))
                    return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            "LeanCorpus repository root could not be found. Run this benchmark through ./devops benchmark or from inside the repository.");
    }

    private static bool HasInvalidResults(Summary summary)
    {
        return summary.HasCriticalValidationErrors ||
            !summary.Reports.Any() ||
            summary.Reports.Any(report => report.ResultStatistics is null);
    }
}
