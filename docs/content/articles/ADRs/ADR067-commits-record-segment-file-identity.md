---
adr: ADR067
title: "Commits and segment metadata record what a segment's files should contain"
date: 2026-12-24
status: Accepted
version-added: v4.3.0
summary: "Each commit records a checksum of every segment's metadata file, and the metadata records the format version of every codec file, so damage outside a file's own checksum is found."
areas: [index, codecs, recovery, integrity]
relates-to: [ADR026, ADR036, ADR054, ADR066]
---

# ADR067: Commits and segment metadata record what a segment's files should contain

- **Date:** 2026-12-24
- **Status:** Accepted

## Context

Flipping every bit of every file of a small index, one at a time, showed two places where damage went unnoticed:

- **Segment metadata.** `seg_N.seg` is plain JSON without a checksum. A changed bit that still parses, such as one in a field name or a count, was used as if it were right.
- **The version number of a codec file.** The checksum of ADR026 covers the body of a file, not its header. A changed bit elsewhere in the header is refused, because the value is not a valid one. In a format that supports several versions, a changed version number can name another supported version, and the body is then read by the wrong rules. This was possible in `.dvs`, `.fdt`, `.fdx` and `.nrm` files.

Commit files already end with a checksum of their own.

## Decision

- Each segment state in a commit records `MetadataChecksum`, the CRC-32 of that segment's `.seg` file as UTF-8 text.
- Segment metadata records `FormatVersions`: the format version of each framed codec file, by file name after the segment ID. It is read back from the finished files, just before the metadata is written for the last time.
- Every reader that applies a commit's segment state compares the checksum: opening a searcher or a writer, `IndexValidator`, the format inspector, and backups of a snapshot. A mismatch is treated as any other damaged file, with the fallback and rejection reasons of ADR054.
- Opening an index and `IndexValidator` compare each file's version with the recorded one. This needs no further reads, because opening reads every header.
- Both values are optional. A missing one is not checked.
- Migration works both out again for the segments it rewrites.
- Numeric range files and vector graphs are not compared when an index opens. They only speed searches up, and a reader ignores a damaged one.

## Rationale

- **A trailer in the `.seg` file,** as commit files have, would stop earlier releases from reading it. Earlier releases ignore unknown JSON properties.
- **A new frame version whose checksum covers the header** would change every binary format, and earlier releases would refuse the files. The gap is a few bits per file, which a record outside the file covers as well.
- **Recording the versions in the metadata** keeps them with the files they describe, and the commit's checksum protects them.

## Consequences

- With the checks of ADR066, any single changed bit in a segment's files is found, apart from the marker of a numeric range file. A test flips them all.
- Indexes written by earlier releases open as before. The next commit records the checksums of all their metadata files. Their format versions are recorded when a merge or a migration rewrites the segment.
- Version 4.2.2 can read and commit to an index written by 4.3.0. Its commits drop the checksums, and the next 4.3.0 commit records them again.
- Editing a `.seg` file by hand makes the index unreadable. This was never supported.
- Finishing a segment opens each of its files once more to read the header.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-24 | Accepted | Original decision accepted. | 4.3.0 |
