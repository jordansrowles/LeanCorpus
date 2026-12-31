---
adr: ADR059
title: "Public index handles, per-instance configuration and hosting packages"
date: 2026-12-05
status: Proposed
version-added: vNext
summary: "Expose the physical runtime through a lease-based public handle, give each index its own configuration, and add separate dependency injection and options packages."
areas: [indexing, search, configuration, concurrency, server, aot]
depends-on: [ADR041]
relates-to: [ADR-S005]
---

# ADR059: Public index handles, per-instance configuration and hosting packages

- **Date:** 2026-12-05
- **Status:** Proposed

## Context

ADR041 introduced `PhysicalIndexRuntime` as an internal owner for each physical
index. Community Server and the Orchard provider reached it through
`InternalsVisibleTo`; applications had no supported way to own an index with
the same admission, lease and close guarantees.

Engine defaults are process-wide. `LeanCorpusDefaults.Configure` publishes one
snapshot that every new configuration captures, so two indexes in one process
could not use different settings without racing on global state. Validation of
writer, searcher and mapping configurations was internal.

Applications that use Microsoft dependency injection and configuration had to
write their own registration, lifetime and binding code, and a container-owned
`IndexWriter` singleton cannot express close ordering or a read-only open.

## Decision

1. **Public handle.** `LeanCorpusIndexHandle` wraps one `PhysicalIndexRuntime`.
   Work runs inside a `LeanCorpusIndexOperation` lease and reads use a
   `SearcherLease`; `CloseAsync` keeps the ADR041 order and surfaces failures.
   `PhysicalIndexRuntime` stays internal.
2. **Explicit creation.** `LeanCorpusIndexCreation` distinguishes
   `OpenExisting`, `CreateNew` (an initial empty commit), `OpenOrCreate` and
   `OpenDirectory`, which opens an existing directory as it is and writes
   nothing, for copies that receive their first commit later. A read-only open
   never creates a writer or storage.
3. **Bound inspection.** `LeanCorpusIndexHandle.OpenInspector` reads the
   handle's own snapshot under an operation and searcher lease, so close waits
   for the inspector.
4. **Per-instance configuration.** `LeanCorpusConfigurationProfile` holds an
   immutable defaults snapshot and creates fresh writer, searcher, searcher
   manager, query and JSON mapping configurations without publishing anything
   process-wide. Factories run for every configuration. Each configuration's
   `Validate()` method is public.
5. **`LeanCorpus.DI`.** A separate package registers one owner per service
   provider: named indexes through `ILeanCorpusIndexProvider` and indexes
   defined at run time through `ILeanCorpusIndexFactory`. It keeps one open
   index per canonical directory, coalesces concurrent opens, rejects a second
   name or mode for an open directory, makes an open wait for an earlier close
   of the same directory, and closes everything when the provider is disposed.
   Callers receive a `LeanCorpusIndexReference`, which cannot close the index.
6. **`LeanCorpus.Options`.** A separate package binds `Defaults` and then
   `Indices:{name}` into `LeanCorpusIndexOptions` with the configuration
   binding source generator. Only plain values bind; unknown keys and
   undeclared names fail; values are validated by applying them to a profile.
   Neither package depends on the other.
7. **Server adoption.** Community Server opens every index through the shared
   factory with `OpenDirectory`, applies its own writer settings after the
   engine profile, configures `ServerCoreOptions` through `IOptions`, validates
   it when the host starts, and opens the core in a hosted service.

## Rationale

A small public handle gives applications the ADR041 guarantees without making
the runtime's internals a compatibility surface. Profiles remove the need for
global mutation while reusing the existing snapshot and validation code, so
options and dependency injection add no second set of rules. Keeping the two
integration packages separate lets an application bind settings without a
container, or use the container without configuration. `OpenDirectory`
preserves the existing Server behaviour on disk, so commit generations and
replica installation are unchanged.

## Consequences

- Core gains public types; persisted formats are unchanged.
- The DI package grants `InternalsVisibleTo` to Server Core so Server can keep
  using the runtime's operation-scoped commit and refresh calls.
- Server services resolve only after the host starts; resolving them earlier
  fails with an explanation instead of opening storage synchronously.
- Orchard keeps its own runtime cache; adopting the factory there is separate.
- Configuration reload affects indexes opened afterwards, never an open index.
- Both packages are Native AOT compatible and covered by the AOT smoke suite and
  package consumer scenarios on .NET 10 and .NET 11.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-05 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
