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
        => QueueDeleteAt(_admissionSequence.Next(), field, term, isSoftDelete);

    private void QueueDeleteAt(long sequence, string field, string term, bool isSoftDelete)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "QueueDelete requires the caller to hold the write lock.");
        int ordinal = GetFieldOrdinal(field);
        byte[] termUtf8 = System.Text.Encoding.UTF8.GetBytes(term);
        byte[] prefixUtf8 = _deleteQueue.GetPrefix(ordinal)
            ?? System.Text.Encoding.UTF8.GetBytes(field + '\0');

        _deletesSincePrepare?.Queue(ordinal, termUtf8, prefixUtf8, isSoftDelete, sequence);
        if (_deleteQueue.Queue(ordinal, termUtf8, prefixUtf8, isSoftDelete, sequence))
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
        long sequence = _admissionSequence.Next();
        _deletesSincePrepare?.QueueQuery(query, isSoftDelete, sequence);
        _deleteQueue.QueueQuery(query, isSoftDelete, sequence);
        _contentChangedSinceCommit = true;
    }

    #endregion

    #region Public deletes

    /// <summary>Deletes every document containing the query's term, added before this call.</summary>
    /// <param name="query">The field and term identifying the documents.</param>
    public void DeleteDocuments(TermQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidateDeleteTerm(query.Field, query.Term);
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
        ValidateDeleteTerm(query.Field, query.Term);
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
    /// Rejects a field that no document can have, and text that cannot be encoded. Deletes find a term by its field and text joined with a separator,
    /// so a field name containing it could name the term of another field.
    /// </summary>
    private static void ValidateDeleteTerm(string field, string term)
    {
        FieldNameValidator.Validate(field, nameof(field));
        ArgumentNullException.ThrowIfNull(term);
        ValidateEncodable(term);
    }

    /// <summary>
    /// Rejects half a surrogate pair. Encoding turns it into the replacement character, so the delete would remove
    /// the documents that have that character instead.
    /// </summary>
    private static void ValidateEncodable(string term)
    {
        ReadOnlySpan<char> rest = term;
        while (rest.IndexOfAnyInRange('\uD800', '\uDFFF') is >= 0 and int index)
        {
            if (index + 1 >= rest.Length || !char.IsSurrogatePair(rest[index], rest[index + 1]))
                throw new ArgumentException("The text of a delete must not contain half a surrogate pair, which cannot be encoded as UTF-8.", nameof(term));
            rest = rest[(index + 2)..];
        }
    }

    private sealed class DeleteTermVisitor : QueryVisitor
    {
        public override void ConsumeTerm(Query query, string field, string term) => ValidateEncodable(term);

        public override void ConsumeTerms(Query query, string field, IReadOnlyList<string> terms)
        {
            foreach (string term in terms)
                ValidateEncodable(term);
        }
    }

    /// <summary>
    /// Rejects a query that search cannot execute or that ranks across the whole index, so it
    /// fails at the call, with nothing queued, rather than at every later commit.
    /// </summary>
    internal void ValidateDeleteQuery(Query query)
    {
        if (query is TermQuery term)
        {
            ValidateDeleteTerm(term.Field, term.Term);
            return;
        }

        // An empty searcher applies the same composition and rewrite rules as a search (ADR049)
        // without opening any segment.
        using var searcher = new IndexSearcher(_directory, Array.Empty<SegmentInfo>(), new IndexSearcherConfig
        {
            CodecCatalog = _config.CodecCatalog,
            CompatibilityMode = _config.CompatibilityMode,
        });
        searcher.ValidateDeletionQuery(query);
        query.Visit(new DeleteTermVisitor());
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
    /// document admitted before a queued delete remains outside the segment set. After
    /// <see cref="BeginCut"/> the same holds for the documents and deletes before the cut, and only those are applied.
    /// </summary>
    internal void ApplyAllPendingDeletes()
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "ApplyAllPendingDeletes requires the caller to hold the write lock.");
        var deletes = _deletesBeforeCut ?? _deleteQueue;
        if (deletes.Count > 0)
        {
            DeletionApplier.ApplyPendingDeletions(
                deletes, _committedSegments, _segmentDeleteFilters,
                _directory, _commitGeneration, _config.Metrics,
                _config.CodecCatalog, _config.CompatibilityMode);
            deletes.Clear();
            _spatialKinds.DocumentsChanged();
        }

        if (_deletesBeforeCut is not null)
        {
            _deletesBeforeCut = null;
            _flushCoordinator.ReleaseLater();
        }

        // Every delete that is still queued, and every later one, follows every segment document.
        if (_deletesSincePrepare is not { Count: > 0 })
            _segmentDeleteFilters.Clear();
    }

    /// <summary>The number of queued deletes that <see cref="ApplyAllPendingDeletes"/> would apply.</summary>
    internal int DeletesToApply => (_deletesBeforeCut ?? _deleteQueue).Count;

    /// <summary>
    /// Whether deletes were queued after the cut whose deletes <see cref="ApplyAllPendingDeletes"/> has applied. They are
    /// changes that the commit being written does not have.
    /// </summary>
    internal bool HasDeletesAfterCut => _deleteQueue.Count > 0;

    /// <summary>
    /// Whether a delete is queued, or was made since a commit was prepared and must be applied again if that commit is
    /// rolled back.
    /// </summary>
    private bool HasOrderedDeletes => _deleteQueue.Count > 0 || _deletesBeforeCut is { Count: > 0 }
        || _deletesSincePrepare is { Count: > 0 };

    /// <summary>
    /// Starts keeping the deletes made after a commit was prepared, which are the ones still queued and every later one.
    /// Every earlier one has been applied to it. Caller holds <see cref="WriteLock"/>.
    /// </summary>
    internal void KeepDeletesSincePrepare()
    {
        _deletesSincePrepare = new PendingDeleteQueue();
        _deletesSincePrepare.Append(_deleteQueue);
        _segmentDeleteFilters.Clear();
    }

    /// <summary>Stops keeping deletes once the prepared commit is published. Caller holds <see cref="WriteLock"/>.</summary>
    internal void ForgetDeletesSincePrepare() => _deletesSincePrepare = null;

    /// <summary>
    /// Queues every delete made since the commit was prepared again, because rolling back returns to segments without
    /// them. Admission numbers keep them from reaching documents added later. Caller holds <see cref="WriteLock"/>.
    /// </summary>
    /// <returns>Whether there are any.</returns>
    internal bool RequeueDeletesSincePrepare()
    {
        if (_deletesSincePrepare is { } deletes)
            _deleteQueue = deletes;
        _deletesSincePrepare = null;
        return _deleteQueue.Count > 0;
    }

    /// <summary>
    /// Gives an adopted merge output the admission numbers of the source documents it kept, so
    /// queued deletes still apply only to documents admitted before them. Queued deletes are
    /// never applied to only some segments: a query is always evaluated over the whole index.
    /// Caller holds <see cref="WriteLock"/>.
    /// </summary>
    internal void CarryAdmissionSequences(
        IReadOnlyList<SegmentInfo> sources, SegmentInfo? merged, IReadOnlyDictionary<string, int[]>? documentMaps)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "CarryAdmissionSequences requires the caller to hold the write lock.");
        long[]? carried = null;
        foreach (var source in sources)
        {
            // A source without a filter holds only documents admitted before every queued delete.
            if (merged is null)
                break;
            if (_segmentDeleteFilters.Get(source.SegmentId) is not { } filter)
                continue;
            if (documentMaps is null || !documentMaps.TryGetValue(source.SegmentId, out var map))
                throw new InvalidOperationException($"Merge output '{merged.SegmentId}' has no document map for source '{source.SegmentId}'.");

            carried ??= new long[merged.DocCount];
            for (int oldDocId = 0; oldDocId < map.Length; oldDocId++)
            {
                int newDocId = map[oldDocId];
                if (newDocId < 0)
                    continue;
                long admitted = filter.DocSequences is { } sequences && oldDocId < sequences.Length
                    ? sequences[oldDocId]
                    : 0;
                carried[newDocId] = Math.Max(admitted, filter.ResolvedThrough);
            }
        }

        foreach (var source in sources)
            _segmentDeleteFilters.Remove(source.SegmentId);
        if (merged is not null && carried is not null && HasOrderedDeletes)
            _segmentDeleteFilters.Retain(merged.SegmentId, carried);
    }

    /// <summary>
    /// Retains a newly published segment's admission numbers while deletes are queued or kept. Without
    /// any, every later delete follows its documents, so nothing is retained.
    /// Caller holds <see cref="WriteLock"/>.
    /// </summary>
    internal void RetainAdmissionSequences(SegmentInfo segment, long[]? docSequences)
    {
        Debug.Assert(_writeLock.IsHeldByCurrentThread, "RetainAdmissionSequences requires the caller to hold the write lock.");
        if (docSequences is not null && HasOrderedDeletes)
            _segmentDeleteFilters.Retain(segment.SegmentId, docSequences);
    }

    #endregion
}
