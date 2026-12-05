# Serial research lab runner

DevOps 1.1.0 adds a generic runner for trusted local .NET research workloads:

```sh
./devops lab validate src/devops/labs/integrated-qualification.playlist.json
./devops lab run src/devops/labs/integrated-qualification.playlist.json --dry-run
./devops lab run src/devops/labs/integrated-qualification.playlist.json
```

Use `--repo` to select a checkout. Validation and dry run resolve the entire ordered
plan without publication, workload execution or evidence writes. A real run publishes
each project/framework once, then executes one fresh process per expanded step.
Publication is outside measurement. The existing `benchmark workload` command and
its protocol remain supported. Use BenchmarkDotNet for ordinary microbenchmarks.

## Definitions and ordering

Playlists contain `schemaVersion: 1`, `name`, and `labs`, each with a `definition`
path relative to the playlist. Definitions contain `schemaVersion: 1`, `name`,
`workload`, `scenarios`, `profiles`, `repeatBlocks` and `sequence`. Optional
`sourceRevision` pins HEAD; optional `fixtures` declares immutable input files.
The examples under `src/devops/labs/` are executable definitions of this contract.

A workload selects a checkout-relative `.csproj`, `net10.0` or `net11.0`, and a
published DLL filename. Scenario parameters are overlaid by flat profile parameters;
a nested value is replaced as a whole. `repeatBlocks` repeats the whole sequence,
preserving A/A or interleaved control ordering. A repeated definition or label gets
its own numbered child directory. Fixtures are relative to the definition containing
them and are hashed. All inputs and the resolved plan are retained.

Unknown fields, duplicate JSON properties/IDs, unsupported versions/settings,
missing fixtures, escaping project/output paths or links, incorrect source pins,
non-finite numbers and unbounded plans are rejected. Limits are 100 labs,
100 scenarios/profiles per definition, 10,000 expanded children, 1–86,400 seconds
per child and seven days of total child timeout budget. This budget excludes
publication and preparation and is not an elapsed-time guarantee.

V1 accepts `System.GC.Server` and `System.GC.Concurrent` booleans and
`System.GC.DynamicAdaptationMode` integer 0/1. Workloads must attest requested
settings from actual runtime observations. Unsupported or unobservable settings
fail qualification rather than becoming presumed effective. Heap hard limits,
guarded stress, profile inheritance, arbitrary scripts/environment injection,
optional labs, retries, resume, scheduling and parallel execution are unsupported.
Inherited `CORECLR_`/`COR_` profiler controls are also removed.
The recovered GC catalogue and its old JSON examples must be flattened to this
contract; they cannot be passed directly to the runner.

## Runtime and isolation

Publication uses Release, framework-dependent, untrimmed, non-single-file,
non-AOT output. The runner records the absolute dotnet host, selects an installed
stable target runtime, and pins its exact version with `dotnet exec --fx-version`
and disabled roll forward. Each child uses a private runtimeconfig; the original
publication is never rewritten. Multiple-framework and development runtimeconfig
probing overrides are refused.

Inherited `DOTNET_`/`COMPlus_` runtime tuning is removed from the child only;
removed key names are recorded without values. Host-location, CLI-storage and
bundle-extraction variables are preserved. Inherited heap-hard-limit keys are
refused. This policy is intentionally conservative for repeatable experiments.

The runner holds the normal host-wide benchmark lease. Publication acquires its
usual shared checkout lease; the exclusive checkout lease is acquired afterwards
for measurement. Source/input/publication fingerprints are rechecked. These leases
coordinate cooperating DevOps processes; they cannot prevent unrelated activity.
Stop editing the checkout during a batch. Use a dedicated quiet research host for
comparisons. A trusted workload runs with ordinary user privileges; fresh processes
are not a security sandbox.

## Workload protocol and retained evidence

The workload receives two positional arguments, absolute `input.json` and
`results.json` paths. The shared source contract is `Labs/LabProtocol.cs` in the
DevOps project. It has no engine dependency or runtime plugin abstraction.

Input contains schema version, child identity, scenario/profile, source SHA,
resolved-plan hash, exact runtime version, parameters, requested runtime settings,
fixture hashes and a private absolute output directory. Output must include the
matching identity and SHA-256 of the exact input bytes, runtime version/process ID,
correctness checksum, effective configuration attestation and finite metrics.
Optional workload details are retained without domain-specific runner logic.

A zero exit code alone is insufficient. Missing, malformed, mismatched or unverified
terminal evidence invalidates a child. A workload may declare a `comparisonGroup`
for semantic checksums that must agree across fixed-work controls. Approximate
vector results use oracle-based recall instead of requiring identical candidates.

Evidence lives under `artifacts/lab/runs/<batch-guid>/`:

- `run.json`, `plan.resolved.json`, `host.json`, removed environment key names;
- batch-owned publication plus publish-run references and hashes;
- `runs/0001/` with input, private runtimeconfig, runner record, workload output
  and complete stdout/stderr;
- automatic `review/summary.json` and `review/SUMMARY.md`.

Execution, configuration and measurement states are separate. Failed/invalid
children retain their evidence and subsequent scheduled children continue; the
batch fails overall. Cancellation stops the sequence. Isolation/evidence failures
stop it immediately. A record left `running` by an abrupt host death means
interrupted/unknown, never success. There is no automatic resume. Default cleaning
preserves lab evidence and publications; explicit `clean all` follows the existing
active-run protection and can remove completed evidence. Export research evidence
before full cleaning.

## GC and vector consumers

`gc-qualification` and `gc-research` cover W00 empty controls, W02 read-only search,
W03 indexing and W10 mixed ingest/search/refresh. They reuse the sustained benchmark
engine operations with deterministic DataForge documents, explicit commits and
independently checked logical results. Warmup is outside measurement. Fixed-arrival
search samples start at their scheduled arrival, including delayed service; closed
loop remains available with arrival rate zero. Lab runs retain all operation
latencies and report sample counts, allocation/collection/pause counters, managed
heap/commit, RSS and working set separately. Resource budgets are observed bounds,
not OS-enforced cgroups. Cold cache and allocation-stack attribution require
separate controlled diagnostic evidence.

`vector-qualification` and `vector-research` cover synthetic uniform/clustered
Float32 exact retrieval and opt-in graph budgets. The independent scalar cosine
oracle uses logical ordinal tie-breaking and 1e-6 boundary tolerance. Oracle
preparation and index construction are outside retrieval timings. Raw request
latencies, recall, oracle identity, build/merge cost, reopen/merge validation and
available engine route counters are retained. New Int8/BBQ creation remains retired;
no production codec is enabled by this tooling. Frozen package-generated Float32/Int8
fixtures are exercised separately as small reader controls, followed by supported
codec migration and merge checks. Missing graph counters are labelled
unavailable. Allocation counters currently include warmup and correctness checks,
which their metric names explicitly state.

For real embeddings, use `distribution: "real"`, declared hashed `corpusFile` and
`queryFile` fixtures, and matching `documents`, `queries` and `dimension` parameters.
The format is little-endian Int32 row count, Int32 dimension, then contiguous finite
Float32 components. Record the original dataset revision, provenance, licence and
selection policy beside the campaign; a file hash alone does not describe a corpus.
Large data and research reports belong in notes or designated evidence storage.

The runner produces mechanical evidence, not significance tests, speed rankings or
release acceptance. Dirty/unpinned runs are exploratory. Review A/A variability,
matched completed work, runtime settings, cache/host conditions and vector quality
before comparing results. Full GC/vector experiments and scientific reports are deferred. The supplied
short playlists establish execution and correctness only.
