# Mutation testing with Stryker

```bash
./devops stryker list
./devops stryker run --file Index/CommitFileFormat.cs --dry-run
./devops stryker run --file Index/CommitFileFormat.cs --serial
```

Stryker changes production code and runs selected tests against it. Use it when a line is covered but you suspect its assertion would still pass if a comparison changed. To corrupt input bytes instead, use [CodecKit tests](codeckit.md).

## Choose a target

Copy one exact path from the list. Previewing validates the path without fetching the tool. The first real run resolves Stryker.NET 5.2.0 through the SDK. The committed Core profile uses MTP on net10.0 and collects coverage per test. The default is two workers. Use `--serial` to confirm individual findings.

`./devops stryker run --all` runs the entire critical profile. Allow over an hour. Even a single file requires instrumenting the assembly and collecting coverage. Use the manual Mutation workflow for a hosted run. Release qualification includes the critical profile by default. Pull requests and branch pushes never start Stryker.

## Investigate a survivor

Open `artifacts/stryker/runs/<id>/reports/mutation-report.html`. The JSON report sits beside it. The tool can exit successfully with surviving mutants.

| Verdict | Next step |
| --- | --- |
| Killed | Identify the test that detected the changed behaviour. |
| Survived | Find an input that distinguishes the mutant from the original, or explain why the change is equivalent. |
| No coverage | Check the selected guards reach the file and the branch. |
| Compile error or timeout | Inspect the run logs before drawing a conclusion about test quality. |

For a changed CRC comparison, try a valid commit and a copy with one changed body byte. Assert the valid result and the specific rejection. Put fast deterministic guards in a class marked `[Scope(TestScope.Mutation)]`. Run the class through `./devops test core --filter 'FullyQualifiedName~YourGuardTests'` first, then repeat the same serial mutation run.

When extending `src/devops/tests/Rowles.LeanCorpus.Tests.Core/stryker-config.json`, include the guards in the same change and retain the scoped filter. [ADR006](../../articles/ADRs/ADR006-stryker-deferred.md) records the runner and concurrency decisions.

[Choose another test](index.md)
