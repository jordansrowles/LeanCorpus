# Repository statistics

These figures are generated during the documentation build by the same managed
service as `./devops report all --json`. They describe this repository revision,
including development tooling, tests and examples, rather than a NuGet package.

<!-- REPOSITORY_STATISTICS -->

## Scope and interpretation

Project counts include projects in the solution or tracked by Git. C# file and
syntax counts describe tracked files in the checkout; type declarations can
include multiple parts of a partial type. These are structural counts, not a
measure of test quality or runtime behaviour.

Churn is the cumulative number of added and deleted text lines under `src/`
across available Git history. It includes tests, generated source and files
subsequently removed; it is not the current code size. Git rename attribution
uses similarity detection and is approximate. Shallow builds explicitly identify
their limited history.

## JSON data

[Download the selected metrics](repository-statistics.json). The public JSON
contains aggregate counts, source revision, dirty-preview status, report run ID
and generation time. Raw reports and their process logs remain build evidence.

Use `./devops docs build --skip-statistics` to omit collection. The page and JSON
then show unavailable data, without reusing older values.
