using System.Buffers;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Indexer.Columns;
using Rowles.LeanCorpus.Index.Indexer.Postings;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// A per-thread document buffer for concurrent indexing.
/// Each thread accumulates postings independently; the writer merges them on flush.
/// </summary>
internal sealed partial class DocumentsWriterPerThread : IDisposable
{
    private readonly IAnalyser _analyser;
    private readonly Dictionary<string, IAnalyser> _fieldAnalysers;

    private readonly IndexWriterConfig _config;
    private readonly ArrayPool<PostingTermState> _postingsStatePool;
    private readonly ArrayPool<byte> _postingsBytePool;
    private readonly ArrayPool<byte> _shapePrimitivePool;
    private readonly FieldUsageTracker _fieldUsages;
    private readonly Dictionary<string, FieldUsage> _usageCache = new(StringComparer.Ordinal);
    private int _usageCacheVersion;
    private Dictionary<string, FieldUsage> _bufferUsages = new(StringComparer.Ordinal);
    internal PostingsStore Postings { get; private set; }

    /// <summary>Stored-field name-to-ID mapping transferred to a detached flush snapshot.</summary>
    internal Dictionary<string, int> StoredFieldNameToId => _storedFieldNameToId;

    /// <summary>The first child and the parent of each document block, in document order.</summary>
    internal List<(int First, int Parent)>? Blocks;

    // Stored fields as a flat struct-of-arrays buffer (mirrors the main writer).
    // StoredDocStarts[d] = start index into StoredFieldIds/StoredValues for doc d.
    internal List<int> StoredDocStarts = [];
    internal List<int> StoredFieldIds = [];
    internal List<StoredFieldValue> StoredValues = [];
    internal List<string> StoredFieldIdToName = [];

    /// <summary>The numbers that the writer's segments share, or null when this buffer is used on its own.</summary>
    internal StoredFieldNumbering? StoredFieldNumbering { get; set; }

    private Dictionary<string, int> _storedFieldNameToId = new(StringComparer.Ordinal);

    internal Dictionary<string, NumericColumn<double>> NumericColumns = new();
    internal Dictionary<string, NumericColumn<long>> Int64Columns = new();

    // Earlier values of a repeated numeric field, written as companion points (ADR065).
    internal Dictionary<string, List<(int DocId, double Value)>> NumericExtraPoints = new(StringComparer.Ordinal);
    internal Dictionary<string, List<(int DocId, long Value)>> Int64ExtraPoints = new(StringComparer.Ordinal);
    internal Dictionary<string, List<string?>> SortedDocValues = new(StringComparer.Ordinal);
    internal Dictionary<string, Dictionary<int, List<string>>> SortedSetDocValues = new(StringComparer.Ordinal);
    internal Dictionary<string, Dictionary<int, List<byte[]>>> BinaryDocValues = new(StringComparer.Ordinal);
    internal Dictionary<string, Dictionary<int, ReadOnlyMemory<float>>> Vectors = new(StringComparer.Ordinal);
    internal Dictionary<string, PackedBkdFieldBuffer> PackedBkdFields = new(StringComparer.Ordinal);
    internal Dictionary<string, ShapeDocValuesFieldBuffer> ShapeDocValuesFields = new(StringComparer.Ordinal);
    internal Dictionary<string, SpatialFieldKind> SpatialFieldKinds = new(StringComparer.Ordinal);
    internal HashSet<string> FieldNames = new(StringComparer.Ordinal);

    // Per-field token counts: field → docId → count
    internal Dictionary<string, int[]> DocTokenCounts = new(StringComparer.Ordinal);
    internal Dictionary<string, Dictionary<int, float>> FieldBoosts = new(StringComparer.Ordinal);
    internal int DocCount;

    /// <summary>
    /// Admission number of each buffered document, by local document ID (ADR061). A queued
    /// delete applies only to documents whose number is lower than the delete's own.
    /// </summary>
    internal List<long> DocSequences = [];

    /// <summary>
    /// Buffered documents whose analysis failed part-way, in document order. Part of each is in the postings, where it
    /// cannot be removed, so the flush writes them as deleted.
    /// </summary>
    internal List<int>? FailedDocs;

    /// <summary>
    /// Whether the last document or block failed in a way that lost nothing else: it was marked in
    /// <see cref="FailedDocs"/> and the buffer can take more documents.
    /// </summary>
    internal bool LastFailureContained { get; private set; }

    // Set when analysis failed and the buffer itself is intact.
    private bool _analysisFailed;

    /// <summary>The writer's admission counter; <see langword="null"/> for a standalone buffer.</summary>
    internal AdmissionSequence? SequenceSource { get; set; }

    // Next number of a reserved block range; zero when the next document takes its own number.
    private long _nextBlockSequence;
    private readonly SpanPostingTokenSink _spanPostingSink;
    private readonly CountingTokenSink _countingTokenSink = new();
    private readonly Dictionary<string, int> _budgetTokenCounts = new(StringComparer.Ordinal);

    // The last position of each text field, and the document it belongs to. Another value of the field in the same
    // document continues from there.
    private readonly Dictionary<string, (int DocId, int Position)> _lastTextPositions = new(StringComparer.Ordinal);
    private const int ListObjectBytes = 32;
    private long _estimatedRamBytes;
    private long _packedBkdAllocatedBytes;
    private long _preparedSpatialAllocatedBytes;
    private long _shapeDocValuesAllocatedBytes;
    internal long PreparedSpatialAllocatedBytes => Volatile.Read(ref _preparedSpatialAllocatedBytes);
    internal long ShapeDocValuesAllocatedBytes => Volatile.Read(ref _shapeDocValuesAllocatedBytes);

    /// <summary>Estimated RAM usage in bytes for this DWPT's buffers.</summary>
    public long EstimatedRamBytes => Volatile.Read(ref _estimatedRamBytes)
        + Postings.AllocatedBytes
        + Volatile.Read(ref _packedBkdAllocatedBytes)
        + Volatile.Read(ref _preparedSpatialAllocatedBytes)
        + Volatile.Read(ref _shapeDocValuesAllocatedBytes);

    public DocumentsWriterPerThread(IAnalyser defaultAnalyser, Dictionary<string, IAnalyser> fieldAnalysers, IndexWriterConfig config)
        : this(defaultAnalyser, fieldAnalysers, config,
            ArrayPool<PostingTermState>.Shared, ArrayPool<byte>.Shared, ArrayPool<byte>.Shared)
    {
    }

    internal DocumentsWriterPerThread(
        IAnalyser defaultAnalyser,
        Dictionary<string, IAnalyser> fieldAnalysers,
        IndexWriterConfig config,
        FieldUsageTracker fieldUsages)
        : this(defaultAnalyser, fieldAnalysers, config,
            ArrayPool<PostingTermState>.Shared, ArrayPool<byte>.Shared, ArrayPool<byte>.Shared, fieldUsages)
    {
    }

    internal DocumentsWriterPerThread(
        IAnalyser defaultAnalyser,
        Dictionary<string, IAnalyser> fieldAnalysers,
        IndexWriterConfig config,
        ArrayPool<PostingTermState> postingsStatePool,
        ArrayPool<byte> postingsBytePool,
        ArrayPool<byte>? shapePrimitivePool = null,
        FieldUsageTracker? fieldUsages = null)
    {
        ArgumentNullException.ThrowIfNull(defaultAnalyser);
        ArgumentNullException.ThrowIfNull(fieldAnalysers);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(postingsStatePool);
        ArgumentNullException.ThrowIfNull(postingsBytePool);
        _analyser = defaultAnalyser;
        _fieldAnalysers = fieldAnalysers;
        _config = config;
        _postingsStatePool = postingsStatePool;
        _postingsBytePool = postingsBytePool;
        _shapePrimitivePool = shapePrimitivePool ?? ArrayPool<byte>.Shared;
        _fieldUsages = fieldUsages ?? FieldUsageTracker.Create(config, recorded: null);
        Postings = new PostingsStore(
            config.StorePayloads,
            config.StoreTermVectors,
            _postingsStatePool,
            _postingsBytePool);
        _spanPostingSink = new SpanPostingTokenSink(this);
        _estimatedRamBytes = 0;
    }

    /// <summary>Resets all buffers to empty state for reuse.</summary>
    internal void ClearAll()
    {
        Postings.Dispose();
        DisposePackedBkdFields();
        DisposeShapeDocValuesFields();
        ResetAfterSnapshot();
    }

    /// <summary>
    /// Resets all mutable collections to fresh instances. Caller must have already
    /// taken ownership of the previous collections via <see cref="DwptFlushSnapshot.CaptureFrom"/>.
    /// </summary>
    internal void ResetAfterSnapshot()
    {
        Postings = new PostingsStore(
            _config.StorePayloads,
            _config.StoreTermVectors,
            _postingsStatePool,
            _postingsBytePool);
        StoredDocStarts = [];
        StoredFieldIds = [];
        StoredValues = [];
        StoredFieldIdToName = [];
        _storedFieldNameToId = new(StringComparer.Ordinal);
        _bufferUsages = new(StringComparer.Ordinal);
        NumericColumns = new();
        Int64Columns = new();
        NumericExtraPoints = new(StringComparer.Ordinal);
        Int64ExtraPoints = new(StringComparer.Ordinal);
        SortedDocValues = new(StringComparer.Ordinal);
        SortedSetDocValues = new(StringComparer.Ordinal);
        BinaryDocValues = new(StringComparer.Ordinal);
        Vectors = new(StringComparer.Ordinal);
        PackedBkdFields = new(StringComparer.Ordinal);
        ShapeDocValuesFields = new(StringComparer.Ordinal);
        SpatialFieldKinds = new(StringComparer.Ordinal);
        _lastTextPositions.Clear();
        FieldNames = new(StringComparer.Ordinal);
        DocTokenCounts = new(StringComparer.Ordinal);
        FieldBoosts = new(StringComparer.Ordinal);
        Blocks = null;
        FailedDocs = null;
        DocCount = 0;
        DocSequences = [];
        _estimatedRamBytes = 0;
        Volatile.Write(ref _packedBkdAllocatedBytes, 0);
        Volatile.Write(ref _preparedSpatialAllocatedBytes, 0);
        Volatile.Write(ref _shapeDocValuesAllocatedBytes, 0);
    }

    public void Dispose()
    {
        Postings.Dispose();
        DisposePackedBkdFields();
        DisposeShapeDocValuesFields();
    }

    /// <summary>
    /// Indexes a single document into this thread's local buffer.
    /// Not thread-safe; each thread owns its own DWPT instance.
    /// </summary>
    public void AddDocument(LeanDocument doc)
    {
        ValidateDocument(doc);
        EnsureBufferedSpatialKinds(doc);
        AddPrevalidatedDocument(doc, PrepareSpatialShapes(doc));
    }

    /// <summary>Checks document-local admission constraints without changing buffer state.</summary>
    internal void ValidateDocument(LeanDocument doc)
    {
        ValidateTokenBudget(doc);
        ValidateSpatialFieldKinds(doc);
        ValidateFieldBoosts(doc);
    }

    /// <summary>
    /// Refuses a document that repeats a field with two boosts. The buffer keeps one boost for each field and document,
    /// and a conflict found while indexing would stop the writer.
    /// </summary>
    private static void ValidateFieldBoosts(LeanDocument doc)
    {
        for (int i = 1; i < doc.Fields.Count; i++)
        {
            IField field = doc.Fields[i];
            if (field.Boost == 1.0f) // NOSONAR S1244: exactly 1 means no boost, and is not kept
                continue;

            for (int j = 0; j < i; j++)
            {
                float earlier = doc.Fields[j].Boost;
                if (earlier != 1.0f // NOSONAR S1244: exactly 1 means no boost
                    && Math.Abs(earlier - field.Boost) > 1e-6f && doc.Fields[j].Name == field.Name)
                    throw new InvalidOperationException(
                        $"Document field '{field.Name}' was indexed multiple times with conflicting boosts ({earlier} and {field.Boost}). Use one consistent boost per field per document.");
            }
        }
    }

    /// <summary>Adds a document after the writer and DWPT admission checks have completed.</summary>
    internal void AddPrevalidatedDocument(LeanDocument doc)
        => AddPrevalidatedDocument(doc, PrepareSpatialShapes(doc));

    /// <summary>
    /// Adds a document after every check. <paramref name="beforeAdmission"/> runs once the whole document is in the
    /// buffer, just before it is counted, so it does not run for a document whose analysis fails.
    /// </summary>
    internal void AddPrevalidatedDocument(
        LeanDocument doc,
        PreparedSpatialDocument? preparedSpatialShapes,
        Action? beforeAdmission = null)
    {
        int first = DocCount;
        BeginAddition();
        try
        {
            try
            {
                AddDocumentCore(doc, preparedSpatialShapes, beforeAdmission);
            }
            finally
            {
                preparedSpatialShapes?.Dispose();
            }
        }
        catch when (_analysisFailed)
        {
            ContainFailure(first);
            throw;
        }
    }

    private void BeginAddition()
    {
        _analysisFailed = false;
        LastFailureContained = false;
    }

    /// <summary>
    /// Marks the documents from <paramref name="first"/> to the one being added as failed. They keep their document IDs,
    /// because their postings are already written.
    /// </summary>
    private void ContainFailure(int first)
    {
        // The document being added is not counted yet.
        CountDocument(sequence: 0);
        FailedDocs ??= [];
        for (int docId = first; docId < DocCount; docId++)
            FailedDocs.Add(docId);

        // A buffer without a single good document is emptied, so no segment consists of failures.
        if (FailedDocs.Count == DocCount)
            ClearAll();
        LastFailureContained = true;
    }

    private void CountDocument(long sequence)
    {
        DocCount++;
        AddCounted(DocSequences, sequence);
    }

    private void AddDocumentCore(
        LeanDocument doc,
        PreparedSpatialDocument? preparedSpatialShapes,
        Action? beforeAdmission = null)
    {
        int localDocId = DocCount;
        Span<byte> packedGeoPoint = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        Span<byte> geoPointDocValue = stackalloc byte[GeoPointDocValues.ValueLength];
        AddCounted(StoredDocStarts, StoredFieldIds.Count);

        for (int fieldIndex = 0; fieldIndex < doc.Fields.Count; fieldIndex++)
        {
            IField field = doc.Fields[fieldIndex];
            switch (field)
            {
                case TextField tf:
                    TrackFieldBoost(tf.Name, localDocId, tf.Boost);
                    IndexTextField(tf.Name, tf.Value, localDocId, tf.IndexOptions);
                    if (tf.IsStored)
                    {
                        AppendStored(tf.Name, StoredFieldValue.FromString(tf.Value), storeDocValues: false);
                    }
                    break;
                case StringField sf:
                    TrackFieldBoost(sf.Name, localDocId, sf.Boost);
                    IndexStringField(sf.Name, sf.Value, localDocId, UsageOf(sf.Name));
                    if (sf.IsStored)
                    {
                        AppendStored(sf.Name, StoredFieldValue.FromString(sf.Value), storeDocValues: false);
                    }
                    break;
                case NumericField nf:
                    TrackFieldBoost(nf.Name, localDocId, nf.Boost);
                    IndexNumericField(nf.Name, nf.Value, localDocId, UsageOf(nf.Name) != FieldUsage.None);
                    if (nf.IsStored)
                    {
                        var storedValue = nf.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        AppendStored(nf.Name, StoredFieldValue.FromString(storedValue), storeDocValues: false);
                    }
                    break;
                case Int64Field lf:
                    TrackFieldBoost(lf.Name, localDocId, lf.Boost);
                    IndexInt64Field(lf.Name, lf.Value, localDocId, UsageOf(lf.Name) != FieldUsage.None);
                    if (lf.IsStored)
                    {
                        var storedValue = lf.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        AppendStored(lf.Name, StoredFieldValue.FromString(storedValue), storeDocValues: false);
                    }
                    break;
                case StoredField sf:
                    AppendStored(sf.Name, StoredFieldValue.FromString(sf.Value), storeDocValues: false);
                    break;
                case BinaryField bf:
                    AppendStored(bf.Name, StoredFieldValue.FromBinary(bf.Value.Span), storeDocValues: bf.StoreDocValues);
                    break;
                case InetAddressField ipf:
                    AppendStored(
                        ipf.Name,
                        StoredFieldValue.FromBinary(ipf.Value.Span),
                        storeDocValues: ipf.StoreDocValues);
                    break;
                case VectorField vf:
                    TrackFieldBoost(vf.Name, localDocId, vf.Boost);
                    IndexVectorField(vf.Name, vf.Value, localDocId);
                    break;
                case GeoPointField gf:
                    RegisterSpatialField(gf.Name, SpatialFieldKind.GeoPoint);
                    TrackFieldBoost(gf.Name, localDocId, gf.Boost);
                    GeoEncodingUtils.WriteLonSortable(gf.Longitude, packedGeoPoint);
                    GeoEncodingUtils.WriteLatSortable(gf.Latitude, packedGeoPoint[PackedBkdConfig.FixedBytesPerDimension..]);
                    AddPackedBkdValue(
                        gf.Name,
                        PackedBkdConfig.Point2D(_config.BKDMaxLeafSize),
                        packedGeoPoint,
                        localDocId);
                    GeoPointDocValues.Encode(gf.Latitude, gf.Longitude, geoPointDocValue);
                    AddBinaryDocValue(
                        GeoPointDocValues.GetFieldName(gf.Name),
                        localDocId,
                        geoPointDocValue);
                    // Latitude and longitude points cannot be paired across repeats, so a repeated point keeps only the last.
                    IndexNumericField(gf.LatFieldName, gf.Latitude, localDocId, gf.StoreDocValues, keepEarlierValues: false);
                    IndexNumericField(gf.LonFieldName, gf.Longitude, localDocId, gf.StoreDocValues, keepEarlierValues: false);
                    if (gf.IsStored)
                    {
                        AppendStored(gf.Name, StoredFieldValue.FromString(gf.Value), storeDocValues: false);
                        // The point field keeps its own text value as binary doc values (unchanged by ADR060).
                        if (gf.StoreDocValues)
                            AddBinaryDocValue(gf.Name, localDocId, gf.Value);
                    }
                    break;
                case XYPointField xy:
                    RegisterSpatialField(xy.Name, SpatialFieldKind.XYPoint);
                    TrackFieldBoost(xy.Name, localDocId, xy.Boost);
                    XYEncodingUtils.Encode(xy.X, packedGeoPoint);
                    XYEncodingUtils.Encode(xy.Y, packedGeoPoint[PackedBkdConfig.FixedBytesPerDimension..]);
                    AddPackedBkdValue(
                        xy.Name,
                        PackedBkdConfig.Point2D(_config.BKDMaxLeafSize),
                        packedGeoPoint,
                        localDocId);
                    AddBinaryDocValue(xy.Name, localDocId, packedGeoPoint);
                    break;
                case LatLonShapeField geoShape:
                {
                    PreparedShapeValue prepared = GetPreparedSpatialShape(preparedSpatialShapes, fieldIndex);
                    RegisterSpatialField(geoShape.Name, SpatialFieldKind.GeoShape);
                    TrackFieldBoost(geoShape.Name, localDocId, geoShape.Boost);
                    ReadOnlyMemory<byte> packedPrimitives =
                        GetPreparedSpatialDocument(preparedSpatialShapes).GetPackedPrimitives(prepared);
                    IndexPreparedShape(
                        geoShape.Name,
                        SpatialFieldKind.GeoShape,
                        packedPrimitives,
                        localDocId);
                    AddShapeDocValuesValue(prepared, localDocId, packedPrimitives.Span);
                    break;
                }
                case XYShapeField xyShape:
                {
                    PreparedShapeValue prepared = GetPreparedSpatialShape(preparedSpatialShapes, fieldIndex);
                    RegisterSpatialField(xyShape.Name, SpatialFieldKind.XYShape);
                    TrackFieldBoost(xyShape.Name, localDocId, xyShape.Boost);
                    ReadOnlyMemory<byte> packedPrimitives =
                        GetPreparedSpatialDocument(preparedSpatialShapes).GetPackedPrimitives(prepared);
                    IndexPreparedShape(
                        xyShape.Name,
                        SpatialFieldKind.XYShape,
                        packedPrimitives,
                        localDocId);
                    AddShapeDocValuesValue(prepared, localDocId, packedPrimitives.Span);
                    break;
                }
            }
        }

        beforeAdmission?.Invoke();
        CountDocument(_nextBlockSequence > 0 ? _nextBlockSequence++ : SequenceSource?.Next() ?? 0);
    }

    public void AddDocumentBlock(IReadOnlyList<LeanDocument> block)
    {
        ValidateDocumentBlock(block);
        foreach (LeanDocument document in block)
            EnsureBufferedSpatialKinds(document);
        AddPrevalidatedDocumentBlock(block, PrepareSpatialShapes(block));
    }

    /// <summary>Checks every document in a block without changing buffer state.</summary>
    internal void ValidateDocumentBlock(IReadOnlyList<LeanDocument> block)
    {
        var spatialKinds = new Dictionary<string, SpatialFieldKind>(StringComparer.Ordinal);
        for (int i = 0; i < block.Count; i++)
        {
            LeanDocument document = block[i];
            ValidateDocument(document);
            foreach (IField field in document.Fields)
            {
                if (!TryGetSpatialKind(field, out SpatialFieldKind kind))
                    continue;
                if (spatialKinds.TryGetValue(field.Name, out SpatialFieldKind existing) && existing != kind)
                    throw new InvalidOperationException($"Spatial field '{field.Name}' has {existing} and {kind} values in one document block.");
                spatialKinds[field.Name] = kind;
            }
        }
    }

    /// <summary>Adds a block after the writer and DWPT admission checks have completed.</summary>
    internal void AddPrevalidatedDocumentBlock(IReadOnlyList<LeanDocument> block)
        => AddPrevalidatedDocumentBlock(block, PrepareSpatialShapes(block));

    internal void AddPrevalidatedDocumentBlock(
        IReadOnlyList<LeanDocument> block,
        IReadOnlyList<PreparedSpatialDocument?> preparedSpatialShapes)
    {
        int first = DocCount;
        BeginAddition();
        try
        {
            try
            {
                if (preparedSpatialShapes.Count != block.Count)
                    throw new ArgumentException("Prepared spatial document count does not match the document block.", nameof(preparedSpatialShapes));
                // A block takes contiguous numbers, so a delete precedes or follows all of it.
                _nextBlockSequence = SequenceSource?.Reserve(block.Count) ?? 0;
                for (int i = 0; i < block.Count; i++)
                    AddDocumentCore(block[i], preparedSpatialShapes[i]);
                (Blocks ??= []).Add((first, DocCount - 1));
            }
            finally
            {
                _nextBlockSequence = 0;
                foreach (PreparedSpatialDocument? prepared in preparedSpatialShapes)
                    prepared?.Dispose();
            }
        }
        catch when (_analysisFailed)
        {
            ContainFailure(first);
            // What was added stays one block, so its children cannot join the block after it.
            if (DocCount > first)
                (Blocks ??= []).Add((first, DocCount - 1));
            throw;
        }
    }
}
