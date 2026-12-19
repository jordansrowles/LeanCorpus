# Benchmarking changes

LeanCorpus benchmarks answer two different questions: whether a focused operation became faster, and whether an end-to-end workload improved without changing its work. Keep those questions separate.

## Find the existing suite

List benchmark suites through the repository entry point:

```powershell
./devops benchmark --list
```

Add a case to the nearest existing suite when the setup, corpus, and measured operation are genuinely shared. Create a new suite when reusing setup would hide materially different work.

## Define equivalent work

Before comparing results, record:

- corpus and document count;
- indexed fields and options such as positions, DocValues, vectors, and stored fields;
- segment count and merge state;
- commit and durability behaviour;
- directory implementation;
- query, result count, and documents processed per invocation;
- runtime, architecture, and relevant hardware features.

Per-operation allocation is only comparable when each operation performs the same work. Resident memory, memory-mapped pages, managed allocation, and index size are separate measurements.

## Fuzzy cache working sets

The `fuzzy-cache` suite includes the existing cache-effect rows and
`FuzzyCacheWorkingSetBenchmarks` for 1, 127, 128, 129 and 256 distinct no-hit queries.
Each query is checked against every indexed body term using UTF-8 byte edit distance.
The cache capacity and generation reset policy are unchanged.

- **Cold first pass:** one pass of N searches with a fresh searcher per iteration.
  Searcher opening and dictionary loading happen outside timing; the expansion cache starts empty.
- **Primed replay:** one pass of N searches after a complete priming pass.
- **Repeated churn:** three consecutive passes, or 3N searches, after priming.

Time and allocation values are per batch. Divide by N or 3N for a per-search value.
Preflight logs report cache hits and misses per segment dictionary lookup, the reader
count, entries retained at each pass end, zero expansions and zero logical hits.
These counters are collected outside the measured methods. The preflight also checks
that hits reuse the cached empty result. A sequential working set above 128 cannot
remain warm: its replay and churn rows report actual misses rather than assuming hits.
The single-invocation cold rows can produce BenchmarkDotNet's minimum-iteration-time
warning for small sets; those rows describe cache state and do not establish small timing differences.

## Runtime configuration and failures

The managed host runs every benchmark child with `DOTNET_TieredPGO=1` and records the setting in the run manifest and in report rows. Runs from before this setting was recorded did not capture it, so compare them with care.

A campaign continues after a benchmark child fails, so a failed project no longer prevents later projects, such as Rowles.Text, from running. The overall result stays `Failed`. Only a build failure, a timeout or cancellation stops the campaign at once.

## Short sustained workload checks

The managed benchmark command can run a bounded correctness smoke for `ingest-throughput`, `search-readonly` or `ingest-search-refresh`. Use `--dry` to inspect the selected engines and resource limits without building or running the worker:

```bash
./devops benchmark workload ingest-search-refresh --engine both --doc-count 128 \
  --search-operations 128 --concurrency 2 --queue-capacity 16 \
  --refresh-every 16 --duration-seconds 10 --memory-mib 512 --dry
```

Remove `--dry` to execute the internal worker. The run stores versioned input and terminal JSON, child logs, source and host identity, input/output hashes, logical IDs, operation samples and counters under `artifacts/benchmark/runs/`. Two-engine runs record whether completed logical work matched. Every sustained-worker result remains unqualified and cannot supply a performance ratio; controlled, repeated host qualification is a separate step.

## Comparing releases

Use `./devops benchmark release` to compare published packages. To add a release, add its version to `release-matrix.json`, move `latestMinor` if it replaces a patch release, build the harness once with `-p:LeanCorpusVersion=<version>` and commit the new lock file. Set `NUGET_PACKAGES` to an empty directory for that build, so a locally packed copy in your cache cannot be locked instead of the published package. Do not change a scenario between versions: results are comparable only when the harness commit, corpus, queries and host are the same. If a package cannot finish a scenario because of its own defect, add it to `knownFailures` for that version with the reason and the release that fixed it. See [ADR064](../articles/ADRs/ADR064-release-benchmark-matrix.md).

## BenchmarkDotNet shape

Keep global setup outside the measured method. Consume returned values so work cannot be removed. Parameterise meaningful dimensions, but avoid a Cartesian product that makes the suite impractical.

Use a dry run while developing:

```powershell
./devops benchmark --suite <suite> --strat fast
```

Run the repository's normal strategy for evidence intended to support a performance claim.

## Select bounded semantic cases

`--list` includes the configured profiles, case families, engines and workloads. When a profile, case family, engine or workload is selected, the managed planner intersects it with the suite, area, group and any BenchmarkDotNet method filter, then fails when no manifest case remains. The budget counts the selected BenchmarkDotNet parameter combinations, defaults to 16 cases and accepts a `--max-cases` budget up to 64.

```powershell
./devops benchmark --suite all --profile leancorpus-search-v1 `
  --case collapse-complete-leancorpus,collapse-complete-lucenenet `
  --engine leancorpus,lucenenet --workload collapse-top-score-count-v1 `
  --area Search --group collapse-top-score-25-20k --max-cases 2 --dry
```

The semantic manifest is an extension to the existing suite catalogue. Existing suite IDs and aliases still work, and unselected BenchmarkDotNet arguments remain pass-through. A typed case selection converts a matching method filter into exact class/method invocations, applies the registered parameter values in each benchmark host, and shows the parameter map in `--dry` output. A requested `--doccount` must be among the selected family's registered values; otherwise planning fails before a benchmark runs. Core selections include explicit registered cases when needed.

## Manual GitHub Actions runs

Open the **Benchmark** workflow (`.github/workflows/benchmark.yml`) in GitHub Actions
and select **Run workflow**. Choose the framework and hosted runner OS. The
workflow validates the managed case catalogue, prints four fixed two-case
plans, builds the Core benchmark project, runs one fast smoke case, then runs
the collapse, facet and MoreLikeThis shards sequentially with the
`quick-compare` budget. **plan_only** stops after selection validation and
planning. Exhaustive and stress strategies are not offered by this workflow.

Each shard has its own run report, case counts and raw BenchmarkDotNet output.
The collector writes `collected-run-reports.json` and a
`qualification-summary.json`; the summary withholds comparative values unless
the comparator qualifies every selected pair. These bounded CI runs do not
replace controlled-machine performance qualification.

## Correctness before speed

The `compression` suite uses the first 128, 4,096 or 65,536 UTF-8 bytes from the
DataForge `rowles-text-multilingual` v1 English corpus (seed 42, 1,024 records).
Setup verifies an exact encode/decode round trip for the selected codec before
timing one codec call. `OriginalBytes`, `CompressedBytes` and `CompressionRatio`
accompany throughput; the ratio is input bytes divided by encoded bytes.
`correctness/compression-<policy>-<bytes>.json` retains those counts, payload
and decoded hashes, selection rule and DataForge identity within the child run.
These directional codec cases do not qualify a competitive timing comparison.


Add or identify a focused correctness test for the path before optimising it. Search optimisation requires matching document IDs, ordering, total hits, and scores where the public contract promises score equivalence.

The Core `geo` suite compares Geo distance and bounding-box filters against Lucene.NET using the same deterministic synthetic coordinates and stored fixture IDs. It converts LeanCorpus metres to Lucene.NET kilometres with the same 6,371 km Earth radius, sets Lucene.NET's prefix-tree distance error percentage to zero, checks total hits and ordered IDs in global setup, and prepares both query forms before timing. The check warms each index, and BenchmarkDotNet warm-up continues that state, so these results describe warm-query performance only. Distance and bounding-box methods use separate baselines. The implementations use different index algorithms, so treat each operation as a focused comparison rather than a general product ranking. Run it with `./devops benchmark --suite geo --strat fast` for a development smoke; use the default strategy and controlled host for performance evidence.

The Geo comparison covers point-distance and point-bounding-box queries only. Geo nearest benchmarks compare LeanCorpus's exhaustive and best-first execution strategies, while the Geo aggregation and shape metadata benchmarks measure separate LeanCorpus operations. Those workloads do not share a Lucene.NET comparator in this suite: using the point geohash index as a stand-in for shape topology, aggregation results, or spatial metadata would compare different work.

The fuzzy `nohit-edit2` case uses a unique miss term on every measured invocation. LeanCorpus caches empty fuzzy expansions, so reusing one no-hit term would make later calls warm on one side while Lucene.NET continues doing the expansion work. Global setup checks that the scenario returns zero hits in both engines before timing.

For approximate vector search, report recall as well as latency. For cache work, include cold and warm cases. For indexing, include index size and merge or commit effects when they change.

### Vector recall quality

The deterministic `leancorpus-vector` DataForge profile supports uniform, clustered, dense-neighbourhood, near-duplicate, quantisation-friendly, quantisation-hostile and anisotropic vectors. Anisotropic vectors scale component `i` by `1 / sqrt(i + 1)` for both indexed records and queries; this distribution leaves existing version 1 uniform datasets unchanged. Record and held-out query seeds are independent, and query seed and query count are part of benchmark dataset identity.

New Int8 and BBQ benchmark routes, and the original `.hnsw` graph routes,
remain retired after their frozen quality gates failed: HNSW traversal, Int8
source fidelity and merge stability, and BBQ retrieval. Historical frozen rows
remain in the external closeout evidence and must not be reclassified as
passing. The opt-in Float32 vector graph (`.vgr`) is measured by the separate
reference-parity qualification contract in
[ADR052](../articles/ADRs/ADR052-float32-vector-graph.md), not by a repository
benchmark route; until that contract has been run and published, the graph is
implemented and tested but not release-qualified. The exact Float32 reference
remains useful for query correctness and future research; this closeout makes
no vector latency or throughput claim.

The exact Float32 reference uses the independent score and ranking contract:
score error must not exceed `1e-5`, every neighbour strictly above the Kth
score by more than `1e-6` must be returned, and remaining results must belong
to the boundary tie group. The pinned BVAL negative control is unchanged.

## Interpret results

BenchmarkDotNet warnings are evidence, not decoration. Report denied process priority, unstable clocks, multimodal distributions, outliers, and short runs. Cross-machine or cross-runtime comparisons are directional unless the environment and workload are controlled.

A regression threshold should be larger than the observed run-to-run noise. Prefer repeated baseline and candidate measurements, and retain the raw artefacts used to reach a conclusion.

## Documentation output

Generated benchmark reports are not hand-edited. Update benchmark source or report-generation inputs, then use the repository tooling to regenerate the site artefacts when required.

The user-facing [benchmarking guide](../tips/03-benchmarking.md) covers running and reading the published suites.
