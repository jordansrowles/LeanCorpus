# Backup and restore

A LeanCorpus backup captures one complete committed generation, its referenced segment files, and a manifest containing file lengths and checksums. It does not copy whatever happens to be present in the directory at an arbitrary instant.

## Backup an offline or stable index

```csharp
using Rowles.LeanCorpus.Index.Backup;

var result = IndexBackup.Backup(
    indexDirectoryPath: "/srv/search/index",
    backupDirectoryPath: "/srv/backups/index-2026-07-26");

Console.WriteLine(
    $"Backed up generation {result.Manifest.CommitGeneration} " +
    $"with {result.CopiedFiles.Count} files.");
```

By default the latest readable commit is selected, commit statistics are included when present, and an existing backup directory is rejected.

```csharp
var options = new IndexBackupOptions
{
    CommitGeneration = 42,
    IncludeCommitStats = true,
    OverwriteBackupDirectory = false,
};
```

With `OverwriteBackupDirectory = true`, the previous backup stays usable until the new one is complete. The new files are written to a `.new.<id>.tmp` directory inside the backup directory and then moved into place, so there must be room for both backups. If the backup fails or is cancelled, the previous one is kept. If the process stops during the final move, the backup directory has no manifest: the previous files are then in `.retired.<id>.tmp`, and running the backup again replaces both.

Every index file is checked against its checksum before anything is copied. A damaged file stops the backup with an `InvalidDataException` that names it.

## Incremental backups

Pass the previous backup directory to reuse unchanged files. The new manifest records
the parent manifest checksum and marks inherited files without copying them again:

```csharp
var delta = IndexBackup.Backup(
    indexDirectoryPath: "/srv/search/index",
    backupDirectoryPath: "/srv/backups/index-2026-07-27",
    new IndexBackupOptions
    {
        PreviousBackupDirectoryPath = "/srv/backups/index-2026-07-26",
    });
```

Keep the full backup and every later delta available. Validate or restore the chain in
order so inherited files can be resolved:

```csharp
var chain = new[]
{
    "/srv/backups/index-2026-07-26",
    "/srv/backups/index-2026-07-27",
};

var manifest = IndexBackup.ValidateBackup(chain);
IndexBackup.Restore(chain, "/srv/search/index-restored");
```

An incremental backup refuses to overwrite a directory that holds an earlier backup of its
own chain, or one that might be, also when that backup is in a directory further inside. Use
another directory, or delete the old backup first if it is not needed.

Restoring one incremental directory by itself is rejected because it does not contain
the inherited files. Parent checksums, chain depth, file lengths, and CRCs are validated
before files are copied.

## Backup a live writer

Commit the changes to back up, then create a snapshot so merges and deletion policy
cannot remove its files while they are copied:

```csharp
writer.Commit();
var snapshot = writer.CreateSnapshot();
try
{
    var result = writer.BackupSnapshot(
        snapshot,
        "/srv/backups/index-generation-" + snapshot.CommitGeneration);
}
finally
{
    writer.ReleaseSnapshot(snapshot);
}
```

Snapshots retain near-real-time search visibility and do not implicitly commit.
`BackupSnapshot` and `CreateBackupManifest` reject a snapshot whose segment or
deletion state differs from its selected durable commit, including a snapshot
created before the first commit. If writes or a finished merge come between the commit and the snapshot,
commit again and capture a new snapshot before retrying the backup.

Keep the snapshot only for the copy window. A long-lived snapshot pins old segment files and can increase disk use.

```mermaid
sequenceDiagram
    participant App
    participant Writer as IndexWriter
    participant Files as Index directory
    participant Backup as Backup directory

    App->>Writer: CreateSnapshot()
    Writer-->>App: Commit generation and segments
    App->>Writer: BackupSnapshot(snapshot)
    Writer->>Files: Read selected commit files
    Writer->>Backup: Copy files
    Writer->>Backup: Write backup manifest
    Writer->>Backup: Validate lengths and checksums
    Writer-->>App: IndexBackupResult
    App->>Writer: ReleaseSnapshot(snapshot)
```

## Validate a backup

```csharp
var manifest = IndexBackup.ValidateBackup("/srv/backups/index-2026-07-26");
Console.WriteLine($"Generation {manifest.CommitGeneration} is complete.");
```

Validation checks the manifest, expected files, lengths, and checksums. It does not open the index; restore does that before it replaces anything. Run it after transport to another storage system, not only at creation time.

## Restore

Restore into an empty directory, then open or atomically switch your application to it:

```csharp
var restore = IndexBackup.Restore(
    "/srv/backups/index-2026-07-26",
    "/srv/search/index-restored",
    new IndexRestoreOptions
    {
        OverwriteTargetDirectory = false,
        ValidateAfterRestore = true,
        RestoreCommitStats = true,
    });

Console.WriteLine($"Restored {restore.RestoredFiles.Count} files.");
```

The restored copy is checked before it is moved into place. If the check finds an error, restore throws an `InvalidDataException` that describes it and leaves the target as it was. Set `ValidateAfterRestore = false` only to recover what is left of a damaged backup, into an empty directory.

Restore refuses to replace an index that a writer has open, and throws an `IOException`. Close searchers yourself: they are not detected. Restoring to a fresh sibling directory gives you a clear rollback path and avoids mixed generations.

With `OverwriteTargetDirectory = true`, restore stages the backup in a sibling `<target>.restore.<id>.tmp` directory, moves the existing target aside to `<target>.retired.<id>.tmp`, then moves the staged copy into place and persists the parent directory. If that move or the directory barrier fails, restore attempts to put the previous target back and persist the parent directory. If rollback also fails, the exception reports both failures and identifies the target and retired paths. Stop writers and verify both locations before retrying or deleting either copy. If the process stops between the two moves, there is no target directory: rename the `.retired.<id>.tmp` directory back to the target name before you start anything that would create a new index there. The retired copy is deleted after a successful swap; if that clean-up fails, the retired directory stays beside the target and can be removed by hand.

## Backup policy

Choose cadence from recovery-point requirements and indexing cost. Retain more than one independently validated generation, and keep at least one copy outside the index host. Test restore regularly.

A filesystem or volume snapshot is safe only when it preserves the committed files and manifest coherently. Application-level backup makes that commit selection explicit and portable.

## CLI

The `leancorpus` CLI also provides backup and restore commands. See [Index checker CLI](04-cli-checker.md) for syntax.

For corrupt live indexes, use [validation and recovery](03-validation-recovery.md). Recovery and backup solve different problems: recovery finds a usable local commit; backup protects against host, disk, or directory loss.
