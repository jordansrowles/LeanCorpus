using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Server.Core.Relevance;

/// <summary>Names the engine scoring models a text field may select, each with the engine's default parameters.</summary>
internal static class SimilarityCatalogue
{
    private static readonly IReadOnlyDictionary<string, Func<ISimilarity>> Factories = new Dictionary<string, Func<ISimilarity>>(StringComparer.Ordinal)
    {
        ["bm25"] = static () => Bm25Similarity.Instance,
        ["bm25l"] = static () => new Bm25LSimilarity(),
        ["bm25plus"] = static () => new Bm25PlusSimilarity(),
        ["tfidf"] = static () => TfIdfSimilarity.Instance,
        ["tfidf_pivoted"] = static () => TfIdfPivotedSimilarity.Instance,
        ["tfidf_augmented"] = static () => TfIdfAugmentedSimilarity.Instance,
        ["tfidf_double_norm"] = static () => TfIdfDoubleNormSimilarity.Instance,
        ["lm_dirichlet"] = static () => new DirichletSimilarity(),
        ["lm_jelinek_mercer"] = static () => new LMJelinekMercerSimilarity(),
        ["lm_absolute_discounting"] = static () => LMAbsoluteDiscountingSimilarity.Instance,
    };

    internal static IEnumerable<string> Names => Factories.Keys;

    internal static bool Contains(string name) => Factories.ContainsKey(name);

    internal static ISimilarity Create(string name) => Factories[name]();
}
