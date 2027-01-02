using System.Buffers;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;
namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// Writes a segment from an owned detached DWPT snapshot. All helpers are static,
/// operating only on the snapshot, configuration, and path state passed in.
/// </summary>
internal static partial class SegmentFlusher
{
    private static SegmentInfo FlushCore(
        DwptFlushSnapshot source,
        IndexWriterConfig config,
        string directoryPath,
        string segId,
        int commitGeneration,
        long flushSeqNoStart,
        long nextSequenceNumber,
        int minDocsForHnsw,
        out int[]? inversePerm,
        out TimeSpan elapsed)
    {
        inversePerm = null;
        VectorCodecFiles.EnsureCanCreate(config.VectorQuantisation);

        // The detached batch is exclusively owned here, so sorting can safely
        // reorder its metadata before physical publication.
        if (config.IndexSort is not null)
        {
            var sortPerm = ComputeSortPermutation(source, config.IndexSort);
            inversePerm = new int[source.DocCount];
            for (int i = 0; i < source.DocCount; i++)
                inversePerm[sortPerm[i]] = i;
            ApplySortPermutation(source, sortPerm, inversePerm);
        }

        var flushSw = System.Diagnostics.Stopwatch.StartNew();
        using var flushActivity = Diagnostics.LeanCorpusActivitySource.Source
            .StartActivity(Diagnostics.LeanCorpusActivitySource.Flush);

        int docCount = source.DocCount;

        var basePath = Path.Combine(directoryPath, segId);
        flushActivity?.SetTag("index.segment_id", segId);
        flushActivity?.SetTag("index.doc_count", docCount);

        var fieldNames = source.FieldNames.ToList();

        var segInfo = new SegmentInfo
        {
            SegmentId = segId,
            DocCount = docCount,
            LiveDocCount = docCount,
            CommitGeneration = commitGeneration,
            PositionContract = SegmentInfo.CurrentPositionContract,
            MarksEveryBlock = true,
            FieldNames = fieldNames,
            SpatialFields = source.SpatialFieldKinds
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new SpatialFieldInfo { FieldName = pair.Key, Kind = pair.Value })
                .ToList(),
            IndexSortFields = config.IndexSort?.SerialisedFields,
#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
            MinSequenceNumber = config.TrackSequenceNumbers ? flushSeqNoStart : null,
            MaxSequenceNumber = config.TrackSequenceNumbers ? nextSequenceNumber - 1 : null
#pragma warning restore CS0618
        };

        // Norms and field lengths (computed before postings so impact metadata can carry norms).
        var normFields = new HashSet<string>(source.DocTokenCounts.Keys, StringComparer.Ordinal);
        foreach (var fieldName in source.FieldBoosts.Keys)
            normFields.Add(fieldName);

        var fieldNorms = new Dictionary<string, float[]>(normFields.Count, StringComparer.Ordinal);
        var quantisedNorms = new Dictionary<string, byte[]>(normFields.Count, StringComparer.Ordinal);
        var fieldLengths = new Dictionary<string, int[]>(source.DocTokenCounts.Count, StringComparer.Ordinal);
        using var rentedNorms = new RentedArrays<float>();
        using var rentedLengths = new RentedArrays<int>();
        foreach (var fieldName in normFields)
        {
            source.DocTokenCounts.TryGetValue(fieldName, out var counts);
            var norms = rentedNorms.Rent(docCount);
            var qNorms = new byte[docCount];
            int[]? lengths = counts is not null ? rentedLengths.Rent(docCount) : null;
            int countsLen = counts?.Length ?? 0;
            for (int i = 0; i < docCount; i++)
            {
                int tokenCount = counts is not null
                    ? (i < countsLen ? counts[i] : 0)
                    : 1;
                if (lengths is not null)
                    lengths[i] = tokenCount;
                float norm = 1.0f / (1.0f + Math.Max(1, tokenCount));
                norms[i] = norm;
                qNorms[i] = NormsWriter.QuantiseNorm(norm);
            }
            fieldNorms[fieldName] = norms;
            quantisedNorms[fieldName] = qNorms;
            if (lengths is not null)
                fieldLengths[fieldName] = lengths;
        }

        // Sort by UTF-8 byte order and build the dictionary without re-encoding.
        int postingsCount = source.Postings.TermCount;
        TermVectorCollector? termVectors = config.StoreTermVectors
            ? new TermVectorCollector(docCount)
            : null;
        int[]? termIdsBuffer = null;
        long[]? postingsOffsetsBuffer = null;
        try
        {
            ReadOnlySpan<int> termIds = ReadOnlySpan<int>.Empty;
            Span<long> postingsOffsets = Span<long>.Empty;
            if (postingsCount > 0)
            {
                termIdsBuffer = ArrayPool<int>.Shared.Rent(postingsCount);
                for (int i = 0; i < postingsCount; i++)
                    termIdsBuffer[i] = i;
                Array.Sort(termIdsBuffer, 0, postingsCount,
                    Comparer<int>.Create(source.Postings.TermHash.CompareTerms));
                termIds = termIdsBuffer.AsSpan(0, postingsCount);

                postingsOffsetsBuffer = ArrayPool<long>.Shared.Rent(postingsCount);
                postingsOffsets = postingsOffsetsBuffer.AsSpan(0, postingsCount);
            }

            WritePostingsBody(termIds, postingsOffsets, source.Postings, basePath, quantisedNorms, inversePerm, termVectors);

            // The FST reads the owned UTF-8 term pool directly. No per-term byte
            // arrays are needed while the detached batch remains alive.
            var fstBuilder = new FstBuilder(EstimateFstCapacity(postingsCount));
            fstBuilder.EnsureNodeCapacity(postingsCount);
            for (int i = 0; i < postingsCount; i++)
                fstBuilder.Add(source.Postings.TermHash.GetTerm(termIds[i]), postingsOffsets[i]);
            var fstBlob = fstBuilder.Finish();
            TermDictionaryWriter.WriteBlob(basePath + ".dic", fstBlob);
            termVectors?.Write(basePath);
        }
        finally
        {
            if (postingsOffsetsBuffer is not null)
                ArrayPool<long>.Shared.Return(postingsOffsetsBuffer, clearArray: false);
            if (termIdsBuffer is not null)
                ArrayPool<int>.Shared.Return(termIdsBuffer, clearArray: false);
        }

        NormsWriter.Write(basePath + ".nrm", fieldNorms, docCount: docCount, sparseFieldBoosts: source.FieldBoosts);
        rentedNorms.Dispose();

        FieldLengthWriter.Write(basePath + ".fln", fieldLengths, docCount);
        rentedLengths.Dispose();

        // Stored fields
        StoredFieldsWriter.Write(basePath + ".fdt", basePath + ".fdx",
            source.StoredDocStarts, source.StoredFieldIds, source.StoredValues, source.StoredFieldIdToName,
            config.StoredFieldBlockSize, config.CompressionPolicy, config.CodecCatalog);

        // Numeric field index
        WriteNumericIndex(source.NumericIndex, basePath + ".num");

        // 64-bit integer field index
        WriteInt64Index(source.Int64Index, basePath + ".numl");

        // Vectors
        if (source.Vectors.Count > 0)
        {
            var vectorFieldNames = source.Vectors.Keys.ToArray();
            foreach (var (fieldName, perField) in source.Vectors)
            {
                if (perField.Count == 0) continue;
                string? fileStem = Codecs.Vectors.VectorFilePaths.DisambiguatedStem(fieldName, vectorFieldNames);
                string stem = fileStem ?? Codecs.Vectors.VectorFilePaths.Sanitise(fieldName);

                int dimension = 0;
                foreach (var v in perField.Values)
                {
                    if (v.Length > 0) { dimension = v.Length; break; }
                }
                if (dimension == 0) continue;

                if (config.NormaliseVectors)
                {
                    var keys = perField.Keys.ToArray();
                    foreach (var k in keys)
                    {
                        var v = perField[k];
                        if (v.Length != dimension) continue;
                        var copy = v.ToArray();
                        if (Search.Simd.SimdVectorOps.NormaliseInPlace(copy))
                            perField[k] = copy;
                    }
                }
                // The writer creates float32 vectors only (EnsureCanCreate above).
                var quantisation = config.VectorQuantisation;
                var vecPath = Codecs.Vectors.VectorFilePaths.ForStem(basePath, stem, "vec");
                Codecs.Vectors.VectorWriter.WriteField(vecPath, docCount, dimension, perField, quantisation);

                // Float32 vector graph (ADR052): opt-in, built over the stored (normalised when
                // configured) vectors and written before segment publication like every other file.
                bool hasGraph = false;
                bool wantsGraph = config.BuildHnswOnFlush
                    && perField.Count >= 2 && perField.Count >= minDocsForHnsw;
                if (wantsGraph && !Codecs.Hnsw.VectorGraphBuilder.CanBuild(perField.Count, config.HnswBuildConfig))
                    config.Metrics.RecordVectorGraphBuildSkipped(Diagnostics.VectorGraphBuildSkipReason.TooLarge);
                else if (wantsGraph)
                {
                    var docIds = perField.Keys.ToArray();
                    Array.Sort(docIds);
                    var graphSw = System.Diagnostics.Stopwatch.StartNew();
                    var vectorSource = new Codecs.Vectors.InMemoryVectorSource(
                        new Dictionary<int, ReadOnlyMemory<float>>(perField), dimension);
                    // A graph that repair could not make fully reachable is not published; the
                    // field is then searched exactly.
                    using var graph = Codecs.Hnsw.VectorGraphBuilder.TryBuild(vectorSource, docIds, config.HnswBuildConfig,
                        config.HnswSeed ?? Codecs.Hnsw.VectorGraphBuilder.DefaultSeed, config.NormaliseVectors);
                    if (graph is not null)
                    {
                        Codecs.Hnsw.VectorGraphWriter.Write(Codecs.Vectors.VectorFilePaths.ForStem(basePath, stem, "vgr"), graph);
                        graphSw.Stop();
                        config.Metrics.RecordHnswBuild(graphSw.Elapsed, docIds.Length);
                        hasGraph = true;
                    }
                    else
                    {
                        config.Metrics.RecordVectorGraphBuildSkipped(Diagnostics.VectorGraphBuildSkipReason.Unreachable);
                    }
                }

                segInfo.VectorFields.Add(new VectorFieldInfo
                {
                    FieldName = fieldName,
                    Dimension = dimension,
                    Normalised = config.NormaliseVectors,
                    Quantisation = quantisation,
                    HasGraph = hasGraph,
                    FileStem = fileStem,
                });
            }
        }

        WriteDocValues(source, basePath, docCount);
        if (source.NumericIndex.Count > 0)
            WriteNumericBkdTree(source, basePath, docCount, config);
        if (source.Int64Index.Count > 0)
            WriteInt64BkdTree(source, basePath, docCount, config);

        if (source.PackedBkdFields.Count > 0)
        {
            PackedBkdWriter.Write(
                basePath + ".pbkd",
                source.PackedBkdFields,
                PackedBkdBuildOptions.Default with { SpillDirectory = directoryPath });
        }

        if (source.ShapeDocValuesFields.Count > 0)
            ShapeDocValuesWriter.Write(basePath + ".dvg", docCount, source.ShapeDocValuesFields);

        flushSw.Stop();
        config.Metrics.RecordFlush(flushSw.Elapsed);
        elapsed = flushSw.Elapsed;
        return segInfo;
    }

    private static void WriteDocValues(DwptFlushSnapshot source, string basePath, int docCount)
    {
        if (source.NumericDocValues.Count > 0)
        {
            // Only documents that wrote doc values for the field are present. A document that indexed the
            // field without doc values reads as missing, not as zero.
            NumericDocValuesWriter.Write(basePath + ".dvn", DenseColumns(source.NumericDocValues, docCount), docCount,
                PresentDocuments(source.NumericDocValues.Keys, source.SortedNumericDocValues));
        }

        if (source.Int64DocValues.Count > 0)
        {
            Int64DocValuesWriter.Write(basePath + ".dvnl", DenseColumns(source.Int64DocValues, docCount), docCount,
                PresentDocuments(source.Int64DocValues.Keys, source.Int64SortedDocValues));
        }

        if (source.SortedDocValues.Count > 0)
            SortedDocValuesWriter.Write(basePath + ".dvs", DenseColumns(source.SortedDocValues, docCount), docCount);

        if (source.SortedSetDocValues.Count > 0)
            SortedSetDocValuesWriter.Write(basePath + ".dss", DenseMultiValueColumns(source.SortedSetDocValues, docCount), docCount);

        if (source.SortedNumericDocValues.Count > 0)
            SortedNumericDocValuesWriter.Write(basePath + ".dsn", DenseMultiValueColumns(source.SortedNumericDocValues, docCount), docCount);

        if (source.Int64SortedDocValues.Count > 0)
            Int64SortedNumericDocValuesWriter.Write(basePath + ".dsnl", DenseMultiValueColumns(source.Int64SortedDocValues, docCount), docCount);

        if (source.BinaryDocValues.Count > 0)
            BinaryDocValuesWriter.Write(basePath + ".dvb", DenseMultiValueColumns(source.BinaryDocValues, docCount), docCount);
    }

    private static void WriteNumericBkdTree(DwptFlushSnapshot source, string basePath, int docCount, IndexWriterConfig config)
    {
        var bkdData = new Dictionary<string, List<(double Value, int DocId)>>(source.NumericIndex.Count, StringComparer.Ordinal);
        foreach (var (field, docMap) in source.NumericIndex)
        {
            var points = new List<(double Value, int DocId)>(docMap.Count);
            foreach (var (docId, value) in docMap)
            {
                if (docId < docCount)
                    points.Add((value, docId));
            }
            if (points.Count > 0)
                bkdData[field] = points;
        }
        AddCompanionPoints(source.NumericExtraPoints, bkdData, docCount);
        if (bkdData.Count > 0)
            BKDWriter.Write(basePath + ".bkd", bkdData, config.BKDMaxLeafSize);
    }

    private static void WriteInt64BkdTree(DwptFlushSnapshot source, string basePath, int docCount, IndexWriterConfig config)
    {
        var int64BkdData = new Dictionary<string, List<(long Value, int DocId)>>(source.Int64Index.Count, StringComparer.Ordinal);
        foreach (var (field, docMap) in source.Int64Index)
        {
            var points = new List<(long Value, int DocId)>(docMap.Count);
            foreach (var (docId, value) in docMap)
            {
                if (docId < docCount)
                    points.Add((value, docId));
            }
            if (points.Count > 0)
                int64BkdData[field] = points;
        }
        AddCompanionPoints(source.Int64ExtraPoints, int64BkdData, docCount);
        if (int64BkdData.Count > 0)
            Int64BKDWriter.Write(basePath + ".bkdl", int64BkdData, config.BKDMaxLeafSize);
    }

    private sealed class TermVectorCollector
    {
        private readonly Dictionary<string, List<PendingTermVectorEntry>>?[] _docs;

        internal TermVectorCollector(int docCount)
        {
            _docs = new Dictionary<string, List<PendingTermVectorEntry>>?[docCount];
        }

        internal void Add(
            int docId,
            int termId,
            string field,
            string term,
            int freq,
            int[] positions,
            byte[]?[]? payloads,
            int[]? starts,
            int[]? ends)
        {
            if ((uint)docId >= (uint)_docs.Length)
                throw new InvalidDataException("A term-vector document ID is outside the segment.");

            var perDoc = _docs[docId] ??= new Dictionary<string, List<PendingTermVectorEntry>>(StringComparer.Ordinal);
            if (!perDoc.TryGetValue(field, out var entries))
            {
                entries = [];
                perDoc[field] = entries;
            }

            entries.Add(new PendingTermVectorEntry(
                termId,
                new TermVectorEntry(term, freq, positions, payloads, starts, ends)));
        }

        internal void Write(string basePath)
        {
            var docs = new Dictionary<string, List<TermVectorEntry>>?[_docs.Length];
            for (int docId = 0; docId < _docs.Length; docId++)
            {
                var pendingFields = _docs[docId];
                if (pendingFields is null)
                    continue;

                var fields = new Dictionary<string, List<TermVectorEntry>>(StringComparer.Ordinal);
                foreach (var (field, pendingEntries) in pendingFields)
                {
                    pendingEntries.Sort(static (left, right) => left.TermId.CompareTo(right.TermId));
                    var entries = new List<TermVectorEntry>(pendingEntries.Count);
                    foreach (var pending in pendingEntries)
                        entries.Add(pending.Entry);
                    fields[field] = entries;
                }
                docs[docId] = fields;
            }

            TermVectorsWriter.Write(basePath + ".tvd", basePath + ".tvx", docs);
        }
    }

    private readonly record struct PendingTermVectorEntry(int TermId, TermVectorEntry Entry);

    /// <summary>
    /// Writes a segment directly from a <see cref="DwptFlushSnapshot"/> captured earlier.
    /// This is the detached-flush entry point: flush I/O runs without holding
    /// <see cref="IndexWriter.WriteLock"/>, and the caller briefly acquires the lock
    /// afterwards to publish the returned <see cref="SegmentInfo"/>.
    /// </summary>
    public static SegmentInfo FlushFromSnapshot(
        DwptFlushSnapshot snapshot,
        IndexWriterConfig config,
        string directoryPath,
        int ordinal,
        int commitGeneration,
        long seqStart,
        long seqEnd,
        Diagnostics.CompoundPackAccumulator? packStatistics = null,
        Diagnostics.IStoreCheckpointSink? checkpoints = null)
        => FlushFromSnapshot(snapshot, config, directoryPath, ordinal, commitGeneration,
            seqStart, seqEnd, out _, packStatistics, checkpoints);

    /// <summary>
    /// Writes a segment from a detached snapshot and returns, through <c>inversePerm</c>, the
    /// map from each buffer document ID to its segment document ID when an index sort reordered
    /// the documents, or <see langword="null"/> when it did not.
    /// </summary>
    internal static SegmentInfo FlushFromSnapshot(
        DwptFlushSnapshot snapshot,
        IndexWriterConfig config,
        string directoryPath,
        int ordinal,
        int commitGeneration,
        long seqStart,
        long seqEnd,
        out int[]? inversePerm,
        Diagnostics.CompoundPackAccumulator? packStatistics = null,
        Diagnostics.IStoreCheckpointSink? checkpoints = null)
    {
        var segId = $"seg_{ordinal}";
        var segInfo = FlushCore(snapshot, config, directoryPath, segId,
            commitGeneration, seqStart, seqEnd, minDocsForHnsw: 0, out inversePerm, out TimeSpan elapsed);

        var basePath = Path.Combine(directoryPath, segId);

        // Every document is marked except the children, so one added on its own is a block of its own.
        if (snapshot.Blocks is { Count: > 0 } blocks)
        {
            var pbs = new ParentBitSet(snapshot.DocCount);
            int next = 0;
            foreach (var (first, parent) in blocks)
            {
                for (; next < first; next++)
                    pbs.Set(next);
                pbs.Set(parent);
                next = parent + 1;
            }

            for (; next < snapshot.DocCount; next++)
                pbs.Set(next);
            pbs.WriteTo(basePath + ".pbs");
        }

        CompleteSegment(segInfo, config, directoryPath, packStatistics, checkpoints);
        config.Metrics.RecordCodecFlush("all", elapsed, segInfo.TotalBytes);

        if (snapshot.FailedDocs is { Count: > 0 } failedDocs)
            DeletionApplier.DeleteFailedDocuments(basePath, segInfo, failedDocs, inversePerm, commitGeneration);

        SegmentStats segmentStats;
        using (var statisticsDirectory = new MMapDirectory(directoryPath))
        using (var statisticsReader = new SegmentReader(statisticsDirectory, segInfo, config.CodecCatalog))
            segmentStats = SegmentStats.FromSegmentReader(statisticsReader);
        segmentStats.WriteTo(SegmentStats.GetStatsPath(directoryPath, segId, segInfo.DelGeneration));

        return segInfo;
    }

    /// <summary>
    /// Records the sizes of a segment's data files and writes its metadata. The metadata itself, and the deletion and
    /// statistics files, which can change later, do not count. So a segment has the same size however it was made.
    /// </summary>
    internal static void RefreshSegmentSize(
        SegmentInfo segment,
        string directoryPath,
        CodecCatalog? catalog = null)
    {
        long totalBytes = 0;
        var codecBytes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (SegmentFileEntry file in SegmentFileSet.Enumerate(directoryPath, segment.SegmentId, catalog).Files)
        {
            if (file.Kind is SegmentFileKind.Metadata or SegmentFileKind.Statistics or SegmentFileKind.DeletionGeneration or SegmentFileKind.LegacyDeletionFile)
                continue;
            string path = Path.Combine(directoryPath, file.FileName);
            var metadata = FileOpenRetry.GetFileMetadata(path);
            totalBytes += metadata.Length;
            codecBytes[metadata.Extension] = codecBytes.GetValueOrDefault(metadata.Extension) + metadata.Length;
        }

        segment.TotalBytes = totalBytes;
        segment.CodecBytes = codecBytes;
        segment.FormatVersions = SegmentFormatVersions.Read(
            directoryPath, segment.SegmentId, segment.IsCompoundFile, catalog ?? CodecCatalog.Default);
        segment.WriteTo(Path.Combine(directoryPath, segment.SegmentId + ".seg"));
    }

    internal static void CompleteSegment(
        SegmentInfo segment,
        IndexWriterConfig config,
        string directoryPath,
        Diagnostics.CompoundPackAccumulator? packStatistics = null,
        Diagnostics.IStoreCheckpointSink? checkpoints = null)
    {
        checkpoints?.Reach(Diagnostics.StoreCheckpoint.SegmentFilesComplete);
        if (config.UseCompoundFile && SegmentFileSet.Pack(directoryPath, segment.SegmentId, config.CodecCatalog,
                Diagnostics.CompoundPackOrigin.Flush, packStatistics, checkpoints))
            segment.IsCompoundFile = true;
        RefreshSegmentSize(segment, directoryPath, config.CodecCatalog);
    }

    /// <summary>Writes the earlier values of repeated numeric fields under their companion entries (ADR065).</summary>
    private static void AddCompanionPoints<T>(
        Dictionary<string, List<(int DocId, T Value)>> extras,
        Dictionary<string, List<(T Value, int DocId)>> bkdData,
        int docCount)
    {
        foreach (var (field, extraPoints) in extras)
        {
            var points = new List<(T Value, int DocId)>(extraPoints.Count);
            foreach (var (docId, value) in extraPoints)
            {
                if (docId < docCount)
                    points.Add((value, docId));
            }
            if (points.Count > 0)
                bkdData[Index.Segment.NumericPointFields.Companion(field)] = points;
        }
    }

    /// <summary>Gives each column a value for every document. Documents without one get the default.</summary>
    internal static IReadOnlyCollection<KeyValuePair<string, T[]>> DenseColumns<T>(Dictionary<string, List<T>> source, int docCount)
        => new DenseColumnSequence<List<T>, T>(source, docCount, static (list, values) =>
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list)[..Math.Min(list.Count, values.Length)].CopyTo(values));

    /// <summary>
    /// Gives each column the list of values of every document, and leaves out the columns that have none.
    /// </summary>
    internal static IReadOnlyCollection<KeyValuePair<string, IReadOnlyList<T>?[]>> DenseMultiValueColumns<T>(
        Dictionary<string, Dictionary<int, List<T>>> source,
        int docCount)
    {
        var withValues = source
            .Where(column => column.Value.Any(document => (uint)document.Key < (uint)docCount && document.Value.Count > 0))
            .ToDictionary(StringComparer.Ordinal);
        return new DenseColumnSequence<Dictionary<int, List<T>>, IReadOnlyList<T>?>(withValues, docCount, static (documents, values) =>
        {
            foreach (var (docId, docValues) in documents)
            {
                if ((uint)docId < (uint)values.Length && docValues.Count > 0)
                    values[docId] = docValues;
            }
        });
    }

    private static Dictionary<string, IReadOnlyCollection<int>> PresentDocuments<T>(
        IEnumerable<string> fields, Dictionary<string, Dictionary<int, List<T>>> withDocValues)
    {
        var present = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.Ordinal);
        foreach (string field in fields)
        {
            if (withDocValues.TryGetValue(field, out var documents))
                present[field] = documents.Keys;
        }

        return present;
    }

    /// <summary>
    /// Fills one array for one column after the other, so that many columns take no more memory than one. An array is
    /// only valid until the next column.
    /// </summary>
    private sealed class DenseColumnSequence<TSource, T>(
        Dictionary<string, TSource> source, int docCount, FillColumn<TSource, T> fill) : IReadOnlyCollection<KeyValuePair<string, T[]>>
    {
        public int Count => source.Count;

        public IEnumerator<KeyValuePair<string, T[]>> GetEnumerator()
        {
            using var rented = new RentedArrays<T>();
            T[] values = rented.Rent(docCount);
            foreach (var (field, column) in source)
            {
                Array.Clear(values, 0, docCount);
                fill(column, values.AsSpan(0, docCount));
                yield return KeyValuePair.Create(field, values);
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private delegate void FillColumn<TSource, T>(TSource column, Span<T> values);

    /// <summary>Arrays from the shared pool that go back together, also after a failure.</summary>
    private sealed class RentedArrays<T> : IDisposable
    {
        private readonly List<T[]> _arrays = [];

        internal T[] Rent(int length)
        {
            T[] array = ArrayPool<T>.Shared.Rent(length);
            _arrays.Add(array);
            return array;
        }

        public void Dispose()
        {
            foreach (T[] array in _arrays)
                ArrayPool<T>.Shared.Return(array, clearArray: System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _arrays.Clear();
        }
    }

    private static void WriteNumericIndex(Dictionary<string, Dictionary<int, double>> numericIndex, string filePath)
    {
        if (numericIndex.Count == 0) return;
        NumericIndexCodec.WriteDouble(filePath, numericIndex);
    }

    private static void WriteInt64Index(Dictionary<string, Dictionary<int, long>> int64Index, string filePath)
    {
        if (int64Index.Count == 0) return;
        NumericIndexCodec.WriteInt64(filePath, int64Index);
    }
}
