# Running the Community Server

Community Server 1.0.0-preview.1 targets .NET 10 and .NET 11. Building from source requires the .NET 11 SDK and preview C# compiler. The reference host runs in the foreground:

~~~
./devops server start
~~~

Select .NET 10 with `./devops server start -Framework net10.0`; the default is `net11.0`.

The dictionaries for Chinese, Japanese, Korean, Thai, Lao, Burmese and Khmer are not in the repository. To use those languages in a host built from source, run `./devops lexicon build` first. The published packages include them.

Studio's scripts and styles are served from the static assets manifest that build and publish output carry. Run from a NuGet package cache, `LeanCorpus.Server.Local` has no manifest: REST and gRPC still start, the host logs a warning, and Studio needs a built or published host.

The default listeners are http://127.0.0.1:5080 and http://[::1]:5080 for browsers, Studio and REST, and http://127.0.0.1:5081 and http://[::1]:5081 for gRPC. The gRPC listeners accept HTTP/2 only, because plain HTTP cannot negotiate HTTP/2 alongside HTTP/1.1; with HTTPS, both protocols share one listener. Indexes are stored below data/ in the host content root. Press Ctrl+C to stop the process. Set LeanCorpus:DataRoot in configuration, or pass an application argument, to select another data root. A relative path in the settings starts at the content root, not at the folder the host was started from.

For a trusted network only:

~~~
./devops server start -External
~~~

This binds http://0.0.0.0:5080 for browsers and REST and http://0.0.0.0:5081 for gRPC, keeps the IPv6 loopback listeners, and permits remote host headers. Authentication still applies, but traffic is plain HTTP, so use it only on a trusted network or behind a TLS-terminating proxy. Outside DevOps, the host refuses to start with a non-loopback plain HTTP listener unless `LeanCorpus:Security:AllowInsecureHttp=true` is set.

## Signing in

Every route except health and readiness needs a credential, on loopback too. On first start, with no users, the host logs a single-use setup link; open it to create the first Administrator, then use [Studio](06-studio.md) to add users and API keys. Applications send an API key as `Authorization: ApiKey <key>` on REST and as `authorization` metadata on gRPC.

Arguments after -- are passed to the reference application. For example:

~~~
./devops server start -- --LeanCorpus:DataRoot=/srv/leancorpus
~~~

The reference host reads `LeanCorpus:Listeners` and `LeanCorpus:GrpcListeners`, and the bounded `LeanCorpus:Maximum*` settings, from appsettings.json. Setting `--urls` or `Kestrel:Endpoints` replaces both listener sets, so configure gRPC there yourself: a plain HTTP endpoint for gRPC must use HTTP/2 only.

## Health and readiness

Liveness is GET /v1/health; readiness is GET /v1/ready. Both return the normal envelope and include request ID and API version headers.

Health reports healthy, degraded, unhealthy or draining. It includes each index's mode, visible and durable generations, pending operations, commit failures and installation state. A failed commit or installation that leaves the last committed reader usable is degraded. An unrecoverable rollback is unhealthy.

Readiness means that startup and the registry completed, the process is not stopping, and registered indexes still have usable committed runtimes. A degraded index remains ready because committed reads remain available, although writes may be unavailable. An unusable index or a draining/stopped process is not ready.

## Create an index

Create a logical index with PUT /v1/indices/{name}. The request schema is authoritative and the physical directory uses an opaque ID. The schemas and writes page contains the full example.

## Shutdown

Shutdown rejects new operations and waits for admitted requests before closing
physical indexes. If `ShutdownTimeout` expires, disposal throws a timeout and
retains the physical owners in the draining state. Finish or cancel the admitted
requests, then retry disposal. A timeout does not mean the index files are free
to rename or remove. Scans that are still open end with `scan_expired` once the
batch they are reading is finished, whether or not their callers closed them.

Search leases and committed snapshot leases must be disposed before their
physical runtime can close. Executing commit-timer callbacks are joined, and
remaining durability waiters fail when their coordinator closes. A failed close
is reported to the caller rather than treated as successful shutdown. Store
shutdown attempts every physical owner even when one close fails; repeated
callers observe the same close result, and a closed store rejects new owners.

See [physical index lifetimes](../articles/physical-index-lifetimes.md) for the
shared Core ownership contract.
