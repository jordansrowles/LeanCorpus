using System.Reflection;
using Rowles.LeanCorpus.Server.AdminUI;
using Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Security;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

/// <summary>
/// Fails when a Server setting is added without deciding how its effect is tested. Before adding a name here, write a
/// test that fails when the Server ignores the setting. Reading the property back is not enough.
/// </summary>
[Area(TestArea.Server)]
public sealed class SettingCoverageTests
{
    private static readonly Dictionary<Type, string[]> TestedSettings = new()
    {
        [typeof(ServerCoreOptions)] =
        [
            "AdditionalTelemetryMeterNames", "AllowTelemetry", "BackupRoot", "CommitInterval", "DataRoot",
            "DefaultSearchSessionKeepAlive", "EngineProfile", "MaximumAggregationBuckets", "MaximumAggregations",
            "MaximumAnalyseTextChars", "MaximumAnalyseTokens", "MaximumBooleanClauses", "MaximumBulkOperations",
            "MaximumCompiledPhraseClauses", "MaximumCompiledPhraseTerms", "MaximumConcurrentOperations",
            "MaximumConcurrentScans", "MaximumConsistencyWait", "MaximumDeleteByQueryDocuments", "MaximumDocumentBytes",
            "MaximumFuzzyEdits", "MaximumFuzzyExpansions", "MaximumGeoShapePoints", "MaximumHighlightFields",
            "MaximumHybridQueries", "MaximumIdempotencyEntries", "MaximumInspectionItems",
            "MaximumInspectionValueLength", "MaximumMoreLikeThisTerms", "MaximumMultiGetDocuments",
            "MaximumMultiMatchFields", "MaximumPhraseGraphEdges", "MaximumPhraseGraphPaths",
            "MaximumPhraseGraphTraversalSteps", "MaximumPhraseSlop", "MaximumPhraseTokens", "MaximumQueryDepth",
            "MaximumQueryInputChars", "MaximumQuerySyntaxNodes", "MaximumQueryTokens", "MaximumQueuedOperations",
            "MaximumQueuedOperationsPerIndex", "MaximumRankEvaluationQueries", "MaximumRegexpComplexity",
            "MaximumRegexpExpansions", "MaximumRegexpPatternChars", "MaximumRescoreWindow", "MaximumRetainedOperations",
            "MaximumScanBatchSize", "MaximumScanDuration", "MaximumSearchResults", "MaximumSearchSessionKeepAlive",
            "MaximumSearchSessions", "MaximumSlowQueries", "MaximumSuggestions", "MaximumTelemetrySeries",
            "MaximumTelemetryTraces", "MaximumTermsQueryValues", "MaximumUncommittedOperations",
            "MaximumWildcardExpansions", "MaximumWildcardPatternChars", "RefreshInterval", "ShutdownTimeout",
            "SlowQueryThreshold", "TelemetryInterval", "TelemetryRetention", "TelemetryStorageSpans",
        ],
        [typeof(LeanCorpusSecurityOptions)] =
        [
            "AllowInsecureHttp", "AuditReads", "AuditRetention", "BootstrapPasswordFile", "BootstrapUserName",
            "LockoutDuration", "MaximumAuditFileBytes", "MaximumAuditFiles", "MaximumConcurrentSignIns",
            "MaximumFailedSignIns", "MaximumPendingAuditRecords", "MaximumUnauthenticatedAuditFiles",
            "MinimumPasswordLength", "SessionLifetime", "SetupTokenLifetime", "SignInAttemptsPerWindow", "SignInWindow",
            "SystemRoot",
        ],
        [typeof(LeanCorpusAdminUIOptions)] =
        [
            "AdministerPolicy", "AuditTransport", "MaximumImportBytes", "OperatePolicy", "PathPrefix", "ViewPolicy",
        ],
        [typeof(LeanCorpusIndexAdminOptions)] =
        [
            "DefaultSearchField", "DocumentIdField", "FieldAnalysers", "MaximumQueryClauses", "MaximumQueryDepth", "MaximumResults",
        ],
    };

    [Fact]
    public void EveryServerSettingHasATestOfItsEffect()
    {
        foreach ((Type type, string[] tested) in TestedSettings)
        {
            IEnumerable<string> actual = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(static property => property.Name);
            Assert.Equal(tested.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }
}
