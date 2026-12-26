using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Search.Ranking;
using Rowles.LeanCorpus.Search.Spatial.Internal;
using Rowles.LeanCorpus.Search.XY;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Thread-safe query result cache. Entries are keyed by the query, the requested number of results and the searcher
/// that answered. Reads are lock-free. When the soft entry cap is exceeded, or the cache is invalidated, the whole
/// table is replaced by an empty one.
/// </summary>
/// <remarks>
/// <para>
/// An <see cref="IndexSearcher"/> only reuses results that it stored itself, so a searcher that is still finishing a
/// search after a refresh cannot answer for its replacement. Results that <see cref="Put(Query, int, TopDocs)"/>
/// stores directly belong to no searcher: call <see cref="Invalidate"/> when the index they came from changes.
/// </para>
/// <para>
/// A result is copied when it is stored and when it is returned, so callers may change what they receive.
/// </para>
/// </remarks>
public sealed class QueryCache
{
    internal static string CreateQueryFingerprint(Query query) => QueryFingerprint.Create(query);

    /// <summary>
    /// Describes a query in a way that stays the same in another process. A query that can only be told apart by its
    /// hash code is described by its type and field, as hash codes of text change from one process to the next.
    /// </summary>
    internal static string DescribeQuery(Query query)
    {
        string fingerprint = QueryFingerprint.Create(query);
        return fingerprint.Contains(QueryFingerprint.HashMarker, StringComparison.Ordinal)
            ? $"{query.GetType().Name}|{query.Field}"
            : fingerprint;
    }

    private readonly int _maxEntries;
    private volatile Table _table;
    private long _hits;
    private long _misses;

    /// <summary>
    /// Initialises a new <see cref="QueryCache"/> with the specified maximum entry count.
    /// </summary>
    /// <param name="maxEntries">The maximum number of entries to hold. Must be at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="maxEntries"/> is less than 1.</exception>
    public QueryCache(int maxEntries = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _maxEntries = maxEntries;
        _table = new Table(maxEntries);
    }

    /// <summary>Total cache hits since creation.</summary>
    public long Hits => Interlocked.Read(ref _hits);

    /// <summary>Total cache misses since creation.</summary>
    public long Misses => Interlocked.Read(ref _misses);

    /// <summary>Number of cached entries.</summary>
    public int Count => _table.Count;

    /// <summary>
    /// Tries to retrieve a cached result. Returns null on miss.
    /// Lock-free on the read path.
    /// </summary>
    public TopDocs? TryGet(Query query, int topN)
        => TryGet(query, topN, string.Empty);

    /// <summary>Tries to retrieve a result using an additional immutable result identity.</summary>
    /// <remarks>Use this for result-affecting profile, ruleset, or pipeline identities.</remarks>
    public TopDocs? TryGet(Query query, int topN, string resultIdentity)
        => TryGet(query, topN, resultIdentity, stages: null, searcher: 0);

    internal TopDocs? TryGet(Query query, int topN, string resultIdentity, RankingStageComparison? stages, long searcher)
    {
        ArgumentNullException.ThrowIfNull(resultIdentity);
        if (_table.TryGet(CreateKey(query, topN, resultIdentity, stages, searcher)) is { } result)
        {
            Interlocked.Increment(ref _hits);
            return Copy(result);
        }

        Interlocked.Increment(ref _misses);
        return null;
    }

    /// <summary>
    /// Stores a query result in the cache. If the soft entry cap is exceeded,
    /// the entire table is swapped for an empty one.
    /// </summary>
    public void Put(Query query, int topN, TopDocs result)
        => Put(query, topN, result, string.Empty);

    /// <summary>Stores a result using an additional immutable result identity.</summary>
    public void Put(Query query, int topN, TopDocs result, string resultIdentity)
        => Put(query, topN, result, resultIdentity, stages: null, searcher: 0);

    internal void Put(Query query, int topN, TopDocs result, string resultIdentity, RankingStageComparison? stages, long searcher)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(resultIdentity);
        var table = _table;
        table.Set(CreateKey(query, topN, resultIdentity, stages, searcher), Copy(result));

        // Only the first thread to see the full table replaces it.
        if (table.Count > _maxEntries && _table == table)
            Interlocked.CompareExchange(ref _table, new Table(_maxEntries), table);
    }

    /// <summary>Releases all cached entries. The hit and miss counters keep their values.</summary>
    public void Invalidate() => _table = new Table(_maxEntries);

    /// <summary>Clears all entries and resets counters.</summary>
    public void Clear()
    {
        Invalidate();
        Interlocked.Exchange(ref _hits, 0);
        Interlocked.Exchange(ref _misses, 0);
    }

    private static TopDocs Copy(TopDocs result)
        => result.ScoreDocs is { Length: > 0 } scoreDocs
            ? new TopDocs(result.TotalHits, [.. scoreDocs], result.IsPartial)
            : result;

    // Some fingerprints identify a query, or part of one, only by its 32-bit hash code. Two different queries can
    // share that, so the key then holds the query as well and compares it.
    private static CacheKey CreateKey(Query query, int topN, string resultIdentity, RankingStageComparison? stages, long searcher)
    {
        string fingerprint = QueryFingerprint.Create(query);
        bool identifiedByHash = fingerprint.Contains(QueryFingerprint.HashMarker, StringComparison.Ordinal);
        return new CacheKey(fingerprint, topN, resultIdentity, identifiedByHash ? query : null, stages, searcher);
    }

    private readonly record struct CacheKey(
        string QueryFingerprint, int TopN, string ResultIdentity, Query? Query, RankingStageComparison? Stages, long Searcher);

    /// <summary>Results with their number, which is counted here because a concurrent dictionary locks to count.</summary>
    private sealed class Table(int capacity)
    {
        private readonly ConcurrentDictionary<CacheKey, TopDocs> _results = new(Environment.ProcessorCount, capacity);
        private int _count;

        internal int Count => Volatile.Read(ref _count);

        internal TopDocs? TryGet(in CacheKey key) => _results.GetValueOrDefault(key);

        internal void Set(in CacheKey key, TopDocs result)
        {
            if (_results.TryAdd(key, result))
                Interlocked.Increment(ref _count);
            else
                _results[key] = result;
        }
    }

    private static class QueryFingerprint
    {
        internal const string HashMarker = "|hash=";

        public static string Create(Query query)
        {
            var builder = new StringBuilder(128);
            Append(query, builder);
            return builder.ToString();
        }

        private static void Append(Query query, StringBuilder builder)
        {
            builder.Append(query.GetType().Name)
                .Append("|b=")
                .Append(query.Boost.ToString("R", CultureInfo.InvariantCulture));

            switch (query)
            {
                case TermQuery tq:
                    AppendPart(builder, tq.Field);
                    AppendPart(builder, tq.Term);
                    break;
                case PhraseQuery pq:
                    AppendPart(builder, pq.Field);
                    builder.Append("|slop=").Append(pq.Slop);
                    for (int i = 0; i < pq.TermSpan.Length; i++)
                    {
                        builder.Append("|pos=").Append(pq.PositionSpan[i]);
                        AppendPart(builder, pq.TermSpan[i]);
                    }
                    break;
                case MultiPhraseQuery mpq:
                    AppendPart(builder, mpq.Field);
                    builder.Append("|slop=").Append(mpq.Slop);
                    for (int i = 0; i < mpq.TermGroups.Count; i++)
                    {
                        builder.Append("|pos=").Append(mpq.Positions[i]).Append('(');
                        foreach (var term in mpq.TermGroups[i]) AppendPart(builder, term);
                        builder.Append(')');
                    }
                    break;
                case BooleanQuery bq:
                    builder.Append("|msm=").Append(bq.MinimumNumberShouldMatch);
                    foreach (var clause in bq.Clauses)
                    {
                        builder.Append("|").Append(clause.Occur).Append("(");
                        Append(clause.Query, builder);
                        builder.Append(')');
                    }
                    break;
                case DrillDownQuery ddq:
                    builder.Append("|base=(");
                    Append(ddq.BaseQuery, builder);
                    builder.Append(')');
                    foreach (var selection in ddq.Selections)
                    {
                        AppendPart(builder, selection.Field);
                        AppendPart(builder, selection.IndexedValue);
                    }
                    break;
                case ConstantScoreQuery csq:
                    builder.Append("|score=").Append(csq.ConstantScore.ToString("R", CultureInfo.InvariantCulture)).Append("(");
                    Append(csq.Inner, builder);
                    builder.Append(')');
                    break;
                case DisjunctionMaxQuery dmq:
                    builder.Append("|tie=").Append(dmq.TieBreakerMultiplier.ToString("R", CultureInfo.InvariantCulture));
                    foreach (var disjunct in dmq.Disjuncts)
                    {
                        builder.Append("(");
                        Append(disjunct, builder);
                        builder.Append(')');
                    }
                    break;
                case RangeQuery rq:
                    AppendPart(builder, rq.Field);
                    builder.Append("|min=").Append(rq.Min.ToString("R", CultureInfo.InvariantCulture));
                    builder.Append("|max=").Append(rq.Max.ToString("R", CultureInfo.InvariantCulture));
                    builder.Append("|incMin=").Append(rq.IncludeMin);
                    builder.Append("|incMax=").Append(rq.IncludeMax);
                    break;
                case Int64RangeQuery irq:
                    AppendPart(builder, irq.Field);
                    builder.Append("|min=").Append(irq.Min);
                    builder.Append("|max=").Append(irq.Max);
                    builder.Append("|incMin=").Append(irq.IncludeMin);
                    builder.Append("|incMax=").Append(irq.IncludeMax);
                    break;
                case BinaryRangeQuery brq:
                    AppendPart(builder, brq.Field);
                    builder.Append("|incMin=").Append(brq.IncludeLower);
                    builder.Append("|incMax=").Append(brq.IncludeUpper);
                    AppendBytes(builder, brq.Lower);
                    AppendBytes(builder, brq.Upper);
                    break;
                case MatchAllDocsQuery:
                    break;
                case MatchNoDocsQuery mndq:
                    AppendPart(builder, mndq.Reason);
                    break;
                case FieldExistsQuery feq:
                    AppendPart(builder, feq.Field);
                    break;
                case TermInSetQuery tisq:
                    AppendPart(builder, tisq.Field);
                    foreach (var term in tisq.Terms) AppendPart(builder, term);
                    break;
                case TermsQuery termsQuery:
                    AppendPart(builder, termsQuery.Field);
                    foreach (var term in termsQuery.Terms) AppendBytes(builder, term);
                    break;
                case SynonymQuery sq:
                    AppendPart(builder, sq.Field);
                    foreach (var term in sq.Terms) AppendPart(builder, term);
                    break;
                case PointInSetQuery pisq:
                    AppendPart(builder, pisq.Field);
                    foreach (var point in pisq.Points)
                        builder.Append("|pt=").Append(point.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case GeoShapeQuery geoShapeQuery:
                    AppendPart(builder, geoShapeQuery.Field);
                    builder.Append("|relation=").Append((byte)geoShapeQuery.Relation).Append('|');
                    SpatialGeometryFingerprint.Append(geoShapeQuery.Geometry, builder);
                    break;
                case XYShapeQuery xyShapeQuery:
                    AppendPart(builder, xyShapeQuery.Field);
                    builder.Append("|relation=").Append((byte)xyShapeQuery.Relation).Append('|');
                    SpatialGeometryFingerprint.Append(xyShapeQuery.Geometry, builder);
                    break;
                case BinaryPointInSetQuery bpisq:
                    AppendPart(builder, bpisq.Field);
                    foreach (var point in bpisq.Points)
                        AppendBytes(builder, point);
                    break;
                case PrefixQuery pq:
                    AppendPart(builder, pq.Field);
                    AppendPart(builder, pq.Prefix);
                    builder.Append("|exp=").Append(pq.MaximumExpansions);
                    break;
                case WildcardQuery wq:
                    AppendPart(builder, wq.Field);
                    AppendPart(builder, wq.Pattern);
                    builder.Append("|exp=").Append(wq.MaximumExpansions);
                    break;
                case RegexpQuery rq:
                    AppendPart(builder, rq.Field);
                    AppendPart(builder, rq.Pattern);
                    builder.Append("|opt=").Append((int)rq.EffectiveOptions);
                    AppendPart(builder, rq.CultureName ?? string.Empty);
                    builder.Append("|exp=").Append(rq.MaximumExpansions);
                    break;
                case FuzzyQuery fq:
                    AppendPart(builder, fq.Field);
                    AppendPart(builder, fq.Term);
                    builder.Append("|edits=").Append(fq.MaxEdits).Append("|exp=").Append(fq.MaxExpansions);
                    break;
                case FunctionScoreQuery fsq:
                    AppendValuesSource(builder, fsq.ValuesSource);
                    builder.Append("|mode=").Append(fsq.Mode).Append("(");
                    Append(fsq.Inner, builder);
                    builder.Append(')');
                    break;
                case FunctionQuery functionQuery:
                    AppendValuesSource(builder, functionQuery.ValuesSource);
                    break;
                case BlockJoinQuery bjq:
                    builder.Append("|child=(");
                    Append(bjq.ChildQuery, builder);
                    builder.Append(')');
                    break;
                case RrfQuery rrf:
                    builder.Append("|k=").Append(rrf.K).Append("|window=").Append(rrf.WindowSize);
                    foreach (var child in rrf.Queries)
                    {
                        builder.Append("(");
                        Append(child, builder);
                        builder.Append(')');
                    }
                    break;
                case VectorQuery vq:
                    AppendPart(builder, vq.Field);
                    builder.Append("|topK=").Append(vq.TopK)
                        .Append("|ef=").Append(vq.EfSearch)
                        .Append("|over=").Append(vq.IsOversamplingAutomatic ? "auto" : vq.OversamplingFactor)
                        .Append("|vec=");
                    foreach (float value in vq.QueryVector)
                        builder.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(',');
                    if (vq.Filter is not null)
                    {
                        builder.Append("|filter=(");
                        Append(vq.Filter, builder);
                        builder.Append(')');
                    }
                    break;
                case CombinedFieldsQuery cfq:
                    builder.Append("|msm=").Append(cfq.MinimumShouldMatch).Append("|fields=").Append(cfq.Fields.Count);
                    foreach (var field in cfq.Fields) AppendPart(builder, field);
                    foreach (var term in cfq.Terms) AppendPart(builder, term);
                    foreach (var fieldWeight in cfq.FieldWeights.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                    {
                        AppendPart(builder, fieldWeight.Key);
                        builder.Append("|w=").Append(fieldWeight.Value.ToString("R", CultureInfo.InvariantCulture));
                    }
                    break;
                case IntervalsQuery iq:
                    builder.Append("|src=");
                    AppendIntervalsSource(iq.Source, builder);
                    break;
                default:
                    AppendPart(builder, query.Field);
                    builder.Append(HashMarker).Append(query.GetHashCode());
                    break;
            }
        }

        private static void AppendPart(StringBuilder builder, string value)
            => builder.Append('|').Append(value.Length).Append(':').Append(value);

        private static void AppendValuesSource(
            StringBuilder builder,
            Scoring.DoubleValuesSource source)
        {
            AppendPart(builder, source.GetType().FullName ?? source.GetType().Name);
            AppendPart(builder, source.ToString() ?? string.Empty);
            builder.Append(HashMarker).Append(source.GetHashCode());
        }

        private static void AppendBytes(StringBuilder builder, ReadOnlyMemory<byte>? value)
        {
            if (value is null)
            {
                builder.Append("|null");
                return;
            }

            var span = value.Value.Span;
            builder.Append('|').Append(span.Length).Append(':');
            for (int i = 0; i < span.Length; i++)
                builder.Append(span[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        private static void AppendIntervalsSource(IntervalsSource source, StringBuilder builder)
        {
            builder.Append(source.GetType().Name);
            switch (source)
            {
                case IntervalsTermSource termSource:
                    AppendPart(builder, termSource.Field);
                    AppendPart(builder, termSource.Term);
                    break;
                case IntervalsPhraseSource phraseSource:
                    AppendPart(builder, phraseSource.Field);
                    foreach (var term in phraseSource.Terms) AppendPart(builder, term);
                    break;
                case IntervalsOrSource orSource:
                    foreach (var child in orSource.Sources)
                    {
                        builder.Append('(');
                        AppendIntervalsSource(child, builder);
                        builder.Append(')');
                    }
                    break;
                case IntervalsOrderedSource orderedSource:
                    builder.Append("|g=").Append(orderedSource.MaxGaps);
                    foreach (var child in orderedSource.Sources)
                    {
                        builder.Append('(');
                        AppendIntervalsSource(child, builder);
                        builder.Append(')');
                    }
                    break;
                case IntervalsUnorderedSource unorderedSource:
                    builder.Append("|g=").Append(unorderedSource.MaxGaps);
                    foreach (var child in unorderedSource.Sources)
                    {
                        builder.Append('(');
                        AppendIntervalsSource(child, builder);
                        builder.Append(')');
                    }
                    break;
                case IntervalsContainingSource containingSource:
                    builder.Append('(');
                    AppendIntervalsSource(containingSource.Outer, builder);
                    builder.Append(")(");
                    AppendIntervalsSource(containingSource.Inner, builder);
                    builder.Append(')');
                    break;
                case IntervalsContainedBySource containedBySource:
                    builder.Append('(');
                    AppendIntervalsSource(containedBySource.Inner, builder);
                    builder.Append(")(");
                    AppendIntervalsSource(containedBySource.Outer, builder);
                    builder.Append(')');
                    break;
                case IntervalsNotContainingSource notContainingSource:
                    builder.Append('(');
                    AppendIntervalsSource(notContainingSource.Outer, builder);
                    builder.Append(")(");
                    AppendIntervalsSource(notContainingSource.Inner, builder);
                    builder.Append(')');
                    break;
            }
        }
    }
}
