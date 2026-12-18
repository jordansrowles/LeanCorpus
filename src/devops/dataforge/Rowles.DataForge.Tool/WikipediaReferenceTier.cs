using Rowles.DataForge.Workloads;

namespace Rowles.DataForge.Tool;

/// <summary>Exact leading bytes that a larger tier shares with an already accepted smaller one.</summary>
public sealed record WikipediaReferencePrefix(string TierName, long ByteCount, string Sha256);

/// <summary>
/// One published size of the Wikipedia reference. Tiers share the dump, selection order, eligibility and
/// normaliser, so they differ only in how many records of the same ordered sequence they keep.
/// </summary>
public sealed record WikipediaReferenceTier(
    string Alias,
    string DatasetId,
    int DatasetVersion,
    int TargetCount,
    int InitialCandidateLimit,
    int MaximumCandidateLimit,
    WikipediaReferencePrefix? RequiredPrefix)
{
    /// <summary>The accepted 20,000-record v1 reference.</summary>
    public static WikipediaReferenceTier V1 { get; } = new(
        "20k",
        WikipediaReferenceContract.DatasetId,
        WikipediaReferenceContract.DatasetVersion,
        WikipediaReferenceContract.TargetCount,
        WikipediaCandidateSelector.InitialCandidateLimit,
        MaximumCandidateLimit: 1_048_576,
        RequiredPrefix: null);

    /// <summary>
    /// The 500,000-record release benchmark tier. 24.4% of the v1 candidates were eligible, so the first
    /// pass already covers 2,097,152 candidates instead of rereading the dump for each doubling.
    /// </summary>
    public static WikipediaReferenceTier Release500K { get; } = new(
        "500k",
        "leancorpus-wikipedia-en-500k",
        DatasetVersion: 1,
        TargetCount: 500_000,
        InitialCandidateLimit: 2_097_152,
        WikipediaCandidateSelector.MaximumCandidateLimit,
        new WikipediaReferencePrefix("leancorpus-wikipedia-en-v1", 84_845_242,
            "b0465841fa5cdaa5b5ea496b8cf4b5281791ef2fe81229fce1d92903d056d504"));

    public static IReadOnlyList<WikipediaReferenceTier> All { get; } = [V1, Release500K];

    /// <summary>The versioned dataset name used for directories and attribution.</summary>
    public string Name => $"{DatasetId}-v{DatasetVersion}";

    public static WikipediaReferenceTier? Find(string alias) =>
        All.FirstOrDefault(tier => tier.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));

    public static WikipediaReferenceTier? FindByDatasetId(string? datasetId) =>
        All.FirstOrDefault(tier => tier.DatasetId.Equals(datasetId, StringComparison.Ordinal));

    public string ReferencePath(string repositoryRoot) =>
        Path.Combine(repositoryRoot, "artifacts", "dataforge", "reference", Name);
}
