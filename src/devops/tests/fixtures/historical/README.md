# Historical physical index fixtures

This tree generates historical physical index snapshots using a published
LeanCorpus NuGet package. It is excluded from the normal solution build.
`fixtures.json` pins each supported package archive and
assembly, version project, scenario, output manifest and committed archive.
It also pins the pre-v3 BBQ branch snapshot generated from the exact
`fix/bbq-retrieval-quality` baseline recorded under `branchSnapshots`.

List available scenarios with:

```bash
./devops fixtures list
```

Generate a scenario into a new output directory:

```bash
./devops fixtures generate --version 3.1.1 --scenario sparse-hnsw
./devops fixtures generate --version 3.1.1 --scenario migration
```

Use `--package-source` to supply a local package directory or an HTTPS NuGet
feed. Restore uses only that source, an isolated package cache, the checked-in
lock file, and the exact versioned project. The generator verifies both the
`.nupkg` SHA-256 and loaded assembly SHA-256 before invoking a scenario. It does
not reference the current Core project or its writers.

Each output directory must be new. If `--output-dir` is omitted, generated
archives and manifests are written beneath the command's run evidence in
`artifacts/data/runs/<run-id>/generated/`. Compare them with the committed
snapshots at `src/devops/tests/Rowles.LeanCorpus.Tests.Shared/Fixtures/Indexes/`;
ordinary tests read only those immutable snapshots.

The `sparse-hnsw` scenario preserves Float32 and Int8 vectors in loose and
compound indexes, with two segments per layout and sparse graph membership.
The `migration` scenario preserves the comprehensive release corpus in loose
and compound layouts, including stored fields, deletions, vector and Geo
compatibility data.

The 4.1.0 `postings` scenario (`./devops fixtures generate --version 4.1.0 --scenario postings`)
is the 5.0 postings migration oracle. It writes 450 documents in three segments with the published
4.1.0 package: analysed text with positions and repeated terms, docs-only string terms, single-posting
terms, one field whose terms have positions in some documents only, full 128-document blocks with
skip data, default string and numeric side structures, and three deletions, in loose and compound
layouts. The manifest records 4.1.0's own hits and exact score bits for a fixed query set. Its
version project compiles only `PostingsScenario`, selected by the `HISTORICAL_POSTINGS` constant.

The `branchSnapshots` entry is a frozen compatibility input, not a package
generation scenario. Its one-purpose generator lives in
`branch-snapshots/pre-v3-bbq`, requires the pinned baseline commit, and writes
only to a new directory outside the repository. Ordinary tests use the
committed archive and manifest; they never rerun this generator.

The deprecated `data fixtures` route and the `data migration-fixtures-311`
alias for the migration scenario remain while automation moves to
`fixtures generate`.
