using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    internal void ValidateDocument(LeanDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);
        _config.Schema?.Validate(doc);
        ValidateAnalysisIdentities(doc);
        ValidateSpatialKinds(doc);
    }

    /// <summary>
    /// Rejects a document before any mutation when one of its analysed fields would change analysis
    /// identity (ADR051), so the rejection leaves the writer usable.
    /// </summary>
    private void ValidateAnalysisIdentities(LeanDocument doc)
    {
        var fields = doc.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            if (fields[i] is TextField text)
                AnalysisIdentities.EnsureField(text.Name);
        }
    }

    internal void ValidateDocuments(IReadOnlyList<LeanDocument> documents)
    {
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);
        if (_config.Schema is not { } schema)
        {
            for (int i = 0; i < documents.Count; i++)
            {
                ArgumentNullException.ThrowIfNull(documents[i]);
                ValidateAnalysisIdentities(documents[i]);
                ValidateSpatialKinds(documents[i]);
            }
            return;
        }

        for (int i = 0; i < documents.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(documents[i]);
            schema.Validate(documents[i]);
            ValidateAnalysisIdentities(documents[i]);
            ValidateSpatialKinds(documents[i]);
        }
    }

    #region Spatial kinds

    /// <summary>
    /// Rejects a document before any mutation when one of its spatial fields would change kind (ADR034). Runs outside
    /// the buffers, because looking at the segments takes the write lock.
    /// </summary>
    private void ValidateSpatialKinds(LeanDocument doc)
    {
        if (AcceptsAnySpatialKindForTests)
            return;
        var fields = doc.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            if (DocumentsWriterPerThread.TryGetSpatialKind(fields[i], out SpatialFieldKind kind))
                EnsureSpatialKindAccepted(fields[i].Name, kind);
        }
    }

    private void EnsureSpatialKindAccepted(string field, SpatialFieldKind kind)
    {
        if (!_spatialKinds.TryAccept(field, kind))
            ReviewSpatialKinds(field, kind);
    }

    private void ReviewSpatialKinds(string field, SpatialFieldKind kind)
    {
        lock (_writeLock)
        {
            // Another thread may have reviewed the field while this one waited.
            if (!_spatialKinds.TryAccept(field, kind))
                _spatialKinds.Review(field, used => IsSpatialKindUsed(field, used));
        }
        _spatialKinds.EnsureAccepted(field, kind);
    }

    /// <summary>Refuses a kind that is not recorded, without looking at the segments, so it is safe inside a buffer.</summary>
    internal void EnsureSpatialKindsRecorded(LeanDocument doc)
    {
        if (AcceptsAnySpatialKindForTests)
            return;
        foreach (IField field in doc.Fields)
        {
            if (DocumentsWriterPerThread.TryGetSpatialKind(field, out SpatialFieldKind kind))
                _spatialKinds.EnsureAccepted(field.Name, kind);
        }
    }

    /// <summary>Whether a document that is kept has a value of the kind. Caller holds <see cref="WriteLock"/>.</summary>
    private bool IsSpatialKindUsed(string field, SpatialFieldKind kind)
    {
        // Rolling a prepared commit back returns to the segments it replaced.
        foreach (SegmentInfo segment in _committedSegments.Concat(_preparedSegments ?? []))
        {
            if (segment.HasNothingToKeep
                || !SpatialPointFieldCompatibility.TryGetKind(segment, field, out SpatialFieldKind held)
                || held != kind)
                continue;
            using var reader = new SegmentReader(_directory, segment, _config.CodecCatalog);
            if (SpatialFieldUsage.HasKeptValue(segment, reader, field))
                return true;
        }
        return false;
    }

    #endregion

    /// <summary>
    /// Reserves vector dimensions and spatial kinds only after DWPT-local token preflight has succeeded.
    /// The complete document or block is checked before a new field is recorded.
    /// </summary>
    /// <param name="document">The document to admit.</param>
    /// <param name="holdsSpatialKinds">
    /// Whether the buffer holds every spatial kind of the document. Those stay recorded until the buffer is a segment.
    /// </param>
    internal void ReserveFieldShapes(LeanDocument document, bool holdsSpatialKinds)
    {
        string? fieldName = null;
        int dimension = 0;
        Dictionary<string, int>? incoming = null;
        foreach (var field in document.Fields)
        {
            if (field is not VectorField vector)
                continue;
            VectorField.EnsureFinite(vector.Value.Span);
            if (fieldName is null)
            {
                fieldName = vector.Name;
                dimension = vector.Value.Length;
                continue;
            }

            incoming ??= new Dictionary<string, int>(StringComparer.Ordinal) { [fieldName] = dimension };
            if (incoming.TryGetValue(vector.Name, out int existing) && existing != vector.Value.Length)
                throw new ArgumentException($"Vector field '{vector.Name}' has inconsistent dimensions within one document.", nameof(document));
            incoming[vector.Name] = vector.Value.Length;
        }
        if (fieldName is not null)
            incoming ??= new Dictionary<string, int>(1, StringComparer.Ordinal) { [fieldName] = dimension };
        List<(string, SpatialFieldKind)>? spatial = null;
        if (!holdsSpatialKinds)
            CollectSpatialKinds(document, ref spatial);
        ReserveFieldShapes(incoming, spatial);
    }

    private void CollectSpatialKinds(LeanDocument document, ref List<(string Field, SpatialFieldKind Kind)>? kinds)
    {
        if (AcceptsAnySpatialKindForTests)
            return;
        var fields = document.Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            if (!DocumentsWriterPerThread.TryGetSpatialKind(fields[i], out SpatialFieldKind kind))
                continue;
            (string, SpatialFieldKind) field = (fields[i].Name, kind);
            kinds ??= [];
            if (!kinds.Contains(field))
                kinds.Add(field);
        }
    }

    internal void ReserveFieldShapes(IReadOnlyList<LeanDocument> documents)
    {
        List<(string, SpatialFieldKind)>? spatial = null;
        Dictionary<string, int>? incoming = null;
        foreach (var document in documents)
        {
            CollectSpatialKinds(document, ref spatial);
            foreach (var field in document.Fields)
            {
                if (field is not VectorField vector)
                    continue;
                VectorField.EnsureFinite(vector.Value.Span);
                incoming ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (incoming.TryGetValue(vector.Name, out int existing) && existing != vector.Value.Length)
                    throw new ArgumentException($"Vector field '{vector.Name}' has inconsistent dimensions within one admission batch.", nameof(documents));
                incoming[vector.Name] = vector.Value.Length;
            }
        }
        ReserveFieldShapes(incoming, spatial);
    }

    private void ReserveFieldShapes(Dictionary<string, int>? incoming, List<(string, SpatialFieldKind)>? spatial)
    {
        if (incoming is null)
        {
            if (spatial is not null)
                _spatialKinds.Reserve(spatial);
            return;
        }
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);

        lock (_vectorDimensionLock)
        {
            EnsureVectorDimensionsMatch(incoming);
            // Either both are recorded or neither is.
            if (spatial is not null)
                _spatialKinds.Reserve(spatial);
            foreach (var (fieldName, dimension) in incoming)
            {
                _vectorDimensions.TryAdd(fieldName, dimension);
                _documentVectorFields.Add(fieldName);
            }
        }
    }

    /// <summary>
    /// Forgets the vector fields that only a rolled-back import had. A field that any document used stays, because that
    /// document can still be buffered. Call after the segments were rolled back.
    /// </summary>
    internal void ReleaseRolledBackVectorDimensions()
    {
        lock (_vectorDimensionLock)
        {
            var used = _committedSegments
                .SelectMany(static segment => segment.VectorFields, static (_, field) => field.FieldName)
                .Concat(_documentVectorFields)
                .ToHashSet(StringComparer.Ordinal);
            foreach (string field in _vectorDimensions.Keys.Where(field => !used.Contains(field)).ToList())
                _vectorDimensions.Remove(field);
        }
    }

    private void EnsureImportedVectorDimensionsMatch(Dictionary<string, int> incoming)
    {
        EnsureVectorDimensionsMatch(incoming);
        foreach (var segment in _committedSegments)
        {
            foreach (var field in segment.VectorFields)
            {
                if (incoming.TryGetValue(field.FieldName, out int dimension) && dimension != field.Dimension)
                    throw new ArgumentException($"Imported vector field '{field.FieldName}' conflicts with an existing segment's dimension {field.Dimension}.");
            }
        }
    }

    private void EnsureVectorDimensionsMatch(Dictionary<string, int> incoming)
    {
        foreach (var (fieldName, dimension) in incoming)
        {
            if (_vectorDimensions.TryGetValue(fieldName, out int existingDimension) && existingDimension != dimension)
                throw new ArgumentException($"Vector field '{fieldName}' has dimension {dimension}, but the index requires {existingDimension}.");
        }
    }
}
