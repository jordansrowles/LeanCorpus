# LeanCorpus DevOps: unreleased

## Changed

- `./devops pack --validate-packages` checks the LeanCorpus API against the published 4.0.1 package instead of 3.1.1, so a 4.0.x patch that removes or changes an API shipped in 4.0.0 now fails validation. The compression consumer check takes the Core version the codecs must reject from a new `incompatibleCoreVersion` field in the compression contract of `.config/devops/package-policy.json` (still 3.1.1), so the two settings no longer share one value. ([afd094024](https://github.com/jordansrowles/LeanCorpus/commit/afd094024bb0c439749939851c4319bd34a9686d))

## Fixed

- `./devops docs test` accepts a changelog stream whose only release page is a dated version file, so a release that renames `unreleased.md` no longer fails static validation with "Required staged document is missing". ([fcfce5bfa](https://github.com/jordansrowles/LeanCorpus/commit/fcfce5bfa306e8b8eee90267eda53b23fd6dabf0))
