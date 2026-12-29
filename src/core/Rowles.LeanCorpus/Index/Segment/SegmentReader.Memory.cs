using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

internal sealed partial class SegmentReaderState
{
    internal SegmentReaderCacheResourceUsage GetRetainedResourceUsage()
    {
        long postingsAndTermsBytes = 0;
        long normsAndLengthsBytes = 0;
        long storedFieldsBytes = 0;
        long termVectorsBytes = 0;
        long docValuesBytes = 0;
        long numericIndexesBytes = 0;
        long spatialIndexesBytes = 0;
        long vectorsBytes = 0;
        long mappedVectorBytes = 0;
        long mappedFileBytes = 0;
        long liveDocsAndParentsBytes = 0;
        const long readerShellEstimateBytes = 2_048;
        const long spatialDirectoryEstimateBytes = 1_024;

        object lockObj = LazyInitializer.EnsureInitialized(ref _lazyInitLock)!;
        lock (lockObj)
        {
            // Only memory the state holds is weighed. Files read through a mapping are reported
            // separately: evicting the state frees nothing the page cache would not keep, while
            // reopening it reloads the held norms on every query (ADR011).
            if (_dictionaryReader is not null)
                AddMapped(ref postingsAndTermsBytes, ref mappedFileBytes, FileBytes(".dic"));
            if (_postingsInput is not null)
                AddMapped(ref postingsAndTermsBytes, ref mappedFileBytes, FileBytes(".pos"));
            postingsAndTermsBytes += _termOffsetCache.Count * 192L;

            if (_normState is { } norms)
            {
                normsAndLengthsBytes += FileBytes(".nrm") + FileBytes(".fln");
                foreach (byte[] values in norms.Norms.Values)
                    normsAndLengthsBytes += RetainedSize.OfArray(values.LongLength, sizeof(byte));
                foreach (float[] values in norms.Boosts.Values)
                    normsAndLengthsBytes += RetainedSize.OfArray(values.LongLength, sizeof(float));
                foreach (int[] values in norms.FieldLengths.Values)
                    normsAndLengthsBytes += RetainedSize.OfArray(values.LongLength, sizeof(int));
            }

            if (_storedReader is { } storedReader)
            {
                storedFieldsBytes = storedReader.HeldBytes;
                AddMapped(ref storedFieldsBytes, ref mappedFileBytes, FileBytes(".fdt"));
            }
            if (_termVectorsReader is { } termVectorsReader)
            {
                termVectorsBytes = termVectorsReader.HeldBytes;
                AddMapped(ref termVectorsBytes, ref mappedFileBytes, FileBytes(".tvd"));
            }

            foreach (IndexInput input in _docValuesInputs)
                AddMapped(ref docValuesBytes, ref mappedFileBytes, Math.Max(0, input.Length));
            docValuesBytes += GetMaterialisedDocValuesEstimate();

            if (_numericIndex is not null)
                numericIndexesBytes += FileBytes(".num") + EstimateNumericIndex(_numericIndex);
            if (_int64Index is not null)
                numericIndexesBytes += FileBytes(".numl") + EstimateNumericIndex(_int64Index);

            if (_bkdReader is not null)
            {
                spatialIndexesBytes += spatialDirectoryEstimateBytes;
                AddMapped(ref spatialIndexesBytes, ref mappedFileBytes, FileBytes(".bkd"));
            }
            if (_int64BkdReader is not null)
            {
                spatialIndexesBytes += spatialDirectoryEstimateBytes;
                AddMapped(ref spatialIndexesBytes, ref mappedFileBytes, FileBytes(".bkdl"));
            }
            if (_packedBkdReader is not null)
            {
                spatialIndexesBytes += spatialDirectoryEstimateBytes;
                AddMapped(ref spatialIndexesBytes, ref mappedFileBytes, FileBytes(".pbkd"));
            }
            if (_shapeDocValuesReader is not null)
            {
                spatialIndexesBytes += spatialDirectoryEstimateBytes;
                AddMapped(ref spatialIndexesBytes, ref mappedFileBytes, FileBytes(".dvg"));
            }

            if (_parentBitSet is not null)
                liveDocsAndParentsBytes += FileBytes(".pbs") * 2;
        }

        foreach ((string fieldName, VectorFieldState fieldState) in _vectorFieldStates)
        {
            lock (fieldState.LoadLock)
            {
                // Float32 vector values are read through the mapped file: evicting the state frees
                // no memory the page cache would not keep anyway, but reopening it costs every
                // query, so the mapped length is reported separately and not weighed (ADR011, ADR052).
                if (fieldState.Vector is { } vectorReader)
                {
                    vectorsBytes += vectorReader.MaterialisedBytes;
                    mappedVectorBytes += Math.Max(0, FileBytes(_vectorPaths[fieldName]) - vectorReader.MaterialisedBytes);
                }
                else if (fieldState.QuantisedVector is not null)
                {
                    vectorsBytes += FileBytes(_vectorPaths[fieldName]);
                }
                if (fieldState.Graph is not null)
                {
                    vectorsBytes += FileBytes(VectorFileExtension(fieldName, "hnsw")) * 2;
                }
                if (fieldState.VectorGraph is { } vectorGraph)
                {
                    // Document IDs, upper levels and inverse norms are held; level zero is mapped.
                    vectorsBytes += vectorGraph.MaterialisedBytes;
                    mappedVectorBytes += vectorGraph.MappedBytes;
                }
            }
        }

        return new SegmentReaderCacheResourceUsage(
            postingsAndTermsBytes,
            normsAndLengthsBytes,
            storedFieldsBytes,
            termVectorsBytes,
            docValuesBytes,
            numericIndexesBytes,
            spatialIndexesBytes,
            vectorsBytes,
            liveDocsAndParentsBytes,
            readerShellEstimateBytes,
            mappedVectorBytes,
            mappedFileBytes);
    }

    /// <summary>
    /// Adds a mapped file's length to the separately reported total, or to the weighed component in
    /// a browser, where a mapping is a copy in WebAssembly memory that eviction does free.
    /// </summary>
    private static void AddMapped(ref long weighedBytes, ref long mappedBytes, long length)
    {
        if (OperatingSystem.IsBrowser())
            weighedBytes += length;
        else
            mappedBytes += length;
    }

    private long FileBytes(string extension)
    {
        lock (_fileLengthCacheLock)
        {
            if (_fileLengthCache.TryGetValue(extension, out long cachedLength))
                return cachedLength;

            long length = _files.Exists(extension)
                ? Math.Max(0, _files.GetFileLength(extension))
                : 0;
            _fileLengthCache.Add(extension, length);
            return length;
        }
    }

    /// <summary>
    /// Returns <see cref="EstimateMaterialisedDocValues"/>, recomputing it only when a column set has
    /// been opened or a compatibility array materialised since the last call. Each is assigned once
    /// and never changed or released while the state lives, so the set that exists determines the
    /// estimate exactly.
    /// Callers hold the state's lazy-initialisation lock.
    /// </summary>
    private long GetMaterialisedDocValuesEstimate()
    {
        int mask = (_numericDocValues is not null ? 1 : 0)
            | (_int64DocValues is not null ? 2 : 0)
            | (_sortedDocValues is not null ? 4 : 0)
            | (_sortedDocValueTerms is not null ? 8 : 0)
            | (_sortedSetDocValues is not null ? 16 : 0)
            | (_sortedSetDocValueTerms is not null ? 32 : 0)
            | (_sortedNumericDocValues is not null ? 64 : 0)
            | (_int64SortedDocValues is not null ? 128 : 0)
            | (_binaryDocValues is not null ? 256 : 0)
            | (_numericDocValueColumns is not null ? 512 : 0)
            | (_int64DocValueColumns is not null ? 1024 : 0)
            | (_sortedDocValueColumns is not null ? 2048 : 0)
            | (_sortedSetDocValueColumns is not null ? 4096 : 0)
            | (_sortedNumericDocValueColumns is not null ? 8192 : 0)
            | (_int64SortedDocValueColumns is not null ? 16384 : 0)
            | (_binaryDocValueColumns is not null ? 32768 : 0);
        if (mask != _materialisedDocValuesEstimateMask)
        {
            _materialisedDocValuesEstimateBytes = EstimateMaterialisedDocValues();
            _materialisedDocValuesEstimateMask = mask;
        }

        return _materialisedDocValuesEstimateBytes;
    }

    private long EstimateMaterialisedDocValues()
    {
        long bytes = SumHeldBytes(_numericDocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_int64DocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_sortedDocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_sortedSetDocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_sortedNumericDocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_int64SortedDocValueColumns, static column => column.HeldBytes)
            + SumHeldBytes(_binaryDocValueColumns, static column => column.HeldBytes);
        if (_numericDocValues is not null)
            foreach (double[] values in _numericDocValues.Values)
                bytes += RetainedSize.OfArray(values.LongLength, sizeof(double));
        if (_int64DocValues is not null)
            foreach (long[] values in _int64DocValues.Values)
                bytes += RetainedSize.OfArray(values.LongLength, sizeof(long));
        if (_sortedDocValues is not null)
            foreach (string[] values in _sortedDocValues.Values)
                bytes += RetainedSize.OfStrings(values);
        if (_sortedDocValueTerms is not null)
            foreach (string[] values in _sortedDocValueTerms.Values)
                bytes += RetainedSize.OfStrings(values);
        if (_sortedSetDocValues is not null)
            foreach (string[][] values in _sortedSetDocValues.Values)
            {
                bytes += RetainedSize.OfArray(values.LongLength, IntPtr.Size);
                foreach (string[] documentValues in values)
                    bytes += RetainedSize.OfStrings(documentValues);
            }
        if (_sortedSetDocValueTerms is not null)
            foreach (string[] values in _sortedSetDocValueTerms.Values)
                bytes += RetainedSize.OfStrings(values);
        if (_sortedNumericDocValues is not null)
            foreach (double[][] values in _sortedNumericDocValues.Values)
            {
                bytes += RetainedSize.OfArray(values.LongLength, IntPtr.Size);
                foreach (double[] documentValues in values)
                    bytes += RetainedSize.OfArray(documentValues.LongLength, sizeof(double));
            }
        if (_int64SortedDocValues is not null)
            foreach (long[][] values in _int64SortedDocValues.Values)
            {
                bytes += RetainedSize.OfArray(values.LongLength, IntPtr.Size);
                foreach (long[] documentValues in values)
                    bytes += RetainedSize.OfArray(documentValues.LongLength, sizeof(long));
            }
        if (_binaryDocValues is not null)
            foreach (byte[][][] values in _binaryDocValues.Values)
            {
                bytes += RetainedSize.OfArray(values.LongLength, IntPtr.Size);
                foreach (byte[][] documentValues in values)
                {
                    bytes += RetainedSize.OfArray(documentValues.LongLength, IntPtr.Size);
                    foreach (byte[] value in documentValues)
                        bytes += RetainedSize.OfArray(value.LongLength, sizeof(byte));
                }
            }
        return bytes;
    }

    private static long SumHeldBytes<TColumn>(Dictionary<string, TColumn>? columns, Func<TColumn, long> heldBytes)
        => columns?.Values.Sum(heldBytes) ?? 0;

    private static long EstimateNumericIndex<TValue>(Dictionary<string, Dictionary<int, TValue>> values)
    {
        long bytes = values.Count * 64L;
        foreach ((string field, Dictionary<int, TValue> fieldValues) in values)
            bytes += 48 + field.Length * sizeof(char) + fieldValues.Count * 64L;
        return bytes;
    }
}
