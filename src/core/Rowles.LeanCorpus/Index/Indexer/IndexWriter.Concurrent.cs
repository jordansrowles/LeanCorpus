using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    /// <summary>Adds a batch through bounded concurrent DWPT producers.</summary>
    /// <remarks>
    /// This throughput-oriented API does not preserve input document-ID order.
    /// Use <see cref="AddDocuments(IReadOnlyList{LeanDocument})"/> when insertion
    /// order is required.
    /// </remarks>
    public void AddDocumentsConcurrent(IReadOnlyList<LeanDocument> documents)
    {
        DwptManager.AddDocumentsConcurrent(this, documents);
    }
}
