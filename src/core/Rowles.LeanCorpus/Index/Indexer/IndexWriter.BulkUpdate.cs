using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    /// <summary>
    /// Replaces documents identified by distinct terms as one ordered batch. Each delete applies
    /// only to documents added before this call (ADR061), so no replacement in the batch can be
    /// removed by the batch's own deletes or by deletes queued earlier.
    /// </summary>
    /// <remarks>
    /// Each update is applied as a whole. If one fails while its document is being indexed, the updates before it stay
    /// and may be committed, and that document and the ones after it keep their old versions.
    /// </remarks>
    /// <param name="field">The indexed field used to identify existing documents.</param>
    /// <param name="updates">The distinct delete terms and their replacement documents, in input order.</param>
    /// <exception cref="ArgumentException">The field name is not valid or a delete term is repeated in the batch.</exception>
    public void UpdateDocuments(string field, IReadOnlyList<(string Term, LeanDocument Replacement)> updates)
    {
        FieldNameValidator.Validate(field, nameof(field));
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
            return;

        EnterIndexingOperation();
        try
        {
            HashSet<string> terms = new(StringComparer.Ordinal);
            // The caller's list is read once: a second reading could fail or differ after deletes are queued.
            string[] deletes = new string[updates.Count];
            LeanDocument[] replacements = new LeanDocument[deletes.Length];
            for (int i = 0; i < deletes.Length; i++)
            {
                (string term, LeanDocument replacement) = updates[i];
                ArgumentNullException.ThrowIfNull(term);
                if (!terms.Add(term))
                    throw new ArgumentException("A replacement batch requires distinct delete terms.", nameof(updates));
                ValidateDocument(replacement);
                deletes[i] = term;
                replacements[i] = replacement;
            }

            lock (_writeLock)
            {
                DwptManager.ValidateDocumentBatch(this, replacements);
                ValidateVectorDimensions(replacements);
                // Each delete is queued with its own replacement, so a failure keeps the old version. All of them take the
                // number of the first, which comes before every replacement.
                long sequence = 0;
                for (int i = 0; i < deletes.Length; i++)
                {
                    string term = deletes[i];
                    DwptManager.ReplaceDocument(this, replacements[i], () =>
                    {
                        if (sequence == 0)
                            sequence = _admissionSequence.Next();
                        QueueDeleteAt(sequence, field, term, isSoftDelete: false);
                    });
                }
            }

            ThrottleForMerge();
        }
        finally
        {
            ExitIndexingOperation();
        }
    }
}
