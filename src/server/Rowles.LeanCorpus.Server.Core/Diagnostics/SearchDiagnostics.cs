using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics;

/// <summary>
/// Keeps bounded, in-memory search diagnostics: a slow-query log and per-index analytics. Nothing is persisted, and
/// queries are serialised only when a search is slow or matches nothing.
/// </summary>
internal sealed class SearchDiagnostics(TimeSpan? slowThreshold, int maximumSlowQueries, TimeProvider time)
{
    /// <summary>Serialised queries longer than this are counted but not kept.</summary>
    internal const int MaximumQueryChars = 4_096;

    /// <summary>The most distinct zero-hit queries tracked per index; later distinct queries are not tracked.</summary>
    internal const int MaximumTrackedQueries = 1_000;

    /// <summary>The most recent durations kept per index for percentiles.</summary>
    internal const int LatencySamples = 1_024;

    private readonly Queue<SlowQueryEntry> _slow = new();
    private readonly Dictionary<string, IndexStatistics> _indices = new(StringComparer.Ordinal);

    internal TimeSpan? SlowThreshold => slowThreshold;

    internal void RecordSearch(string indexName, string actor, QueryDefinition query, TimeSpan duration, long? totalHits, string? failureCode)
    {
        bool slow = slowThreshold is { } threshold && duration >= threshold;
        bool zeroHits = totalHits == 0;
        (string Text, JsonElement Element)? serialised = slow || zeroHits ? Serialise(query) : null;

        Statistics(indexName).Record(duration, totalHits, failureCode, zeroHits ? serialised : null);
        if (failureCode is not null)
            ServerMetrics.SearchFailures.Add(1, new KeyValuePair<string, object?>("code", failureCode switch
            {
                "timeout" or "cancelled" or ApiFailureCodes.InvalidQuery or ApiFailureCodes.IndexNotFound or ApiFailureCodes.QueryTooComplex
                    or ApiFailureCodes.UnsupportedSearch or ApiFailureCodes.InvalidSort or ApiFailureCodes.InvalidSearchRequest => failureCode,
                _ => "other",
            }));
        if (zeroHits)
            ServerMetrics.ZeroHitSearches.Add(1);
        if (!slow)
            return;
        ServerMetrics.SlowSearches.Add(1);
        SlowQueryEntry entry = new(time.GetUtcNow(), indexName, actor, duration.TotalMilliseconds, totalHits, failureCode, serialised?.Element);
        lock (_slow)
        {
            _slow.Enqueue(entry);
            while (_slow.Count > maximumSlowQueries)
                _slow.Dequeue();
        }
    }

    internal SlowQueryLogResponse SlowQueries()
    {
        lock (_slow)
            return new SlowQueryLogResponse(slowThreshold?.TotalMilliseconds, _slow.Reverse().ToArray());
    }

    internal SearchAnalyticsResponse Analytics(string indexName) => Statistics(indexName).Snapshot(indexName);

    /// <summary>Drops an index's analytics, so a new index with the same name starts clean.</summary>
    internal void Forget(string indexName)
    {
        lock (_indices)
            _indices.Remove(indexName);
    }

    private IndexStatistics Statistics(string indexName)
    {
        lock (_indices)
        {
            if (!_indices.TryGetValue(indexName, out IndexStatistics? statistics))
                _indices[indexName] = statistics = new IndexStatistics(time.GetUtcNow());
            return statistics;
        }
    }

    private static (string, JsonElement)? Serialise(QueryDefinition query)
    {
        string text = JsonSerializer.Serialize(query, ServerJsonSerialiserContext.Default.QueryDefinition);
        if (text.Length > MaximumQueryChars)
            return null;
        using JsonDocument document = JsonDocument.Parse(text);
        return (text, document.RootElement.Clone());
    }

    private sealed class IndexStatistics(DateTimeOffset since)
    {
        private readonly Lock _sync = new();
        private readonly double[] _latencies = new double[LatencySamples];
        private readonly Dictionary<string, (JsonElement Query, long Count)> _zeroHitQueries = new(StringComparer.Ordinal);
        private int _latencyCount;
        private int _latencyNext;
        private long _searches;
        private long _zeroHits;
        private long _failures;
        private double _totalMilliseconds;
        private double _maxMilliseconds;

        internal void Record(TimeSpan duration, long? totalHits, string? failureCode, (string Text, JsonElement Element)? zeroHitQuery)
        {
            lock (_sync)
            {
                if (failureCode is not null)
                {
                    _failures++;
                    return;
                }
                double milliseconds = duration.TotalMilliseconds;
                _searches++;
                _totalMilliseconds += milliseconds;
                _maxMilliseconds = Math.Max(_maxMilliseconds, milliseconds);
                _latencies[_latencyNext] = milliseconds;
                _latencyNext = (_latencyNext + 1) % _latencies.Length;
                _latencyCount = Math.Min(_latencyCount + 1, _latencies.Length);
                if (totalHits != 0)
                    return;
                _zeroHits++;
                if (zeroHitQuery is not { } query)
                    return;
                if (_zeroHitQueries.TryGetValue(query.Text, out (JsonElement Query, long Count) seen))
                    _zeroHitQueries[query.Text] = (seen.Query, seen.Count + 1);
                else if (_zeroHitQueries.Count < MaximumTrackedQueries)
                    _zeroHitQueries[query.Text] = (query.Element, 1);
            }
        }

        internal SearchAnalyticsResponse Snapshot(string indexName)
        {
            lock (_sync)
            {
                double[] samples = _latencies.AsSpan(0, _latencyCount).ToArray();
                Array.Sort(samples);
                QueryFrequency[] top = _zeroHitQueries.Values
                    .OrderByDescending(pair => pair.Count)
                    .Take(10)
                    .Select(pair => new QueryFrequency(pair.Query, pair.Count))
                    .ToArray();
                return new SearchAnalyticsResponse(
                    indexName,
                    since,
                    _searches,
                    _zeroHits,
                    _failures,
                    _searches == 0 ? 0 : _totalMilliseconds / _searches,
                    Percentile(samples, 0.50),
                    Percentile(samples, 0.95),
                    _maxMilliseconds,
                    top);
            }
        }

        /// <summary>The nearest-rank percentile of sorted samples.</summary>
        private static double Percentile(double[] sorted, double fraction) =>
            sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];
    }
}
