using System.Collections.Frozen;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>Describes every failure code the Server and its Studio use. Transports map the category to their own status.</summary>
public static class ApiFailureCatalog
{
    /// <summary>Gets every known code, in the order of <see cref="ApiFailureCodes"/>.</summary>
    public static IReadOnlyList<ApiFailureDefinition> All { get; } = Array.AsReadOnly<ApiFailureDefinition>(
    [
        new(ApiFailureCodes.IndexNotFound, ApiFailureCategory.NotFound, "The index does not exist.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.DocumentNotFound, ApiFailureCategory.NotFound, "The document does not exist.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.AliasNotFound, ApiFailureCategory.NotFound, "The alias does not exist.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.BackupNotFound, ApiFailureCategory.NotFound, "The backup does not exist.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.OperationNotFound, ApiFailureCategory.NotFound, "The operation does not exist.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.SearchSessionNotFound, ApiFailureCategory.NotFound, "The search session does not exist or has expired.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.IndexExists, ApiFailureCategory.AlreadyExists, "An index or alias with that name already exists.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.BackupExists, ApiFailureCategory.AlreadyExists, "A backup with that name already exists.", ApiFailureRetry.Never, ApiFailureAudience.Request),

        new(ApiFailureCodes.SchemaIncompatible, ApiFailureCategory.Precondition, "The schema change is not compatible with the index.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.AliasConflict, ApiFailureCategory.Precondition, "The alias change conflicts with an index or alias.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.IndexReadOnly, ApiFailureCategory.Precondition, "The index cannot be written.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.IndexUnusable, ApiFailureCategory.Precondition, "The index cannot be used until it is reopened or restored.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.OperationTargetChanged, ApiFailureCategory.Precondition, "The target changed before the operation finished.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Request),
        new(ApiFailureCodes.IdempotencyConflict, ApiFailureCategory.Conflict, "The idempotency key was used for a different request.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.WriteConflict, ApiFailureCategory.Conflict, "Other writes kept changing the index.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.ScanExpired, ApiFailureCategory.Conflict, "The scan ran out of time.", ApiFailureRetry.Later, ApiFailureAudience.Request),

        new(ApiFailureCodes.Unauthenticated, ApiFailureCategory.Unauthenticated, "Authentication is required.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.SessionExpired, ApiFailureCategory.Unauthenticated, "The sign-in is no longer valid.", ApiFailureRetry.Never, ApiFailureAudience.Studio),
        new(ApiFailureCodes.Forbidden, ApiFailureCategory.Forbidden, "The caller may not perform this operation.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InspectionDenied, ApiFailureCategory.Forbidden, "The inspection is not allowed.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.FeatureUnavailable, ApiFailureCategory.Forbidden, "The feature is not available on this server.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.TelemetryNotAllowed, ApiFailureCategory.Forbidden, "The host does not allow telemetry collection.", ApiFailureRetry.Never, ApiFailureAudience.Request),

        new(ApiFailureCodes.RequestTooLarge, ApiFailureCategory.TooLarge, "The request is too large.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.DocumentTooLarge, ApiFailureCategory.TooLarge, "The document is too large.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.ScanLimitReached, ApiFailureCategory.CapacityReached, "Too many scans are open.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.SearchSessionLimitReached, ApiFailureCategory.CapacityReached, "Too many search sessions are open.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.OperationQueueFull, ApiFailureCategory.CapacityReached, "The operation queue is full.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.RouteUnavailable, ApiFailureCategory.Unavailable, "The request cannot run on this server.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.ConsistencyUnavailable, ApiFailureCategory.Unavailable, "The requested consistency is not available.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.IndexUnavailable, ApiFailureCategory.Unavailable, "The index could not be opened.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.IndexListUnavailable, ApiFailureCategory.Unavailable, "The index list is not available.", ApiFailureRetry.Later, ApiFailureAudience.Studio),
        new(ApiFailureCodes.InspectionUnavailable, ApiFailureCategory.Unavailable, "The index changed while it was being inspected.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.OperationStoreUnavailable, ApiFailureCategory.Unavailable, "The operation could not be recorded.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.ServerStopping, ApiFailureCategory.Unavailable, "The server is stopping.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.ConsistencyWaitTimeout, ApiFailureCategory.Timeout, "The write was not visible in time.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.ConsistencyWaitCancelled, ApiFailureCategory.Cancelled, "The caller stopped waiting for the write.", ApiFailureRetry.Later, ApiFailureAudience.Request),
        new(ApiFailureCodes.RequestCancelled, ApiFailureCategory.Cancelled, "The caller cancelled the request.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Request),

        new(ApiFailureCodes.UnsupportedQuery, ApiFailureCategory.Unsupported, "The query is not supported here.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.UnsupportedSearch, ApiFailureCategory.Unsupported, "The search is not supported.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.UnsupportedFacet, ApiFailureCategory.Unsupported, "The facet is not supported.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.ExplainNotSupported, ApiFailureCategory.Unsupported, "The query cannot be explained.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InspectionNotSupported, ApiFailureCategory.Unsupported, "The inspection is not supported.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.DurabilityNotSupported, ApiFailureCategory.Unsupported, "The write durability is not supported.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.ScanNotSupported, ApiFailureCategory.Unsupported, "Scans are not supported by this server.", ApiFailureRetry.Never, ApiFailureAudience.Request),

        new(ApiFailureCodes.ConfirmationRequired, ApiFailureCategory.ConfirmationRequired, "The change needs confirmation.", ApiFailureRetry.Never, ApiFailureAudience.Request, [ConfirmationTokenDetail]),
        new(ApiFailureCodes.ConfirmationMismatch, ApiFailureCategory.ConfirmationRequired, "The confirmation does not match.", ApiFailureRetry.Never, ApiFailureAudience.Studio),
        new(ApiFailureCodes.WriteTokenRequired, ApiFailureCategory.ConfirmationRequired, "The search needs a write token.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidRequest, ApiFailureCategory.Validation, "The request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidJson, ApiFailureCategory.Validation, "The JSON is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidIndexName, ApiFailureCategory.Validation, "The index name is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSchema, ApiFailureCategory.Validation, "The schema is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidTopology, ApiFailureCategory.Validation, "The topology is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSettings, ApiFailureCategory.Validation, "The settings are not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidDocument, ApiFailureCategory.Validation, "The document is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidDocumentId, ApiFailureCategory.Validation, "The document ID is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidBulkRequest, ApiFailureCategory.Validation, "The bulk request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidMultiGetRequest, ApiFailureCategory.Validation, "The multi-get request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidDeleteRequest, ApiFailureCategory.Validation, "The delete request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidOperation, ApiFailureCategory.Validation, "The operation is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidDurability, ApiFailureCategory.Validation, "The write durability is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.UnknownField, ApiFailureCategory.Validation, "The field is not in the schema.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.MultiValueNotAllowed, ApiFailureCategory.Validation, "The field takes one value.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.SchemaValidation, ApiFailureCategory.Validation, "The document does not match the schema.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSearchRequest, ApiFailureCategory.Validation, "The search request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidScanRequest, ApiFailureCategory.Validation, "The scan request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSuggestRequest, ApiFailureCategory.Validation, "The suggest request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidExplainRequest, ApiFailureCategory.Validation, "The explain request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidRankEvaluationRequest, ApiFailureCategory.Validation, "The ranking evaluation request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidQuery, ApiFailureCategory.Validation, "The query is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidQueryField, ApiFailureCategory.Validation, "The field cannot be used in this query.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidRange, ApiFailureCategory.Validation, "The range is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidVector, ApiFailureCategory.Validation, "The vector is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.QueryTooComplex, ApiFailureCategory.Validation, "The query is too complex.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSort, ApiFailureCategory.Validation, "The sort is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidSearchAfter, ApiFailureCategory.Validation, "The search-after cursor is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidCollapse, ApiFailureCategory.Validation, "The collapse is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidHighlight, ApiFailureCategory.Validation, "The highlight is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidFacet, ApiFailureCategory.Validation, "The facet is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidFacetField, ApiFailureCategory.Validation, "The field cannot be used in this facet.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidAggregation, ApiFailureCategory.Validation, "The aggregation is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.AggregationTooLarge, ApiFailureCategory.Validation, "The aggregation is too large.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidWriteToken, ApiFailureCategory.Validation, "The write token is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.DeleteByQueryTooLarge, ApiFailureCategory.Validation, "The query matches too many documents.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidInspectionLimit, ApiFailureCategory.Validation, "The inspection limit is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidInspectionResource, ApiFailureCategory.Validation, "The inspection resource is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidInspectionField, ApiFailureCategory.Validation, "The inspection field is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidInspectionRequest, ApiFailureCategory.Validation, "The inspection request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InspectionWindowExceeded, ApiFailureCategory.Validation, "The inspection window is too large.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidAnalyseRequest, ApiFailureCategory.Validation, "The analysis request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidAlias, ApiFailureCategory.Validation, "The alias is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidAliasRequest, ApiFailureCategory.Validation, "The alias request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidReindexRequest, ApiFailureCategory.Validation, "The reindex request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidBackupName, ApiFailureCategory.Validation, "The backup name is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidBackupParent, ApiFailureCategory.Validation, "The backup parent is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidBackupChain, ApiFailureCategory.Validation, "The backup chain is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),
        new(ApiFailureCodes.InvalidTelemetryRequest, ApiFailureCategory.Validation, "The telemetry request is not valid.", ApiFailureRetry.Never, ApiFailureAudience.Request),

        new(ApiFailureCodes.EndpointNotFound, ApiFailureCategory.NotFound, "There is no such endpoint.", ApiFailureRetry.Never, ApiFailureAudience.Framework),
        new(ApiFailureCodes.MethodNotAllowed, ApiFailureCategory.Unsupported, "The endpoint does not accept this method.", ApiFailureRetry.Never, ApiFailureAudience.Framework),
        new(ApiFailureCodes.UnsupportedMediaType, ApiFailureCategory.Unsupported, "The endpoint does not accept this content type.", ApiFailureRetry.Never, ApiFailureAudience.Framework),

        new(ApiFailureCodes.InternalError, ApiFailureCategory.Internal, "The server failed unexpectedly.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Request),
        new(ApiFailureCodes.StorageError, ApiFailureCategory.Internal, "The index storage failed.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Request),
        new(ApiFailureCodes.OperationFailed, ApiFailureCategory.Internal, "The operation failed.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Embedded),
        new(ApiFailureCodes.CodecMigrationFailed, ApiFailureCategory.Internal, "The codec migration failed.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Embedded),
        new(ApiFailureCodes.ReindexIncomplete, ApiFailureCategory.Precondition, "The reindex did not copy every document.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Embedded),
        new(ApiFailureCodes.OperationInterrupted, ApiFailureCategory.Unavailable, "The server stopped before the operation finished.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Embedded),
        new(ApiFailureCodes.WriteNotAcknowledged, ApiFailureCategory.Unavailable, "The write was not acknowledged.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Embedded),
        new(ApiFailureCodes.EmptyResponse, ApiFailureCategory.Internal, "The server returned no result.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Studio),
        new(ApiFailureCodes.UploadFailed, ApiFailureCategory.Internal, "The upload failed.", ApiFailureRetry.CheckFirst, ApiFailureAudience.Studio),
    ]);

    private static readonly FrozenDictionary<string, ApiFailureDefinition> s_byCode = All.ToFrozenDictionary(static definition => definition.Code, StringComparer.Ordinal);

    /// <summary>The detail a <see cref="ApiFailureCodes.ConfirmationRequired"/> failure carries: the token that confirms the change.</summary>
    public const string ConfirmationTokenDetail = "confirmationToken";

    /// <summary>Finds a code's definition, or <see langword="null"/> for a code this version does not know.</summary>
    public static ApiFailureDefinition? Find(string? code) => code is not null && s_byCode.TryGetValue(code, out ApiFailureDefinition? definition) ? definition : null;

    /// <summary>
    /// The code's category. A code this version does not know, such as one from an application's own interception port,
    /// is <see cref="ApiFailureCategory.Internal"/>: nothing is guessed from its name.
    /// </summary>
    public static ApiFailureCategory CategoryOf(string? code) => Find(code)?.Category ?? ApiFailureCategory.Internal;
}
