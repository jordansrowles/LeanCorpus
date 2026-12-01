# Store and commit diagnostics

A commit is several distinct pieces of work: flushing segments, packing compound files, flushing
data files to storage, writing and publishing the commit marker, and the directory barriers around
it. LeanCorpus reports each piece separately, so you can explain a slow or failed commit from
evidence rather than from its total time.

## Last commit

`IndexWriter.LastCommitDiagnostics` describes the writer's most recent `Commit`, `PrepareCommit`,
compaction or forced merge. It is `null` until the first one.

```csharp
using Rowles.LeanCorpus.Diagnostics;

writer.Commit();
var last = writer.LastCommitDiagnostics!;

Console.WriteLine($"{last.Operation} generation {last.Generation}: {last.Duration.TotalMilliseconds:F1} ms");
foreach (var phase in last.Phases)
{
    if (phase.Status == CommitPhaseStatus.Completed)
        Console.WriteLine($"  {phase.Phase,-40} {phase.Duration.TotalMilliseconds,8:F2} ms");
}

var durability = last.Durability;
Console.WriteLine($"  candidates: {durability.CandidateFiles} files, {durability.CandidateBytes} bytes");
Console.WriteLine($"  persisted:  {durability.PersistenceRequests} requests in {durability.PersistenceElapsed.TotalMilliseconds:F1} ms");
Console.WriteLine($"  directory:  {last.PrePublicationDirectoryPersistence} / {last.PostPublicationDirectoryPersistence}");
```

### Phases

Every phase appears once, in protocol order:

| Phase | Work |
|---|---|
| `Flush` | Waiting for and completing segment flushes, including compound packing they perform. |
| `ApplyDeletes` | Applying queued deletions to committed segments. |
| `Merge` | Merging segments, for compaction and forced merges. |
| `MetadataPreparation` | Writing commit statistics and serialising the commit marker. |
| `DurabilitySelection` | Selecting the dirty data files the commit must persist. |
| `DataFilePersistence` | Flushing the selected data files to storage. |
| `PrePublicationDirectoryPersistence` | The directory barrier before the marker is written. |
| `MarkerWrite` | Writing the temporary commit marker. |
| `MarkerPersistence` | Flushing the temporary marker to storage. |
| `Publication` | Renaming the marker into place. For `PrepareCommit` this is the pending marker, which readers cannot see yet. |
| `PostPublicationDirectoryPersistence` | The directory barrier after the marker is published. |
| `Cleanup` | Applying the deletion policy, removing obsolete files and scheduling merges. |

A phase the operation does not perform, such as `DataFilePersistence` with `DurableCommits = false`,
is `NotApplicable`, not a zero. When an operation fails, the phase that failed is `Failed`,
`FailedPhase` names it, the phases it completed keep their timings, and the phases it would still
have performed are `NotReached`.

### Durability fan-out

`Durability` keeps the files a durable commit *selected* apart from the persistence *requests* it
made, and counts files and bytes separately. The number of objects flushed matters independently of
the bytes, especially on Windows, where each file flush has a fixed cost. Compound files reduce the
object count without reducing the bytes.

`MissingFiles` counts selected files that had been removed before they were flushed, for example by
failed merge cleanup. They are discarded rather than failing the commit.

### Directory barriers

`PrePublicationDirectoryPersistence` and `PostPublicationDirectoryPersistence` report what the
platform did. `Unsupported` means the volume rejected directory persistence; LeanCorpus remembers
that per volume and later barriers report `SkippedUnsupported` instead of repeating the call.

### Compound packing

`CompoundPackingDuringOperation` is the packing completed while the operation ran, including the
flushes it performed. `CompoundPackingBeforeOperation` is the packing that background flushes and
merges completed since the previous operation: its cost was paid outside this commit's duration.
Compare the packing time with `DataFilePersistence` to see whether fewer files paid for the packing.

### Reopen durability baseline

The first time a process opens an existing index with `DurableCommits = true`, it cannot know that
the inherited segment files were flushed by the process that wrote them. It registers them once, and
the next durable commit flushes them. `DurabilityBaseline` reports the generation opened, whether a
baseline was required, how many inherited files it registered, and `ConsumedByOperation` on the
commit that flushed them. That first commit is expected to be slower than the next.

### What durable means here

A successful durable commit means LeanCorpus's durable commit path completed: the selected files and
the marker were flushed and the directory barriers ran or were reported unsupported. Whether the
data survives a physical power loss also depends on the storage stack beneath the filesystem.

## Store snapshot

`MMapDirectory.CaptureDiagnostics` and `IndexWriter.CaptureStoreDiagnostics` capture what the Store
holds right now. Use them when a process keeps files open longer than expected, deletes stay pending,
or memory-mapped bytes grow.

```csharp
var snapshot = writer.CaptureStoreDiagnostics(new StoreSnapshotOptions { IncludeFiles = true });
Console.WriteLine(snapshot.Format());
```

```text
Directory: MMapDirectory
Open inputs: 3
Active mappings: 3 (1843200 bytes)
Shared slices: 14
File leases: 17
Pending deletes: 1
Directory persistence: Supported
Last commit:
  operation: Commit, generation 184, durable: True
  ...
Files:
  seg_12.cfs: mappings 1, shared slices 14, leases 15, operations 14
  seg_9.cfs: mappings 0, shared slices 0, leases 1, operations 0, delete pending
```

The snapshot counts inputs opened through that directory instance, their physical mappings, shared
slices such as compound members, file leases from every reader of the directory, and deletes waiting
for their last lease. `IncludeFiles` lists each physical file, grouping a compound container's member
slices under its one mapping. File names appear only with `IncludeFiles` and the directory path only
with `IncludePaths`.

`DirectoryPersistence` reports what this process has observed when persisting the directory
(`Unknown` until the first durable barrier), without probing.

Capturing copies Store state under each lock with field reads only and does no filesystem work, so it
is safe on a busy index. It is not transactional: counts from different parts can disagree slightly
while other threads open and close inputs.

## Store trace

Set `IndexWriterConfig.StoreTraceLevel` to keep a bounded trace of what the Store did:

| Level | Keeps |
|---|---|
| `Summary` (default) | The last commit's diagnostics only. Adds no work to flushes, packs or merges. |
| `Checkpoints` | A 512-entry ring of Store checkpoints from commits, flushes, compound packs and merges. |
| `Verbose` | The checkpoint ring plus one event per data file a durable commit persists, with its name, size and time. |

The checkpoints are `SegmentFilesComplete`, `CompoundTemporaryClosed`, `CompoundPublished`,
`CompoundLooseMembersDeleted`, `DurabilityCandidatesSelected`, `DataFilesPersisted`,
`CommitMarkerTemporaryWritten`, `CommitMarkerTemporaryPersisted`, `BeforeCommitPublication`,
`AfterCommitPublication`, `AfterPublicationDirectoryPersist` and `CommitReturned`. When the ring is
full the oldest events are dropped and `DroppedTraceEvents` counts them.

## Metrics

These commit instruments are published on the `Rowles.LeanCorpus` meter. Tag values come from fixed
lists; paths, file names, segment IDs and generations are never tags. The
[instrument inventory](08-instrument-inventory.md) lists every instrument, including the Store's
input, mapping, lease, deletion, output and retry instruments, with its recording point and cost.
The [activity inventory](09-activity-inventory.md) does the same for spans, and says which signals
are operational and which are for investigation.

| Instrument | Kind | Unit | Tags |
|---|---|---|---|
| `leancorpus.index.commit.phase.duration` | Histogram | ms | `phase`, `durable` |
| `leancorpus.index.commit.operations` | Counter | `{operation}` | `operation`, `result` |
| `leancorpus.store.durability.candidate_files` | Counter | `{file}` | |
| `leancorpus.store.durability.candidate_bytes` | Counter | By | |
| `leancorpus.store.persistence.requests` | Counter | `{request}` | `target`, `result` |
| `leancorpus.store.persistence.duration` | Histogram | ms | `target`, `result` |
| `leancorpus.store.durability.baselines` | Counter | `{baseline}` | |
| `leancorpus.store.durability.baseline_files` | Counter | `{file}` | |
| `leancorpus.store.compound.packs` | Counter | `{pack}` | `origin` |
| `leancorpus.store.compound.members` | Counter | `{file}` | `origin` |
| `leancorpus.store.compound.input_bytes` | Counter | By | `origin` |
| `leancorpus.store.compound.output_bytes` | Counter | By | `origin` |
| `leancorpus.store.compound.pack.duration` | Histogram | ms | `origin` |

Tag values:

- `phase`: the phase names above in snake case, for example `data_file_persistence`.
- `operation`: `commit`, `prepare_commit`, `publish_prepared_commit`, `compact`, `force_merge`.
- `result`: `success` or `failure`; directory requests can also be `unsupported` or
  `skipped_unsupported`.
- `target`: `file` or `directory`. Every physical flush is counted, including temporary commit
  markers and backups, not only commit data files.
- `origin`: `flush`, `merge` or `migration`.

Derive shares such as "share of commit time spent persisting files" from the phase histogram;
LeanCorpus does not classify commits itself.

## Benchmark evidence

Store results depend on the machine as much as on the code, so DevOps benchmark runs record where
they ran. Every run under `artifacts/benchmark/runs/<run-id>/` has an `environment.json`:

| Section | Contents |
|---|---|
| `source` | Commit, branch and whether the working tree was clean |
| `runtime` | Benchmark target framework, selected SDK, runtime identifier, and the DevOps host's own runtime |
| `operatingSystem`, `hardware` | OS, architectures, logical processors, CPU model, memory, host fingerprint |
| `storage` | Filesystem, volume, size and free space where the benchmark data lives |
| `virtualisation` | `virtual`, `bare-metal` or `unknown`, the hypervisor and firmware vendor |
| `runner` | `local` or `github-actions`, with the runner image where known |

Anything that cannot be determined is written as `unknown`. `environmentInstanceId` identifies one
machine allocation and `launchId` one run, so an analysis can treat repeated launches on the same
machine as related rather than independent. Set `LEANCORPUS_ENVIRONMENT_INSTANCE_ID` to name the
allocation yourself, for example on a hosted runner.

`./devops benchmark --suite storage` runs the Store benchmarks together: memory-mapped I/O, compound
reads, flush, merge, the commit durability matrix and reader lifecycle. The commit matrix covers
fresh, repeated and reopened indexes, and writes one Store evidence record per iteration to
`core/<n>/store-evidence/*.ndjson`: the commits' diagnostics as above, a lifecycle label
(`fresh`, `reopened-first`, `reopened-steady` or `reopened`) and filesystem counter deltas. A
malformed record fails the run.

`./devops benchmark --suite store-telemetry` measures what this telemetry itself costs: each
recording point with no listener, with a metrics listener and with detailed measurement.

## See also

- [OpenTelemetry](04-opentelemetry.md)
- [Metrics](01-metrics.md)
