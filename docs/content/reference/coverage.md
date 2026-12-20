# Coverage reports

[Open the complete and technique coverage reports](../coverage/index.html).

The report index shows the source revision, framework, included suites and
collection filters. The complete report covers Core, hosting, the Orchard provider
and SourceGen on `net10.0`. This is not a whole-repository percentage: standalone
Rowles.Text, Community Server, browser, Native AOT and other suites that
`./devops coverage` does not collect by default are outside its scope.
Explicit tests and tests marked `Coverage=Skip` are excluded by default.

## Complete report

The complete report merges coverage from all eligible tests in those suites,
including tests without technique tags. It remains separate from the filtered
reports, so repeated technique runs do not inflate the combined result.

## Technique reports

Core currently declares three testing techniques:

- **PropertyBased:** coverage reached by tests tagged PropertyBased.
- **StateMachine:** coverage reached by tests tagged StateMachine.
- **Metamorphic:** coverage reached by tests tagged Metamorphic.

These reports show code reach, not the strength of assertions or test oracles.
A test can have several technique tags, so percentages are not additive.
Unit, integration and chaos are test categories, separate from these techniques.

## Generate reports locally

```bash
./devops coverage --framework net10.0 --by-technique --generate-report
```

Each report has independent raw Cobertura data and a retained run manifest under
`artifacts/coverage/runs/`. The complete run links its technique run IDs. Its
`index.html` links to all generated HTML reports and identifies uncommitted source.

## Published report availability

The documentation build only publishes successful, clean evidence matching its
source revision, framework and complete registered coverage scope. A technique
failure prevents publication of that collection. Missing or mismatched data and
`--skip-coverage` produce an unavailable page and remove stale generated reports.

For a site preview of a specific retained collection, including one collected
with uncommitted changes:

```bash
./devops docs build --skip-benchmarks --coverage-run <complete-run-id>
```

The report index labels this as preview evidence and preserves the collection's
source revision, completion time and uncommitted-source status. It does not claim
to measure the current site build. Normal builds retain the clean-source checks.

## JSON and badges

[Coverage metrics and provenance](../coverage/summary.json) includes each report's
`metrics.linecoverage`, `metrics.branchcoverage`, covered and total counts, source
run, framework and filters. Percentages use the same ReportGenerator calculation
as the HTML report. Each report also exposes its original `Summary.json`.

The site generates Shields endpoint JSON for both lines and branches:

| Report | Line badge JSON | Branch badge JSON |
| --- | --- | --- |
| Complete | `coverage/badges/complete-lines.json` | `coverage/badges/complete-branches.json` |
| PropertyBased | `coverage/badges/PropertyBased-lines.json` | `coverage/badges/PropertyBased-branches.json` |
| StateMachine | `coverage/badges/StateMachine-lines.json` | `coverage/badges/StateMachine-branches.json` |
| Metamorphic | `coverage/badges/Metamorphic-lines.json` | `coverage/badges/Metamorphic-branches.json` |

After deployment, a complete line-coverage badge can use the
[Shields endpoint format](https://shields.io/badges/endpoint-badge):

```markdown
[![Coverage](https://img.shields.io/endpoint?url=https%3A%2F%2Fleancorpus.com%2Fcoverage%2Fbadges%2Fcomplete-lines.json)](https://leancorpus.com/coverage/index.html)
```

Preview badges include “preview” in their labels. Missing evidence produces
“unavailable”, so a skipped build cannot retain an old percentage. Shields must
be able to reach the deployed endpoint; a LAN-only preview is not sufficient.

Each badge endpoint also has a local `.svg` variant with the same name, generated
from the same metrics. The homepage uses these images so coverage badges work
in local previews and without a request to an external badge service.
