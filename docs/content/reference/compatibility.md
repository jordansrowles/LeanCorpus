# Compatibility

Use this page before upgrading packages or moving an index between deployments.

| Boundary | Rule |
|---|---|
| Runtime | LeanCorpus and Rowles.Text target `net10.0` and `net11.0`. |
| Packages | Packages version independently. Use the package versions listed for your LeanCorpus release in the [version support matrix](#version-support-matrix). |
| Indexes | 4.x reads and migrates supported 3.x indexes; 5.0 reads and migrates 3.1.1 and 4.x indexes. Opening an index with an older major version than the one that wrote or migrated it is unsupported; retain a pre-upgrade backup. |
| Codecs | Codec changes require a migration or explicit backward-read compatibility. |
| Spatial point kinds | Geo and XY point encodings are distinct despite sharing the same Packed BKD dimensions. Queries resolve kind per segment; metadata-less legacy Geo requires both `_lat` and `_lon` fields. Incompatible kinds cannot be merged under one field name. No codec change or migration is required. |
| Shape DocValues | LeanCorpus 4.0 adds `.dvg` v1 under the existing DocValues family. It does not change `.pbkd` v1 or require migration. Indexed shape queries continue to use Packed BKD when `.dvg` is absent; shape centroid and bounds aggregations require complete `.dvg` coverage for the field. |
| Native AOT | Core contracts are supported; optional codec registration must be explicit. |

## Version support matrix

Each column is a LeanCorpus release line. Releases before 3.1.1 are not covered.
Versions marked *unreleased* are in development and can change before release.

### Release lines

| | 3.1.1 | 4.0.x | 4.1.0 | 4.2 | 4.3 | 4.4 | 4.5 | 5.0 |
|---|---|---|---|---|---|---|---|---|
| Status | Previous major | Superseded by 4.1 | Superseded by 4.2 | Superseded by 4.3 | Superseded by 4.4 | Superseded by 4.5 | Current release | In development (`vnext`), unreleased |
| Target frameworks | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` | `net10.0`, `net11.0` |
| Native AOT | Core, Rowles.Text and compression | Core, Rowles.Text and compression | Core, Rowles.Text, compression and language packs | As 4.1.0, plus `LeanCorpus.Options` and `LeanCorpus.DI` | As 4.2 | As 4.2 | As 4.2 | As 4.2 |

### Packages

| Package | 3.1.1 | 4.0.x | 4.1.0 | 4.2 | 4.3 | 4.4 | 4.5 | 5.0 |
|---|---|---|---|---|---|---|---|---|
| `LeanCorpus` | 3.1.1 | 4.0.0 to 4.0.2 | 4.1.0 | 4.2.0 to 4.2.2 | 4.3.0 | 4.4.0 | 4.5.0 | 5.0.0, unreleased |
| `Rowles.Text` | 1.0.0 | 2.0.0 | 2.1.0 | 2.1.0 | 2.1.1 | 2.1.2 | 2.2.0 | 3.0.0, unreleased |
| `LeanCorpus.Compression.LZ4`, `.Snappy`, `.Zstandard` | 1.0.1 | 2.0.0 | 2.0.0 | 2.0.0 | 2.0.0 | 2.0.0 | 2.0.0 | 3.0.0, unreleased |
| `LeanCorpus.SourceGen` | 1.1.0 | 1.1.0 | 1.1.0 | 1.1.0 | 1.1.0 | 1.2.0 | 1.2.0 | 1.1.0; the 5.0 field usage support is unreleased |
| `LeanCorpus.Chinese`, `.Japanese`, `.Korean`, `.SouthEastAsian` | Not available | Not available | 1.0.0 | 1.0.0 | 1.0.0 | 1.0.0 | 1.0.0 | 1.0.0 |
| `LeanCorpus.Options` | Not available | Not available | Not available | 1.0.0-preview.1 | 1.0.0-preview.2 | 1.0.0-preview.2 | 1.0.0-preview.2 | Unreleased |
| `LeanCorpus.DI` | Not available | Not available | Not available | 1.0.0-preview.1 | 1.0.0-preview.1 | 1.0.0-preview.2 | 1.0.0-preview.2 | Unreleased |
| `LeanCorpus.OrchardCore.Search` | Not available | Not available | Not available | 1.0.0-preview.2 | Not available | 1.0.0-preview.3 | Not available | Unreleased |

- **Rowles.Text** has no package dependency on LeanCorpus. LeanCorpus builds the
  same analysis source into its own assembly
  ([ADR021](../articles/ADRs/ADR021-rowles-text-analysis-package.md)), so use the
  Rowles.Text version from the same column when an application uses both.
- **Compression packages** from 2.0.0 declare the LeanCorpus major they
  support: 2.0.0 requires `[4.0.0, 5.0.0)` and 3.0.0 requires `[5.0.0, 6.0.0)`.
  1.0.1 declares only LeanCorpus 2.0.0 or later, so NuGet does not stop it
  being installed with 4.x or 5.0; use it with 3.1.1 only.
- **Language packs** contain lexicon data only and reference no package
  ([ADR056](../articles/ADRs/ADR056-language-packs.md)). They need the 4.1
  analysis code, so use them with LeanCorpus 4.1.0 or Rowles.Text 2.1.0 and
  later. The 4.1 packs first published under `Rowles.LeanCorpus.*` IDs are
  unlisted; use the `LeanCorpus.*` IDs.
- **LeanCorpus.Options and LeanCorpus.DI** depend on the index handle and
  configuration profile types introduced in 4.2 (ADR059). Each package can be used independently.
- **LeanCorpus.OrchardCore.Search** requires one exact LeanCorpus version: 1.0.0-preview.1 needs 4.2.0, 1.0.0-preview.2 needs 4.2.1 and 1.0.0-preview.3 needs 4.4.0. No preview works with 4.5 yet, so stay on 4.4.0 with Orchard Core. Upgrade the two packages together.
- **Community Server** packages are unreleased previews for the 5.0 line and are
  not covered by this matrix.

### Indexes

| Index written by | 3.1.1 | 4.0.x | 4.1.0 | 4.2 | 4.3 | 4.4 | 4.5 | 5.0 |
|---|---|---|---|---|---|---|---|---|
| 3.1.1 | Read and write | Read; migrate before writing | Read; migrate before writing | Read; migrate before writing | Read; migrate before writing | Read; migrate before writing | Read; migrate before writing | Read; migrate before writing |
| 4.0.x, or 4.1 to 4.5 | Unsupported | Read and write | Read and write | Read and write | Read and write | Read and write | Read and write | Read; migrate to postings v5 before writing |
| 5.0 | Unsupported | Unsupported | Unsupported | Unsupported | Unsupported | Unsupported | Unsupported | Read and write |

4.1 to 4.5 do not change the index format. 4.3 and later record checksums and file
versions in an index, which 4.2 ignores. An index containing `.vgr` vector
graph files needs 4.0 or later. A 3.1.1 index migrates to 5.0 in one pass, so
an intermediate 4.x migration is not needed.

Use [Upgrade guide](upgrades.md) and [CodecKit migrations](../contributors/codeckit/03-migrations.md) for release-specific actions.
See [Shape DocValues and spatial aggregations](../articles/ADRs/ADR035-shape-docvalues-and-spatial-aggregations.md) for the persisted format contract.
