# Validation and recovery

## Validate an index

`IndexValidator.Check` checks the latest commit without modifying files:

```csharp
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;

using var dir = new MMapDirectory("./index");
IndexCheckResult result = IndexValidator.Check(dir);

if (!result.IsHealthy)
{
    foreach (var issue in result.DetailedIssues)
        Console.Error.WriteLine($"{issue.Severity} {issue.Code} {issue.SegmentId} {issue.FileName} {issue.Message}");
}

Console.WriteLine($"Commit generation: {result.CommitGeneration}");
Console.WriteLine($"Segments checked: {result.SegmentsChecked}");
Console.WriteLine($"Documents checked: {result.DocumentsChecked}");
```

## Shallow validation

The default check is catalogue-driven. It verifies the newest readable `segments_N` commit, logical loose and compound members, canonical or declared legacy framing, format identity and version support, exact body bounds, segment metadata, required files and relevant cross-file descriptors. It does not scan every large body checksum.

## Deep validation

```csharp
var result = IndexValidator.Check(dir, new IndexCheckOptions
{
    VerifyDocValues = true,
    VerifyStoredFields = true
});
```

| Option | Checks |
|---|---|
| `Deep` | Enables every deep check |
| `VerifyPostings` | Reads postings, validates document IDs |
| `VerifyStoredFields` | Reads stored fields for every document |
| `VerifyDocValues` | Reads numeric, sorted, sorted-set, sorted-numeric, and binary DocValues |
| `VerifyVectors` | Opens vector files, checks count and dimensions |
| `VerifyHnsw` | Reads HNSW graph files through the vector reader source |
| `VerifyLiveDocs` | Has no extra effect: every check reads live-doc files and compares their counts |

Set `IncludeOrphans = true` to list index files that no readable commit uses, as `Info` issues with code `LLIDX055`. They do not make the index unhealthy. Files kept for older commits are not listed. While a writer is open, its uncommitted files are.

`Deep` also reads all of the norms, numeric range, spatial and shape files, which have no option of their own. They are reported as `LLIDX056`, `LLIDX057` and `LLIDX058`. The file that marks the parents of document blocks is read as well, and reported as `LLIDX050`. `VerifyPostings` checks that the term dictionary holds every term it records.

Deep validation also streams canonical bodies through their declared checksum algorithm. It reports a structured frame or checksum issue without materialising random-access files.

## Issue fields

Each `IndexCheckIssue` has:

| Field | Meaning |
|---|---|
| `Severity` | `Info`, `Warning`, or `Error` |
| `Code` | Stable `LLIDX###` issue code |
| `Message` | Human-readable detail |
| `FileName` | Related file name |
| `SegmentId` | Related segment ID |
| `IsRepairable` | Whether future repair tooling could fix it |
| `SuggestedActions` | Repair or recovery actions to consider |

`IsHealthy` is true when no issue has `Error` severity.

## Crash recovery

```csharp
var commit = IndexRecovery.RecoverLatestCommit("./index", cleanupOrphans: true);
if (commit is null)
    Console.WriteLine("No valid commit; index is empty or unrecoverable.");
```

Finds the newest valid commit, falling back to older generations. Cleans up orphaned segment files and stale temp files, unless a writer has the index open: its unpublished files look like orphans. `IndexWriter` runs recovery on open; `SearcherManager` calls it with `cleanupOrphans: false`.

Recovery records why it rejects each commit:

| Reason | Meaning | Recovery |
|---|---|---|
| `missing_file` | A referenced file does not exist | Falls back to an older commit |
| `invalid_data` | A file is invalid, truncated or unsupported | Falls back to an older commit |
| `access_denied` | The process was denied access to a file | A searcher falls back to an older commit. A writer, or recovery with `cleanupOrphans: true`, stops and throws `IOException` |
| `io_error` | Any other input or output failure | As for `access_denied` |
| `mapping_failed` | A file opened but could not be memory-mapped, for example because memory or address space is exhausted | Stops and throws `IOException`; no commit is selected and no files change |

A mapping failure says nothing about whether the data is valid, so recovery does not fall back or delete newer segments. Release other searchers or free memory, then retry. A writer also stops when a file could not be read, because its next commit would replace a newer one that may be intact. Make the file readable, then open the writer again. When every commit is rejected for another reason, recovery throws `InvalidDataException`; its message lists each commit's reason and file.

Each rejection is also reported as an `index.recovery.commit_rejected` event on the `leancorpus.index.recovery` activity and counted by `leancorpus.index.recovery.commit_rejections`. See [OpenTelemetry](../observability/04-opentelemetry.md).

## Checking file contents

Opening an index to search checks the structure of every file: its header, footer and lengths. Files up to 64 KB are read in full. The contents of larger files are checked in the background, so opening time does not grow with the size of the index. Opening an `IndexWriter` always checks everything first.

```csharp
var searchers = new SearcherManager(directory, new SearcherManagerConfig
{
    SearcherConfig =
    {
        FileDamaged = file => logger.LogError("{File} is damaged: {Reason}", file.FileName, file.Reason),
    },
});
```

Each file is read once while the directory stays open, however many searchers use it. Files that a writer in the same process produced are not read again.

Damage outside a file's own checksum is found when the index opens. Each commit records a checksum of every segment's `.seg` file, and that file records the format version of the segment's other files. Indexes written before 4.3.0 gain the checksums at their next commit, and the versions when a merge or a migration rewrites the segment.

By default searches continue after damage is found, because a damaged byte usually affects few documents, but results from that segment may be wrong. Restore a [backup](08-backup-and-restore.md), or index the documents again. To stop using the segment at once, set `DamagedFilePolicy` to `FailSearches`. To check everything before the first search, and fall back to an older commit when a file is damaged, set `FileCheckMode` to `OnOpen`.

Damage is also reported as an `index.file_damaged` event on the `leancorpus.index.file_check` activity.

## Format inventory

```csharp
using Rowles.LeanCorpus.Index.Format;

var inventory = IndexFormatInspector.Inspect(dir);
foreach (var segment in inventory.Segments)
{
    Console.WriteLine(segment.SegmentId);
    foreach (var file in segment.Files)
        Console.WriteLine(
            $"  {file.FileName}: {file.FormatId}, frame={file.FrameVersion}, " +
            $"format={file.FormatVersion}, checksum={file.ChecksumStatus}, " +
            $"location={file.PhysicalLocation}");
}
```

Reports stable format and family IDs, frame kind/version, body-format version, current status, checksum algorithm/status, logical member name, physical loose/compound location, sidecars and orphan files. Future, unknown, mismatched and corrupt formats are reported in `inventory.Issues` rather than guessed.

## Compatibility and migration

```csharp
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Index.Migration;

var compatibility = IndexCompatibility.Check(dir, new IndexCompatibilityOptions
{
    DeepValidation = true,
    AllowSupportedOlderFormats = true
});

if (compatibility.CanMigrate)
{
    var plan = IndexCodecMigrator.Plan(dir);
    foreach (var action in plan.Actions)
        Console.WriteLine(action.Description);
}
```

Compatibility statuses: `Compatible`, `MigrationRecommended`, `MigrationRequired`, `ReadOnlyRetired`, `UnsupportedFutureFormat`, `UnknownFormat`, `Corrupt`, `Empty`. `ReadOnlyRetired` means the index is readable but a retired representation, such as committed BBQ, blocks mutation and migration. Historical Int8 is not covered by this status: current v3/tag-1 indexes can remain `Compatible` and `CanWrite` because permitted rewrites and merges emit Float32 rather than new Int8. Older Int8 bodies have an approved structural migration to v3/tag 1 when the required presence proof is available. The result also exposes `CanRead`, `CanWrite`, `CanValidate`, `CanMigrate`, `MustReject`, and `RequiresMigration`.

`IndexCodecMigrator.Migrate` copies the index to a staging directory, rewrites older codec files, deep-validates the staged index, publishes the files back, and records `migration_state.json` markers:

```csharp
var result = IndexCodecMigrator.Migrate(dir, new IndexCodecMigrationOptions
{
    DryRun = false,
    StagingDirectory = "./index.migration"
});
```

The staging directory must not exist yet. The migrator refuses one that does without changing anything, and later removes only a directory that it created itself. A directory that a version before 4.3 left at a path you chose is kept, so delete it yourself.

## Commit CRC

New commit files include a CRC32 trailer. Recovery validates it before loading the JSON body. A mismatch falls back to an older valid generation.

## See also

- [Index checker CLI](04-cli-checker.md)
- [Migrating indexes to 3.0](11-codec-migration-3-0.md)
- <xref:Rowles.LeanCorpus.Index.IndexValidator>
- <xref:Rowles.LeanCorpus.Index.IndexRecovery>
- <xref:Rowles.LeanCorpus.Index.Format.IndexFormatInspector>
- <xref:Rowles.LeanCorpus.Index.Compatibility.IndexCompatibility>
- <xref:Rowles.LeanCorpus.Index.Migration.IndexCodecMigrator>
