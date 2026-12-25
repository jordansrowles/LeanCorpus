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

## Run a whole area

```bash
./devops stryker run --area Index --dry-run
./devops stryker run --area Index --file Index/Indexer
./devops stryker run --area Index --file Index/Backup,Index/Format
./devops stryker run --area Store --concurrency 4
./devops stryker run --area Index --file Index/Backup --chaos
```

The critical profile covers a short list of files. Use `--area` to mutate everything else, one area at a time.

| Area | Files | Tests |
| --- | --- | --- |
| `Store` | `Store/` in Core | Store and CodecKit areas |
| `Index` | `Index/` in Core | Index and Store areas |
| `Codecs` | `Codecs/` in Core | CodecKit and Index areas |
| `Search` | `Search/` in Core | Search area |
| `Other` | The rest of Core | Every other area |
| `Text` | `Rowles.Text` | Its own tests |

Add `--file` with files or folders, separated by commas, to narrow the run. Generated code, Core's chaos tests and tests too slow for Stryker are left out. Add `--chaos` to run the chaos tests of a Core area too, which gives a fairer answer for commit, recovery and file code. `Store` then runs the Index tests as well, because the crash and power loss tests are there. The slow ones are listed in `StrykerArea.cs`. If the log says a test timed out while capturing coverage, add it there. Analysis code is mutated through `Text` only. All other settings come from the critical profile, and the configuration used is saved beside the reports.

Large areas take many hours, and reports appear only when a run finishes, so split `Index`, `Codecs` and `Search` by folder. A test outside the chosen areas may still catch a surviving change. Check the whole suite before calling a survivor a gap.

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
