# Update and delete

## Delete by term or query

```csharp
writer.DeleteDocuments(new TermQuery("id", "abc-123"));

var stale = new BooleanQuery.Builder()
    .Add(new TermQuery("status", "archived"), Occur.Must)
    .Add(new TermQuery("pinned", "true"), Occur.MustNot)
    .Build();
writer.DeleteDocuments(stale);

writer.Commit();
```

Deletes are queued and applied at the next commit, or when a near-real-time reader is opened
with `GetNrtSegments()`. A `TermQuery` delete looks the term up directly. Any other query is
evaluated once over the whole index when the delete is applied, exactly as a search over the same
segments would match it, including fuzzy and other expanding queries whose expansion limit spans
the index. Do not change a query object after passing it to the writer.

Queries that rank or limit their matches across the index (`VectorQuery`, `MoreLikeThisQuery`
and `RrfQuery`) cannot select documents to delete. They are rejected with
`NotSupportedException` when passed to `DeleteDocuments`, `SoftDeleteDocuments` or
`UpdateDocuments`, including when a custom query rewrites to one or contains one, and nothing is
queued.

A term with half a surrogate pair cannot be stored, so deletes and updates refuse it with an `ArgumentException`.

A delete applies only to documents added before it. A document added after the delete survives
even when it matches, including across automatic flushes and concurrent producers:

```csharp
writer.DeleteDocuments(new TermQuery("id", "abc-123"));
writer.AddDocument(doc); // doc has id abc-123 and survives the commit
writer.Commit();
```

## Update (delete-then-add)

```csharp
var doc = new LeanDocument();
doc.Add(new StringField("id", "abc-123"));
doc.Add(new TextField("body", "Updated content"));

writer.UpdateDocument("id", "abc-123", doc);
writer.Commit();
```

The delete and add land in the same commit. Readers never see a window where the document is
missing. Updates do not flush buffered documents, so many updates before a commit build normal
sized segments rather than one segment per update.

## Update by query

```csharp
var replacement = new LeanDocument();
replacement.Add(new StringField("id", "abc-123"));
replacement.Add(new TextField("body", "Replacement content"));

writer.UpdateDocuments(new TermQuery("id", "abc-123"), replacement);
writer.Commit();
```

`UpdateDocuments` accepts any query that `DeleteDocuments` accepts and replaces exactly the
documents that query matches: every `Must` clause must match and `MustNot` clauses exclude
documents. The replacement is not deleted even when it matches the query.

To replace many documents identified by distinct terms in one call, use
`UpdateDocuments(field, updates)`.

## When a document cannot be indexed

An analyser, tokeniser, filter or character filter can throw part way through a document. The exception reaches the
caller, that document is left out, and the writer goes on with everything else it holds:

- `AddDocumentBlock` leaves out the whole block, so no child joins another parent.
- `UpdateDocument` and `UpdateDocuments` delete nothing, so the old version stays.
- `UpdateDocuments(field, updates)`, `AddDocuments` and the asynchronous methods keep the documents before the failed
  one. `AddDocumentsConcurrent` can also keep some of those after it.

The words already read from the document take up space until the next merge, as those of a deleted document do.

If the writer itself fails, for example because a segment cannot be written, it cannot be used again: dispose it and open
a new one, which starts from the last commit.

## Sequence numbers (removed)

LeanCorpus 5.0 removes `IndexWriterConfig.TrackSequenceNumbers`, `IndexWriter.NextSequenceNumber`
and the segment `MinSequenceNumber` and `MaxSequenceNumber` properties, which 4.2 deprecated.
The ranges they recorded followed flush order, not document admission order, so they could not
identify which documents changed or resume a replication stream. Delete ordering uses an
internal admission order that is not persisted; see ADR061. Segments written with the ranges
still open, and the ranges are dropped when the segment metadata is next written.

## Soft deletes

Mark documents deleted without immediately removing them:

```csharp
var config = new IndexWriterConfig
{
    SoftDeletesEnabled = true,
    SoftDeleteRetentionSeconds = TimeSpan.FromHours(24).TotalSeconds,
};

writer.SoftDeleteDocuments(new TermQuery("id", "abc-123"));
writer.SoftDeleteDocuments(new PrefixQuery("id", "draft-"));
writer.Commit();
```

Soft deletes follow the same ordering as hard deletes, and a hard delete wins over a soft delete
of the same document applied with it, in either call order. A hard `TermQuery` delete also removes
a document soft deleted earlier, so retention no longer keeps it. A hard delete by any other query
matches only documents a search can see, which excludes soft-deleted ones. Soft-deleted documents are excluded from results but retained until the retention period expires and a merge reclaims them. A writer opened without `SoftDeletesEnabled` keeps every document that was soft deleted before.

## AddIndexes

Merge segments from another index without re-analysing. Its text must have been analysed as this writer would do it:
otherwise, or if it was written by LeanCorpus 3.x or earlier, `AddIndexes` throws an `AnalysisIdentityMismatchException` and
changes nothing. Reindex it, or set `AcceptAnalysisIdentityChanges` to import its terms as they are.

```csharp
var sourceDir = new MMapDirectory("/path/to/other/index");
writer.AddIndexes(sourceDir);
writer.Commit();
```


Useful for restoring archived segments, merging partitioned indexes, or bootstrapping from a snapshot.

## Two-phase commit

`PrepareCommit()` stages all pending changes without making them visible to readers:

```csharp
writer.AddDocument(doc1);
writer.AddDocument(doc2);
writer.PrepareCommit();

// Changes are staged but not visible yet.
// Rollback() would discard them.

writer.Commit(); // Makes the staged changes visible
```

Use `PrepareCommit()` when you need atomic visibility: add several documents, stage the commit, then either publish or roll back as a unit. Readers never see a partial batch.

Changes made after `PrepareCommit()` belong to the next commit, whichever way this one ends. `Rollback()` keeps them, including both halves of an update: the old version stays visible until the next `Commit()` publishes the new one. Before 4.3, a rollback could drop those changes.

A prepared commit that is never committed is rolled back. Disposing the writer rolls it back, and after a crash the next writer to open the index discards it, so the index stays at the last commit. Before 4.2.2, the next writer published it.

## ForceMerge

Reduce the number of segments in the index:

```csharp
writer.ForceMerge(maxSegments: 1);
```

`ForceMerge` consolidates segments down to `maxSegments`. A single-segment merge eliminates all deleted documents and produces the smallest possible index. Merges are I/O-intensive, so call it during maintenance windows, not on every commit. `ForceMerge(1)` and `Compact()` also rewrite an index that is already one segment if that removes deleted documents. Before 4.3 they left it alone, so the space was never reclaimed. Soft-deleted documents are kept until their retention time ends, so they do not cause a rewrite. With a higher `maxSegments`, an index already within the limit is left as it is. Segments in which every document is deleted are removed by the next merge that includes them.

If a background merge cannot write its output, for example because the disk is full, the merge is dropped and tried again later. The writer stays usable. A merge that finds a missing or damaged file still stops the writer.

Documents can be deleted while a background merge runs. The merge is kept and the deletes move to the merged segment, so those documents stay hidden and a later merge reclaims their space. Before 4.3, such a merge was thrown away and started again.

`ForceMerge` splits the segments into at most `maxSegments` contiguous groups of similar document count and merges the groups concurrently, up to `MaxConcurrentMerges`. Contiguous groups keep global document order. If a held snapshot protects some segments, those segments are left in place and the remaining ones are merged.

`ForceMerge` and `Compact` publish a commit before they delete anything:

- Documents added since the last commit are flushed and become durable alongside merged segments, pending deletions and adopted background merges as a new commit generation, under the same durability rules as `Commit()`. Like `Commit()`, these calls publish changes that `Rollback()` can no longer discard.
- Segments that were merged away are deleted only after that commit is published, and only if no commit kept by the `DeletionPolicy` and no held snapshot still references them. A crash at any point leaves the previous commit or the new one readable.
- A call that changes nothing writes nothing. If publication fails, retrying the call or calling `Commit()` publishes the merged state.
- Both throw `InvalidOperationException` while a prepared commit is pending; call `Commit()` or `Rollback()` first.

## Background merges and disposal

Background merges run while documents are added, after each segment is written, and after commits and `GetNrtSegments()`. They continue on their own: when a merge's output is adopted, the merge policy is consulted again. Merged output is not durable until the next `Commit()`, `ForceMerge` or `Compact`. In a browser, merges only run at a commit. Before 4.4 that was so everywhere, so a large load with one commit at the end kept every segment it had written.

A merge deletes its sources at once if no commit and no held snapshot uses them. Otherwise they go after a later commit. Segments returned by `GetNrtSegments()` also keep their files until the next commit, so open a searcher on them before that, or hold a snapshot.

Merging while loading takes processor time: a load of 400,000 documents took about a fifth longer and left half as many segments, which made most searches faster. To load as fast as possible and merge once at the end, use `NoMergePolicy.Instance` for the load, then open a writer with the default policy and call `ForceMerge(n)`.

The default `TieredMergePolicy(10)` groups segments by size, each tier ten times larger than the one below, and merges ten segments of the lowest full tier. Each byte is therefore rewritten about once per tier, and an index settles at up to about ten segments per tier rather than one. A segment with at least `DeletesPctAllowed` (20%) of its documents deleted is merged with the smallest other segment of its tier or a lower one, so deletes in a small segment never rewrite a large one. Soft-deleted documents that must still be kept do not count as deleted. Before 4.2.2 the policy counted every segment together, so it merged the whole index whenever ten segments existed or any segment passed the deletion limit. Call `ForceMerge` to reach fewer segments.

`Dispose()` does not commit. It cancels running merges, which stop at their next checkpoint, and deletes merge output that no commit references. To keep the result of background merges, wait for them and commit before disposing:

```csharp
writer.WaitForMerges(cancellationToken);
writer.Commit();
writer.Dispose();
```

`WaitForMerges` returns when no background merge is running, including merges scheduled while it waits. If other threads keep adding documents, that can take as long as they do. Cancelling the wait does not cancel the merges. `PrepareCommit`, `ForceMerge` and `Compact` also wait for running merges, but no new one starts while they do.


## See also

- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.DeleteDocuments(Rowles.LeanCorpus.Search.Queries.TermQuery)>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.DeleteDocuments(Rowles.LeanCorpus.Search.Query)>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.UpdateDocuments(Rowles.LeanCorpus.Search.Query,Rowles.LeanCorpus.Document.LeanDocument)>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.UpdateDocument(System.String,System.String,Rowles.LeanCorpus.Document.LeanDocument)>
