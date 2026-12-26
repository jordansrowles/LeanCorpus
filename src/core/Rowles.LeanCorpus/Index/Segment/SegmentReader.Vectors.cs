using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Hnsw;
using Rowles.LeanCorpus.Codecs.Vectors;

namespace Rowles.LeanCorpus.Index.Segment;

internal sealed partial class SegmentReaderState
{
    /// <summary>Returns whether this segment has vector data.</summary>
    public bool HasVectors => _vectorPaths.Count > 0;

    /// <summary>Reads the vector for a given document from the first available vector field (legacy convenience).</summary>
    public float[]? GetVector(int docId)
    {
        foreach (var fieldName in _vectorPaths.Keys)
        {
            var result = ReadVectorFromField(fieldName, docId);
            if (result is not null)
                return result;
        }
        return null;
    }

    /// <summary>Reads the vector for a given document on the named vector field.</summary>
    public float[]? GetVector(string fieldName, int docId)
    {
        if (ReadVectorFromField(fieldName, docId) is { } vec)
            return vec;
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            return GetVector(docId);
        return null;
    }

    internal bool HasVector(string fieldName, int docId)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();
        if (!_vectorFieldStates.TryGetValue(fieldName, out var state) || !EnsureVectorReadersLoaded(fieldName, state))
            return false;
        if (state.Vector is { HasPersistedPresence: true } vector)
            return vector.HasVector(docId);
        if (state.QuantisedVector is { HasPersistedPresence: true } quantised)
            return quantised.HasVector(docId);
        // Legacy dense bodies have no presence. Persisted graph membership is authoritative.
        if (FindVectorField(fieldName)?.HasHnsw == true)
            return GetHnswGraph(fieldName)?.ContainsNode(docId) == true;
        throw new InvalidDataException($"UnsupportedMigrationPath: v1 vector field '{fieldName}' has no authoritative persisted presence; rebuild it from source documents.");
    }

    /// <summary>
    /// Returns the stored vector for an exact scan without allocating. Float32 vectors are
    /// borrowed from the mapped file; other stored forms decode into <paramref name="scratch"/>,
    /// which must have the field's dimension. Returns an empty span when the document has no
    /// vector. The span is valid only while the caller's query pin holds this state.
    /// </summary>
    internal ReadOnlySpan<float> BorrowVector(string fieldName, int docId, Span<float> scratch)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
            return default;

        if (fieldState.Vector is { } vectorReader)
            return vectorReader.ReadVectorSpan(docId, scratch);
        if (fieldState.QuantisedVector is { } quantisedVectorReader)
        {
            quantisedVectorReader.ReadVector(docId, scratch);
            return scratch;
        }
        return default;
    }

    internal bool TryCopyVectorTo(string fieldName, int docId, Span<float> destination)
    {
        if (string.IsNullOrEmpty(fieldName) && _vectorPaths.Count == 1)
            fieldName = _vectorPaths.Keys.First();

        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
        {
            destination.Clear();
            return false;
        }

        if (!EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
        {
            destination.Clear();
            return false;
        }

        if (fieldState.Vector is { } vectorReader)
        {
            vectorReader.ReadVector(docId, destination);
            return true;
        }

        if (fieldState.QuantisedVector is { } quantisedVectorReader)
        {
            quantisedVectorReader.ReadVector(docId, destination);
            return true;
        }

        destination.Clear();
        return false;
    }

    internal bool UsesBbqOsq(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState))
            return false;

        return fieldState.QuantisedVector?.StorageKind == QuantisedVectorStorageKind.BbqOsqCanonicalInt8;
    }

    internal VectorScoringGeneration GetVectorScoringGeneration(string fieldName)
    {
        VectorFieldInfo? field = _info.VectorFields.FirstOrDefault(candidate =>
            string.Equals(candidate.FieldName, fieldName, StringComparison.Ordinal));
        if (field is null)
            throw new InvalidDataException($"Vector field '{fieldName}' has no segment metadata.");

        return field.Quantisation switch
        {
            VectorQuantisation.None => VectorScoringGeneration.Float32,
            VectorQuantisation.Int8 => VectorScoringGeneration.Int8Scalar,
            VectorQuantisation.BBQ when UsesBbqOsq(fieldName) => VectorScoringGeneration.BbqOsqV3,
            VectorQuantisation.BBQ => VectorScoringGeneration.LegacyBbqSign,
            _ => throw new InvalidDataException(
                $"Vector field '{fieldName}' has unsupported quantisation '{field.Quantisation}'."),
        };
    }

    private float[]? ReadVectorFromField(string fieldName, int docId)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState) || !HasVector(fieldName, docId))
            return null;

        if (fieldState.Vector is { } vectorReader)
            return vectorReader.ReadVector(docId);
        return fieldState.QuantisedVector?.ReadVector(docId);
    }

    private bool EnsureVectorReadersLoaded(string fieldName, VectorFieldState fieldState)
    {
        if (fieldState.Vector is not null || fieldState.QuantisedVector is not null)
            return true;
        if (!_vectorPaths.TryGetValue(fieldName, out var path))
            return false;

        lock (fieldState.LoadLock)
        {
            if (fieldState.Vector is not null || fieldState.QuantisedVector is not null)
                return true;

            if (_vectorQuantisation.TryGetValue(fieldName, out var quantisation)
                && quantisation != VectorQuantisation.None)
            {
                var vector = QuantisedVectorReader.Open(_files.OpenInput(path));
                try
                {
                    ValidateVectorMetadata(fieldName, vector.DocCount, vector.Dimension);
                    if (vector.Quantisation != quantisation)
                        throw new InvalidDataException("Vector quantisation does not match segment metadata.");
                    fieldState.SetQuantisedVector(vector);
                }
                catch { vector.Dispose(); throw; }
            }
            else
            {
                var vector = VectorReader.Open(_files.OpenInput(path));
                try
                {
                    ValidateVectorMetadata(fieldName, vector.VectorCount, vector.Dimension);
                    fieldState.SetVector(vector);
                }
                catch { vector.Dispose(); throw; }
            }
            return true;
        }
    }

    private void ValidateVectorMetadata(string fieldName, int docCount, int dimension)
    {
        var field = _info.VectorFields.FirstOrDefault(field => field.FieldName == fieldName);
        if (docCount != _info.DocCount || (field is not null && dimension != field.Dimension))
            throw new InvalidDataException("Vector body count or dimension does not match segment metadata.");
    }

    /// <summary>Returns the field names with vector data in this segment.</summary>
    public IReadOnlyCollection<string> VectorFieldNames => _vectorPaths.Keys;

    /// <summary>
    /// Returns the (lazy-loaded) HNSW graph for the given vector field, or null if no graph exists.
    /// Thread-safe; the first caller materialises the graph and subsequent callers reuse it.
    /// </summary>
    internal HnswGraph? GetHnswGraph(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
            return null;
        if (fieldState.GraphLoaded)
            return fieldState.Graph;

        lock (fieldState.LoadLock)
        {
            if (fieldState.GraphLoaded)
                return fieldState.Graph;

            string hnswExtension = VectorFileExtension(fieldName, "hnsw");
            HnswGraph? graph = null;

            if (_files.Exists(hnswExtension) && EnsureVectorReadersLoaded(fieldName, fieldState))
            {
                IVectorSource? src = null;
                if (fieldState.Vector is { } vr)
                    src = new VectorReaderSource(vr);
                else if (fieldState.QuantisedVector is { } qr)
                    src = new QuantisedVectorSource(qr);

                if (src is not null)
                {
                    bool? expectedNormalised = _info.VectorFields
                        .FirstOrDefault(vf => vf.FieldName == fieldName)?.Normalised;
                    graph = HnswReader.Read(_files.OpenInput(hnswExtension), src, expectedNormalised, docIdRemap: null);
                }
            }
            fieldState.SetGraph(graph);
            return graph;
        }
    }

    /// <summary>
    /// Returns the (lazy-loaded) Float32 vector graph for an unquantised field that declares one
    /// (ADR052), or null. A graph that fails its checksum or validation is never exposed and the
    /// failure is remembered; a transient I/O failure is reported but retried on the next call.
    /// <paramref name="unavailableReason"/> names the failure and queries search exactly.
    /// </summary>
    internal VectorGraph? GetVectorGraph(string fieldName, out string? unavailableReason)
    {
        unavailableReason = null;
        VectorFieldInfo? field = FindVectorField(fieldName);
        if (field is not { HasGraph: true, Quantisation: VectorQuantisation.None }
            || !_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState))
            return null;
        if (fieldState.VectorGraphLoaded)
        {
            unavailableReason = fieldState.VectorGraphFailure;
            return fieldState.VectorGraph;
        }

        lock (fieldState.LoadLock)
        {
            if (!fieldState.VectorGraphLoaded)
            {
                VectorGraph? graph = null;
                string? failure = null;
                try
                {
                    if (_graphValidation is not null && _graphValidation.TryGetFailure(fieldName, out string? known))
                    {
                        failure = known;
                    }
                    else if (!EnsureVectorReadersLoaded(fieldName, fieldState)
                        || fieldState.Vector is not { HasPersistedPresence: true } vectors)
                    {
                        failure = "the field has no Float32 vectors with persisted presence";
                    }
                    else
                    {
                        string extension = Path.GetFileName(VectorFieldFiles.GraphFile(_basePath, field))[_info.SegmentId.Length..];
                        bool validated = _graphValidation?.IsValidated(fieldName) == true;
                        graph = VectorGraphReader.Read(_files.OpenInput(extension), new VectorGraphReader.Expectation(
                            field.Dimension, field.Normalised, _info.DocCount, vectors.HasVector), fullValidation: !validated);
                        _graphValidation?.RecordValidated(fieldName);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or CodecFileException or EndOfStreamException)
                {
                    // Structural, checksum or truncated-body failure: the file itself is bad, so
                    // remember it for this state and for every later state of the same reader.
                    // EndOfStreamException is an IOException but never transient here.
                    failure = ex.Message;
                    _graphValidation?.RecordFailure(fieldName, failure);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A transient open failure (sharing violation, handle exhaustion) must not
                    // disable the graph for the reader's lifetime: report it and retry next query.
                    unavailableReason = ex.Message;
                    return null;
                }

                fieldState.SetVectorGraph(graph, failure);
            }

            unavailableReason = fieldState.VectorGraphFailure;
            return fieldState.VectorGraph;
        }
    }

    /// <summary>
    /// Returns the segment metadata for a vector field. A loop rather than a capturing lambda: this
    /// runs once per scored vector, and a captured parameter would allocate on every call.
    /// </summary>
    private VectorFieldInfo? FindVectorField(string fieldName)
    {
        foreach (VectorFieldInfo field in _info.VectorFields)
        {
            if (string.Equals(field.FieldName, fieldName, StringComparison.Ordinal))
                return field;
        }
        return null;
    }

    /// <summary>Returns the field's Float32 vector reader, or null for quantised or absent fields.</summary>
    internal VectorReader? GetFloat32VectorReader(string fieldName)
    {
        if (!_vectorFieldStates.TryGetValue(fieldName, out VectorFieldState? fieldState)
            || !EnsureVectorReadersLoaded(fieldName, fieldState))
            return null;
        return fieldState.Vector;
    }

    /// <summary>Returns the segment-relative name of a vector field's file with the given extension.</summary>
    private string VectorFileExtension(string fieldName, string extension)
    {
        foreach (VectorFieldInfo field in _info.VectorFields)
        {
            if (string.Equals(field.FieldName, fieldName, StringComparison.Ordinal))
                return Path.GetFileName(VectorFilePaths.ForStem(_basePath, VectorFieldFiles.StemOf(field), extension))[_info.SegmentId.Length..];
        }

        return Path.GetFileName(VectorFilePaths.ForStem(_basePath, VectorFilePaths.Sanitise(fieldName), extension))[_info.SegmentId.Length..];
    }
}
