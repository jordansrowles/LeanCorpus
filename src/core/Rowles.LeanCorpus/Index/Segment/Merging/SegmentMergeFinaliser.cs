using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Index.Segment.Merging;

/// <summary>Owns destination preparation and registered-file cleanup.</summary>
internal static class SegmentMergeFinaliser
{
    internal static SegmentInfo Finish(SegmentMergePlan plan, List<VectorFieldInfo> mergedVectorFields,
        MMapDirectory directory, CodecCatalog catalog, bool useCompoundFile,
        Diagnostics.CompoundPackAccumulator? packStatistics = null,
        Diagnostics.IStoreCheckpointSink? checkpoints = null)
    {
        LiveDocs? mergedLiveDocs = null;
        if (plan.SoftDeletes.Count > 0)
        {
            mergedLiveDocs = new LiveDocs(plan.TotalDocs);
            foreach (var (docId, timestamp) in plan.SoftDeletes)
                mergedLiveDocs.SoftDelete(docId, timestamp);
            LiveDocs.Serialise(plan.BasePath + ".del", mergedLiveDocs);
        }

        var mergedInfo = new SegmentInfo
        {
            SegmentId = plan.SegmentId,
            DocCount = plan.TotalDocs,
            LiveDocCount = mergedLiveDocs?.LiveCount ?? plan.TotalDocs,
            CommitGeneration = plan.CommitGeneration,
            // A merge never launders collapsed positions: it is marked only when every source is.
            PositionContract = plan.Segments.All(static segment => segment.HasPositionContract)
                ? SegmentInfo.CurrentPositionContract
                : null,
            // Children in an older segment may be documents added on their own, and still may be after merging.
            MarksEveryBlock = plan.Segments.All(segment => segment.MarksEveryBlock || plan.Readers[segment.SegmentId].GetParentBitSet() is null),
            FieldNames = plan.FieldNames.ToList(),
            // A merged segment serves a usage for a field only when every source holding the field did. An imported
            // segment from before usages were recorded serves what its doc values allow.
            FieldUsages = Rowles.LeanCorpus.Index.Indexer.FieldUsages.Intersect(
                plan.Segments.Select(segment => (IReadOnlyDictionary<string, Rowles.LeanCorpus.Index.Indexer.FieldUsage>?)segment.FieldUsages
                    ?? Rowles.LeanCorpus.Index.Indexer.FieldUsages.Infer(plan.Readers[segment.SegmentId], segment.FieldNames)),
                field => plan.Readers.Values.Any(reader => Rowles.LeanCorpus.Index.Indexer.FieldUsages.HasNumbers(reader, field))),
            IndexSortFields = plan.IndexSortFields?.ToList(),
            VectorFields = mergedVectorFields,
            SpatialFields = plan.SpatialFields.ToList(),
            EarliestSoftDeleteTimestamp = mergedLiveDocs?.EarliestSoftDeleteTimestamp,
        };
        checkpoints?.Reach(Diagnostics.StoreCheckpoint.SegmentFilesComplete);
        if (useCompoundFile && SegmentFileSet.Pack(directory.DirectoryPath, plan.SegmentId, catalog,
                Diagnostics.CompoundPackOrigin.Merge, packStatistics, checkpoints))
            mergedInfo.IsCompoundFile = true;
        SegmentFlusher.RefreshSegmentSize(mergedInfo, directory.DirectoryPath, catalog);

        SegmentStats mergedStats;
        using (var statisticsReader = new SegmentReader(directory, mergedInfo, catalog))
            mergedStats = SegmentStats.FromSegmentReader(statisticsReader);
        mergedStats.WriteTo(SegmentStats.GetStatsPath(directory.DirectoryPath, plan.SegmentId));

        return mergedInfo;
    }

    internal static void Cleanup(MMapDirectory directory, string segmentId, CodecCatalog catalog)
    {
        try
        {
            SegmentFileSet.Enumerate(directory.DirectoryPath, segmentId, catalog)
                .DeleteAllOwnedFiles(directory, "failed merge destination cleanup");
        }
        catch (Exception exception)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "failed merge destination inventory");
        }
    }
}
