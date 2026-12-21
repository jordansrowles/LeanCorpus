---
adr: ADR006
title: "Run scoped Stryker.NET mutation tests locally through DevOps"
date: 2026-06-17
last-updated: 2026-12-20
status: Accepted
version-added: 2.0.0
summary: "Run the critical profile on demand through DevOps and reserve hosted mutation testing for manual workflows."
areas: [testing, tooling]
---

# ADR006: Run scoped Stryker.NET mutation tests locally through DevOps

- **Date:** 2026-06-17
- **Status:** Accepted

## Context

Stryker.NET was evaluated as a mutation-testing tool for the LeanCorpus core library.
Installation, configuration, CI integration, and a runner script were prototyped. Stryker
4.14.2 discovered 74 tests against the core library and began mutating at Standard level.

In December 2026 issue #124 re-ran the evaluation against `main` (`e99e714a2`) with
Stryker.NET 5.2.0 on the Microsoft Testing Platform (MTP) runner, and reproduced the
original failure on the evaluated commit (`ee7542632`).

## Problem

Every 4.14.2 run failed with `Internal error due to compile error` in
`CSharpRollbackProcess.Start`. Safe Mode rolled back the methods whose mutations produced
compile errors, but the post-rollback compilation still failed, and Stryker stopped.

The original record attributed this to stale `[InterceptsLocation]` checksums in the SDK's
`GlobalUsings.g.cs` (CS9234). That explanation is wrong. `GlobalUsings.g.cs` contains only
`global using` directives, the core library had no interceptor generators, and no CS9234
diagnostic appears when the failure is reproduced. The errors that survive rollback are
`int?` to `int` conversion errors (CS0266) spanning whole methods of the Snowball-generated
stemmers, which 4.14.2 could not attribute to a mutant. The failure does not occur with
Stryker.NET 4.16.0 or 5.2.0 on the same commit.

The upstream issue linked at the time was
[stryker-net#3594](https://github.com/stryker-mutator/stryker-net/issues/3594).

## Decision

The managed DevOps host runs Stryker.NET on explicit request only. Automatic PR and branch runs exclude Stryker.NET. Manual hosted runs follow [ADR063](ADR063-ci-validation-profiles.md). Mutation testing is
not a release gate and LeanCorpus does not publish a mutation score.

Since the December 2026 re-evaluation, Stryker.NET 5.2.0 or later may be used locally as a
scoped diagnostic, under these conditions:

- `test-runner` is set to `mtp` explicitly. The VSTest runner does not activate mutants with
  xUnit v3.
- Every run against `Rowles.LeanCorpus.Tests.Core` uses a `test-case-filter`. Unfiltered
  per-test coverage capture starts one test session per test and takes hours.
- `coverage-analysis` is `perTest`.
- Concurrency is 2 by default. A serial run is the reference when a single verdict matters,
  until the upstream concurrency issue (stryker-net#3832) is fixed.
- Results are read per assembly. Analysis source mutated through `Rowles.LeanCorpus` and
  through `Rowles.Text` is two separate mutation targets (ADR021).

The repository keeps one critical profile, `src/devops/tests/Rowles.LeanCorpus.Tests.Core/stryker-config.json`.
It mutates the files that own on-disk and durability contracts: CodecKit framing,
`IndexInput` and `IndexOutput` encoding, block postings, store durability, the commit point
and segment metadata, and delete application. Its tests are the classes marked
`[Scope(TestScope.Mutation)]`, selected with `test-case-filter: "Scope=Mutation"`. A guard
class is a fast, deterministic test of one of those files. Property, fuzz and long
integration tests are not marked, because per-test coverage capture runs each test in its
own session and stops at 30 seconds. String literals and exception constructor arguments
are not mutated.

On a four-core host at concurrency 2, the whole profile tests about 2,400 mutants in about
95 minutes. About 11 minutes of that is fixed: Stryker builds the assembly, mutates and
compiles all of it, and captures coverage for every guard test whatever the scope. Day-to-day
runs narrow the profile on the command line, for example
`./devops stryker run --file Index/CommitFileFormat.cs`, which keeps the filter and costs the
fixed 11 minutes plus about 2 to 8 seconds per mutant.

`./devops stryker run --area <name>` mutates a whole part of the product instead: `Store`, `Index`,
`Codecs`, `Search` or `Other` in Core, or `Text` for `Rowles.Text`. It keeps the critical profile's
settings and changes only the files and the tests. Core areas select tests by their `Area` trait, so the
filter rule above still holds, and leave out chaos tests. Every area also leaves out a
named list of slow tests: a test that passes the 30-second capture limit runs again for every mutant. An area run is a survey: it uses integration tests
as well as guard classes, so confirm a finding serially before acting on it. Area runs are local only.

## Rationale

The re-evaluation found every validity condition met for scoped runs on `main`: baselines
matched through `./devops test`, a hand-picked known-kill mutant in `CodecFileReader` was
killed by the same tests that fail when it is applied by hand, serial repeats and
concurrency 2 and 4 gave identical per-mutant verdicts on the CodecKit scope, and
`perTest` coverage lost no kills against `off`. `LibraryImport`, System.Text.Json source
generation and the LeanCorpus source generator all mutate and compile.

Automatic mutation testing remains deferred because each Core run still pays several minutes of fixed cost
(Stryker instruments the whole assembly), test filters must be chosen by hand, and one
concurrency issue remains open upstream. The local DevOps route pins 5.2.0 through SDK tool execution and requires an explicit file, the whole critical profile or a named area.

## Consequences

- Mutation runs support local investigation and manual qualification. The critical profile and the `Mutation`
  test scope are committed; reports remain outside version control. Only an explicit run resolves the tool through the SDK.
- A file added to the profile needs guard tests marked in the same change. A test that
  reads process-wide counters must assert exact deltas in a non-parallel collection, or
  its verdict changes with scheduling.
- Windows-only store behaviour (file sharing flags, transient sharing and lock retries,
  directory flush handling) is only exercised on Windows. A change to it needs a
  Windows run of the profile narrowed to the affected `Store` files.
- The `CHAOS_ITERATIONS` environment variable and the fuzz tests from the original
  evaluation remain. CI runs property tests with `CHAOS_ITERATIONS: 25`; stress and
  diagnostic workflows take it as an input.
- Surviving mutants from the re-evaluation feed the chaos-testing work (#126), in particular
  directory `fsync` and `fsync` failure handling, which ordinary assertions cannot observe.
- The manual hosted exception uses the existing critical filter and the cost limit in ADR063.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-06-17 | Accepted | Original decision accepted. | `657e7e100` |
| 2026-12-12 | Amended | Corrected the failure cause from the reproduced 4.14.2 run, confirmed the fix in 4.16.0 and 5.2.0, and allowed scoped local use of Stryker.NET 5.2 or later with the MTP runner. CI and tooling integration remain deferred. | #124 |
| 2026-12-13 | Amended | Added the committed critical profile, the `Mutation` test scope and the Windows narrowed-run rule. | #124 |
| 2026-12-14 | Amended | Added manual DevOps discovery and execution while keeping Stryker out of CI. | #124 |
| 2026-12-15 | Amended | Allow manual hosted mutation testing under ADR063. | ADR063 |
| 2026-12-20 | Amended | Allow local runs over a whole Core area or `Rowles.Text`, outside the critical profile. | #124 |
