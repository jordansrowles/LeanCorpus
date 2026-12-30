using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Searches an immutable composition of multiple directory snapshots without merging their files.
/// </summary>
/// <remarks>
/// A <see cref="VectorQuery"/> selects its <see cref="VectorQuery.TopK"/> candidates across every
/// component, so the composition observes one global selection, as a single snapshot does (ADR049).
/// <see cref="RrfQuery"/> and <see cref="MoreLikeThisQuery"/> are likewise worked out once over every component.
/// </remarks>
public sealed class MultiReader : IDisposable
{
    private readonly IndexSearcher[] _searchers;
    private readonly int[] _docBases;
    private readonly int _totalDocCount;
    private int _disposed;

    /// <summary>
    /// Opens one immutable searcher snapshot per directory in input order.
    /// </summary>
    /// <param name="directories">The directories to compose. Input order defines global document-ID offsets.</param>
    /// <param name="config">Optional searcher configuration applied to every component.</param>
    public MultiReader(IReadOnlyList<Store.MMapDirectory> directories, IndexSearcherConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(directories);
        if (directories.Count == 0)
            throw new ArgumentException("At least one directory is required.", nameof(directories));

        config ??= new IndexSearcherConfig();
        _searchers = new IndexSearcher[directories.Count];
        _docBases = new int[directories.Count];
        int docBase = 0;
        try
        {
            for (int i = 0; i < directories.Count; i++)
            {
                ArgumentNullException.ThrowIfNull(directories[i]);
                var searcher = new IndexSearcher(directories[i], config);
                _searchers[i] = searcher;
                _docBases[i] = docBase;
                docBase = checked(docBase + searcher.Stats.TotalDocCount);
            }
            _totalDocCount = docBase;
        }
        catch
        {
            foreach (var searcher in _searchers)
                searcher?.Dispose();
            throw;
        }
    }

    /// <summary>Gets the number of component snapshots in this composition.</summary>
    public int ReaderCount => _searchers.Length;

    /// <summary>Gets the total number of documents across component snapshots.</summary>
    public int MaxDoc => _totalDocCount;

    /// <summary>Gets the captured commit generation for each component in input order.</summary>
    public IReadOnlyList<int> CommitGenerations
        => _searchers.Select(static searcher => searcher.CommitGeneration).ToArray();

    /// <summary>
    /// Builds an immutable global ordinal map for a sorted DocValues field across the
    /// component snapshots in input order.
    /// </summary>
    /// <param name="fieldName">The sorted or sorted-set DocValues field.</param>
    /// <param name="sortedSet">When true, reads the sorted-set term dictionary.</param>
    /// <returns>A map whose source indexes match the component directory order.</returns>
    public OrdinalMap GetOrdinalMap(string fieldName, bool sortedSet = false)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var sourceTerms = new IReadOnlyList<string>[_searchers.Length];
        for (int i = 0; i < _searchers.Length; i++)
            sourceTerms[i] = _searchers[i].GetOrdinalMap(fieldName, sortedSet).Terms;
        return OrdinalMap.Build(sourceTerms);
    }

    /// <summary>Searches all component snapshots by score.</summary>
    public TopDocs Search(Query query, int topN)
        => Search(query, topN, [SortField.Score]);

    /// <summary>Searches all component snapshots using the supplied sort order.</summary>
    public TopDocs Search(Query query, int topN, params SortField[] sorts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sorts);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (topN <= 0)
            return TopDocs.Empty;
        if (sorts.Length == 0)
            sorts = [SortField.Score];

        var candidates = CollectCandidates(query, topN, sorts, out int totalHits, out bool isPartial);
        candidates.Sort((left, right) => Compare(left, right, sorts));
        int count = Math.Min(topN, candidates.Count);
        var results = new ScoreDoc[count];
        for (int i = 0; i < count; i++)
            results[i] = candidates[i].Document;
        return new TopDocs(totalHits, results, isPartial);
    }

    /// <summary>
    /// Returns the next page after a result from this immutable composition.
    /// </summary>
    public TopDocs SearchAfter(ScoreDoc after, Query query, int topN, params SortField[] sorts)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sorts);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (topN <= 0)
            return TopDocs.Empty;
        if (sorts.Length == 0)
            sorts = [SortField.Score];

        var afterValues = CaptureAfterValues(after, sorts);
        var candidates = CollectCandidates(query, _totalDocCount, sorts, out int totalHits, out bool isPartial);
        candidates.RemoveAll(candidate => Compare(candidate, after, afterValues, sorts) <= 0);
        candidates.Sort((left, right) => Compare(left, right, sorts));
        int count = Math.Min(topN, candidates.Count);
        var results = new ScoreDoc[count];
        for (int i = 0; i < count; i++)
            results[i] = candidates[i].Document;
        return new TopDocs(totalHits, results, isPartial);
    }

    /// <summary>Searches and merges facet counts from all component snapshots.</summary>
    public (TopDocs Results, IReadOnlyList<FacetResult> Facets) SearchWithFacets(
        Query query, int topN, params string[] facetFields)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(facetFields);
        var results = Search(query, topN);
        var counts = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        using var shared = ShareRankings(query);
        foreach (var searcher in _searchers)
        {
            foreach (var facet in searcher.SearchWithFacets(query, searcher.Stats.TotalDocCount, facetFields).Facets)
            {
                if (!counts.TryGetValue(facet.FieldName, out var fieldCounts))
                {
                    fieldCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                    counts.Add(facet.FieldName, fieldCounts);
                }
                foreach (var bucket in facet.Buckets)
                    fieldCounts[bucket.Value] = fieldCounts.GetValueOrDefault(bucket.Value) + bucket.Count;
            }
        }

        var facets = counts.Select(static field =>
        {
            var buckets = field.Value.Select(static pair => new FacetBucket(pair.Key, pair.Value)).ToList();
            buckets.Sort(static (left, right) =>
            {
                int comparison = right.Count.CompareTo(left.Count);
                return comparison != 0 ? comparison : string.CompareOrdinal(left.Value, right.Value);
            });
            return new FacetResult(field.Key, buckets);
        }).ToArray();
        return (results, facets);
    }

    /// <summary>Disposes all component searcher snapshots.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            return;
        foreach (var searcher in _searchers)
            searcher.Dispose();
    }

    private List<CompositeHit> CollectCandidates(Query query, int topN, IReadOnlyList<SortField> sorts, out int totalHits, out bool isPartial)
    {
        using var shared = ShareRankings(query);
        var candidates = new List<CompositeHit>();
        totalHits = 0;
        isPartial = false;
        for (int i = 0; i < _searchers.Length; i++)
        {
            int componentTopN = Math.Min(topN, _searchers[i].Stats.TotalDocCount);
            var local = _searchers[i].Search(query, componentTopN, sorts.ToArray());
            totalHits = checked(totalHits + local.TotalHits);
            isPartial |= local.IsPartial;
            foreach (var document in local.ScoreDocs)
            {
                var global = new ScoreDoc(document.DocId + _docBases[i], document.Score);
                candidates.Add(new CompositeHit(global, CaptureCompositeSortValues(i, document, global, sorts)));
            }
        }
        return candidates;
    }

    /// <summary>
    /// Works out, over all components, what the vector, similar document and combined ranking queries select, and
    /// gives every component its share until disposal.
    /// </summary>
    private SeedScopes? ShareRankings(Query query)
    {
        // Reject unsupported or cyclic composition before walking the tree for such queries and
        // before any component pays for a selection (ADR049).
        _searchers[0].ValidateQueryComposition(query);
        var scopes = SeedGlobalVectorSelections(query);
        try
        {
            // Only the root and the parts of a root combined ranking may be queries of these kinds.
            var root = IndexSearcher.RewriteQuery(query);
            var fusion = root as RrfQuery;
            MoreLikeThisQuery[] similar = [.. (fusion?.Queries ?? [root]).Select(IndexSearcher.RewriteQuery).OfType<MoreLikeThisQuery>()];
            if (fusion is null && similar.Length == 0)
                return scopes;

            scopes ??= new SeedScopes();
            var rankings = new SharedRankings[_searchers.Length];
            for (int i = 0; i < rankings.Length; i++)
            {
                rankings[i] = new SharedRankings();
                scopes.Add(_searchers[i].UseSharedRankings(rankings[i]));
            }

            foreach (var source in similar)
                ShareSimilarTerms(source, rankings);
            if (fusion is not null)
                ShareFusion(fusion, rankings);
            return scopes;
        }
        catch
        {
            scopes?.Dispose();
            throw;
        }
    }

    private void ShareSimilarTerms(MoreLikeThisQuery query, SharedRankings[] rankings)
    {
        int component = ResolveReader(query.DocId, out int localDocId);
        var terms = _searchers[component].ExtractMoreLikeThisTerms(query, localDocId, _totalDocCount,
            term => _searchers.Sum(searcher => searcher.GetMoreLikeThisDocFreq(term)));
        for (int i = 0; i < rankings.Length; i++)
            rankings[i].Similar[query] = (terms, i == component ? localDocId : -1);
    }

    private void ShareFusion(RrfQuery query, SharedRankings[] rankings)
    {
        var parts = new TopDocs[query.Queries.Count];
        for (int part = 0; part < parts.Length; part++)
        {
            var merged = new List<ScoreDoc>();
            for (int i = 0; i < _searchers.Length; i++)
            {
                foreach (var hit in _searchers[i].SearchFusionPart(query.Queries[part], query.WindowSize).ScoreDocs)
                    merged.Add(new ScoreDoc(hit.DocId + _docBases[i], hit.Score));
            }

            merged.Sort(static (left, right) =>
            {
                int byScore = right.Score.CompareTo(left.Score);
                return byScore != 0 ? byScore : left.DocId.CompareTo(right.DocId);
            });
            parts[part] = new TopDocs(merged.Count, [.. merged]);
        }

        var shares = new List<ScoreDoc>[_searchers.Length];
        for (int i = 0; i < shares.Length; i++)
            shares[i] = [];
        foreach (var hit in query.Fuse(parts))
            shares[ResolveReader(hit.DocId, out int localDocId)].Add(new ScoreDoc(localDocId, hit.Score));
        for (int i = 0; i < rankings.Length; i++)
            rankings[i].Fused[query] = [.. shares[i]];
    }

    /// <summary>
    /// Selects each vector query's top candidates across all components and seeds every component
    /// with its share, so component searches and their enclosing clauses see the global set.
    /// Nested vector queries (in another vector query's filter) are selected first.
    /// </summary>
    private SeedScopes? SeedGlobalVectorSelections(Query query)
    {
        var vectors = _searchers[0].CollectVectorQueries(query);
        if (vectors.Count == 0)
            return null;

        // Value-keyed, like the per-search plans, so equal rewritten copies find the global seed.
        var plans = new Dictionary<VectorQuery, PreparedVectorQuery>[_searchers.Length];
        for (int i = 0; i < plans.Length; i++)
            plans[i] = new Dictionary<VectorQuery, PreparedVectorQuery>();

        foreach (var vector in vectors)
        {
            if (plans[0].ContainsKey(vector))
                continue;

            var merged = new List<(ScoreDoc Local, int Component, int CompositeId)>();
            for (int i = 0; i < _searchers.Length; i++)
            {
                PreparedVectorQuery local;
                using (_searchers[i].UsePreparedVectorPlans(plans[i]))
                    local = _searchers[i].SelectVectorCandidates(vector);
                foreach (var member in local.Members)
                    merged.Add((member, i, checked(member.DocId + _docBases[i])));
            }

            merged.Sort(static (left, right) =>
            {
                int byScore = right.Local.Score.CompareTo(left.Local.Score);
                return byScore != 0 ? byScore : left.CompositeId.CompareTo(right.CompositeId);
            });

            var selected = new List<ScoreDoc>[_searchers.Length];
            for (int i = 0; i < selected.Length; i++)
                selected[i] = [];
            int count = Math.Min(vector.TopK, merged.Count);
            for (int i = 0; i < count; i++)
                selected[merged[i].Component].Add(merged[i].Local);
            for (int i = 0; i < _searchers.Length; i++)
                plans[i].Add(vector, new PreparedVectorQuery(selected[i].ToArray()));
        }

        var scopes = new SeedScopes();
        for (int i = 0; i < _searchers.Length; i++)
            scopes.Add(_searchers[i].UsePreparedVectorPlans(plans[i]));
        return scopes;
    }

    private sealed class SeedScopes : IDisposable
    {
        private readonly List<IDisposable> _scopes = [];

        public void Add(IDisposable scope) => _scopes.Add(scope);

        public void Dispose()
        {
            for (int i = _scopes.Count - 1; i >= 0; i--)
                _scopes[i].Dispose();
        }
    }

    private CursorSortValue[] CaptureAfterValues(ScoreDoc after, IReadOnlyList<SortField> sorts)
    {
        int readerIndex = ResolveReader(after.DocId, out int localDocId);
        var local = new ScoreDoc(localDocId, after.Score);
        return CaptureCompositeSortValues(readerIndex, local, after, sorts);
    }

    private CursorSortValue[] CaptureCompositeSortValues(
        int readerIndex,
        ScoreDoc local,
        ScoreDoc global,
        IReadOnlyList<SortField> sorts)
    {
        var values = _searchers[readerIndex].CaptureCursorSortValues(local, sorts);
        for (int i = 0; i < sorts.Count; i++)
        {
            if (sorts[i].Type == SortFieldType.DocId)
                values[i] = CursorSortValue.FromInt64(SortFieldType.DocId, global.DocId);
        }
        return values;
    }

    private int ResolveReader(int globalDocId, out int localDocId)
    {
        if ((uint)globalDocId >= (uint)_totalDocCount)
            throw new ArgumentOutOfRangeException(nameof(globalDocId));
        int low = 0;
        int high = _docBases.Length - 1;
        int result = 0;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            if (_docBases[middle] <= globalDocId)
            {
                result = middle;
                low = middle + 1;
            }
            else
                high = middle - 1;
        }
        localDocId = globalDocId - _docBases[result];
        return result;
    }

    private static int Compare(CompositeHit left, CompositeHit right, IReadOnlyList<SortField> sorts)
        => Compare(left.Values, left.Document.DocId, right.Values, right.Document.DocId, sorts);

    private static int Compare(CompositeHit left, ScoreDoc right, CursorSortValue[] rightValues, IReadOnlyList<SortField> sorts)
        => Compare(left.Values, left.Document.DocId, rightValues, right.DocId, sorts);

    private static int Compare(
        IReadOnlyList<CursorSortValue> left,
        int leftDocId,
        IReadOnlyList<CursorSortValue> right,
        int rightDocId,
        IReadOnlyList<SortField> sorts)
    {
        for (int i = 0; i < sorts.Count; i++)
        {
            bool spatialDistance = sorts[i].Type is SortFieldType.GeoDistance or SortFieldType.XYDistance;
            if (spatialDistance && left[i].IsMissing != right[i].IsMissing)
                return left[i].IsMissing ? 1 : -1;

            int comparison = sorts[i].Type switch
            {
                SortFieldType.Score or SortFieldType.Numeric or SortFieldType.GeoDistance or SortFieldType.XYDistance
                    => left[i].Numeric.CompareTo(right[i].Numeric),
                SortFieldType.DocId or SortFieldType.Int64 => left[i].Int64.CompareTo(right[i].Int64),
                SortFieldType.String => string.CompareOrdinal(left[i].String, right[i].String),
                _ => throw new NotSupportedException($"Sort type '{sorts[i].Type}' is not supported by MultiReader.")
            };
            if (comparison != 0)
                return sorts[i].Descending ? -comparison : comparison;
        }
        return leftDocId.CompareTo(rightDocId);
    }

    private sealed record CompositeHit(ScoreDoc Document, CursorSortValue[] Values);
}
