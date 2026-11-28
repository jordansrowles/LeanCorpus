---
adr: ADR054
title: "Recovery classifies commit rejections and reports them"
date: 2026-11-28
status: Accepted
version-added: v5.0.0
summary: "Recovery records a bounded reason for every commit it rejects, stops instead of falling back when a file could not be mapped, and reports rejections through the LeanCorpus activity source and meter."
areas: [index, recovery, store, diagnostics]
relates-to: [ADR025, ADR026, ADR029, ADR052]
---

# ADR054: Recovery classifies commit rejections and reports them

- **Date:** 2026-11-28
- **Status:** Accepted

## Context

`IndexRecovery` selects the newest commit whose metadata and referenced segment files validate, falling back to older generations. Writer-side recovery then deletes segment files that the selected commit does not reference.

Validation treated every `IOException`, `InvalidDataException`, `UnauthorizedAccessException` and `JsonException` the same way: the commit was "invalid". A missing file, a checksum mismatch, an access failure and a failure to memory-map an intact file were indistinguishable. When no commit validated, recovery reported the index as corrupt without saying why.

Two consequences follow. First, a resource limit can be reported as corruption. The browser investigation for #138 reproduced this: at the 2 GiB WebAssembly ceiling, mapping a segment file throws `IOException("Out of memory")`, every commit is rejected and the index is reported as corrupt, although its files are intact and reopen normally once memory is released. Desktop mapping limits take the same path. Second, a transient failure on the newest commit could make writer-side recovery select an older commit and delete the newer commit's segments as orphans.

Nothing recorded the rejections. The catch blocks did not trace, and recovery started no activity, so `TraceSwallowed` would not have recorded them either.

## Decision

Classify every rejected commit with one reason from a bounded vocabulary:

| Reason | Meaning |
| --- | --- |
| `missing_file` | A referenced file or directory does not exist. |
| `invalid_data` | A file was read and is invalid, truncated or unsupported, including every `CodecFileException`. |
| `mapping_failed` | A file opened but could not be memory-mapped; its contents were never examined. |
| `access_denied` | The process was denied access to a file. |
| `io_error` | Any other input or output failure. |

`IndexInput` raises an internal `IndexInputMappingException` (an `IOException`) when creating the mapping or view fails after the file has opened. Opening the file itself keeps its existing exceptions.

A `mapping_failed` rejection stops recovery before any fallback or file change. Recovery throws an `IOException` that names the index, the commit, the file and the reason, with the mapping failure as its inner exception. The other reasons keep the existing fallback behaviour. When every commit is rejected, recovery still throws `InvalidDataException` stating that the index is corrupt, and the message now lists each commit's reason and file.

Report recovery through the existing `Rowles.LeanCorpus` sources:

- an activity, `leancorpus.index.recovery`, with tags for the outcome (`selected`, `empty`, `corrupt` or `mapping_failed`), the selected generation, whether recovery fell back, the number of commit files and the number rejected;
- an `index.recovery.commit_rejected` event per rejected commit, with the generation, reason, file name, exception type and message;
- counters `leancorpus.index.recovery.commit_rejections` (tag `reason`), `leancorpus.index.recovery.fallbacks` and `leancorpus.index.recovery.refusals` (tag `outcome`).

Metric tags take only the bounded values above, following the store telemetry cardinality policy: no paths, file names, generations or messages on metrics. Those belong on trace events. Writer-side recovery validates commits once before cleanup and once to select; only the selecting pass records rejections, so each rejection is counted once.

## Rationale

- A mapping failure carries no information about data validity. Falling back on it could select stale data and, on the writer side, delete valid newer segments. Stopping preserves the files and lets the caller retry once resources are available.
- The other reasons keep their established behaviour. Missing and invalid files are what generation fallback exists for. Access and other input or output failures are recorded now, so evidence can drive any later change without changing behaviour blindly. Windows delete-pending files, for example, surface as access failures during legitimate concurrent deletion.
- An internal exception type keeps the public contract at `IOException` and avoids a new public API. Detection happens where the cause is known, rather than by matching platform-specific messages or error numbers.
- Existing activity and meter sources need no new dependency and are free when no listener is attached.

## Consequences

- Opening an index after a mapping failure now throws `IOException` instead of `InvalidDataException`, and never falls back for that reason. Callers that catch `InvalidDataException` to detect corruption are unaffected for genuine corruption.
- Corruption messages are longer and name each rejected commit's reason and file.
- Operators can tell a deleted segment from a bad checksum or an exhausted resource from traces and metrics, without reproducing the failure.
- `access_denied` and `io_error` still fall back. Whether they should also stop is a later decision for this ADR, based on recorded evidence.
- Tests inject mapping failures through an internal, flow-scoped `IndexInput` hook.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-11-28 | Accepted | Classified commit rejections, stop on mapping failure, and recovery telemetry. | `5.0/recovery-diagnostics` |
