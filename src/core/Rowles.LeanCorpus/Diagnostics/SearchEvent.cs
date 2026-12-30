namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// A single search event captured by <see cref="SearchAnalytics"/>.
/// </summary>
public sealed record SearchEvent
{
    /// <summary>Gets the UTC timestamp when the search was executed.</summary>
    public DateTime Timestamp { get; init; }

    /// <summary>Gets the short type name of the query (e.g., <c>TermQuery</c>).</summary>
    public string QueryType { get; init; } = string.Empty;

    /// <summary>
    /// Gets the text of the query when <see cref="SearchAnalytics.IncludeQueryText"/> is on, and otherwise its full
    /// type name.
    /// </summary>
    public string Query { get; init; } = string.Empty;

    /// <summary>Gets the elapsed search time in milliseconds, rounded to two decimal places.</summary>
    public double ElapsedMs { get; init; }

    /// <summary>Gets the total number of documents that matched the query.</summary>
    public int TotalHits { get; init; }

    /// <summary>Gets a value indicating whether this search was served from the query cache.</summary>
    public bool CacheHit { get; init; }
}
