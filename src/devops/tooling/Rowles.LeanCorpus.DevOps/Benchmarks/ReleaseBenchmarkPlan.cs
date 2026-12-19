using System.Text.Json;

namespace Rowles.LeanCorpus.DevOps.Benchmarks;

/// <summary>A scenario that a published package cannot finish because of a defect in that package.</summary>
/// <param name="FixedIn">The first release with the fix, or null while no release has it.</param>
internal sealed record ReleaseKnownFailure(string Scenario, string Reason, string? FixedIn = null);

internal sealed record ReleaseMatrixVersion(
    string Version, bool LatestMinor = false, IReadOnlyList<ReleaseKnownFailure>? KnownFailures = null);

/// <summary>The published packages the release benchmark may run, in release order.</summary>
internal sealed record ReleaseMatrix(
    int SchemaVersion,
    IReadOnlyList<ReleaseMatrixVersion> Leancorpus,
    IReadOnlyList<string> RowlesText,
    string LuceneNet)
{
    public const string RelativePath = "src/devops/benchmarks/release-matrix.json";

    public static ReleaseMatrix Load(string repositoryRoot)
    {
        var path = Path.Combine(repositoryRoot, RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var matrix = JsonSerializer.Deserialize<ReleaseMatrix>(File.ReadAllBytes(path), JsonSerializerOptions.Web);
        if (matrix is not { SchemaVersion: 1, Leancorpus.Count: > 0, RowlesText: not null, LuceneNet.Length: > 0 })
            throw new InvalidDataException($"'{RelativePath}' is not a valid release matrix.");
        var order = matrix.Leancorpus.Select(static entry => entry.Version).ToList();
        foreach (var entry in matrix.Leancorpus)
            foreach (var failure in entry.KnownFailures ?? [])
            {
                if (string.IsNullOrWhiteSpace(failure.Scenario) || string.IsNullOrWhiteSpace(failure.Reason))
                    throw new InvalidDataException($"A known failure of LeanCorpus {entry.Version} needs a scenario and a reason.");
                if (failure.Scenario == ReleaseBenchmarkPlan.IngestScenario)
                    throw new InvalidDataException($"LeanCorpus {entry.Version} cannot skip '{failure.Scenario}', because later scenarios read the index it builds.");
                if (failure.FixedIn is { } fixedIn && order.IndexOf(fixedIn) <= order.IndexOf(entry.Version))
                    throw new InvalidDataException($"The '{failure.Scenario}' failure of LeanCorpus {entry.Version} must be fixed in a later release of the matrix, not '{fixedIn}'.");
            }
        return matrix;
    }
}

/// <summary>One build of the harness against one package version, and the pass of scenarios it runs.</summary>
/// <param name="Label">Unique name of the pass, used for evidence and work directories.</param>
/// <param name="BuildVersion">The package version the harness is built with. Lucene.NET shares a LeanCorpus build.</param>
/// <param name="KnownFailures">Scenarios a measured run records as known failures instead of starting them.</param>
internal sealed record ReleaseBenchmarkPass(
    string Label, string Engine, string EngineVersion, string BuildVersion, IReadOnlyList<ReleaseKnownFailure>? KnownFailures = null)
{
    public bool IsText => Engine == "rowles-text";

    public ReleaseKnownFailure? FindKnownFailure(string scenario) => KnownFailures?.FirstOrDefault(failure => failure.Scenario == scenario);

    public string BuildKey => (IsText ? "rowles-text-" : "leancorpus-") + BuildVersion;
}

internal static class ReleaseBenchmarkPlan
{
    public const string FirstControl = "lucenenet-first";
    public const string LastControl = "lucenenet-last";
    public const string IngestScenario = "ingest";

    /// <summary>Lucene.NET runs first and last, so a host that drifted during the run is visible.</summary>
    public static IReadOnlyList<ReleaseBenchmarkPass> Create(ReleaseMatrix matrix, string selection)
    {
        IReadOnlyList<string> versions;
        if (selection.Equals("latest-minors", StringComparison.OrdinalIgnoreCase))
            versions = [.. matrix.Leancorpus.Where(static entry => entry.LatestMinor).Select(static entry => entry.Version)];
        else if (selection.Equals("all", StringComparison.OrdinalIgnoreCase))
            versions = [.. matrix.Leancorpus.Select(static entry => entry.Version)];
        else
        {
            var requested = selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            versions = [.. matrix.Leancorpus.Select(static entry => entry.Version).Where(requested.Contains)];
            var unknown = requested.Except(versions, StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0 || versions.Count == 0)
                throw new ArgumentException(unknown.Length > 0
                    ? $"LeanCorpus {string.Join(", ", unknown)} is not in {ReleaseMatrix.RelativePath}."
                    : "Select at least one LeanCorpus version.");
        }
        var controlBuild = versions[^1];
        var knownFailures = matrix.Leancorpus.ToDictionary(static entry => entry.Version, static entry => entry.KnownFailures, StringComparer.Ordinal);
        return
        [
            new(FirstControl, "lucenenet", matrix.LuceneNet, controlBuild),
            .. versions.Select(version => new ReleaseBenchmarkPass("leancorpus-" + version, "leancorpus", version, version, knownFailures[version])),
            .. matrix.RowlesText.Select(static version => new ReleaseBenchmarkPass("rowles-text-" + version, "rowles-text", version, version)),
            new(LastControl, "lucenenet", matrix.LuceneNet, controlBuild)
        ];
    }

    /// <summary>The Lucene.NET control measurements whose mean moved by more than <paramref name="threshold"/>.</summary>
    public static IReadOnlyList<ReleaseDrift> FindDrift(
        IReadOnlyDictionary<string, double> first, IReadOnlyDictionary<string, double> last, double threshold = 0.05)
        => [.. first.Where(pair => pair.Value > 0 && last.ContainsKey(pair.Key))
            .Select(pair => new ReleaseDrift(pair.Key, pair.Value, last[pair.Key], (last[pair.Key] / pair.Value) - 1))
            .Where(drift => Math.Abs(drift.RelativeChange) > threshold)
            .OrderByDescending(static drift => Math.Abs(drift.RelativeChange))];
}

internal sealed record ReleaseDrift(string Measurement, double FirstMeanNanoseconds, double LastMeanNanoseconds, double RelativeChange);
