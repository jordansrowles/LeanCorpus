namespace Rowles.LeanCorpus.Search.Queries;

/// <summary>
/// Reciprocal Rank Fusion (RRF) query that merges result lists from multiple child
/// queries without requiring score normalisation.
/// <para>
/// Score formula: <c>score(d) = Σ 1/(k + rank_i(d))</c> where <c>k</c> defaults to 60.
/// </para>
/// <para>
/// A rank counts when it is within <see cref="WindowSize"/>. Every document that a child query matches is a hit;
/// those outside every window come last, with a score of zero.
/// </para>
/// </summary>
public sealed class RrfQuery : Query
{
    private readonly List<Query> _queries = [];

    /// <summary>The ranking constant <c>k</c>. Higher values reduce the impact of top-ranked results. Default: 60.</summary>
    public int K { get; }

    /// <summary>How many of each child query's best documents count towards the ranking. Default: 1,000.</summary>
    /// <remarks>The ranking is the same for every page size. A larger window costs more time and memory for each child.</remarks>
    public int WindowSize { get; }

    private const int DefaultWindowSize = 1000;

    /// <summary>The child queries whose result lists will be fused.</summary>
    public IReadOnlyList<Query> Queries => _queries;

    /// <inheritdoc/>
    public override string Field => _queries.Count > 0 ? _queries[0].Field : string.Empty;

    /// <summary>Initialises a new <see cref="RrfQuery"/> with the given rank constant.</summary>
    /// <param name="k">
    /// The ranking constant. Higher values reduce the impact of top-ranked results.
    /// Must be greater than zero. Default: 60.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="k"/> is zero or negative.</exception>
    public RrfQuery(int k = 60)
        : this(k, DefaultWindowSize)
    {
    }

    /// <summary>Initialises a new <see cref="RrfQuery"/> with the given rank constant and window.</summary>
    /// <param name="k">The ranking constant. Must be greater than zero.</param>
    /// <param name="windowSize">How many of each child query's best documents count. Must be greater than zero.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when either value is zero or negative.</exception>
    public RrfQuery(int k, int windowSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSize);
        K = k;
        WindowSize = windowSize;
    }

    /// <summary>Adds a child query whose results will be fused. Returns <c>this</c> for chaining.</summary>
    public RrfQuery Add(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);
        _queries.Add(query);
        return this;
    }

    /// <summary>
    /// Combines multiple <see cref="Scoring.TopDocs"/> result sets using RRF scoring.
    /// </summary>
    /// <param name="resultSets">The lists to combine, each with its best document first.</param>
    /// <param name="topN">The maximum number of results to return.</param>
    /// <param name="k">The ranking constant. Must be greater than zero.</param>
    /// <returns>The combined ranking. It is partial when one of the lists is.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="k"/> is zero or negative.</exception>
    public static Scoring.TopDocs Combine(Scoring.TopDocs[] resultSets, int topN, int k = 60)
    {
        ArgumentNullException.ThrowIfNull(resultSets);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        if (resultSets.Length == 0 || topN <= 0)
            return Scoring.TopDocs.Empty;

        var ranked = Fuse(resultSets, k, int.MaxValue, boost: 1);
        return new Scoring.TopDocs(
            ranked.Length,
            ranked.Length > topN ? ranked[..topN] : ranked,
            Array.Exists(resultSets, static results => results.IsPartial));
    }

    /// <summary>Scores the documents within the window of a child's list, best first.</summary>
    internal Scoring.ScoreDoc[] Fuse(Scoring.TopDocs[] resultSets) => Fuse(resultSets, K, WindowSize, Boost);

    private static Scoring.ScoreDoc[] Fuse(Scoring.TopDocs[] resultSets, int k, int windowSize, float boost)
    {
        var scores = new Dictionary<int, float>();
        foreach (var results in resultSets)
        {
            int count = Math.Min(results.ScoreDocs.Length, windowSize);
            for (int i = 0; i < count; i++)
            {
                int docId = results.ScoreDocs[i].DocId;
                scores[docId] = scores.GetValueOrDefault(docId) + 1.0f / ((long)k + i + 1);
            }
        }

        var ranked = new Scoring.ScoreDoc[scores.Count];
        int next = 0;
        foreach (var (docId, score) in scores)
            ranked[next++] = new Scoring.ScoreDoc(docId, score * boost);

        // Ties are in document order, as in every other search.
        Array.Sort(ranked, static (a, b) =>
        {
            int byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.DocId.CompareTo(b.DocId);
        });
        return ranked;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) =>
        obj is RrfQuery other &&
        K == other.K && WindowSize == other.WindowSize && Boost == other.Boost && // NOSONAR: S1244, equal queries have exactly equal boosts.
        _queries.Count == other._queries.Count &&
        _queries.SequenceEqual(other._queries);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(nameof(RrfQuery));
        h.Add(K);
        h.Add(WindowSize);
        foreach (var q in _queries) h.Add(q);
        return CombineBoost(h.ToHashCode());
    }

    /// <inheritdoc/>
    public override void Visit(QueryVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        foreach (var query in _queries)
            query.Visit(visitor.GetSubVisitor(Occur.Should, this));
    }
}
