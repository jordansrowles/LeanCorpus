namespace Rowles.LeanCorpus.Index.Segment;

internal readonly record struct SegmentReaderCacheResourceUsage(
    long PostingsAndTermsBytes,
    long NormsAndLengthsBytes,
    long StoredFieldsBytes,
    long TermVectorsBytes,
    long DocValuesBytes,
    long NumericIndexesBytes,
    long SpatialIndexesBytes,
    long VectorsBytes,
    long LiveDocsAndParentsBytes,
    long OtherBytes,
    long MappedVectorBytes = 0,
    long MappedFileBytes = 0)
{
    // MappedVectorBytes and MappedFileBytes are reported but deliberately not part of TotalBytes,
    // the weighed budget.
    internal long TotalBytes => PostingsAndTermsBytes + NormsAndLengthsBytes + StoredFieldsBytes
        + TermVectorsBytes + DocValuesBytes + NumericIndexesBytes + SpatialIndexesBytes
        + VectorsBytes + LiveDocsAndParentsBytes + OtherBytes;

    public static SegmentReaderCacheResourceUsage operator +(
        SegmentReaderCacheResourceUsage left,
        SegmentReaderCacheResourceUsage right)
        => new(
            left.PostingsAndTermsBytes + right.PostingsAndTermsBytes,
            left.NormsAndLengthsBytes + right.NormsAndLengthsBytes,
            left.StoredFieldsBytes + right.StoredFieldsBytes,
            left.TermVectorsBytes + right.TermVectorsBytes,
            left.DocValuesBytes + right.DocValuesBytes,
            left.NumericIndexesBytes + right.NumericIndexesBytes,
            left.SpatialIndexesBytes + right.SpatialIndexesBytes,
            left.VectorsBytes + right.VectorsBytes,
            left.LiveDocsAndParentsBytes + right.LiveDocsAndParentsBytes,
            left.OtherBytes + right.OtherBytes,
            left.MappedVectorBytes + right.MappedVectorBytes,
            left.MappedFileBytes + right.MappedFileBytes);

    public static SegmentReaderCacheResourceUsage operator -(
        SegmentReaderCacheResourceUsage left,
        SegmentReaderCacheResourceUsage right)
        => new(
            left.PostingsAndTermsBytes - right.PostingsAndTermsBytes,
            left.NormsAndLengthsBytes - right.NormsAndLengthsBytes,
            left.StoredFieldsBytes - right.StoredFieldsBytes,
            left.TermVectorsBytes - right.TermVectorsBytes,
            left.DocValuesBytes - right.DocValuesBytes,
            left.NumericIndexesBytes - right.NumericIndexesBytes,
            left.SpatialIndexesBytes - right.SpatialIndexesBytes,
            left.VectorsBytes - right.VectorsBytes,
            left.LiveDocsAndParentsBytes - right.LiveDocsAndParentsBytes,
            left.OtherBytes - right.OtherBytes,
            left.MappedVectorBytes - right.MappedVectorBytes,
            left.MappedFileBytes - right.MappedFileBytes);
}

internal readonly record struct SegmentReaderCacheResourceMetrics(
    int EntryCount,
    long EvictionCount,
    long RetainedBytes,
    long MaximumRetainedBytes,
    SegmentReaderCacheResourceUsage Resources);
