using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Relevance;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>Describes what this server accepts, from the same catalogues that validation uses.</summary>
internal static class ServerCapabilitiesBuilder
{
    internal static ServerCapabilities Build(ServerCoreOptions options) => new(
        Enum.GetValues<IndexFieldType>(),
        Enum.GetValues<QueryKind>(),
        Enum.GetValues<FacetKind>(),
        IndexSchemaValidator.BuiltInAnalysers.Order(StringComparer.Ordinal).ToArray(),
        AnalysisComponentRegistry.TokeniserNames.Order(StringComparer.Ordinal).ToArray(),
        AnalysisComponentRegistry.CharacterFilterNames.Order(StringComparer.Ordinal).ToArray(),
        AnalysisComponentRegistry.TokenFilterNames.Order(StringComparer.Ordinal).ToArray(),
        FieldValueCodec.BuiltInNormalisers.Keys.Order(StringComparer.Ordinal).ToArray(),
        SimilarityCatalogue.Names.Order(StringComparer.Ordinal).ToArray(),
        FieldValueCodec.NamedDateFormats,
        new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [nameof(options.MaximumSearchResults)] = options.MaximumSearchResults,
            [nameof(options.MaximumBulkOperations)] = options.MaximumBulkOperations,
            [nameof(options.MaximumDocumentBytes)] = options.MaximumDocumentBytes,
            [nameof(options.MaximumScanBatchSize)] = options.MaximumScanBatchSize,
            [nameof(options.MaximumQueryDepth)] = options.MaximumQueryDepth,
            [nameof(options.MaximumQueryInputChars)] = options.MaximumQueryInputChars,
            [nameof(options.MaximumQueryTokens)] = options.MaximumQueryTokens,
            [nameof(options.MaximumBooleanClauses)] = options.MaximumBooleanClauses,
            [nameof(options.MaximumPhraseSlop)] = options.MaximumPhraseSlop,
            [nameof(options.MaximumFuzzyEdits)] = options.MaximumFuzzyEdits,
            [nameof(options.MaximumFuzzyExpansions)] = options.MaximumFuzzyExpansions,
            [nameof(options.MaximumWildcardExpansions)] = options.MaximumWildcardExpansions,
            [nameof(options.MaximumRegexpExpansions)] = options.MaximumRegexpExpansions,
            [nameof(options.MaximumTermsQueryValues)] = options.MaximumTermsQueryValues,
            [nameof(options.MaximumMultiMatchFields)] = options.MaximumMultiMatchFields,
            [nameof(options.MaximumMoreLikeThisTerms)] = options.MaximumMoreLikeThisTerms,
            [nameof(options.MaximumHybridQueries)] = options.MaximumHybridQueries,
            [nameof(options.MaximumGeoShapePoints)] = options.MaximumGeoShapePoints,
            [nameof(options.MaximumConcurrentOperations)] = options.MaximumConcurrentOperations,
            [nameof(options.MaximumQueuedOperations)] = options.MaximumQueuedOperations,
            [nameof(options.MaximumQueuedOperationsPerIndex)] = options.MaximumQueuedOperationsPerIndex,
            [nameof(options.MaximumMultiGetDocuments)] = options.MaximumMultiGetDocuments,
            [nameof(options.MaximumDeleteByQueryDocuments)] = options.MaximumDeleteByQueryDocuments,
            [nameof(options.MaximumAnalyseTextChars)] = options.MaximumAnalyseTextChars,
            [nameof(options.MaximumAnalyseTokens)] = options.MaximumAnalyseTokens,
            [nameof(options.MaximumRescoreWindow)] = options.MaximumRescoreWindow,
            [nameof(options.MaximumSuggestions)] = options.MaximumSuggestions,
            [nameof(options.MaximumRankEvaluationQueries)] = options.MaximumRankEvaluationQueries,
            [nameof(options.MaximumAggregations)] = options.MaximumAggregations,
            [nameof(options.MaximumAggregationBuckets)] = options.MaximumAggregationBuckets,
            [nameof(options.MaximumHighlightFields)] = options.MaximumHighlightFields,
            [nameof(options.MaximumSearchSessions)] = options.MaximumSearchSessions,
            [nameof(options.MaximumSearchSessionKeepAlive)] = (long)options.MaximumSearchSessionKeepAlive.TotalMilliseconds,
            [nameof(options.MaximumInspectionItems)] = options.MaximumInspectionItems,
            [nameof(options.MaximumTelemetrySeries)] = options.MaximumTelemetrySeries,
            [nameof(options.MaximumTelemetryTraces)] = options.MaximumTelemetryTraces,
        },
        Enum.GetValues<AggregationKind>());
}
