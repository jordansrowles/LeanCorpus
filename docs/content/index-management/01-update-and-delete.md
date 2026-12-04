# Update and delete

## Delete by query

```csharp
writer.DeleteDocuments(new TermQuery("id", "abc-123"));
writer.Commit();
```

Deletes are buffered and applied at commit time.

## Update (delete-then-add)

```csharp
var doc = new LeanDocument();
doc.Add(new StringField("id", "abc-123"));
doc.Add(new TextField("body", "Updated content"));

writer.UpdateDocument("id", "abc-123", doc);
writer.Commit();
```

The delete and add land in the same commit. Readers never see a window where the document is missing.

## Update by query

```csharp
var replacement = new LeanDocument();
replacement.Add(new StringField("id", "abc-123"));
replacement.Add(new TextField("body", "Replacement content"));

writer.UpdateDocuments(new TermQuery("id", "abc-123"), replacement);
writer.Commit();
```

`UpdateDocuments` accepts any `Query`, not just `TermQuery`.

## Sequence numbers

Track document versions for change-data-capture and replication:

```csharp
var config = new IndexWriterConfig
{
    TrackSequenceNumbers = true,
};

// Each commit gets a monotonically increasing sequence number
long seq = writer.NextSequenceNumber;
writer.Commit();
```

Sequence numbers are persisted through commits and merges. Use them to identify which documents changed between two points in time, or to resume a replication stream from a known position.

## Soft deletes

Mark documents deleted without immediately removing them:

```csharp
var config = new IndexWriterConfig
{
    SoftDeletesEnabled = true,
    SoftDeleteRetentionSeconds = TimeSpan.FromHours(24).TotalSeconds,
};

writer.SoftDeleteDocuments(new TermQuery("id", "abc-123"));
writer.Commit();
```

Soft-deleted documents are excluded from results but retained until the retention period expires and a merge reclaims them.

## AddIndexes

Merge segments from another index without re-analysing:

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

## ForceMerge

Reduce the number of segments in the index:

```csharp
writer.ForceMerge(maxSegments: 1);
```

`ForceMerge` consolidates segments down to `maxSegments`. A single-segment merge eliminates all deleted documents and produces the smallest possible index. Merges are I/O-intensive, so call it during maintenance windows, not on every commit.

`ForceMerge` splits the segments into at most `maxSegments` contiguous groups of similar document count and merges the groups concurrently, up to `MaxConcurrentMerges`. Contiguous groups keep global document order. If a held snapshot protects some segments, those segments are left in place and the remaining ones are merged.

`ForceMerge` and `Compact` publish a commit before they delete anything:

- Documents added since the last commit are flushed and become durable alongside merged segments, pending deletions and adopted background merges as a new commit generation, under the same durability rules as `Commit()`. Like `Commit()`, these calls publish changes that `Rollback()` can no longer discard.
- Segments that were merged away are deleted only after that commit is published, and only if no commit kept by the `DeletionPolicy` and no held snapshot still references them. A crash at any point leaves the previous commit or the new one readable.
- A call that changes nothing writes nothing. If publication fails, retrying the call or calling `Commit()` publishes the merged state.
- Both throw `InvalidOperationException` while a prepared commit is pending; call `Commit()` or `Rollback()` first.

## Background merges and disposal

Background merges run after commits and continue on their own: when a merge's output is adopted, the merge policy is consulted again without waiting for another commit. Merged output is not durable until the next `Commit()`, `ForceMerge` or `Compact`.

`Dispose()` does not commit. It cancels running merges, which stop at their next checkpoint, and deletes merge output that no commit references. To keep the result of background merges, wait for them and commit before disposing:

```csharp
writer.WaitForMerges(cancellationToken);
writer.Commit();
writer.Dispose();
```

`WaitForMerges` returns when no background merge is running, including merges scheduled while it waits. Cancelling the wait does not cancel the merges.


## See also

- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.DeleteDocuments(Rowles.LeanCorpus.Search.Queries.TermQuery)>
- <xref:Rowles.LeanCorpus.Index.Indexer.IndexWriter.UpdateDocument(System.String,System.String,Rowles.LeanCorpus.Document.LeanDocument)>
