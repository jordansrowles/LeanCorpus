using System.Diagnostics;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    #region Queueing

    /// <summary>
    /// Queues a term delete numbered after every document already added (ADR061). Caller holds
    /// <see cref="WriteLock"/>. Hard deletes always win over soft deletes for the same document.
    /// </summary>
    private void QueueDelete(string field, string term, bool isSoftDelete)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "QueueDelete requires the caller to hold the write lock.");
        int ordinal = GetFieldOrdinal(field);
        byte[] termUtf8 = System.Text.Encoding.UTF8.GetBytes(term);
        byte[] prefixUtf8 = _deleteQueue.GetPrefix(ordinal)
            ?? System.Text.Encoding.UTF8.GetBytes(field + '\0');

        if (_deleteQueue.Queue(ordinal, termUtf8, prefixUtf8, isSoftDelete, _admissionSequence.Next()))
            _contentChangedSinceCommit = true;
    }

    /// <summary>
    /// Queues a query delete numbered after every document already added. A
    /// <see cref="TermQuery"/> uses the term path. Caller holds <see cref="WriteLock"/>.
    /// </summary>
    private void QueueQueryDelete(Query query, bool isSoftDelete)
    {
        if (query is TermQuery termQuery)
        {
            QueueDelete(termQuery.Field, termQuery.Term, isSoftDelete);
            return;
        }

        Debug.Assert(_writeLock.IsHeldByCurrentThread, "QueueQueryDelete requires the caller to hold the write lock.");
        _deleteQueue.QueueQuery(query, isSoftDelete, _admissionSequence.Next());
        _contentChangedSinceCommit = true;
    }

    #endregion

    #region Public deletes

    /// <summary>Deletes every document containing the query's term, added before this call.</summary>
    /// <param name="query">The field and term identifying the documents.</param>
    public void DeleteDocuments(TermQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.DeleteQueue);
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailed();
        lock (_writeLock)
        {
            QueueDelete(query.Field, query.Term, isSoftDelete: false);
        }
    }

    /// <summary>Deletes every document matching <paramref name="query"/>, added before this call.</summary>
    /// <param name="query">
    /// The query selecting the documents. It is evaluated when deletes are applied (at the next
    /// commit or near-real-time refresh), so it must not be changed after this call.
    /// </param>
    /// <exception cref="NotSupportedException">
    /// The query ranks or limits its matches across the whole index (vector, more-like-this or
    /// reciprocal rank fusion queries), or cannot be executed.
    /// </exception>
    public void DeleteDocuments(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var activity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.DeleteQueue);
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailed();
        ValidateDeleteQuery(query);
        lock (_writeLock)
        {
            QueueQueryDelete(query, isSoftDelete: false);
        }
    }

    /// <summary>Soft deletes every document containing the query's term, added before this call.</summary>
    /// <param name="query">The field and term identifying the documents.</param>
    /// <exception cref="InvalidOperationException">Soft deletes are not enabled.</exception>
    public void SoftDeleteDocuments(TermQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailed();
        ThrowIfSoftDeletesDisabled();

        lock (_writeLock)
        {
            QueueDelete(query.Field, query.Term, isSoftDelete: true);
        }
    }

    /// <summary>Soft deletes every document matching <paramref name="query"/>, added before this call.</summary>
    /// <param name="query">
    /// The query selecting the documents. It is evaluated when deletes are applied, so it must
    /// not be changed after this call.
    /// </param>
    /// <exception cref="InvalidOperationException">Soft deletes are not enabled.</exception>
    /// <exception cref="NotSupportedException">
    /// The query ranks or limits its matches across the whole index, or cannot be executed.
    /// </exception>
    public void SoftDeleteDocuments(Query query)
    {
        ArgumentNullException.ThrowIfNull(query);
        ThrowIfClosingOrDisposed();
        ThrowIfIndexingFailed();
        ThrowIfSoftDeletesDisabled();
        ValidateDeleteQuery(query);

        lock (_writeLock)
        {
            QueueQueryDelete(query, isSoftDelete: true);
        }
    }

    /// <summary>
    /// Rejects a query that cannot be evaluated segment by segment when deletes are applied, so it
    /// fails at the call rather than at every later commit.
    /// </summary>
    internal void ValidateDeleteQuery(Query query)
    {
        if (query is TermQuery)
            return;

        // An empty searcher applies the same composition rules as a search (ADR049) without
        // opening any segment.
        using (var searcher = new IndexSearcher(_directory, Array.Empty<SegmentInfo>(), new IndexSearcherConfig
               {
                   CodecCatalog = _config.CodecCatalog,
                   CompatibilityMode = _config.CompatibilityMode,
               }))
        {
            searcher.ValidateQueryComposition(query);
        }

        var detector = new RankedQueryDetector();
        query.Visit(detector);
        if (detector.Found is { } ranked)
            throw new NotSupportedException(
                $"{ranked.GetType().Name} ranks or limits its matches across the whole index and cannot select documents to delete. " +
                "Delete the matching documents by term or by a filtering query instead.");
    }

    /// <summary>Finds a query whose matches depend on whole-index ranking rather than on each document.</summary>
    private sealed class RankedQueryDetector : QueryVisitor
    {
        public Query? Found { get; private set; }

        public override QueryVisitor GetSubVisitor(Occur occur, Query parent)
        {
            Check(parent);
            return this;
        }

        public override void VisitLeaf(Query query) => Check(query);

        private void Check(Query query)
        {
            if (Found is null && query is VectorQuery or MoreLikeThisQuery or RrfQuery)
                Found = query;
        }
    }

    private void ThrowIfSoftDeletesDisabled()
    {
        if (!_config.SoftDeletesEnabled)
            throw new InvalidOperationException(
                "SoftDeletesEnabled must be true in IndexWriterConfig to use SoftDeleteDocuments.");
    }

    #endregion

    #region Application

    /// <summary>
    /// Applies the whole queue to every segment and releases it. Caller holds
    /// <see cref="WriteLock"/> and has flushed and published every buffered document, so no
    /// document admitted before a queued delete remains outside the segment set.
    /// </summary>
    internal void ApplyAllPendingDeletes()
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "ApplyAllPendingDeletes requires the caller to hold the write lock.");
        if (_deleteQueue.Count > 0)
        {
            DeletionApplier.ApplyPendingDeletions(
                _deleteQueue, _committedSegments, _segmentDeleteFilters,
                _directory, _commitGeneration, _config.Metrics,
                _config.CodecCatalog, _config.CompatibilityMode);
            _deleteQueue.Clear();
        }

        // With the queue empty, every later delete follows every segment document.
        _segmentDeleteFilters.Clear();
    }

    /// <summary>
    /// Applies the queue to <paramref name="segments"/> only, leaving it queued for the rest, and
    /// records that those segments reflect every delete issued so far. Used before a merge
    /// combines segments whose per-document admission numbers it cannot carry.
    /// Caller holds <see cref="WriteLock"/>.
    /// </summary>
    /// <returns>The admission number the segments are resolved through, or zero when nothing was queued.</returns>
    internal long ResolvePendingDeletes(IReadOnlyList<SegmentInfo> segments)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "ResolvePendingDeletes requires the caller to hold the write lock.");
        if (_deleteQueue.Count == 0)
            return 0;

        long resolvedThrough = _admissionSequence.Current;
        DeletionApplier.ApplyPendingDeletions(
            _deleteQueue, segments, _segmentDeleteFilters,
            _directory, _commitGeneration, _config.Metrics,
            _config.CodecCatalog, _config.CompatibilityMode);
        foreach (var segment in segments)
            _segmentDeleteFilters.MarkResolved(segment.SegmentId, resolvedThrough);
        return resolvedThrough;
    }

    /// <summary>
    /// Retains a newly published segment's admission numbers while deletes are queued. Without
    /// queued deletes every later delete follows its documents, so nothing is retained.
    /// Caller holds <see cref="WriteLock"/>.
    /// </summary>
    internal void RetainAdmissionSequences(SegmentInfo segment, long[]? docSequences)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "RetainAdmissionSequences requires the caller to hold the write lock.");
        if (docSequences is not null && _deleteQueue.Count > 0)
            _segmentDeleteFilters.Retain(segment.SegmentId, docSequences);
    }

    #endregion
}
