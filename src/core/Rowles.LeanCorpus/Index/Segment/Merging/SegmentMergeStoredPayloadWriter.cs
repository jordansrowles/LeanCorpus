using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.TermVectors;

namespace Rowles.LeanCorpus.Index.Segment.Merging;

/// <summary>Owns per-document stored payload streaming.</summary>
internal static class SegmentMergeStoredPayloadWriter
{
    /// <summary>Documents copied between cancellation checkpoints (a power of two).</summary>
    private const int CheckpointInterval = 1024;

    internal static void Write(SegmentMergePlan plan, CodecCatalog catalog,
        FieldCompressionPolicy compression, int blockSize,
        SegmentMergeDocValuesWriter.State columns, SegmentMergeVectorWriter.State vectors,
        SegmentMergeSpatialWriter.State spatial, Action? checkpoint = null)
    {
        bool anyTermVectors = plan.Readers.Values.Any(reader => reader.HasTermVectors);
        using var storedWriter = new StoredFieldsStreamWriter(
            plan.BasePath + ".fdt", plan.BasePath + ".fdx", blockSize, compression, catalog);
        using var termVectorWriter = anyTermVectors
            ? new TermVectorsStreamWriter(plan.BasePath + ".tvd", plan.BasePath + ".tvx") : null;
        foreach (var source in plan.DocumentMap.Sources)
        {
            SegmentMergeSpatialWriter.AccumulateSource(source, spatial);
            checkpoint?.Invoke();
            SegmentMergeDocValuesWriter.AccumulateSource(source, columns, checkpoint);
            checkpoint?.Invoke();
            SegmentMergeVectorWriter.AccumulateSource(source, vectors);
            checkpoint?.Invoke();
        }
        int copied = 0, runEnd = 0;
        for (int newDocId = 0; newDocId < plan.TotalDocs; newDocId++)
        {
            if (checkpoint is not null && (newDocId & (CheckpointInterval - 1)) == CheckpointInterval - 1)
                checkpoint();
            var document = plan.DocumentMap.Documents[newDocId];
            if (newDocId == copied)
            {
                if (newDocId == runEnd)
                    runEnd = FindRunEnd(plan.DocumentMap.Documents, newDocId);
                copied += document.Reader.CopyStoredFields(storedWriter, document.OldDocId, runEnd - newDocId);
            }
            if (termVectorWriter is not null)
                termVectorWriter.AddDocument(document.Reader.HasTermVectors
                    ? document.Reader.GetTermVectors(document.OldDocId) : null);
            SegmentMergeSpatialWriter.CopyDocument(document, newDocId, spatial);
        }
    }

    /// <summary>Returns the end of the documents, from the given one on, that follow each other in one source segment.</summary>
    private static int FindRunEnd(IReadOnlyList<SegmentMergeDocumentMap.MergeDocument> documents, int start)
    {
        var (_, reader, oldDocId) = documents[start];
        int end = start + 1;
        while (end < documents.Count && ReferenceEquals(documents[end].Reader, reader) && documents[end].OldDocId == oldDocId + (end - start))
            end++;
        return end;
    }
}
