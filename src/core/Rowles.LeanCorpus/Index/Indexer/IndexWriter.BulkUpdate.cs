using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    /// <summary>
    /// Replaces documents identified by distinct terms as one ordered batch. Each delete applies
    /// only to documents added before this call (ADR061), so no replacement in the batch can be
    /// removed by the batch's own deletes or by deletes queued earlier.
    /// </summary>
    /// <param name="field">The indexed field used to identify existing documents.</param>
    /// <param name="updates">The distinct delete terms and their replacement documents, in input order.</param>
    /// <exception cref="ArgumentException">The field is empty or a delete term is repeated in the batch.</exception>
    public void UpdateDocuments(string field, IReadOnlyList<(string Term, LeanDocument Replacement)> updates)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
            return;

        EnterIndexingOperation();
        try
        {
            HashSet<string> terms = new(StringComparer.Ordinal);
            LeanDocument[] replacements = new LeanDocument[updates.Count];
            for (int i = 0; i < updates.Count; i++)
            {
                (string term, LeanDocument replacement) = updates[i];
                ArgumentNullException.ThrowIfNull(term);
                if (!terms.Add(term))
                    throw new ArgumentException("A replacement batch requires distinct delete terms.", nameof(updates));
                ValidateDocument(replacement);
                replacements[i] = replacement;
            }

            bool enteredCore = false;
            try
            {
                lock (_writeLock)
                {
                    DwptManager.ValidateDocumentBatch(this, replacements);
                    ValidateVectorDimensions(replacements);

                    foreach ((string term, _) in updates)
                        QueueDelete(field, term, isSoftDelete: false);

                    enteredCore = true;
                    AddDocuments(replacements);
                }
            }
            catch
            {
                if (enteredCore)
                    MarkIndexingFailed();
                throw;
            }
        }
        finally
        {
            ExitIndexingOperation();
        }
    }
}
