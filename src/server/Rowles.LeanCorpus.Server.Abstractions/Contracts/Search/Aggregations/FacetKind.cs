namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>Identifies a facet aggregation shape.</summary>
public enum FacetKind
{
    /// <summary>Groups exact values.</summary>
    Terms,
    /// <summary>Groups numeric or date ranges.</summary>
    Range,
    /// <summary>Groups dates into calendar or fixed intervals.</summary>
    DateHistogram
}
