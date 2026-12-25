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
        for (int newDocId = 0; newDocId < plan.TotalDocs; newDocId++)
        {
            if (checkpoint is not null && (newDocId & (CheckpointInterval - 1)) == CheckpointInterval - 1)
                checkpoint();
            var document = plan.DocumentMap.Documents[newDocId];
            storedWriter.AddDocument(document.Reader.GetStoredFieldValues(document.OldDocId));
            if (termVectorWriter is not null)
                termVectorWriter.AddDocument(document.Reader.HasTermVectors
                    ? document.Reader.GetTermVectors(document.OldDocId) : null);
            SegmentMergeSpatialWriter.CopyDocument(document, newDocId, spatial);
        }
    }
}
