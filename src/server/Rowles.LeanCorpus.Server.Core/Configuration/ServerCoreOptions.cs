namespace Rowles.LeanCorpus.Server.Core.Configuration;

using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Search.Queries;

/// <summary>Configures local Server Core storage and request limits.</summary>
public sealed class ServerCoreOptions
{
    /// <summary>Gets or sets the directory that contains the server registry and index data.</summary>
    public string DataRoot { get; set; } = string.Empty;

    /// <summary>Gets or sets the maximum number of bulk operations accepted in one request.</summary>
    public int MaximumBulkOperations { get; set; } = 10_000;

    /// <summary>Gets or sets the maximum number of results returned by a search.</summary>
    public int MaximumSearchResults { get; set; } = 1_000;

    /// <summary>Gets or sets the largest batch a scan may return.</summary>
    public int MaximumScanBatchSize { get; set; } = 1_000;

    /// <summary>Gets or sets how long one scan may hold its snapshot before it must be resumed with its cursor.</summary>
    public TimeSpan MaximumScanDuration { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets how many scans may hold snapshots at once across the server.</summary>
    public int MaximumConcurrentScans { get; set; } = 16;

    /// <summary>Gets or sets the maximum serialised document size accepted by the write path.</summary>
    public long MaximumDocumentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Gets or sets the maximum nesting depth accepted in a query.</summary>
    public int MaximumQueryDepth { get; set; } = 32;

    /// <summary>Gets or sets the maximum UTF-16 character count accepted in query-string text.</summary>
    public int MaximumQueryInputChars { get; set; } = 65_536;

    /// <summary>Gets or sets the maximum parser token count accepted in query-string text.</summary>
    public int MaximumQueryTokens { get; set; } = 8_260;

    /// <summary>Gets or sets the maximum syntax nodes created while parsing and lowering query-string text.</summary>
    public int MaximumQuerySyntaxNodes { get; set; } = 16_384;

    /// <summary>Gets or sets the maximum number of Boolean clauses accepted in one query.</summary>
    public int MaximumBooleanClauses { get; set; } = 1_024;

    /// <summary>Gets or sets the maximum distinct matching dictionary terms allowed for one wildcard clause.</summary>
    public int MaximumWildcardExpansions { get; set; } = 1_024;

    /// <summary>Gets or sets the maximum UTF-16 character count in a wildcard pattern.</summary>
    public int MaximumWildcardPatternChars { get; set; } = 4_096;

    /// <summary>Gets or sets the maximum UTF-16 character count in a regular-expression pattern.</summary>
    public int MaximumRegexpPatternChars { get; set; } = 4_096;

    /// <summary>Gets or sets the maximum distinct matching dictionary terms allowed for one regular-expression clause.</summary>
    public int MaximumRegexpExpansions { get; set; } = 1_024;

    /// <summary>Gets or sets the existing regular-expression parser complexity admission limit.</summary>
    public int MaximumRegexpComplexity { get; set; } = 4_096;

    /// <summary>Gets or sets the maximum analysed phrase tokens accepted in one query.</summary>
    public int MaximumPhraseTokens { get; set; } = 16_384;

    /// <summary>Gets or sets the maximum phrase token-graph edges read in one query.</summary>
    public int MaximumPhraseGraphEdges { get; set; } = 8_192;

    /// <summary>Gets or sets the maximum phrase token-graph traversal steps in one query.</summary>
    public int MaximumPhraseGraphTraversalSteps { get; set; } = 65_536;

    /// <summary>Gets or sets the maximum phrase token-graph paths emitted in one query.</summary>
    public int MaximumPhraseGraphPaths { get; set; } = 256;

    /// <summary>Gets or sets the maximum terms retained across compiled phrase paths.</summary>
    public int MaximumCompiledPhraseTerms { get; set; } = 65_536;

    /// <summary>Gets or sets the maximum Boolean clauses generated from phrase paths.</summary>
    public int MaximumCompiledPhraseClauses { get; set; } = 512;

    /// <summary>Gets or sets the maximum fuzzy edit distance accepted by query-string searches.</summary>
    public int MaximumFuzzyEdits { get; set; } = 2;

    /// <summary>Gets or sets the maximum phrase slop accepted by query-string and structured phrase searches.</summary>
    public int MaximumPhraseSlop { get; set; } = PhraseQuery.MaximumSlop;

    /// <summary>Gets or sets the maximum number of values in one terms query.</summary>
    public int MaximumTermsQueryValues { get; set; } = 1_024;

    /// <summary>Gets or sets the maximum number of fields in one multi-field match query.</summary>
    public int MaximumMultiMatchFields { get; set; } = 32;

    /// <summary>Gets or sets the maximum number of terms one fuzzy term expands to.</summary>
    public int MaximumFuzzyExpansions { get; set; } = 50;

    /// <summary>Gets or sets the maximum number of terms a more-like-this query selects.</summary>
    public int MaximumMoreLikeThisTerms { get; set; } = 100;

    /// <summary>Gets or sets the most positions one geo shape may have, in a document or a query.</summary>
    public int MaximumGeoShapePoints { get; set; } = 10_000;

    /// <summary>Gets or sets where backups are written; <c>{DataRoot}/backups</c> when not set.</summary>
    public string? BackupRoot { get; set; }

    /// <summary>Gets or sets how many long-running operations run at once; the rest wait in order.</summary>
    public int MaximumConcurrentOperations { get; set; } = 2;

    /// <summary>Gets or sets how many accepted operations may wait to run, across all indexes; more are refused as retryable.</summary>
    public int MaximumQueuedOperations { get; set; } = 64;

    /// <summary>Gets or sets how many accepted operations may wait for one index; more are refused as retryable.</summary>
    public int MaximumQueuedOperationsPerIndex { get; set; } = 8;

    /// <summary>
    /// Gets or sets how many operations the registry keeps; the oldest finished ones are dropped first. Queued and
    /// running operations are bounded by <see cref="MaximumQueuedOperations"/> and <see cref="MaximumConcurrentOperations"/>.
    /// </summary>
    public int MaximumRetainedOperations { get; set; } = 500;

    /// <summary>Gets or sets the most documents one multi-get may read.</summary>
    public int MaximumMultiGetDocuments { get; set; } = 1_000;

    /// <summary>Gets or sets the most documents one delete-by-query may delete; a query that matches more is refused.</summary>
    public int MaximumDeleteByQueryDocuments { get; set; } = 10_000;

    /// <summary>Gets or sets the longest text one analyse request may submit, in characters.</summary>
    public int MaximumAnalyseTextChars { get; set; } = 10_000;

    /// <summary>Gets or sets the most tokens an analyse request returns per stage.</summary>
    public int MaximumAnalyseTokens { get; set; } = 1_000;

    /// <summary>Gets or sets how long a search takes before the slow-query log records it, or <see langword="null"/> to turn the log off.</summary>
    public TimeSpan? SlowQueryThreshold { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets how many slow searches the in-memory log keeps.</summary>
    public int MaximumSlowQueries { get; set; } = 100;

    /// <summary>Gets or sets the largest window of first-pass hits a search may rescore.</summary>
    public int MaximumRescoreWindow { get; set; } = 1_000;

    /// <summary>Gets or sets the most options a suggest request returns per token.</summary>
    public int MaximumSuggestions { get; set; } = 50;

    /// <summary>Gets or sets the most rated queries one rank evaluation may run.</summary>
    public int MaximumRankEvaluationQueries { get; set; } = 100;

    /// <summary>Gets or sets the most facets and aggregations one search may request, counted together.</summary>
    public int MaximumAggregations { get; set; } = 16;

    /// <summary>Gets or sets the most buckets one facet or histogram aggregation may return.</summary>
    public int MaximumAggregationBuckets { get; set; } = 1_000;

    /// <summary>Gets or sets the most fields one search may highlight.</summary>
    public int MaximumHighlightFields { get; set; } = 8;

    /// <summary>Gets or sets the most point-in-time search sessions open at once across all indexes.</summary>
    public int MaximumSearchSessions { get; set; } = 64;

    /// <summary>Gets or sets how long a search session stays open after each use when the request names no keep-alive.</summary>
    public TimeSpan DefaultSearchSessionKeepAlive { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets the longest keep-alive a search session may request.</summary>
    public TimeSpan MaximumSearchSessionKeepAlive { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Gets or sets the maximum number of queries one hybrid query fuses.</summary>
    public int MaximumHybridQueries { get; set; } = 8;

    /// <summary>Gets or sets the maximum inspection items returned by one request.</summary>
    public int MaximumInspectionItems { get; set; } = 1_000;

    /// <summary>Gets or sets the maximum length of an inspected value.</summary>
    public int MaximumInspectionValueLength { get; set; } = 4_096;

    /// <summary>Gets or sets the default background commit interval.</summary>
    public TimeSpan CommitInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets the number of pending operations that triggers an early commit.</summary>
    public int MaximumUncommittedOperations { get; set; } = 1_000;

    /// <summary>
    /// Gets or sets how often committed writes are made visible to searches. A background commit does this too, so a write
    /// never waits longer than <see cref="CommitInterval"/> plus the commit itself.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets the maximum number of idempotency records retained per index.</summary>
    public int MaximumIdempotencyEntries { get; set; } = 10_000;

    /// <summary>Gets or sets the maximum time a read-your-writes request waits for a local commit.</summary>
    public TimeSpan MaximumConsistencyWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets how long shutdown waits for active operations to drain.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets whether an administrator may switch telemetry collection on. When <see langword="false"/>, collection
    /// stays off whatever was recorded before, and requests to switch it on are refused.
    /// </summary>
    public bool AllowTelemetry { get; set; } = true;

    /// <summary>Gets or sets the width of one telemetry aggregation interval; at least one second.</summary>
    public TimeSpan TelemetryInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets how much telemetry history is kept; at least one interval and at most 8,640 intervals.</summary>
    public TimeSpan TelemetryRetention { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Gets or sets the most distinct telemetry series kept; readings for further series are counted as dropped.</summary>
    public int MaximumTelemetrySeries { get; set; } = 512;

    /// <summary>
    /// Gets or sets the most recent span summaries kept while telemetry is on, split evenly between the collected
    /// activity sources.
    /// </summary>
    public int MaximumTelemetryTraces { get; set; } = 2_000;

    /// <summary>
    /// Gets or sets whether telemetry also keeps spans from the engine's storage layer
    /// (<c>Rowles.LeanCorpus.FileSystem</c>: file opens, mappings and reads). They are off by default: reader refresh
    /// produces hundreds per second on an idle server. Storage metrics are collected either way.
    /// </summary>
    public bool TelemetryStorageSpans { get; set; }

    /// <summary>Exact process-wide meter names to collect when telemetry is enabled.</summary>
    public List<string> AdditionalTelemetryMeterNames { get; } = [];

    /// <summary>
    /// Gets or sets the engine settings for every index this server opens. When <see langword="null"/>, the process-wide
    /// <see cref="LeanCorpusDefaults"/> apply. The server still sets each index's schema, analysers, sequence tracking and
    /// refresh interval itself. Hosts usually set this from <c>LeanCorpus:Defaults</c> through LeanCorpus.Options.
    /// </summary>
    public LeanCorpusConfigurationProfile? EngineProfile { get; set; }

    /// <summary>Gets or sets the internal commit observer used by the local registry.</summary>
    internal ILocalCommitObserver? CommitObserver { get; set; }

    /// <summary>Validates the Core-only configuration before opening storage.</summary>
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(DataRoot);
        ValidatePositive(MaximumBulkOperations, nameof(MaximumBulkOperations));
        ValidatePositive(MaximumSearchResults, nameof(MaximumSearchResults));
        ValidatePositive(MaximumScanBatchSize, nameof(MaximumScanBatchSize));
        ValidatePositive(MaximumConcurrentScans, nameof(MaximumConcurrentScans));
        ValidateInterval(MaximumScanDuration, nameof(MaximumScanDuration));
        ValidatePositive(MaximumDocumentBytes, nameof(MaximumDocumentBytes));
        ValidatePositive(MaximumQueryDepth, nameof(MaximumQueryDepth));
        ValidatePositive(MaximumQueryInputChars, nameof(MaximumQueryInputChars));
        ValidatePositive(MaximumQueryTokens, nameof(MaximumQueryTokens));
        ValidatePositive(MaximumQuerySyntaxNodes, nameof(MaximumQuerySyntaxNodes));
        ValidatePositive(MaximumBooleanClauses, nameof(MaximumBooleanClauses));
        ValidatePositive(MaximumWildcardExpansions, nameof(MaximumWildcardExpansions));
        ValidatePositive(MaximumWildcardPatternChars, nameof(MaximumWildcardPatternChars));
        ValidatePositive(MaximumRegexpPatternChars, nameof(MaximumRegexpPatternChars));
        ValidatePositive(MaximumRegexpExpansions, nameof(MaximumRegexpExpansions));
        ValidatePositive(MaximumRegexpComplexity, nameof(MaximumRegexpComplexity));
        ValidatePositive(MaximumPhraseTokens, nameof(MaximumPhraseTokens));
        ValidatePositive(MaximumPhraseGraphEdges, nameof(MaximumPhraseGraphEdges));
        ValidatePositive(MaximumPhraseGraphTraversalSteps, nameof(MaximumPhraseGraphTraversalSteps));
        ValidatePositive(MaximumPhraseGraphPaths, nameof(MaximumPhraseGraphPaths));
        ValidatePositive(MaximumCompiledPhraseTerms, nameof(MaximumCompiledPhraseTerms));
        ValidatePositive(MaximumCompiledPhraseClauses, nameof(MaximumCompiledPhraseClauses));
        if (MaximumFuzzyEdits is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(MaximumFuzzyEdits));
        if (MaximumPhraseSlop is < 0 or > PhraseQuery.MaximumSlop)
            throw new ArgumentOutOfRangeException(nameof(MaximumPhraseSlop));
        ValidatePositive(MaximumTermsQueryValues, nameof(MaximumTermsQueryValues));
        if (MaximumTermsQueryValues > TermInSetQuery.MaxTermCount)
            throw new ArgumentOutOfRangeException(nameof(MaximumTermsQueryValues));
        ValidatePositive(MaximumMultiMatchFields, nameof(MaximumMultiMatchFields));
        ValidatePositive(MaximumFuzzyExpansions, nameof(MaximumFuzzyExpansions));
        ValidatePositive(MaximumMoreLikeThisTerms, nameof(MaximumMoreLikeThisTerms));
        ValidatePositive(MaximumGeoShapePoints, nameof(MaximumGeoShapePoints));
        ValidatePositive(MaximumConcurrentOperations, nameof(MaximumConcurrentOperations));
        ValidatePositive(MaximumQueuedOperations, nameof(MaximumQueuedOperations));
        ValidatePositive(MaximumQueuedOperationsPerIndex, nameof(MaximumQueuedOperationsPerIndex));
        ValidatePositive(MaximumRetainedOperations, nameof(MaximumRetainedOperations));
        ValidatePositive(MaximumMultiGetDocuments, nameof(MaximumMultiGetDocuments));
        ValidatePositive(MaximumDeleteByQueryDocuments, nameof(MaximumDeleteByQueryDocuments));
        ValidatePositive(MaximumAnalyseTextChars, nameof(MaximumAnalyseTextChars));
        ValidatePositive(MaximumAnalyseTokens, nameof(MaximumAnalyseTokens));
        ValidatePositive(MaximumRescoreWindow, nameof(MaximumRescoreWindow));
        ValidatePositive(MaximumSlowQueries, nameof(MaximumSlowQueries));
        if (SlowQueryThreshold is { } slow && slow < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SlowQueryThreshold), "The slow query threshold cannot be negative.");
        ValidatePositive(MaximumSuggestions, nameof(MaximumSuggestions));
        ValidatePositive(MaximumRankEvaluationQueries, nameof(MaximumRankEvaluationQueries));
        ValidatePositive(MaximumAggregations, nameof(MaximumAggregations));
        ValidatePositive(MaximumAggregationBuckets, nameof(MaximumAggregationBuckets));
        ValidatePositive(MaximumHighlightFields, nameof(MaximumHighlightFields));
        ValidatePositive(MaximumSearchSessions, nameof(MaximumSearchSessions));
        if (DefaultSearchSessionKeepAlive <= TimeSpan.Zero || MaximumSearchSessionKeepAlive < DefaultSearchSessionKeepAlive)
            throw new ArgumentOutOfRangeException(nameof(DefaultSearchSessionKeepAlive), "The default search session keep-alive must be positive and no longer than the maximum.");
        if (MaximumHybridQueries < 2)
            throw new ArgumentOutOfRangeException(nameof(MaximumHybridQueries), "Hybrid queries fuse at least two queries.");
        ValidatePositive(MaximumInspectionItems, nameof(MaximumInspectionItems));
        ValidatePositive(MaximumInspectionValueLength, nameof(MaximumInspectionValueLength));
        ValidatePositive(MaximumIdempotencyEntries, nameof(MaximumIdempotencyEntries));
        ValidatePositive(MaximumUncommittedOperations, nameof(MaximumUncommittedOperations));
        ValidateInterval(CommitInterval, nameof(CommitInterval));
        ValidateInterval(RefreshInterval, nameof(RefreshInterval));
        ValidateInterval(MaximumConsistencyWait, nameof(MaximumConsistencyWait));
        ValidateInterval(ShutdownTimeout, nameof(ShutdownTimeout));
        if (AdditionalTelemetryMeterNames.Count > 16 || AdditionalTelemetryMeterNames.Any(static name =>
            string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Contains('*') || name.Contains('?')
            || name == Diagnostics.Telemetry.ServerTelemetry.SessionMeterName))
            throw new ArgumentException("Supply up to 16 exact public meter names.", nameof(AdditionalTelemetryMeterNames));

        if (TelemetryInterval < TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(TelemetryInterval), "The telemetry interval must be at least one second.");
        ValidateInterval(TelemetryInterval, nameof(TelemetryInterval));
        if (TelemetryRetention < TelemetryInterval || TelemetryRetention / TelemetryInterval > MaximumTelemetryIntervals)
            throw new ArgumentOutOfRangeException(nameof(TelemetryRetention), $"The telemetry retention must cover between one and {MaximumTelemetryIntervals} intervals.");
        ValidatePositive(MaximumTelemetrySeries, nameof(MaximumTelemetrySeries));
        ValidatePositive(MaximumTelemetryTraces, nameof(MaximumTelemetryTraces));
    }

    /// <summary>The most telemetry intervals the retention may cover: a day at ten-second intervals.</summary>
    private const int MaximumTelemetryIntervals = 8_640;

    /// <summary>The longest interval or wait. .NET timers and waits refuse not much more than this.</summary>
    internal static readonly TimeSpan MaximumInterval = TimeSpan.FromDays(24);

    /// <summary>Explains why a time cannot be an interval or a wait, or returns <see langword="null"/> when it can.</summary>
    internal static string? IntervalProblem(TimeSpan value) =>
        value > TimeSpan.Zero && value <= MaximumInterval
            ? null
            : $"must be positive and at most {MaximumInterval.Days} days, and is {value:c}. In configuration a number alone means days, so write 00:00:05 for five seconds.";

    private static void ValidateInterval(TimeSpan value, string name)
    {
        if (IntervalProblem(value) is { } problem)
            throw new ArgumentOutOfRangeException(name, $"{name} {problem}");
    }

    private static void ValidatePositive(long value, string name)
    {
        if (value <= 0)
            throw new ArgumentOutOfRangeException(name);
    }
}
