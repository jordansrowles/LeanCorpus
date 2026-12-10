# Managed DevOps 1.1.0 lab runner: delivery contract

Issue: [#129](https://github.com/jordansrowles/LeanCorpus/issues/129).

This delivery adds the generic lab runner, GC/vector workload adapters and small
repeatable qualification playlists. Full GC tuning and vector research campaigns
are deferred by the owner on 5 December 2026. Those campaigns and their scientific
reports are follow-on work, rather than conditions for merging this tooling PR.
No performance improvement or research conclusion is claimed by this delivery.

See [the lab runner guide](../lab-runner.md) for the implemented file formats,
command examples, runtime policy, limits and evidence layout.

## Implementation boundary

- Add `lab validate <playlist>` and `lab run <playlist> [--dry-run]` to the existing
  managed host. Preserve the recursive `--repo` option and stale-host protection.
- Reuse process execution, publication, SDK selection, repository provenance,
  host/repository leases, atomic writes and the canonical `run.json` envelope.
- Keep the orchestration generic: strict versioned JSON, flat profiles, an explicit
  bounded serial sequence, one publication per project/framework and a fresh
  process for every measurement. No GC/vector branching belongs in DevOps.
- Use a source-linked JSON envelope without a new package or plugin system.
  Workloads own correctness, runtime attestation and domain-specific observations.
- Reuse sustained benchmark engine operations for GC workloads. Preserve the
  existing benchmark CLI and protocol defaults; added controls are opt-in.
- Keep Core/Rowles.Text APIs, package versions and persisted formats unchanged.
  DevOps alone moves to 1.1.0. New Int8/BBQ writes remain retired.

## Merge acceptance

| Area | Required evidence |
| --- | --- |
| Planning | Unknown fields/versions, duplicate IDs/properties, invalid paths, missing fixtures, mismatched source pins and excessive budgets fail before execution. Validation/dry run perform no workload preparation or evidence writes. |
| Runtime | Exact runtime selection, private runtimeconfig, scoped removal of inherited conflicting variables and observed effective stock-GC settings. Shared publication stays unchanged. |
| Isolation | Serial children, host-wide benchmark exclusion, publication before exclusive checkout leasing, process-tree timeout/cancellation and no successor after uncertain termination. |
| Failures | Failed exits, zero exit without evidence, malformed/mismatched results, timeout, cancellation and preparation failure remain failures and retain earlier evidence. Not-run children remain visible. |
| Evidence | Source/input/publication hashes, preparation references, child logs/records and mechanical JSON/Markdown summaries. An abruptly orphaned running record is unknown/interrupted, never success. |
| Consumers | Completed short playlists covering W00 controls, actual indexing/search/mixed engine work, independent scalar vector ground truth, exact/graph retrieval and supported historical Float32/Int8 reads. Reopen and merge checks belong to the workload. |
| Compatibility | Current-tree managed bootstrap/regressions, .NET 10/.NET 11 workload smoke, Windows managed-host/process qualification and canonical documentation checks. Default cleaning preserves lab evidence/publications; explicit full cleaning keeps existing active-run protection. |
| Review | DevOps version/changelog/help/docs aligned, source diff checked and full experiments explicitly recorded as deferred. |

The short playlists establish execution and correctness. They do not establish
stable throughput, latency percentiles, statistical significance, tuning advice,
graph release qualification or a cross-platform performance comparison. Small
historical Int8 controls cannot establish large-corpus quantisation performance.

## Deferred research

The supplied longer research playlists are starting definitions, not completed
experiments. Before using them for conclusions, pin a clean source revision and
inputs, select a quiet host, declare resource/cache/warmup policies, run A/A
controls, retain raw observations and establish matched completed work.

The later GC programme includes allocation attribution, stock-GC screening,
fixed-work and service-arrival comparisons, storage interaction and confirmation
of candidate settings. Exact allocation stacks and controlled cold-cache
experiments need their own diagnostic evidence and host prerequisites.

The later vector programme includes independently qualified real-embedding
corpora/oracles, controlled representation and graph-budget comparisons,
reranking/persistence analysis and repeated quality/cost confirmation. Only
supported readable/creatable formats may be used; a research harness does not
authorise a retired production writer.

Large retained data and scientific reports belong in designated research storage,
not the engine source tree. Automated statistics, generic tracing/cgroup
orchestration, retries/resume, arbitrary scripts/environment injection, remote
workers, parallel execution and scheduling remain outside this delivery.
