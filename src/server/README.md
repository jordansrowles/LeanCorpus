# LeanCorpus Community Server

LeanCorpus Community Server `1.0.0-preview.1` is a local, single-node gRPC and HTTP host for LeanCorpus with a built-in management UI (Studio). It is secure by default and has no licence, cluster or external-service dependency.

## Quick start

From the repository root:

```bash
./devops build
./devops server start
```

The reference host targets .NET 10 and .NET 11 and runs in the foreground and binds to `127.0.0.1:5080` and `[::1]:5080` for browsers, Studio and REST, and to `127.0.0.1:5081` and `[::1]:5081` for gRPC (HTTP/2 only). It stores the registry and physical index data below `data/` by default. Use `LeanCorpus:DataRoot` in configuration or `--LeanCorpus:DataRoot=/path/to/data` to select another root.

Every route except health and readiness needs a signed-in user or an API key, on loopback too. On first start, with no users, the host logs a single-use setup link. Open it to create the first Administrator, then sign in to Studio at `http://127.0.0.1:5080/studio` and create API keys under **API keys**. Each key has one role: Viewer (read and search), Operator (also writes and maintenance) or Administrator (also index lifecycle, users, keys and audit).

`./devops server start -External` binds `0.0.0.0:5080` and `0.0.0.0:5081` over plain HTTP. Authentication still applies, but traffic is unencrypted, so use it only on a trusted network or behind a TLS-terminating proxy. Outside DevOps, a non-loopback plain HTTP listener fails at start-up unless `LeanCorpus:Security:AllowInsecureHttp=true` is set.

Check the host and set a key for the examples below:

```bash
curl http://127.0.0.1:5080/v1/health
curl http://127.0.0.1:5080/v1/ready
KEY='lcs_...'   # an Administrator key created in Studio
```

## First index and write

Create a logical index with an authoritative schema. Field `type` uses the `IndexFieldType` values, so `0` is Text, `1` is Keyword and `2` is Int64.

```bash
curl -X PUT http://127.0.0.1:5080/v1/indices/books \
  -H "Authorization: ApiKey $KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "indexName":"books",
    "schema":{"fields":[
      {"name":"title","type":0,"indexed":true,"stored":true,"multiValued":false,"analyser":"standard"},
      {"name":"isbn","type":1,"indexed":true,"stored":true,"multiValued":false}
    ],"analysis":{}},
    "topology":{"shardCount":1,"replicaCount":0},
    "settings":{"refreshInterval":null,"commitInterval":null,"defaultField":"title","maximumQueryClauses":null}
  }'
```

Bulk writes accept `Memory` or `LocalFsync` independently of `refresh`. `Memory` acknowledges an accepted local writer operation; `LocalFsync` waits for a local durable commit. `refresh: true` makes committed data visible before the response. Successful writes return a versioned `writeToken`; send that token with `consistency: "ReadYourWrites"` when a search must wait for the write.

Applications should call the Server over gRPC with the `LeanCorpus.Server.Client` package, which also provides streaming `Scan` (export every match from one snapshot) and `Ingest` (ordered, acknowledged batch writes). REST is for management, scripts and tooling.

The complete preview guide is in [`docs/server`](../../docs/content/server/index.md), including schema rules, cursor paging, REST/gRPC examples, Studio and persistence details.

## Package boundaries

| Project | Purpose |
| --- | --- |
| `LeanCorpus.Server.Abstractions` | BCL-only contracts, interception ports and Community defaults |
| `LeanCorpus.Server.Core` | Local registry, schema mapping, writes, search, explain and inspection |
| `LeanCorpus.Server.AspNetCore` | Reusable REST endpoint and dependency-injection integration |
| `LeanCorpus.Server.Grpc` | gRPC service implementations over the Core service interfaces, including `Scan` and `Ingest` streams |
| `LeanCorpus.Server.Security` | Server-owned users, API keys, roles, setup token, exposure guard and JSONL audit log |
| `LeanCorpus.Server.Local` | Reference executable and composition root |
| `LeanCorpus.Server.Client` | gRPC client: generated contract, API key credentials, query builders and stream helpers; no ASP.NET Core dependency |
| `LeanCorpus.Server.AdminUI` | Fluent UI Blazor index management components that applications with interactive server rendering can host under their own prefix and policies |
| `LeanCorpus.Server.Studio` | The Server's management UI: sign-in, setup, indices, aliases, operations, diagnostics, users, API keys and audit |

The Community implementation deliberately has no Enterprise or distributed-server dependency.

## Preview limitations

Community `1.0.0-preview.1` is one local shard with no replicas. Terms facets are the supported facet subset. Highlights, range facets, postings/terms/analysis inspection, cluster administration, `Replica` consistency, `Quorum` durability and `Replicated` durability return typed unsupported failures. Preview contracts may change before the final `1.0.0` release.
