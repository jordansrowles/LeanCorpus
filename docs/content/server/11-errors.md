# Errors

A failed request carries a code that never changes its meaning. Act on the code, not on the message: the text is for people and can improve in any release. New codes can appear, so treat one you do not know like its HTTP or gRPC status.

## Over REST

The body of a failed request is an [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457.html) problem, `application/problem+json`:

~~~json
{
  "type": "https://leancorpus.com/server/11-errors.html#index_not_found",
  "title": "The index does not exist.",
  "status": 404,
  "detail": "The index does not exist.",
  "code": "index_not_found",
  "retryable": false,
  "requestId": "8a3c0d2f6f0b4a55b1f7a7c1f2d9e410"
}
~~~

`title` is the same for every failure with that code, and `detail` is about this request. `details` is present only for codes that carry structured details, such as the token of `confirmation_required`. Requests that no endpoint accepted, such as an unknown address or a body that is not JSON, get the same body.

## Over gRPC

A failed call ends with a non-OK status whose detail is the message. The trailers carry the rest:

| Trailer | Meaning |
| --- | --- |
| `leancorpus-failure-code` | The code |
| `leancorpus-retryable` | `true` or `false` |
| `leancorpus-request-id` | The request identifier |
| `leancorpus-confirmation-token` | The token to send back, with `confirmation_required` only |

`LeanCorpusFailure.FromException` in `LeanCorpus.Server.Client` reads them. `IsServerFailure` is false when the call failed on the way, for example because the connection was lost, and the Server sent no code.

A stream can fail after some messages. What arrived before stays valid: a scan resumes from its last cursor, and acknowledged ingest batches stay applied. A rejected ingest batch or bulk item is reported in its own acknowledgement or result, and does not end the call.

## Trying again

`retryable` says whether this failure may pass by itself. The table's last column says what a repeat can do:

- **No:** the same request fails again until something about it, or the server, changes.
- **Yes, later:** the request changed nothing. Send it again after a pause.
- **Check first:** some or all of the work may have been done. Look at the result before trying again.

A write that ends with a cancelled call, a passed deadline, a lost connection or an internal error may have been applied. `LeanCorpusFailure.MayHaveBeenApplied` says so. Send it again with the same idempotency key, and it is applied once.

## Finding the cause

Every response has its request identifier in `X-Request-ID` or the trailer. The audit log records it, and so does the server's log. Messages never contain the cause of a failure inside the server, such as an exception or a path: the log has it, under the same identifier.

## Codes

### Resources

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="index_not_found"></a>`index_not_found` | 404 | NotFound | The index does not exist. | No |
| <a id="document_not_found"></a>`document_not_found` | 404 | NotFound | The document does not exist. | No |
| <a id="alias_not_found"></a>`alias_not_found` | 404 | NotFound | The alias does not exist. | No |
| <a id="backup_not_found"></a>`backup_not_found` | 404 | NotFound | The backup does not exist. | No |
| <a id="operation_not_found"></a>`operation_not_found` | 404 | NotFound | The operation does not exist. | No |
| <a id="search_session_not_found"></a>`search_session_not_found` | 404 | NotFound | The search session does not exist or has expired. | No |
| <a id="index_exists"></a>`index_exists` | 409 | AlreadyExists | An index or alias with that name already exists. | No |
| <a id="backup_exists"></a>`backup_exists` | 409 | AlreadyExists | A backup with that name already exists. | No |

### State

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="schema_incompatible"></a>`schema_incompatible` | 409 | FailedPrecondition | The schema change is not compatible with the index. | No |
| <a id="alias_conflict"></a>`alias_conflict` | 409 | FailedPrecondition | The alias change conflicts with an index or alias. | No |
| <a id="index_read_only"></a>`index_read_only` | 409 | FailedPrecondition | The index cannot be written. | No |
| <a id="index_unusable"></a>`index_unusable` | 409 | FailedPrecondition | The index cannot be used until it is reopened or restored. | No |
| <a id="operation_target_changed"></a>`operation_target_changed` | 409 | FailedPrecondition | The target changed before the operation finished. | Check first |
| <a id="idempotency_conflict"></a>`idempotency_conflict` | 409 | Aborted | The idempotency key was used for a different request. | No |
| <a id="write_conflict"></a>`write_conflict` | 409 | Aborted | Other writes kept changing the index. | Yes, later |
| <a id="scan_expired"></a>`scan_expired` | 409 | Aborted | The scan ran out of time. | Yes, later |

### Access

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="unauthenticated"></a>`unauthenticated` | 401 | Unauthenticated | Authentication is required. | No |
| <a id="session_expired"></a>`session_expired` | 401 | Unauthenticated | The sign-in is no longer valid. Studio only. | No |
| <a id="forbidden"></a>`forbidden` | 403 | PermissionDenied | The caller may not perform this operation. | No |
| <a id="inspection_denied"></a>`inspection_denied` | 403 | PermissionDenied | The inspection is not allowed. | No |
| <a id="feature_unavailable"></a>`feature_unavailable` | 403 | PermissionDenied | The feature is not available on this server. | No |
| <a id="telemetry_not_allowed"></a>`telemetry_not_allowed` | 403 | PermissionDenied | The host does not allow telemetry collection. | No |

### Limits and availability

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="request_too_large"></a>`request_too_large` | 413 | ResourceExhausted | The request is too large. | No |
| <a id="document_too_large"></a>`document_too_large` | 413 | ResourceExhausted | The document is too large. | No |
| <a id="scan_limit_reached"></a>`scan_limit_reached` | 429 | ResourceExhausted | Too many scans are open. | Yes, later |
| <a id="search_session_limit_reached"></a>`search_session_limit_reached` | 429 | ResourceExhausted | Too many search sessions are open. | Yes, later |
| <a id="operation_queue_full"></a>`operation_queue_full` | 429 | ResourceExhausted | The operation queue is full. | Yes, later |
| <a id="route_unavailable"></a>`route_unavailable` | 503 | Unavailable | The request cannot run on this server. | Yes, later |
| <a id="consistency_unavailable"></a>`consistency_unavailable` | 503 | Unavailable | The requested consistency is not available. | No |
| <a id="index_unavailable"></a>`index_unavailable` | 503 | Unavailable | The index could not be opened. | Yes, later |
| <a id="index_list_unavailable"></a>`index_list_unavailable` | 503 | Unavailable | The index list is not available. Studio only. | Yes, later |
| <a id="inspection_unavailable"></a>`inspection_unavailable` | 503 | Unavailable | The index changed while it was being inspected. | Yes, later |
| <a id="operation_store_unavailable"></a>`operation_store_unavailable` | 503 | Unavailable | The operation could not be recorded. | Yes, later |
| <a id="server_stopping"></a>`server_stopping` | 503 | Unavailable | The server is stopping. | Yes, later |
| <a id="consistency_wait_timeout"></a>`consistency_wait_timeout` | 503 | DeadlineExceeded | The write was not visible in time. | Yes, later |
| <a id="consistency_wait_cancelled"></a>`consistency_wait_cancelled` | 503 | Cancelled | The caller stopped waiting for the write. | Yes, later |
| <a id="request_cancelled"></a>`request_cancelled` | 503 | Cancelled | The caller cancelled the request. | Check first |

### Unsupported requests

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="unsupported_query"></a>`unsupported_query` | 422 | Unimplemented | The query is not supported here. | No |
| <a id="unsupported_search"></a>`unsupported_search` | 422 | Unimplemented | The search is not supported. | No |
| <a id="unsupported_facet"></a>`unsupported_facet` | 422 | Unimplemented | The facet is not supported. | No |
| <a id="explain_not_supported"></a>`explain_not_supported` | 422 | Unimplemented | The query cannot be explained. | No |
| <a id="inspection_not_supported"></a>`inspection_not_supported` | 422 | Unimplemented | The inspection is not supported. | No |
| <a id="durability_not_supported"></a>`durability_not_supported` | 422 | Unimplemented | The write durability is not supported. | No |
| <a id="scan_not_supported"></a>`scan_not_supported` | 422 | Unimplemented | Scans are not supported by this server. | No |

### Invalid requests

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="confirmation_required"></a>`confirmation_required` | 400 | FailedPrecondition | The change needs confirmation. | No |
| <a id="confirmation_mismatch"></a>`confirmation_mismatch` | 400 | FailedPrecondition | The confirmation does not match. Studio only. | No |
| <a id="write_token_required"></a>`write_token_required` | 400 | FailedPrecondition | The search needs a write token. | No |
| <a id="invalid_request"></a>`invalid_request` | 400 | InvalidArgument | The request is not valid. | No |
| <a id="invalid_json"></a>`invalid_json` | 400 | InvalidArgument | The JSON is not valid. | No |
| <a id="invalid_index_name"></a>`invalid_index_name` | 400 | InvalidArgument | The index name is not valid. | No |
| <a id="invalid_schema"></a>`invalid_schema` | 400 | InvalidArgument | The schema is not valid. | No |
| <a id="invalid_topology"></a>`invalid_topology` | 400 | InvalidArgument | The topology is not valid. | No |
| <a id="invalid_settings"></a>`invalid_settings` | 400 | InvalidArgument | The settings are not valid. | No |
| <a id="invalid_document"></a>`invalid_document` | 400 | InvalidArgument | The document is not valid. | No |
| <a id="invalid_document_id"></a>`invalid_document_id` | 400 | InvalidArgument | The document ID is not valid. | No |
| <a id="invalid_bulk_request"></a>`invalid_bulk_request` | 400 | InvalidArgument | The bulk request is not valid. | No |
| <a id="invalid_multi_get_request"></a>`invalid_multi_get_request` | 400 | InvalidArgument | The multi-get request is not valid. | No |
| <a id="invalid_delete_request"></a>`invalid_delete_request` | 400 | InvalidArgument | The delete request is not valid. | No |
| <a id="invalid_operation"></a>`invalid_operation` | 400 | InvalidArgument | The operation is not valid. | No |
| <a id="invalid_durability"></a>`invalid_durability` | 400 | InvalidArgument | The write durability is not valid. | No |
| <a id="unknown_field"></a>`unknown_field` | 400 | InvalidArgument | The field is not in the schema. | No |
| <a id="multi_value_not_allowed"></a>`multi_value_not_allowed` | 400 | InvalidArgument | The field takes one value. | No |
| <a id="schema_validation"></a>`schema_validation` | 400 | InvalidArgument | The document does not match the schema. | No |
| <a id="invalid_search_request"></a>`invalid_search_request` | 400 | InvalidArgument | The search request is not valid. | No |
| <a id="invalid_scan_request"></a>`invalid_scan_request` | 400 | InvalidArgument | The scan request is not valid. | No |
| <a id="invalid_suggest_request"></a>`invalid_suggest_request` | 400 | InvalidArgument | The suggest request is not valid. | No |
| <a id="invalid_explain_request"></a>`invalid_explain_request` | 400 | InvalidArgument | The explain request is not valid. | No |
| <a id="invalid_rank_evaluation_request"></a>`invalid_rank_evaluation_request` | 400 | InvalidArgument | The ranking evaluation request is not valid. | No |
| <a id="invalid_query"></a>`invalid_query` | 400 | InvalidArgument | The query is not valid. | No |
| <a id="invalid_query_field"></a>`invalid_query_field` | 400 | InvalidArgument | The field cannot be used in this query. | No |
| <a id="invalid_range"></a>`invalid_range` | 400 | InvalidArgument | The range is not valid. | No |
| <a id="invalid_vector"></a>`invalid_vector` | 400 | InvalidArgument | The vector is not valid. | No |
| <a id="query_too_complex"></a>`query_too_complex` | 400 | InvalidArgument | The query is too complex. | No |
| <a id="invalid_sort"></a>`invalid_sort` | 400 | InvalidArgument | The sort is not valid. | No |
| <a id="invalid_search_after"></a>`invalid_search_after` | 400 | InvalidArgument | The search-after cursor is not valid. | No |
| <a id="invalid_collapse"></a>`invalid_collapse` | 400 | InvalidArgument | The collapse is not valid. | No |
| <a id="invalid_highlight"></a>`invalid_highlight` | 400 | InvalidArgument | The highlight is not valid. | No |
| <a id="invalid_facet"></a>`invalid_facet` | 400 | InvalidArgument | The facet is not valid. | No |
| <a id="invalid_facet_field"></a>`invalid_facet_field` | 400 | InvalidArgument | The field cannot be used in this facet. | No |
| <a id="invalid_aggregation"></a>`invalid_aggregation` | 400 | InvalidArgument | The aggregation is not valid. | No |
| <a id="aggregation_too_large"></a>`aggregation_too_large` | 400 | InvalidArgument | The aggregation is too large. | No |
| <a id="invalid_write_token"></a>`invalid_write_token` | 400 | InvalidArgument | The write token is not valid. | No |
| <a id="delete_by_query_too_large"></a>`delete_by_query_too_large` | 400 | InvalidArgument | The query matches too many documents. | No |
| <a id="invalid_inspection_limit"></a>`invalid_inspection_limit` | 400 | InvalidArgument | The inspection limit is not valid. | No |
| <a id="invalid_inspection_resource"></a>`invalid_inspection_resource` | 400 | InvalidArgument | The inspection resource is not valid. | No |
| <a id="invalid_inspection_field"></a>`invalid_inspection_field` | 400 | InvalidArgument | The inspection field is not valid. | No |
| <a id="invalid_inspection_request"></a>`invalid_inspection_request` | 400 | InvalidArgument | The inspection request is not valid. | No |
| <a id="inspection_window_exceeded"></a>`inspection_window_exceeded` | 400 | InvalidArgument | The inspection window is too large. | No |
| <a id="invalid_analyse_request"></a>`invalid_analyse_request` | 400 | InvalidArgument | The analysis request is not valid. | No |
| <a id="invalid_alias"></a>`invalid_alias` | 400 | InvalidArgument | The alias is not valid. | No |
| <a id="invalid_alias_request"></a>`invalid_alias_request` | 400 | InvalidArgument | The alias request is not valid. | No |
| <a id="invalid_reindex_request"></a>`invalid_reindex_request` | 400 | InvalidArgument | The reindex request is not valid. | No |
| <a id="invalid_backup_name"></a>`invalid_backup_name` | 400 | InvalidArgument | The backup name is not valid. | No |
| <a id="invalid_backup_parent"></a>`invalid_backup_parent` | 400 | InvalidArgument | The backup parent is not valid. | No |
| <a id="invalid_backup_chain"></a>`invalid_backup_chain` | 400 | InvalidArgument | The backup chain is not valid. | No |
| <a id="invalid_telemetry_request"></a>`invalid_telemetry_request` | 400 | InvalidArgument | The telemetry request is not valid. | No |

### HTTP requests the API cannot route

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="endpoint_not_found"></a>`endpoint_not_found` | 404 | - | There is no such endpoint. REST only. | No |
| <a id="method_not_allowed"></a>`method_not_allowed` | 405 | - | The endpoint does not accept this method. REST only. | No |
| <a id="unsupported_media_type"></a>`unsupported_media_type` | 415 | - | The endpoint does not accept this content type. REST only. | No |

### Failures of the server

| Code | HTTP | gRPC | Meaning | Try again |
| --- | --- | --- | --- | --- |
| <a id="internal_error"></a>`internal_error` | 500 | Internal | The server failed unexpectedly. | Check first |
| <a id="storage_error"></a>`storage_error` | 500 | Internal | The index storage failed. | Check first |
| <a id="operation_failed"></a>`operation_failed` | 500 | Internal | The operation failed. Only in an operation status or the audit log. | Check first |
| <a id="codec_migration_failed"></a>`codec_migration_failed` | 500 | Internal | The codec migration failed. Only in an operation status or the audit log. | Check first |
| <a id="reindex_incomplete"></a>`reindex_incomplete` | 409 | FailedPrecondition | The reindex did not copy every document. Only in an operation status or the audit log. | Check first |
| <a id="operation_interrupted"></a>`operation_interrupted` | 503 | Unavailable | The server stopped before the operation finished. Only in an operation status or the audit log. | Check first |
| <a id="write_not_acknowledged"></a>`write_not_acknowledged` | 503 | Unavailable | The write was not acknowledged. Only in an operation status or the audit log. | Check first |
| <a id="empty_response"></a>`empty_response` | 500 | Internal | The server returned no result. Studio only. | Check first |
| <a id="upload_failed"></a>`upload_failed` | 500 | Internal | The upload failed. Studio only. | Check first |
