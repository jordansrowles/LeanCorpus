using System.Buffers.Binary;

namespace Rowles.LeanCorpus.Codecs.PackedBkd.Internal;

internal static partial class PackedBkdBuilder
{
    private static int SelectSplitDimension(
        ReadOnlySpan<byte> minimum,
        ReadOnlySpan<byte> maximum,
        PackedBkdConfig config,
        ReadOnlySpan<int> parentSplits)
    {
        int selected = -1;
        ulong selectedSpan = 0;
        int maximumSplits = 0;
        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
            maximumSplits = Math.Max(maximumSplits, parentSplits[dimension]);

        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            ulong span = UnsignedSpan(
                minimum.Slice(dimension * config.BytesPerDimension, config.BytesPerDimension),
                maximum.Slice(dimension * config.BytesPerDimension, config.BytesPerDimension));
            if (span != 0 && parentSplits[dimension] < maximumSplits / 2)
                return dimension;
        }

        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            int offset = dimension * config.BytesPerDimension;
            ulong span = UnsignedSpan(
                minimum.Slice(offset, config.BytesPerDimension),
                maximum.Slice(offset, config.BytesPerDimension));
            if (selected < 0 || span > selectedSpan)
            {
                selected = dimension;
                selectedSpan = span;
            }
        }
        return Math.Max(0, selected);
    }

    private static ulong UnsignedSpan(ReadOnlySpan<byte> minimum, ReadOnlySpan<byte> maximum)
        => BinaryPrimitives.ReadUInt32BigEndian(maximum) - BinaryPrimitives.ReadUInt32BigEndian(minimum);

    private static void RadixSelectRange(
        int[] order,
        ReadOnlySpan<byte> records,
        int start,
        int count,
        int target,
        PackedBkdConfig config,
        int splitDimension,
        CancellationToken cancellationToken,
        int keyByte = 0)
    {
        int keyLength = checked(config.PackedBytesLength + sizeof(int));
        if (count < 2 || keyByte >= keyLength)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        Span<int> counts = stackalloc int[256];
        Span<int> starts = stackalloc int[256];
        Span<int> next = stackalloc int[256];
        counts.Clear();
        for (int i = start; i < start + count; i++)
        {
            if ((i & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            counts[GetKeyByte(records.Slice(order[i] * config.RecordBytes), config, splitDimension, keyByte)]++;
        }
        PartitionOrder(order, records, start, count, config, splitDimension, keyByte, counts, starts, next, cancellationToken);
        int bucket = 0;
        while (target >= starts[bucket] + counts[bucket])
            bucket++;
        if (counts[bucket] > 1)
            RadixSelectRange(order, records, starts[bucket], counts[bucket], target, config, splitDimension, cancellationToken, keyByte + 1);
    }

    private static void RadixSortRange(
        int[] order,
        ReadOnlySpan<byte> records,
        int start,
        int count,
        PackedBkdConfig config,
        int splitDimension,
        CancellationToken cancellationToken,
        int keyByte = 0)
    {
        int keyLength = checked(config.PackedBytesLength + sizeof(int));
        if (count < 2 || keyByte >= keyLength)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        Span<int> counts = stackalloc int[256];
        Span<int> starts = stackalloc int[256];
        Span<int> next = stackalloc int[256];
        counts.Clear();
        for (int i = start; i < start + count; i++)
        {
            if (((i - start) & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            counts[GetKeyByte(records.Slice(order[i] * config.RecordBytes), config, splitDimension, keyByte)]++;
        }
        PartitionOrder(order, records, start, count, config, splitDimension, keyByte, counts, starts, next, cancellationToken);
        for (int bucket = 0; bucket < counts.Length; bucket++)
            if (counts[bucket] > 1)
                RadixSortRange(order, records, starts[bucket], counts[bucket], config, splitDimension, cancellationToken, keyByte + 1);
    }

    private static void PartitionOrder(
        int[] order,
        ReadOnlySpan<byte> records,
        int start,
        int count,
        PackedBkdConfig config,
        int splitDimension,
        int keyByte,
        ReadOnlySpan<int> counts,
        Span<int> starts,
        Span<int> next,
        CancellationToken cancellationToken)
    {
        int offset = start;
        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            starts[bucket] = offset;
            next[bucket] = offset;
            offset += counts[bucket];
        }
        for (int bucket = 0; bucket < counts.Length; bucket++)
        {
            int end = starts[bucket] + counts[bucket];
            while (next[bucket] < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int position = next[bucket];
                int recordIndex = order[position];
                int recordBucket = GetKeyByte(records.Slice(recordIndex * config.RecordBytes), config, splitDimension, keyByte);
                if (recordBucket == bucket)
                {
                    next[bucket]++;
                    continue;
                }
                int target = next[recordBucket]++;
                (order[position], order[target]) = (order[target], order[position]);
            }
        }
    }

    private static void ComputeBounds(
        ReadOnlySpan<byte> records,
        int start,
        int count,
        PackedBkdConfig config,
        byte[] minimum,
        byte[] maximum,
        CancellationToken cancellationToken)
    {
        int firstRecord = checked(start * config.RecordBytes);
        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            int offset = checked(dimension * config.BytesPerDimension);
            records.Slice(firstRecord + offset, config.BytesPerDimension).CopyTo(minimum.AsSpan(offset, config.BytesPerDimension));
            records.Slice(firstRecord + offset, config.BytesPerDimension).CopyTo(maximum.AsSpan(offset, config.BytesPerDimension));
        }
        using var scan = Diagnostics.LeanCorpusActivitySource.Source.HasListeners()
            ? Diagnostics.LeanCorpusActivitySource.Source.StartActivity(
                Diagnostics.LeanCorpusActivitySource.PackedBkdBoundsScan,
                System.Diagnostics.ActivityKind.Internal,
                parentContext: default(System.Diagnostics.ActivityContext),
                tags: new System.Diagnostics.ActivityTagsCollection
                {
                    { "packed_bkd.build_path", "memory" },
                    { "packed_bkd.point_count", count },
                    { "packed_bkd.points_scanned", 1 },
                })
            : null;
        for (int point = 1; point < count; point++)
        {
            if ((point & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int recordOffset = checked((start + point) * config.RecordBytes);
            UpdateBounds(records.Slice(recordOffset), config, minimum, maximum);
        }
        scan?.SetTag("packed_bkd.points_scanned", count);
    }

    private static void ComputeBounds(
        ReadOnlySpan<byte> records,
        int[] order,
        int start,
        int count,
        PackedBkdConfig config,
        byte[] minimum,
        byte[] maximum,
        CancellationToken cancellationToken)
    {
        int firstRecord = checked(order[start] * config.RecordBytes);
        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            int offset = checked(dimension * config.BytesPerDimension);
            records.Slice(firstRecord + offset, config.BytesPerDimension).CopyTo(minimum.AsSpan(offset, config.BytesPerDimension));
            records.Slice(firstRecord + offset, config.BytesPerDimension).CopyTo(maximum.AsSpan(offset, config.BytesPerDimension));
        }
        for (int i = 1; i < count; i++)
        {
            if ((i & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            int recordOffset = checked(order[start + i] * config.RecordBytes);
            UpdateBounds(records.Slice(recordOffset), config, minimum, maximum);
        }
    }

    private static void ScanBounds(
        PackedBkdSpillRecordStore records,
        int start,
        int count,
        PackedBkdConfig config,
        byte[] minimum,
        byte[] maximum,
        CancellationToken cancellationToken)
    {
        Span<byte> record = stackalloc byte[config.RecordBytes];
        records.Read(start, record);
        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            int offset = checked(dimension * config.BytesPerDimension);
            record.Slice(offset, config.BytesPerDimension).CopyTo(minimum.AsSpan(offset, config.BytesPerDimension));
            record.Slice(offset, config.BytesPerDimension).CopyTo(maximum.AsSpan(offset, config.BytesPerDimension));
        }
        using var scan = Diagnostics.LeanCorpusActivitySource.Source.HasListeners()
            ? Diagnostics.LeanCorpusActivitySource.Source.StartActivity(
                Diagnostics.LeanCorpusActivitySource.PackedBkdBoundsScan,
                System.Diagnostics.ActivityKind.Internal,
                parentContext: default(System.Diagnostics.ActivityContext),
                tags: new System.Diagnostics.ActivityTagsCollection
                {
                    { "packed_bkd.build_path", "spill" },
                    { "packed_bkd.point_count", count },
                    { "packed_bkd.points_scanned", 1 },
                })
            : null;
        for (int i = 1; i < count; i++)
        {
            if ((i & 0x3ff) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            records.Read(start + i, record);
            UpdateBounds(record, config, minimum, maximum);
        }
        scan?.SetTag("packed_bkd.points_scanned", count);
    }

    private static void UpdateBounds(
        ReadOnlySpan<byte> record,
        PackedBkdConfig config,
        byte[] minimum,
        byte[] maximum)
    {
        for (int dimension = 0; dimension < config.IndexedDimensions; dimension++)
        {
            int offset = checked(dimension * config.BytesPerDimension);
            ReadOnlySpan<byte> value = record.Slice(offset, config.BytesPerDimension);
            if (value.SequenceCompareTo(minimum.AsSpan(offset, config.BytesPerDimension)) < 0)
                value.CopyTo(minimum.AsSpan(offset, config.BytesPerDimension));
            if (value.SequenceCompareTo(maximum.AsSpan(offset, config.BytesPerDimension)) > 0)
                value.CopyTo(maximum.AsSpan(offset, config.BytesPerDimension));
        }
    }

    private static Span<byte> BoundsAtDepth(byte[] bounds, int depth, int bytesPerNode)
        => bounds.AsSpan(checked(depth * bytesPerNode), bytesPerNode);
}
