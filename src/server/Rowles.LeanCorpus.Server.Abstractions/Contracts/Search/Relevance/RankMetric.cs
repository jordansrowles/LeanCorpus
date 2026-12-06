using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>A ranking quality metric, computed over the top <c>K</c> hits of each rated query.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RankMetric>))]
public enum RankMetric
{
    /// <summary>The share of the top <c>K</c> hits that are relevant.</summary>
    PrecisionAtK,

    /// <summary>The share of relevant rated documents found in the top <c>K</c> hits.</summary>
    RecallAtK,

    /// <summary>The reciprocal of the rank of the first relevant hit, or zero when none is in the top <c>K</c>.</summary>
    MeanReciprocalRank,

    /// <summary>Normalised discounted cumulative gain, using the graded ratings as gains.</summary>
    NormalisedDiscountedCumulativeGain,
}
