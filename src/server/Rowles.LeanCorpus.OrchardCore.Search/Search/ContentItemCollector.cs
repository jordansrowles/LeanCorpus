using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.OrchardCore.Search.Search;

/// <summary>
/// Keeps the best document of each content item while a search goes over its matches once. Documents with equal scores
/// are in the order of their document IDs.
/// </summary>
internal sealed class ContentItemCollector : ISideCollector
{
    private readonly Dictionary<string, (float Score, string DocumentId)> _items = new(StringComparer.Ordinal);

    /// <summary>Gets the number of content items found.</summary>
    public int Count => _items.Count;

    public void Collect(int globalDocId, float score, SegmentReader reader, int localDocId)
    {
        reader.TryGetSortedDocValue(LeanCorpusDocumentMapper.DocumentIdField, localDocId, out string documentId);
        if (!reader.TryGetSortedDocValue(LeanCorpusDocumentMapper.ContentItemIdField, localDocId, out string contentId))
            contentId = documentId;
        if (string.IsNullOrWhiteSpace(contentId))
            return;

        if (!_items.TryGetValue(contentId, out var best) || score > best.Score
            || (score.CompareTo(best.Score) == 0 && string.CompareOrdinal(documentId, best.DocumentId) < 0))
            _items[contentId] = (score, documentId);
    }

    /// <summary>Gets the content item IDs of one page, best first.</summary>
    public string[] GetPage(int start, int size)
        => size == 0 || start >= _items.Count
            ? []
            : [.. _items
                .OrderByDescending(static item => item.Value.Score)
                .ThenBy(static item => item.Value.DocumentId, StringComparer.Ordinal)
                .Skip(start)
                .Take(size)
                .Select(static item => item.Key)];
}
