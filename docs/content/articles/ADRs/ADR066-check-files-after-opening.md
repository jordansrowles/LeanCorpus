---
adr: ADR066
title: "Searchers check file contents after opening"
date: 2026-12-23
status: Accepted
version-added: v4.3.0
summary: "Opening an index to search checks the structure of its files at once and their contents in the background, while opening a writer still checks everything first."
last-updated: 2026-12-31
areas: [index, recovery, search, store]
relates-to: [ADR026, ADR036, ADR053, ADR054]
---

# ADR066: Searchers check file contents after opening

- **Date:** 2026-12-23
- **Status:** Accepted

## Context

Recovery validates every file of the commit it selects. For canonical files that includes the body checksum, so opening an index reads all of it. On the release benchmark, an index of 500,000 Wikipedia articles (about 2.2 GB) takes about 5 seconds to open when its files are not in the page cache, and about 2 seconds in a new process when they are. The time grows with the index.

ADR026 already separates the two steps: `CodecFileReader.Open` checks the header, footer and lengths without reading the body, and checksum validation is explicit.

The full check protects less than its cost suggests. It runs once, before the first search. Damage that appears later is not noticed, and a file already in the page cache is checked there, not on the disk.

Backup has the opposite problem. It works out a checksum of the file it copies, so a damaged source file gives a backup that verifies.

## Decision

### Opening

- Opening a **writer** keeps the full check. A writer deletes files that the selected commit does not reference, so it must not select a commit on less evidence.
- Opening a **searcher** checks the commit, the segment metadata, the required files, every file that the segment metadata records, and each file's header, footer and lengths. Files of up to 64 KB are read in full. Missing, empty and cut-off files still fail at once, with the fallback and the rejection reasons of ADR054.
- A directory also remembers which segments passed this check. When a searcher is refreshed, or another one is opened, the files of such a segment are not opened again as long as its metadata and the length and last write time of each file are the same. A missing, replaced or shortened file is still found at once. A file that was written less than 0.1 second before its check is checked again next time, because systems round the time of a write and a second change could go unnoticed. Deletions change without the segment, so they are always checked.
- Files without a canonical frame have no checksum. They are validated at opening, as now.
- The contents of the remaining files are checked in the background.

### The background check

- A directory remembers which files have been checked. An entry holds the name, length and last write time, so a replaced file is checked again. A writer records the files of a segment it produced when it first commits them, because their checksums were worked out from the bytes as they were written. It records the length and time the file had when it was closed, so one that changed before the commit is checked. A full check by a writer records every file it read.
- Each searcher has one thread that goes through its files that are not yet recorded, with the term dictionaries first. Only one of them reads a directory at a time. The thread runs at below normal priority, reads in 64 KB steps, pauses to stay under a speed limit, and ends when the list is empty.
- The searcher's snapshot lease keeps the files on disk. Closing the searcher stops the thread at its next step, before the lease ends.
- A new commit adds only its new files.
- A failure to read a file is not damage. It is counted, and the next searcher tries the file again.
- The browser has no threads to spare, so opening there keeps the full check.

### Damage found after opening

- The damage is reported once per file through the activity source, a metric and a callback in the searcher settings. A callback, unlike an event, cannot be attached too late. Metric tags hold no file names, as in ADR054.
- Searches continue by default. A setting makes searches that use the segment fail instead.
- The commit in use does not change. Searches have already returned results from it, so falling back to an older commit would make documents disappear without an error.

### Merges and backups

- A merge checks its source files before it reads them, unless the directory has recorded them as checked and they have not changed since. A damaged one stops the merge, because its output would get a new checksum that hides the damage.
- A backup checks every file before it copies anything, and refuses a damaged one. It reads each file for its own checksum anyway, so it does not rely on an earlier check.

### Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| When to check | In the background | Or all at opening, as in 4.2, or not at all |
| Speed limit | 100 MB a second | Zero means no limit. Confirmed by the measurements below |
| On damage | Report | Or fail searches that use the segment |

## Rationale

- Opening time should depend on the number of files, not on their size. Applications that restart often pay the full check every time for files that did not change.
- Checking in the background finds the same damage, later. Turning the check off by default would open just as fast, but would find nothing.
- Checking each block when it is first read would find damage before it reaches a result. It needs a checksum per block, which changes the file formats, so it is left to 5.0.
- Continuing to search is the default because a damaged byte usually affects few documents, while stopping takes the whole segment offline. Users who prefer no answer to a possibly wrong one can choose it.
- A structural check is enough for a searcher after a crash. A durable commit is flushed to disk before it is published, and cut-off files are found by their footer. Without durable commits a file can have the right length and wrong contents. The background check then reports it, and the next writer falls back.

## Consequences

- A searcher can return results from a damaged file until the check reaches it. In 4.2 it would have refused to open or used an older commit. The setting restores that behaviour.
- The check brings the whole index through the page cache, which can push out pages that searches need. With memory limited to 1 GB for a 2.2 GB index, searches were 1.5% slower on average during the check.
- A directory keeps one small entry per file.
- `IndexRecovery.RecoverLatestCommit` keeps its full check for callers outside the library.

## Measurements

One 8-core Linux server, 500,000 Wikipedia articles, 2.2 GB in 50 segments, 23 December 2026. Each figure comes from one to three runs.

| Measurement | `OnOpen` | `Background` |
|---|---:|---:|
| Open, files not in the page cache | 4.8 to 5.2 s | 0.6 to 1.1 s |
| Open in a new process, files in the page cache | 1.9 to 2.1 s | 0.6 s |

- The check took 22 seconds at 100 MB a second and 1.9 seconds without a limit. Either way it used about 2 seconds of processor time.
- Searches during the check were 2% to 3% slower on average than with the check off, and at most 5% slower at the 99th percentile.
- 100 single-bit changes at random places in files with checksums were all found and attributed to the right file: 61 by the background check and 39 when opening.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-23 | Proposed | Original proposal recorded. | 4.3.0 |
| 2026-12-23 | Accepted | Accepted as proposed. Searches continue by default when damage is found, and a structural check is enough for a searcher after a crash. | 4.3.0 |
| 2026-12-23 | Clarified | Damage is reported through a callback, each searcher owns its check, written files are recorded at commit, and backups check every file. | 4.3.0 |
| 2026-12-25 | Amended | Merges check source files that changed, written files are recorded as they were when closed, and a missing file that the segment metadata records rejects the commit, except point trees that can be rebuilt. | 4.4.0 |
| 2026-12-31 | Amended | A refresh does not open the files of segments that passed the check before and have not changed since. | 4.5.0 |
