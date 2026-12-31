namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

/// <summary>
/// The machine-readable codes a LeanCorpus Server failure carries. A code keeps its meaning for good: it is never reused,
/// and a caller must accept codes it does not know. <see cref="ApiFailureCatalog"/> describes each one.
/// </summary>
public static class ApiFailureCodes
{
    #region Resources

    /// <summary>The index does not exist.</summary>
    public const string IndexNotFound = "index_not_found";

    /// <summary>The document does not exist.</summary>
    public const string DocumentNotFound = "document_not_found";

    /// <summary>The alias does not exist.</summary>
    public const string AliasNotFound = "alias_not_found";

    /// <summary>The backup does not exist.</summary>
    public const string BackupNotFound = "backup_not_found";

    /// <summary>The operation does not exist.</summary>
    public const string OperationNotFound = "operation_not_found";

    /// <summary>The search session does not exist or has expired.</summary>
    public const string SearchSessionNotFound = "search_session_not_found";

    /// <summary>An index or alias with that name already exists.</summary>
    public const string IndexExists = "index_exists";

    /// <summary>A backup with that name already exists.</summary>
    public const string BackupExists = "backup_exists";

    #endregion

    #region State

    /// <summary>The schema change is not compatible with the index.</summary>
    public const string SchemaIncompatible = "schema_incompatible";

    /// <summary>The alias change conflicts with an index or alias.</summary>
    public const string AliasConflict = "alias_conflict";

    /// <summary>The index cannot be written.</summary>
    public const string IndexReadOnly = "index_read_only";

    /// <summary>The index cannot be used until it is reopened or restored.</summary>
    public const string IndexUnusable = "index_unusable";

    /// <summary>The target changed before the operation finished.</summary>
    public const string OperationTargetChanged = "operation_target_changed";

    /// <summary>The idempotency key was used for a different request.</summary>
    public const string IdempotencyConflict = "idempotency_conflict";

    /// <summary>Other writes kept changing the index.</summary>
    public const string WriteConflict = "write_conflict";

    /// <summary>The scan ran out of time.</summary>
    public const string ScanExpired = "scan_expired";

    #endregion

    #region Access

    /// <summary>Authentication is required.</summary>
    public const string Unauthenticated = "unauthenticated";

    /// <summary>The sign-in is no longer valid.</summary>
    public const string SessionExpired = "session_expired";

    /// <summary>The caller may not perform this operation.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>The inspection is not allowed.</summary>
    public const string InspectionDenied = "inspection_denied";

    /// <summary>The feature is not available on this server.</summary>
    public const string FeatureUnavailable = "feature_unavailable";

    /// <summary>The host does not allow telemetry collection.</summary>
    public const string TelemetryNotAllowed = "telemetry_not_allowed";

    #endregion

    #region Limits and availability

    /// <summary>The request is too large.</summary>
    public const string RequestTooLarge = "request_too_large";

    /// <summary>The document is too large.</summary>
    public const string DocumentTooLarge = "document_too_large";

    /// <summary>Too many scans are open.</summary>
    public const string ScanLimitReached = "scan_limit_reached";

    /// <summary>Too many search sessions are open.</summary>
    public const string SearchSessionLimitReached = "search_session_limit_reached";

    /// <summary>The operation queue is full.</summary>
    public const string OperationQueueFull = "operation_queue_full";

    /// <summary>The request cannot run on this server.</summary>
    public const string RouteUnavailable = "route_unavailable";

    /// <summary>The requested consistency is not available.</summary>
    public const string ConsistencyUnavailable = "consistency_unavailable";

    /// <summary>The index could not be opened.</summary>
    public const string IndexUnavailable = "index_unavailable";

    /// <summary>The index list is not available.</summary>
    public const string IndexListUnavailable = "index_list_unavailable";

    /// <summary>The index changed while it was being inspected.</summary>
    public const string InspectionUnavailable = "inspection_unavailable";

    /// <summary>The operation could not be recorded.</summary>
    public const string OperationStoreUnavailable = "operation_store_unavailable";

    /// <summary>The server is stopping.</summary>
    public const string ServerStopping = "server_stopping";

    /// <summary>The write was not visible in time.</summary>
    public const string ConsistencyWaitTimeout = "consistency_wait_timeout";

    /// <summary>The caller stopped waiting for the write.</summary>
    public const string ConsistencyWaitCancelled = "consistency_wait_cancelled";

    /// <summary>The caller cancelled the request.</summary>
    public const string RequestCancelled = "request_cancelled";

    #endregion

    #region Unsupported requests

    /// <summary>The query is not supported here.</summary>
    public const string UnsupportedQuery = "unsupported_query";

    /// <summary>The search is not supported.</summary>
    public const string UnsupportedSearch = "unsupported_search";

    /// <summary>The facet is not supported.</summary>
    public const string UnsupportedFacet = "unsupported_facet";

    /// <summary>The query cannot be explained.</summary>
    public const string ExplainNotSupported = "explain_not_supported";

    /// <summary>The inspection is not supported.</summary>
    public const string InspectionNotSupported = "inspection_not_supported";

    /// <summary>The write durability is not supported.</summary>
    public const string DurabilityNotSupported = "durability_not_supported";

    /// <summary>Scans are not supported by this server.</summary>
    public const string ScanNotSupported = "scan_not_supported";

    #endregion

    #region Invalid requests

    /// <summary>The change needs confirmation.</summary>
    public const string ConfirmationRequired = "confirmation_required";

    /// <summary>The confirmation does not match.</summary>
    public const string ConfirmationMismatch = "confirmation_mismatch";

    /// <summary>The search needs a write token.</summary>
    public const string WriteTokenRequired = "write_token_required";

    /// <summary>The request is not valid.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>The JSON is not valid.</summary>
    public const string InvalidJson = "invalid_json";

    /// <summary>The index name is not valid.</summary>
    public const string InvalidIndexName = "invalid_index_name";

    /// <summary>The schema is not valid.</summary>
    public const string InvalidSchema = "invalid_schema";

    /// <summary>The topology is not valid.</summary>
    public const string InvalidTopology = "invalid_topology";

    /// <summary>The settings are not valid.</summary>
    public const string InvalidSettings = "invalid_settings";

    /// <summary>The document is not valid.</summary>
    public const string InvalidDocument = "invalid_document";

    /// <summary>The document ID is not valid.</summary>
    public const string InvalidDocumentId = "invalid_document_id";

    /// <summary>The bulk request is not valid.</summary>
    public const string InvalidBulkRequest = "invalid_bulk_request";

    /// <summary>The multi-get request is not valid.</summary>
    public const string InvalidMultiGetRequest = "invalid_multi_get_request";

    /// <summary>The delete request is not valid.</summary>
    public const string InvalidDeleteRequest = "invalid_delete_request";

    /// <summary>The operation is not valid.</summary>
    public const string InvalidOperation = "invalid_operation";

    /// <summary>The write durability is not valid.</summary>
    public const string InvalidDurability = "invalid_durability";

    /// <summary>The field is not in the schema.</summary>
    public const string UnknownField = "unknown_field";

    /// <summary>The field takes one value.</summary>
    public const string MultiValueNotAllowed = "multi_value_not_allowed";

    /// <summary>The document does not match the schema.</summary>
    public const string SchemaValidation = "schema_validation";

    /// <summary>The search request is not valid.</summary>
    public const string InvalidSearchRequest = "invalid_search_request";

    /// <summary>The scan request is not valid.</summary>
    public const string InvalidScanRequest = "invalid_scan_request";

    /// <summary>The suggest request is not valid.</summary>
    public const string InvalidSuggestRequest = "invalid_suggest_request";

    /// <summary>The explain request is not valid.</summary>
    public const string InvalidExplainRequest = "invalid_explain_request";

    /// <summary>The ranking evaluation request is not valid.</summary>
    public const string InvalidRankEvaluationRequest = "invalid_rank_evaluation_request";

    /// <summary>The query is not valid.</summary>
    public const string InvalidQuery = "invalid_query";

    /// <summary>The field cannot be used in this query.</summary>
    public const string InvalidQueryField = "invalid_query_field";

    /// <summary>The range is not valid.</summary>
    public const string InvalidRange = "invalid_range";

    /// <summary>The vector is not valid.</summary>
    public const string InvalidVector = "invalid_vector";

    /// <summary>The query is too complex.</summary>
    public const string QueryTooComplex = "query_too_complex";

    /// <summary>The sort is not valid.</summary>
    public const string InvalidSort = "invalid_sort";

    /// <summary>The search-after cursor is not valid.</summary>
    public const string InvalidSearchAfter = "invalid_search_after";

    /// <summary>The collapse is not valid.</summary>
    public const string InvalidCollapse = "invalid_collapse";

    /// <summary>The highlight is not valid.</summary>
    public const string InvalidHighlight = "invalid_highlight";

    /// <summary>The facet is not valid.</summary>
    public const string InvalidFacet = "invalid_facet";

    /// <summary>The field cannot be used in this facet.</summary>
    public const string InvalidFacetField = "invalid_facet_field";

    /// <summary>The aggregation is not valid.</summary>
    public const string InvalidAggregation = "invalid_aggregation";

    /// <summary>The aggregation is too large.</summary>
    public const string AggregationTooLarge = "aggregation_too_large";

    /// <summary>The write token is not valid.</summary>
    public const string InvalidWriteToken = "invalid_write_token";

    /// <summary>The query matches too many documents.</summary>
    public const string DeleteByQueryTooLarge = "delete_by_query_too_large";

    /// <summary>The inspection limit is not valid.</summary>
    public const string InvalidInspectionLimit = "invalid_inspection_limit";

    /// <summary>The inspection resource is not valid.</summary>
    public const string InvalidInspectionResource = "invalid_inspection_resource";

    /// <summary>The inspection field is not valid.</summary>
    public const string InvalidInspectionField = "invalid_inspection_field";

    /// <summary>The inspection request is not valid.</summary>
    public const string InvalidInspectionRequest = "invalid_inspection_request";

    /// <summary>The inspection window is too large.</summary>
    public const string InspectionWindowExceeded = "inspection_window_exceeded";

    /// <summary>The analysis request is not valid.</summary>
    public const string InvalidAnalyseRequest = "invalid_analyse_request";

    /// <summary>The alias is not valid.</summary>
    public const string InvalidAlias = "invalid_alias";

    /// <summary>The alias request is not valid.</summary>
    public const string InvalidAliasRequest = "invalid_alias_request";

    /// <summary>The reindex request is not valid.</summary>
    public const string InvalidReindexRequest = "invalid_reindex_request";

    /// <summary>The backup name is not valid.</summary>
    public const string InvalidBackupName = "invalid_backup_name";

    /// <summary>The backup parent is not valid.</summary>
    public const string InvalidBackupParent = "invalid_backup_parent";

    /// <summary>The backup chain is not valid.</summary>
    public const string InvalidBackupChain = "invalid_backup_chain";

    /// <summary>The telemetry request is not valid.</summary>
    public const string InvalidTelemetryRequest = "invalid_telemetry_request";

    #endregion

    #region HTTP requests the API cannot route

    /// <summary>There is no such endpoint.</summary>
    public const string EndpointNotFound = "endpoint_not_found";

    /// <summary>The endpoint does not accept this method.</summary>
    public const string MethodNotAllowed = "method_not_allowed";

    /// <summary>The endpoint does not accept this content type.</summary>
    public const string UnsupportedMediaType = "unsupported_media_type";

    #endregion

    #region Failures of the server

    /// <summary>The server failed unexpectedly.</summary>
    public const string InternalError = "internal_error";

    /// <summary>The index storage failed.</summary>
    public const string StorageError = "storage_error";

    /// <summary>The operation failed.</summary>
    public const string OperationFailed = "operation_failed";

    /// <summary>The codec migration failed.</summary>
    public const string CodecMigrationFailed = "codec_migration_failed";

    /// <summary>The reindex did not copy every document.</summary>
    public const string ReindexIncomplete = "reindex_incomplete";

    /// <summary>The server stopped before the operation finished.</summary>
    public const string OperationInterrupted = "operation_interrupted";

    /// <summary>The write was not acknowledged.</summary>
    public const string WriteNotAcknowledged = "write_not_acknowledged";

    /// <summary>The server returned no result.</summary>
    public const string EmptyResponse = "empty_response";

    /// <summary>The upload failed.</summary>
    public const string UploadFailed = "upload_failed";

    #endregion
}
