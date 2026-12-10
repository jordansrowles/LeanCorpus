# LeanCorpus DevOps: unreleased

## Added

- DevOps 1.1.0 adds `lab validate` and `lab run` with strict declarative playlists, publish-once preparation, serial fresh processes, verified runtime settings and retained per-child evidence.
- GC and vector lab workloads provide deterministic correctness checks, stock-GC controls, scalar vector ground truth, retrieval quality/cost observations and integrated qualification playlists.

- `./devops lexicon build` downloads hash-pinned language-pack sources, compiles MeCab dictionaries deterministically and verifies resource identities and hashes before packing. CI builds the data before product builds and tests. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- Package validation includes the four optional language packs and isolated consumers that register each pack and check its tokens and analysis identity. API validation uses Rowles.Text 2.0.0 and LeanCorpus 4.0.2 as baselines. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- `./devops benchmark` writes a versioned `environment.json` to every run directory, recording the source state, benchmark target framework and selected SDK, operating system, processors and memory, the filesystem and volume holding the benchmark data, virtualisation and runner metadata, with `unknown` for anything that cannot be determined. `environmentInstanceId` identifies the machine allocation (`LEANCORPUS_ENVIRONMENT_INSTANCE_ID`, otherwise a hash of the Linux machine and boot IDs) so repeated launches on one machine are not mistaken for independent samples, and benchmark children receive it. ([1a54c6ac1](https://github.com/jordansrowles/LeanCorpus/commit/1a54c6ac164c7ab617e08ec032e8e8d55af897d2))
- `./devops benchmark` collects and schema-checks Store evidence records that benchmarks write under `store-evidence/`, lists them as run artifacts, and fails the run on a malformed record. ([1a54c6ac1](https://github.com/jordansrowles/LeanCorpus/commit/1a54c6ac164c7ab617e08ec032e8e8d55af897d2))

## Changed

- `./devops pack --validate-packages` checks the LeanCorpus API against the published 4.0.1 package instead of 3.1.1, so a 4.0.x patch that removes or changes an API shipped in 4.0.0 now fails validation. The compression consumer check takes the Core version the codecs must reject from a new `incompatibleCoreVersion` field in the compression contract of `.config/devops/package-policy.json` (still 3.1.1), so the two settings no longer share one value. ([afd094024](https://github.com/jordansrowles/LeanCorpus/commit/afd094024bb0c439749939851c4319bd34a9686d))

## Fixed

- The DevOps release archive dependency lock now matches the ILLink version requested by the pinned stable SDK, so locked distribution builds can complete.

- `./devops docs test` accepts a changelog stream whose only release page is a dated version file, so a release that renames `unreleased.md` no longer fails static validation with "Required staged document is missing". ([fcfce5bfa](https://github.com/jordansrowles/LeanCorpus/commit/fcfce5bfa306e8b8eee90267eda53b23fd6dabf0))
- `./devops docs build` groups each changelog stream into one `N.x` section per major version, with releases newest first inside it, instead of one section per release, so the 4.0.x and other patch releases no longer each appear under their own repeated `4.x` heading. ([a2e5a9aef](https://github.com/jordansrowles/LeanCorpus/commit/a2e5a9aef904b973a128e9216431a382710bff42))
