using System.Text.Json;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Core.QueryTranslation;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexExecutor
{
    /// <summary>How many times delete-by-query refreshes a stale snapshot before it gives up.</summary>
    private const int DeleteByQueryAttempts = 3;

    #region Get and multi-get

    /// <summary>Reads documents by identifier from the latest visible snapshot, in request order.</summary>
    internal async ValueTask<MultiGetResponse> GetDocumentsAsync(LocalIndexHandle index, IReadOnlyList<string> documentIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(documentIds);
        using IDisposable operation = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        using SearcherLease lease = index.Runtime.Searchers.AcquireLease();
        DocumentResponse[] documents = new DocumentResponse[documentIds.Count];
        for (int i = 0; i < documentIds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            documents[i] = ReadDocument(lease, documentIds[i]);
        }
        return new MultiGetResponse(documents, lease.CommitGeneration);
    }

    private static DocumentResponse ReadDocument(SearcherLease lease, string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return new DocumentResponse(documentId ?? string.Empty, false, null);
        TopDocs match = lease.Searcher.Search(new TermQuery(ServerDocumentMapper.DocumentIdField, documentId), 1);
        if (match.ScoreDocs.Length == 0)
            return new DocumentResponse(documentId, false, null);
        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(match.ScoreDocs[0].DocId);
        if (!stored.TryGetValue(ServerDocumentMapper.RawDocumentField, out IReadOnlyList<string>? raw) || raw.Count == 0)
            return new DocumentResponse(documentId, true, null);
        using JsonDocument parsed = JsonDocument.Parse(raw[0]);
        return new DocumentResponse(documentId, true, parsed.RootElement.Clone());
    }

    #endregion

    #region Delete by query

    /// <summary>
    /// Deletes every document that matches a query. The matches are collected from a snapshot that is current with the
    /// writer while the write lock is held, so exactly the documents that match at that moment are deleted.
    /// </summary>
    internal async ValueTask<(LocalWriteResult Write, int Deleted)> DeleteByQueryAsync(LocalIndexHandle index, DeleteByQueryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query is null)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidDeleteRequest, "A query is required."));
        if (IsRankOnly(request.Query))
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidDeleteRequest, "Hybrid and more-like-this queries rank a top-k window and cannot select documents to delete."));
        using LocalIndexHandle.OperationLease operationLease = await index.EnterOperationWithLeaseAsync(cancellationToken).ConfigureAwait(false);
        if (index.Mode != LocalIndexOpenMode.ReadWrite)
            throw new InvalidOperationException("The selected local index is read-only.");
        IndexRuntime runtime = index.Runtime;

        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool commitRequired = false;
            long lastSequence = 0;
            int deleted = 0;
            bool current;
            lock (runtime.WriteLock)
            {
                using SearcherLease lease = runtime.Searchers.AcquireLease();
                current = runtime.PendingOperations == 0 && lease.CommitGeneration == runtime.Writer.CurrentCommitGeneration;
                if (current)
                {
                    string[] identifiers = CollectMatches(lease, runtime, index, request, cancellationToken);
                    foreach (string identifier in identifiers)
                    {
                        runtime.Writer.DeleteDocuments(new TermQuery(ServerDocumentMapper.DocumentIdField, identifier));
                        lastSequence = runtime.MarkWrite();
                    }
                    deleted = identifiers.Length;
                    commitRequired = deleted > 0
                        && (request.Refresh || request.Durability == RequestedWriteDurability.LocalFsync || runtime.PendingOperations >= _options.MaximumUncommittedOperations);
                }
            }

            if (!current)
            {
                if (attempt >= DeleteByQueryAttempts)
                    throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.WriteConflict, "Concurrent writes kept the index changing; retry the delete.", Retryable: true));
                // Publish pending writes so the next attempt sees every document the writer holds.
                _ = Commit(runtime, refresh: true, operationLease);
                continue;
            }

            LocalCommitReceipt? receipt = commitRequired ? Commit(runtime, request.Refresh, operationLease) : null;
            using SearcherLease visible = runtime.Searchers.AcquireLease();
            LocalWriteResult write = new([], deleted, receipt is not null, receipt, lastSequence, visible.CommitGeneration);
            return (write, deleted);
        }
    }

    private string[] CollectMatches(SearcherLease lease, IndexRuntime runtime, LocalIndexHandle index, DeleteByQueryRequest request, CancellationToken cancellationToken)
    {
        if (!ServerQueryTranslator.TryTranslate(request.Query, runtime.Schema, _options, index.Descriptor.Settings.DefaultField, index.Descriptor.Settings.MaximumQueryClauses, out Query? query, out ApiFailure? failure, DocumentResolver(lease, cancellationToken)))
            throw new LocalExecutionException(failure!);
        TopKDetector detector = new();
        query!.Visit(detector);
        if (detector.Found)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.InvalidDeleteRequest, "Vector queries rank a top-k window and cannot select documents to delete."));
        int count = lease.Searcher.Count(query);
        if (count > _options.MaximumDeleteByQueryDocuments)
            throw new LocalExecutionException(new ApiFailure(ApiFailureCodes.DeleteByQueryTooLarge,
                $"The query matches {count} documents; delete-by-query removes at most {_options.MaximumDeleteByQueryDocuments}. Narrow the query and repeat."));
        if (count == 0)
            return [];
        TopDocs matches = lease.Searcher.Search(query, count, cancellationToken);
        string[] identifiers = new string[matches.ScoreDocs.Length];
        int written = 0;
        foreach (ScoreDoc match in matches.ScoreDocs)
        {
            IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(match.DocId);
            if (stored.TryGetValue(ServerDocumentMapper.DocumentIdField, out IReadOnlyList<string>? values) && values.Count > 0)
                identifiers[written++] = values[0];
        }
        return written == identifiers.Length ? identifiers : identifiers[..written];
    }

    private static LocalCommitReceipt? Commit(IndexRuntime runtime, bool refresh, LocalIndexHandle.OperationLease operationLease) =>
        runtime.Commits.CommitUnderOperation(refresh, operationLease.PhysicalOperation) switch
        {
            CommitPublished published => published.Receipt,
            CommitFailed failed => throw new IOException(failed.Message, failed.Exception),
            _ => null
        };

    /// <summary>Finds vector leaves anywhere in a query, which select a top-k window rather than a set.</summary>
    private sealed class TopKDetector : QueryVisitor
    {
        internal bool Found { get; private set; }

        public override void VisitLeaf(Query query)
        {
            if (query is VectorQuery)
                Found = true;
        }
    }

    #endregion
}
