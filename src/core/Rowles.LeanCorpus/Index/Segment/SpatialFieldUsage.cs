using Rowles.LeanCorpus.Codecs.PackedBkd;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>Tells whether a segment's spatial field still has a value that a merge would keep.</summary>
internal static class SpatialFieldUsage
{
    internal static bool HasKeptValue(SegmentInfo info, SegmentReader reader, string field)
    {
        if (info.HasNothingToKeep)
            return false;
        // A merge keeps soft-deleted documents until their retention ends, so all of them count until then.
        bool keepsAll = info.EarliestSoftDeleteTimestamp.HasValue;
        var visitor = new KeptValueVisitor(reader, keepsAll);
        reader.IntersectPackedBkd(field, ref visitor);
        return visitor.Found || HasKeptOlderGeoPoint(reader, field, keepsAll);
    }

    private static bool HasKeptOlderGeoPoint(SegmentReader reader, string field, bool keepsAll)
    {
        if (SpatialPointFieldCompatibility.Resolve(reader, field) != SpatialPointFieldResolution.LegacyGeo)
            return false;
        string latitude = field + "_lat";
        for (int document = 0; document < reader.MaxDoc; document++)
        {
            if ((keepsAll || reader.IsLive(document)) && reader.TryGetNumericValue(latitude, document, out _))
                return true;
        }
        return false;
    }

    private struct KeptValueVisitor(SegmentReader reader, bool keepsAll) : IPackedBkdIntersectVisitor
    {
        internal bool Found { get; private set; }

        // One value is enough. Crossing cells are asked about one by one, so nothing more is read after it.
        public readonly PackedBkdCellRelation Compare(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum)
            => Found ? PackedBkdCellRelation.Outside : PackedBkdCellRelation.Crosses;

        public void Visit(int docId) => Found = Found || keepsAll || reader.IsLive(docId);

        public void Visit(int docId, ReadOnlySpan<byte> packedValue) => Visit(docId);
    }
}
