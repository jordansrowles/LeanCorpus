---
adr: ADR066
title: "Searchers check file contents after opening"
date: 2026-12-23
status: Accepted
version-added: v4.3.0
summary: "Opening an index to search checks the structure of its files at once and their contents in the background, while opening a writer still checks everything first."
last-updated: 2026-12-23
areas: [index, recovery, search, store]
relates-to: [ADR026, ADR036, ADR053, ADR054]
---

# ADR066: Searchers check file contents after opening

- **Date:** 2026-12-23
- **Status:** Accepted

## Context

Recovery validates every file of the commit it selects. For canonical files that includes the body checksum, so opening an index reads all of it. On the release benchmark, an index of 500,000 Wikipedia articles (about 2.2 GB) takes 4.9 seconds to open with its files in the page cache. The time grows with the index.

ADR026 already separates the two steps: `CodecFileReader.Open` checks the header, footer and lengths without reading the body, and checksum validation is explicit.

The full check protects less than its cost suggests. It runs once, before the first search. Damage that appears later is not noticed, and a file already in the page cache is checked there, not on the disk.

Backup has the opposite problem. It works out a checksum of the file it copies, so a damaged source file gives a backup that verifies.

## Decision

### Opening

- Opening a **writer** keeps the full check. A writer deletes files that the selected commit does not reference, so it must not select a commit on less evidence.
- Opening a **searcher** checks the commit, the segment metadata, the required files, and each file's header, footer and lengths. Files of up to 64 KB are read in full. Missing, empty and cut-off files still fail at once, with the fallback and the rejection reasons of ADR054.
- Files without a canonical frame have no checksum. They are validated at opening, as now.
- The contents of the remaining files are checked in the background.

### The background check

- A directory remembers which files have been checked. An entry holds the name, length and last write time, so a replaced file is checked again. Files written through the directory are recorded when they are completed, because their checksum was worked out from the bytes as they were written. A full check by a writer records every file it read.
- One thread per directory goes through the files that are not yet recorded, with the term dictionaries first. It runs at below normal priority, reads in 64 KB steps, pauses to stay under a speed limit, and ends when the list is empty.
- The thread holds a snapshot lease while it reads a file. It stops at the next step when the last searcher closes or the file is no longer needed.
- A new commit adds only its new files.
- A failure to read a file is not damage. It is recorded, and the file is tried again after the next refresh.
- The browser has no threads to spare, so opening there keeps the full check.

### Damage found after opening

- The damage is reported once per file through the activity source, a metric and an event on the owner that opened the index. Metric tags hold no file names, as in ADR054.
- Searches continue by default. A setting makes searches that use the segment fail instead.
- The commit in use does not change. Searches have already returned results from it, so falling back to an older commit would make documents disappear without an error.

### Merges and backups

- A merge reads only files that its writer checked when it opened, or wrote itself, so it needs no further check.
- A backup checks each file that is not yet recorded before it copies it, and refuses to copy a damaged file.

### Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| When to check | In the background | Or all at opening, as in 4.2, or not at all |
| Speed limit | 100 MB a second | Zero means no limit. The default is confirmed by measurement before release |
| On damage | Report | Or fail searches that use the segment |

## Rationale

- Opening time should depend on the number of files, not on their size. Applications that restart often pay the full check every time for files that did not change.
- Checking in the background finds the same damage, later. Turning the check off by default would open just as fast, but would find nothing.
- Checking each block when it is first read would find damage before it reaches a result. It needs a checksum per block, which changes the file formats, so it is left to 5.0.
- Continuing to search is the default because a damaged byte usually affects few documents, while stopping takes the whole segment offline. Users who prefer no answer to a possibly wrong one can choose it.
- A structural check is enough for a searcher after a crash. A durable commit is flushed to disk before it is published, and cut-off files are found by their footer. Without durable commits a file can have the right length and wrong contents. The background check then reports it, and the next writer falls back.

## Consequences

- A searcher can return results from a damaged file until the check reaches it. In 4.2 it would have refused to open or used an older commit. The setting restores that behaviour.
- The check brings the whole index through the page cache, which can push out pages that searches need. The effect on search times is measured with memory limited before the default speed is fixed.
- A directory keeps one small entry per file.
- `IndexRecovery.RecoverLatestCommit` keeps its full check for callers outside the library.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-23 | Proposed | Original proposal recorded. | 4.3.0 |
| 2026-12-23 | Accepted | Accepted as proposed. Searches continue by default when damage is found, and a structural check is enough for a searcher after a crash. | 4.3.0 |
