# REST and gRPC APIs

REST routes are under /v1:

- health, readiness and capabilities;
- index list, create, delete, schema (with `schema:check`), statistics, settings and aliases;
- bulk documents, document get and multi-get, delete-by-query, refresh, commit and force merge;
- search, count, query validation, explain, search sessions, suggestions and rank evaluation;
- analysis of text against an index field, a named analyser or an inline chain;
- bounded inspection for inventory, fields, reader state, segments, storage and document samples, and typed inspection of terms, postings, documents, commits and field statistics;
- long-running operations and backups;
- the slow-query log and per-index search analytics;
- the runtime telemetry switch, its readings and recent span summaries ([Telemetry](10-telemetry.md)).

The full route list is in the Community OpenAPI document. [Search and explain](04-search-and-explain.md) and [Operations, backups and aliases](09-operations-backups-and-aliases.md) describe the request shapes.

A successful REST response is an envelope containing isSuccess, metadata and value. A failed one is a problem document with a stable code; [Errors](11-errors.md) lists every code with its HTTP and gRPC status. Responses include X-Request-ID and X-API-Version: 1. A body that is not valid JSON, or does not match the request contract, is refused with HTTP 400 and `invalid_request`; the message names the JSON path that failed, such as `$.query`.

Deleting an index and changing its schema or settings need confirmation. Send the request; the response is `confirmation_required` (HTTP 400) with the token in `details.confirmationToken`. Send the same request again with that token, in the body's `confirmationToken` or the `X-LeanCorpus-Confirm` header:

~~~bash
curl -X DELETE http://127.0.0.1:5080/v1/indices/books -H 'Authorization: ApiKey <key>'
curl -X DELETE http://127.0.0.1:5080/v1/indices/books -H 'Authorization: ApiKey <key>' -H 'X-LeanCorpus-Confirm: <confirmationToken>'
~~~

The token is the same for every request that makes the same change to the same index, so a script can keep it.

For example:

~~~bash
curl -X POST http://127.0.0.1:5080/v1/indices/books/search -H 'Content-Type: application/json' -d '{"query":{"kind":"term","field":"isbn","value":"978-1"},"size":10,"consistency":"Local"}'
~~~

Durability and consistency use their string contract values in REST JSON: Memory, LocalFsync, Quorum, Replicated, Local, Primary, Replica and ReadYourWrites. The token fields are version, indexId, sequenceNumber, commitGeneration and contentToken. Unsupported Community values return stable failures such as durability_not_supported or consistency_unavailable, with no write or read side effect.

Applications should use gRPC through the LeanCorpus.Server.Client package. The reference host serves gRPC on its own listener, http://127.0.0.1:5081 by default, separate from the REST and Studio listener on 5080. The client has no ASP.NET Core dependency, is built with the trimming and Native AOT analysers, and sends an API key created in Studio as `authorization: ApiKey <key>` metadata:

~~~csharp
using LeanCorpusClient client = new(new Uri("https://search.example:5443"), apiKey);

SearchResponse response = await client.Search.SearchAsync(new SearchRequest
{
    IndexName = "books",
    Query = Queries.Boolean(
        must: [Queries.QueryString("streaming search")],
        mustNot: [Queries.Term("isbn", "978-1")]),
    Size = 10,
});
foreach (SearchHit hit in response.Hits)
    Console.WriteLine(DocumentJson.ToJson(hit.DocumentJson));
~~~

Every message is typed: queries are a `Query` oneof, and schemas, settings, durability and consistency are protobuf messages and enums. Documents, inspection data, sort values and search-after cursors travel as UTF-8 JSON bytes, so Int64 values stay exact; `DocumentJson` converts them, including with source-generated `JsonTypeInfo` metadata.

A failed call ends with a non-OK gRPC status: for example NotFound for index_not_found, PermissionDenied for forbidden, InvalidArgument for invalid requests and Unimplemented for unsupported Community features. The trailers carry the code, whether a retry may succeed and the request identifier; `LeanCorpusFailure.FromException` reads them. See [Errors](11-errors.md). Per-item outcomes, such as a rejected document in a bulk request, are reported in the response rather than failing the call.

Two streaming calls cover large reads and writes:

- `Scan` streams every match of a query from one point-in-time snapshot, in a stable order (the requested sort fields, then `_id`; `_id` ascending by default). Each batch carries a cursor. The snapshot is held for at most the server's maximum scan duration (10 minutes by default), and the number of open scans is limited (16 by default). An open scan, including one waiting for a slow reader, does not block searches or writes on its index. An expired scan ends with `scan_expired`; `client.ScanAsync` resumes it from the last cursor on a fresh snapshot.
- `Ingest` is bidirectional. The client sends batches with a batch ID and optional idempotency key; the server applies them in order and acknowledges each after its requested durability. A rejected batch is reported in its acknowledgement and the stream continues. `client.IngestAsync` keeps a bounded number of batches in flight; if the batch source throws, it cancels the call and rethrows that exception, and batches already acknowledged stay applied. Resending a batch with the same idempotency key after a dropped stream does not apply it twice.

~~~csharp
await foreach (ScanBatch batch in client.ScanAsync(new ScanRequest
{
    IndexName = "books",
    Query = Queries.QueryString("search"),
    BatchSize = 500,
}))
{
    foreach (SearchHit hit in batch.Hits)
        Export(hit.DocumentId, hit.DocumentJson);
}
~~~

`CommitIndex` and `ForceMerge` are available to Operator keys, as they are over REST.

Typed inspection of terms and postings also streams: `StreamTerms` and `StreamPostings` page through the whole index in bounded batches. `OperationService.Watch` streams a long-running operation's status until it finishes; REST clients poll `GET /v1/operations/{id}` instead.

The source-controlled artefacts are Server.Abstractions/Contracts/OpenApi/lean-corpus-server.community.v1.openapi.json and Contracts/Grpc/lean-corpus-server.v1.proto. The Community OpenAPI document contains only Community routes; Enterprise routes are not registered by the local host.
