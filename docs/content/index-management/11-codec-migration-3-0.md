# Migrating indexes to 3.0

LeanCorpus 3.0 introduces a canonical self-identifying frame with checksums for current binary codec files. Supported indexes from 2.0 onwards remain readable, and the migration tooling can rewrite supported formats without a full reindex.

## Before upgrading

1. Stop every process that can write the index.
2. Create and verify a backup of the current commit.
3. Keep the old application binaries with that backup if rollback may be needed.
4. Run the 3.0 inspector and compatibility check before migration.

Older LeanCorpus releases do not understand files written with the 3.0 frame. A migrated or newly written 3.0 index must not be opened by a 2.x process.

## Inspect and check compatibility

```powershell
leancorpus-cli.exe inspect .\index
leancorpus-cli.exe compat .\index --deep
```

`Compatible` means every persistent file is current. `MigrationRecommended` means the index is readable but at least one supported file uses an older version or frame. `MigrationRequired` means the configured write policy will not open it until migration. Future, unknown or corrupt formats are rejected rather than guessed.

Compound segments are reported as logical members, including their physical `.cfs` location.

## Review a dry-run

Dry-run is the default and does not modify the index:

```powershell
leancorpus-cli.exe migrate .\index --dry-run --json --output .\migration-plan.json
```

Review every action. The plan distinguishes body-preserving reframes, body rewrites, coordinated family rewrites and unsupported paths. If any action is unsupported, restore or rebuild the affected data before proceeding.

## Execute the migration

Use a staging path on the same filesystem when possible:

```powershell
leancorpus-cli.exe migrate .\index --execute --staging .\index.migration
```

The migrator copies the selected commit into staging, writes current files through the same writers used by normal indexing and merging, deep-validates the result, repacks compound segments where necessary, and publishes the validated result. `migration_state.json` records recoverable progress.

The staging directory must not exist yet; the migrator creates it and removes it afterwards.

Do not delete staging or recovery markers during an active or interrupted migration. Rerun the migrator after resolving the underlying failure.

## Validate the result

```powershell
leancorpus-cli.exe check .\index --deep
leancorpus-cli.exe inspect .\index
leancorpus-cli.exe compat .\index --deep
```

Current binary files should report Frame 1, their catalogue body-format version, xxHash64 and a valid checksum after deep checking. Search and stored-data smoke tests should return the same results as the source index.

## Rollback

Rollback means restoring the verified pre-migration backup. Do not copy selected 2.x files over a 3.0 commit or attempt an in-place downgrade. The commit manifest and all referenced segment files must come from one consistent backup generation.

## API workflow

```csharp
using Rowles.LeanCorpus.Index.Migration;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./index");
var plan = IndexCodecMigrator.Plan(directory);

if (!plan.CanExecute)
    throw new InvalidOperationException("Migration plan contains unsupported actions.");

var result = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions
{
    DryRun = false,
    StagingDirectory = "./index.migration",
    ValidateBeforeMigration = true,
    ValidateAfterMigration = true
});

if (!result.Succeeded)
    throw new InvalidDataException("Index migration failed validation.");
```

## See also

- [Backup and restore](08-backup-and-restore.md)
- [Validation and recovery](03-validation-recovery.md)
- [Index checker CLI](04-cli-checker.md)

## LeanCorpus 4.0 vector presence migration

Float `.vec` v1 bodies and Int8 `.vq` v1/v2 bodies migrate structurally to
`.vec` v2 and `.vq` v3. For v1 vector bodies, the owning `.seg` metadata must
declare a persisted HNSW graph so the migrator can reconstruct presence after
validating graph membership, unique document IDs and document bounds. Int8 v2
already contains presence bits, which are validated and copied. Dense vector
bytes, Int8 parameters and encoded values remain unchanged; migration does not
dequantise or requantise Int8 data. The HNSW body stays at v1 and is
reassociated with the migrated segment.

BBQ-tagged `.vq` bodies remain readable and searchable, but 4.0 does not migrate
them. Planning reports an unsupported path and stops before changing source
files. Any committed BBQ field makes its whole index read-only to writers,
including mixed indexes and all-deleted fields. To continue indexing, rebuild
a separate Float32 index from the original documents and embeddings; decoded
BBQ values do not restore the original components.

This BBQ restriction does not retire historical Int8 migration or merge. Int8
`.vq` v1/v2 can be structurally migrated to v3/tag 1 without requantisation.
When a historical Int8 segment is merged, its decoded values are written as
Float32 `.vec` v2. Neither path creates a new Int8 encoding.

Without persisted HNSW membership, v1 presence cannot be reconstructed. Planning
reports a non-executable action with `UnsupportedMigrationPath`; migration stops
before changing source files. Non-zero dense contents are not presence evidence.
Rebuild such indexes from the original documents instead.

Compound members use the same staged rewrite and normal repacking protocol.
Publication failure preserves the last committed source index and supports retry.

Frozen loose and compound release fixtures are generated by the published
LeanCorpus 3.1.1 package. Their manifests record package and assembly hashes,
committed deletions, vector-bearing IDs and every physical file hash. Offline
acceptance verifies stored fields, DocValues, liveness, search, sparse vectors
and HNSW membership through planning, migration, reopen and force merge. Both
layouts physically sort on `sort:id`, preserving released metadata
`String:sort:id:False` and sorted search results throughout. Acceptance checks
the complete expected codec action set, with no index-sort rewrite.
Focused vector tests additionally cover Int8 structural migration and BBQ
migration denial. The resulting `.vec` v2 and `.vq` v3 formats are one-way
persisted-format boundaries; a 3.1.1 reader is not expected to open them.

Regenerate deliberately with `./devops fixtures generate --version 3.1.1
--scenario migration` using the pinned SDK and the isolated package source.
`./devops fixtures list` also lists the sparse HNSW migration scenario.
The deprecated `data fixtures` and `data migration-fixtures-311` routes remain
as aliases. Ordinary tests never invoke a generator or download the
historical package. See `src/devops/tests/fixtures/historical/README.md` for both scenarios,
package and assembly pins, and archive generation details.

## Field-length v1 to v2

The catalogue migration path rewrites field-length v1 files into the existing
v2 VarInt body. The bounded reader rejects counts shorter than the owning
segment, validates any historical zero-only pooled-array tail, and checks
encoded lengths and values before allocating decoded arrays. Non-zero excess,
malformed values and trailing data are rejected; migrated output uses the exact
segment document count. Compound logical members use the existing staging and
repacking lifecycle.
