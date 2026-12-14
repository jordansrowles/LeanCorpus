namespace Rowles.LeanCorpus.Index.Indexer;

internal readonly record struct WriterSyncContext(IndexWriter Owner, WriterSyncPoint Point, int DocumentCount, int SegmentOrdinal, string? Detail);
