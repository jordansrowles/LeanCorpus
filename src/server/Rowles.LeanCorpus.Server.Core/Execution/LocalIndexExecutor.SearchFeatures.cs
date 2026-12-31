using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;
using EngineAggregationResult = Rowles.LeanCorpus.Search.Aggregations.AggregationResult;
using EngineFacetResult = Rowles.LeanCorpus.Search.Scoring.FacetResult;
using ServerAggregationResult = Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.AggregationResult;
using ServerFacetBucket = Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.FacetBucket;
using ServerFacetResult = Rowles.LeanCorpus.Server.Abstractions.Contracts.Search.FacetResult;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexExecutor
{
    private const int MaximumPercentiles = 20;
    private const int MaximumHighlightTagLength = 64;

    #region Sessions, count and validation

    /// <summary>Opens a point-in-time session on the index's current snapshot and registers it with the handle.</summary>
    internal async ValueTask<LocalSearchSession> OpenSearchSessionAsync(LocalIndexHandle index, string indexName, TimeSpan keepAlive, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        using (await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false))
        {
            IndexRuntime runtime = index.Runtime;
            IDisposable pin = runtime.EnterPhysicalOperation();
            SearcherLease lease;
            try
            {
                lease = runtime.Searchers.AcquireLease();
            }
            catch
            {
                pin.Dispose();
                throw;
            }
            LocalSearchSession session = new(LocalSearchSessionRegistry.NewIdentifier(), indexName, index, runtime, pin, lease, keepAlive, now);
            // Registered under the gate, so no runtime transition can start between taking the pin and registering it.
            index.AddHeldSnapshot(session);
            return session;
        }
    }

    /// <summary>Counts matching documents on the latest snapshot or on a session's snapshot.</summary>
    internal async ValueTask<CountResponse> CountAsync(LocalIndexHandle index, CountRequest request, LocalSearchSession? session, Func<DateTimeOffset> clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        using IDisposable operationLease = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        using SessionUse use = SessionUse.Enter(session, clock);
        IndexRuntime runtime = session?.Runtime ?? index.Runtime;
        if (IsRankOnly(request.Query))
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.UnsupportedSearch, "Hybrid and more-like-this queries return a ranked list and cannot be counted."));
        SearcherLease? owned = session is null ? runtime.Searchers.AcquireLease() : null;
        try
        {
            SearcherLease lease = owned ?? session!.Lease;
            if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? failure, DocumentResolver(lease, cancellationToken)))
                throw new LocalExecutionException(failure!);
            return new CountResponse(lease.Searcher.Count(query!), lease.CommitGeneration);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>Translates a query against the schema and limits without running it.</summary>
    internal async ValueTask<ValidateQueryResponse> ValidateQueryAsync(LocalIndexHandle index, ValidateQueryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query is null)
            return new ValidateQueryResponse(false, null, new ApiFailure(ApiFailureCodes.InvalidQuery, "A query is required."));
        using IDisposable operationLease = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        IndexRuntime runtime = index.Runtime;
        // A more-like-this source document is resolved on the current snapshot, as a search would.
        using SearcherLease lease = runtime.Searchers.AcquireLease();
        try
        {
            return ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? failure, DocumentResolver(lease, cancellationToken))
                ? new ValidateQueryResponse(true, QueryDescriber.Describe(query!))
                : new ValidateQueryResponse(false, null, failure);
        }
        catch (QueryExpansionLimitException exception)
        {
            return new ValidateQueryResponse(false, null, new ApiFailure(ApiFailureCodes.QueryTooComplex, exception.Message));
        }
    }

    /// <summary>One use of a session, entered while the index operation gate is held.</summary>
    private readonly struct SessionUse : IDisposable
    {
        private readonly LocalSearchSession? _session;
        private readonly Func<DateTimeOffset>? _clock;

        private SessionUse(LocalSearchSession session, Func<DateTimeOffset> clock)
        {
            _session = session;
            _clock = clock;
        }

        internal static SessionUse Enter(LocalSearchSession? session, Func<DateTimeOffset> clock)
        {
            if (session is null)
                return default;
            if (!session.TryEnter(clock()))
                throw new LocalExecutionException(SessionNotFound());
            return new SessionUse(session, clock);
        }

        public void Dispose() => _session?.Exit(_clock!());
    }

    internal static ApiFailure SessionNotFound() =>
        new(ApiFailureCodes.SearchSessionNotFound, "The search session does not exist, has expired, or was closed because its index changed.");

    #endregion

    #region Facets

    private static readonly Regex FixedInterval = new(@"^([1-9][0-9]{0,8})(ms|s|m|h|d)$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private IFacetRequest[] BuildFacetRequests(IReadOnlyList<FacetDefinition>? definitions, CompiledIndexSchema schema)
    {
        if (definitions is null or { Count: 0 })
            return [];
        HashSet<string> names = new(StringComparer.Ordinal);
        IFacetRequest[] requests = new IFacetRequest[definitions.Count];
        for (int i = 0; i < definitions.Count; i++)
        {
            FacetDefinition definition = definitions[i];
            if (string.IsNullOrWhiteSpace(definition.Name) || !names.Add(definition.Name))
                throw InvalidFacet("Facet names must be present and unique within a search.");
            if (definition.Size is < 1 || definition.Size > _options.MaximumAggregationBuckets)
                throw InvalidFacet($"Facet '{definition.Name}' asks for a size outside 1 to {_options.MaximumAggregationBuckets}.");
            if (!schema.Fields.TryGetValue(definition.Field ?? string.Empty, out CompiledFieldDefinition? field) || !field.DocValues)
                throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidFacetField, $"Field '{definition.Field}' cannot be faceted; facets need an indexed field with doc values."));
            try
            {
                requests[i] = definition.Kind switch
                {
                    FacetKind.Terms => new FacetRequest(field.Source.Name, limit: definition.Size ?? _options.MaximumAggregationBuckets, name: definition.Name),
                    FacetKind.Range => BuildRangeFacet(definition, field),
                    FacetKind.DateHistogram => BuildDateHistogram(definition, field),
                    _ => throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.UnsupportedFacet, $"Facet kind '{definition.Kind}' is not supported.")),
                };
            }
            catch (ArgumentException exception)
            {
                throw InvalidFacet($"Facet '{definition.Name}' is not valid: {exception.Message}");
            }
        }
        return requests;
    }

    private IFacetRequest BuildRangeFacet(FacetDefinition definition, CompiledFieldDefinition field)
    {
        if (definition.Ranges is not { Count: > 0 } ranges || ranges.Count > _options.MaximumAggregationBuckets)
            throw InvalidFacet($"Range facet '{definition.Name}' needs between 1 and {_options.MaximumAggregationBuckets} ranges.");
        switch (field.Source.Type)
        {
            case IndexFieldType.Double:
                return new NumericRangeFacetRequest(field.Source.Name, ranges.Select(range => new NumericRange(range.Key, range.From, range.To)).ToArray(), limit: ranges.Count, name: definition.Name);
            case IndexFieldType.Int64:
            case IndexFieldType.DateTime:
                return new Int64RangeFacetRequest(field.Source.Name, ranges.Select(range => new Int64Range(range.Key, WholeBound(definition, range.From), WholeBound(definition, range.To))).ToArray(), limit: ranges.Count, name: definition.Name);
            default:
                throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidFacetField, $"Range facets need an Int64, Double or DateTime field; '{field.Source.Name}' is {field.Source.Type}."));
        }
    }

    private static long? WholeBound(FacetDefinition definition, double? bound)
    {
        if (bound is not { } value)
            return null;
        if (!double.IsInteger(value) || value < long.MinValue || value >= long.MaxValue)
            throw InvalidFacet($"Range facet '{definition.Name}' bounds must be whole numbers for an integer or date field (dates are unix milliseconds).");
        return (long)value;
    }

    private IFacetRequest BuildDateHistogram(FacetDefinition definition, CompiledFieldDefinition field)
    {
        if (field.Source.Type != IndexFieldType.DateTime)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidFacetField, $"Date histograms need a DateTime field; '{field.Source.Name}' is {field.Source.Type}."));
        DateHistogramInterval interval = ParseInterval(definition);
        // One extra bucket is requested so that a histogram that would exceed the budget can be detected and refused.
        return new DateHistogramFacetRequest(field.Source.Name, interval, limit: (definition.Size ?? _options.MaximumAggregationBuckets) + 1, name: definition.Name);
    }

    private static DateHistogramInterval ParseInterval(FacetDefinition definition)
    {
        string text = definition.Interval?.Trim().ToLowerInvariant() ?? throw InvalidFacet($"Date histogram '{definition.Name}' needs an interval.");
        switch (text)
        {
            case "minute": return DateHistogramInterval.Minute;
            case "hour": return DateHistogramInterval.Hour;
            case "day": return DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Day);
            case "week": return DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Week);
            case "month": return DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Month);
            case "quarter": return DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Quarter);
            case "year": return DateHistogramInterval.Calendar(DateHistogramCalendarInterval.Year);
        }
        Match match = FixedInterval.Match(text);
        if (!match.Success)
            throw InvalidFacet($"'{definition.Interval}' is not an interval. Use minute, hour, day, week, month, quarter, year, or a fixed width such as 15m, 6h or 2d.");
        long amount = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        TimeSpan width = match.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(amount),
            "s" => TimeSpan.FromSeconds(amount),
            "m" => TimeSpan.FromMinutes(amount),
            "h" => TimeSpan.FromHours(amount),
            _ => TimeSpan.FromDays(amount),
        };
        return DateHistogramInterval.Fixed(width);
    }

    private IReadOnlyList<ServerFacetResult> MapFacets(IReadOnlyList<FacetDefinition> requested, IReadOnlyList<EngineFacetResult> actual)
    {
        Dictionary<string, EngineFacetResult> byName = new(StringComparer.Ordinal);
        foreach (EngineFacetResult facet in actual)
            byName.TryAdd(facet.Name, facet);
        List<ServerFacetResult> result = new(requested.Count);
        foreach (FacetDefinition definition in requested)
        {
            byName.TryGetValue(definition.Name, out EngineFacetResult? facet);
            IReadOnlyList<Rowles.LeanCorpus.Search.Scoring.FacetBucket> buckets = facet?.Buckets ?? [];
            ServerFacetBucket[] mapped;
            if (definition.Kind == FacetKind.Range)
            {
                // Ranges come back in the order they were requested, including empty ones.
                Dictionary<string, long> counts = new(StringComparer.Ordinal);
                foreach (var bucket in buckets)
                    counts[bucket.Value] = bucket.Count;
                mapped = definition.Ranges!.Select(range => new ServerFacetBucket(range.Key, counts.GetValueOrDefault(range.Key))).ToArray();
            }
            else
            {
                int limit = definition.Size ?? _options.MaximumAggregationBuckets;
                if (definition.Kind == FacetKind.DateHistogram && definition.Size is null && buckets.Count > limit)
                    throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.AggregationTooLarge, $"Date histogram '{definition.Name}' has more than {limit} buckets; use a wider interval or a narrower query."));
                mapped = buckets.Take(limit).Select(bucket => new ServerFacetBucket(bucket.Value, bucket.Count)).ToArray();
            }
            result.Add(new ServerFacetResult(definition.Name, FacetCompleteness.Complete, mapped));
        }
        return result;
    }

    private static LocalExecutionException InvalidFacet(string message) => new(new ApiFailure(ApiFailureCodes.InvalidFacet, message));

    #endregion

    #region Aggregations

    private ISearchAggregationRequest[] BuildAggregations(IReadOnlyList<AggregationDefinition>? definitions, CompiledIndexSchema schema)
    {
        if (definitions is null or { Count: 0 })
            return [];
        HashSet<string> names = new(StringComparer.Ordinal);
        ISearchAggregationRequest[] requests = new ISearchAggregationRequest[definitions.Count];
        for (int i = 0; i < definitions.Count; i++)
        {
            AggregationDefinition definition = definitions[i];
            if (string.IsNullOrWhiteSpace(definition.Name) || !names.Add(definition.Name))
                throw InvalidAggregation("Aggregation names must be present and unique within a search.");
            if (!schema.Fields.TryGetValue(definition.Field ?? string.Empty, out CompiledFieldDefinition? field) || !field.Source.Indexed)
                throw InvalidAggregation($"Field '{definition.Field}' is not an indexed field of this index.");
            bool geo = definition.Kind is AggregationKind.GeoBounds or AggregationKind.GeoCentroid;
            if (geo && field.Source.Type != IndexFieldType.GeoPoint)
                throw InvalidAggregation($"Aggregation '{definition.Name}' needs a GeoPoint field; '{field.Source.Name}' is {field.Source.Type}.");
            if (!geo && (field.Source.Type is not (IndexFieldType.Int64 or IndexFieldType.Double or IndexFieldType.DateTime) || !field.DocValues))
                throw InvalidAggregation($"Aggregation '{definition.Name}' needs an Int64, Double or DateTime field with doc values.");
            try
            {
                requests[i] = definition.Kind switch
                {
                    AggregationKind.Stats => new AggregationRequest(definition.Name, field.Source.Name, AggregationType.Stats),
                    AggregationKind.Histogram => new AggregationRequest(definition.Name, field.Source.Name, AggregationType.Histogram)
                    {
                        HistogramInterval = definition.Interval is { } interval && double.IsFinite(interval) && interval > 0
                            ? interval
                            : throw InvalidAggregation($"Histogram '{definition.Name}' needs a positive interval."),
                    },
                    AggregationKind.Cardinality => new AggregationRequest(definition.Name, field.Source.Name, AggregationType.Cardinality),
                    AggregationKind.Percentiles => new AggregationRequest(definition.Name, field.Source.Name, AggregationType.TDigestPercentiles)
                    {
                        Percentiles = ValidatePercentiles(definition),
                    },
                    AggregationKind.GeoBounds => new GeoBoundsAggregationRequest(definition.Name, field.Source.Name),
                    AggregationKind.GeoCentroid => new GeoCentroidAggregationRequest(definition.Name, field.Source.Name),
                    _ => throw InvalidAggregation($"Aggregation kind '{definition.Kind}' is not supported."),
                };
            }
            catch (ArgumentException exception)
            {
                throw InvalidAggregation($"Aggregation '{definition.Name}' is not valid: {exception.Message}");
            }
        }
        return requests;
    }

    private static IReadOnlyList<double> ValidatePercentiles(AggregationDefinition definition)
    {
        if (definition.Percentiles is null)
            return [50, 90, 95, 99];
        if (definition.Percentiles.Count is 0 or > MaximumPercentiles || definition.Percentiles.Any(value => !double.IsFinite(value) || value is < 0 or > 100))
            throw InvalidAggregation($"Percentiles '{definition.Name}' needs between 1 and {MaximumPercentiles} values from 0 to 100.");
        return definition.Percentiles.ToArray();
    }

    private IReadOnlyList<ServerAggregationResult> MapAggregations(IReadOnlyList<AggregationDefinition> requested, IReadOnlyList<ISearchAggregationResult> actual)
    {
        Dictionary<string, ISearchAggregationResult> byName = new(StringComparer.Ordinal);
        foreach (ISearchAggregationResult item in actual)
            byName.TryAdd(item.Name, item);
        List<ServerAggregationResult> results = new(requested.Count);
        foreach (AggregationDefinition definition in requested)
        {
            byName.TryGetValue(definition.Name, out ISearchAggregationResult? value);
            results.Add(value switch
            {
                GeoBoundsAggregationResult bounds => new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, bounds.ContributingDocumentCount,
                    Bounds: bounds.Bounds is { } box ? new GeoBounds(box.North, box.West, box.South, box.East) : null),
                GeoCentroidAggregationResult centroid => new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, centroid.ContributingDocumentCount,
                    Centroid: centroid.Centroid is { } point ? new GeoCoordinate(point.Latitude, point.Longitude) : null),
                CardinalityAggregationResult cardinality => new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, (long)Math.Round(cardinality.EstimatedCardinality),
                    Cardinality: Math.Round(cardinality.EstimatedCardinality)),
                PercentileAggregationResult percentiles => new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, percentiles.Count,
                    Percentiles: percentiles.Count == 0 ? [] : percentiles.Percentiles.Select(item => new AggregationPercentile(item.Percentile, item.Value)).ToArray()),
                EngineAggregationResult numeric => MapNumeric(definition, numeric),
                _ => new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, 0,
                    Buckets: definition.Kind == AggregationKind.Histogram ? [] : null,
                    Cardinality: definition.Kind == AggregationKind.Cardinality ? 0 : null,
                    Percentiles: definition.Kind == AggregationKind.Percentiles ? [] : null),
            });
        }
        return results;
    }

    private ServerAggregationResult MapNumeric(AggregationDefinition definition, EngineAggregationResult numeric)
    {
        bool any = numeric.Count > 0;
        IReadOnlyList<AggregationBucket>? buckets = null;
        if (definition.Kind == AggregationKind.Histogram)
        {
            IReadOnlyList<HistogramBucket> source = numeric.Buckets ?? [];
            if (source.Count > _options.MaximumAggregationBuckets)
                throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.AggregationTooLarge, $"Histogram '{definition.Name}' has more than {_options.MaximumAggregationBuckets} buckets; use a wider interval or a narrower query."));
            buckets = source.Select(bucket => new AggregationBucket(bucket.LowerBound, bucket.UpperBound, bucket.Count)).ToArray();
        }
        return new ServerAggregationResult(definition.Name, definition.Field, definition.Kind, numeric.Count,
            any ? numeric.Min : null, any ? numeric.Max : null, any ? numeric.Sum : null, any ? numeric.Avg : null, buckets);
    }

    private static LocalExecutionException InvalidAggregation(string message) => new(new ApiFailure(ApiFailureCodes.InvalidAggregation, message));

    #endregion

    #region Highlights and collapse

    /// <summary>The fields to highlight, each with its highlighter and the query terms that target it.</summary>
    private sealed record HighlightPlan(IReadOnlyList<HighlightField> Fields, string PreTag, int FragmentLength, int FragmentCount);

    private sealed record HighlightField(string Name, Highlighter Highlighter, IReadOnlySet<string> Terms);

    private HighlightPlan? BuildHighlightPlan(SearchRequest request, CompiledIndexSchema schema, Query query)
    {
        if (request.Highlight is null && !request.IncludeHighlights)
            return null;
        HighlightDefinition definition = request.Highlight ?? new HighlightDefinition();
        if (string.IsNullOrEmpty(definition.PreTag) || string.IsNullOrEmpty(definition.PostTag)
            || definition.PreTag.Length > MaximumHighlightTagLength || definition.PostTag.Length > MaximumHighlightTagLength)
            throw InvalidHighlight($"Highlight tags must be between 1 and {MaximumHighlightTagLength} characters.");
        if (definition.FragmentLength is < 20 or > 1_000)
            throw InvalidHighlight("The highlight fragment length must be between 20 and 1000 characters.");
        if (definition.FragmentCount is < 1 or > 10)
            throw InvalidHighlight("The highlight fragment count must be between 1 and 10.");

        List<CompiledFieldDefinition> fields = [];
        if (definition.Fields is { Count: > 0 } named)
        {
            foreach (string name in named.Distinct(StringComparer.Ordinal))
            {
                if (!schema.Fields.TryGetValue(name, out CompiledFieldDefinition? field) || field.Source is not { Type: IndexFieldType.Text, Indexed: true, Stored: true })
                    throw InvalidHighlight($"Field '{name}' cannot be highlighted; highlights need an indexed, stored text field.");
                fields.Add(field);
            }
            if (fields.Count > _options.MaximumHighlightFields)
                throw InvalidHighlight($"A search may highlight at most {_options.MaximumHighlightFields} fields.");
        }
        else
        {
            fields.AddRange(schema.Fields.Values
                .Where(field => field.Source is { Type: IndexFieldType.Text, Indexed: true, Stored: true })
                .OrderBy(field => field.Source.Name, StringComparer.Ordinal)
                .Take(_options.MaximumHighlightFields));
        }

        FieldTermCollector collector = new();
        query.Visit(collector);
        List<HighlightField> plan = [];
        foreach (CompiledFieldDefinition field in fields)
        {
            if (collector.Terms.TryGetValue(field.Source.Name, out HashSet<string>? terms) && terms.Count > 0)
                plan.Add(new HighlightField(field.Source.Name, new Highlighter(definition.PreTag, definition.PostTag, field.Analyser), terms));
        }
        return new HighlightPlan(plan, definition.PreTag, definition.FragmentLength, definition.FragmentCount);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? Highlight(HighlightPlan plan, JsonElement document)
    {
        Dictionary<string, IReadOnlyList<string>> highlights = new(StringComparer.Ordinal);
        foreach (HighlightField field in plan.Fields)
        {
            if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty(field.Name, out JsonElement value))
                continue;
            List<string> fragments = [];
            foreach (string text in TextValues(value))
            {
                string fragment = field.Highlighter.GetBestFragment(text, field.Terms, plan.FragmentLength);
                if (fragment.Contains(plan.PreTag, StringComparison.Ordinal))
                    fragments.Add(fragment);
                if (fragments.Count == plan.FragmentCount)
                    break;
            }
            if (fragments.Count > 0)
                highlights[field.Name] = fragments;
        }
        return highlights;
    }

    private static IEnumerable<string> TextValues(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            yield return value.GetString()!;
            yield break;
        }
        if (value.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                yield return item.GetString()!;
        }
    }

    private static LocalExecutionException InvalidHighlight(string message) => new(new ApiFailure(ApiFailureCodes.InvalidHighlight, message));

    /// <summary>Collects the terms a query targets, by field, ignoring prohibited clauses.</summary>
    private sealed class FieldTermCollector : QueryVisitor
    {
        private static readonly QueryVisitor Ignore = new IgnoringVisitor();

        internal Dictionary<string, HashSet<string>> Terms { get; } = new(StringComparer.Ordinal);

        public override QueryVisitor GetSubVisitor(Occur occur, Query parent) => occur == Occur.MustNot ? Ignore : this;

        public override void ConsumeTerm(Query query, string field, string term) => For(field).Add(term);

        public override void ConsumeTerms(Query query, string field, IReadOnlyList<string> terms)
        {
            HashSet<string> set = For(field);
            foreach (string term in terms)
                set.Add(term);
        }

        private HashSet<string> For(string field)
        {
            if (!Terms.TryGetValue(field, out HashSet<string>? set))
                Terms[field] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return set;
        }

        private sealed class IgnoringVisitor : QueryVisitor
        {
            public override QueryVisitor GetSubVisitor(Occur occur, Query parent) => this;
        }
    }

    private static CollapseField? BuildCollapse(SearchRequest request, CompiledIndexSchema schema)
    {
        if (request.Collapse is null)
            return null;
        if (request.Sort is { Count: > 0 } || request.SearchAfter is not null)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.UnsupportedSearch, "Collapsed results are ordered by score; they cannot be sorted or paged with search-after."));
        if (!schema.Fields.TryGetValue(request.Collapse.Field ?? string.Empty, out CompiledFieldDefinition? field)
            || field.Source.Type != IndexFieldType.Keyword || !field.DocValues || field.Source.MultiValued)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidCollapse, $"Field '{request.Collapse.Field}' cannot collapse results; collapse needs a single-valued keyword field with doc values."));
        return new CollapseField(field.Source.Name);
    }

    #endregion
}
