using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Document;

namespace Rowles.LeanCorpus.Index.Indexer;

public sealed partial class IndexWriter
{
    internal void ValidateDocument(LeanDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);
        _config.Schema?.Validate(doc);
        ValidateAnalysisIdentities(doc);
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
            }
            return;
        }

        for (int i = 0; i < documents.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(documents[i]);
            schema.Validate(documents[i]);
            ValidateAnalysisIdentities(documents[i]);
        }
    }

    /// <summary>
    /// Reserves vector dimensions only after DWPT-local token preflight has succeeded.
    /// The complete document or block is checked before a new field dimension is recorded.
    /// </summary>
    internal void ValidateVectorDimensions(LeanDocument document)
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
        if (fieldName is null)
            return;
        ValidateIncomingVectorDimensions(incoming ?? new Dictionary<string, int>(1, StringComparer.Ordinal) { [fieldName] = dimension });
    }

    internal void ValidateVectorDimensions(IEnumerable<LeanDocument> documents)
    {
        Dictionary<string, int>? incoming = null;
        foreach (var document in documents)
        {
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
        if (incoming is not null)
            ValidateIncomingVectorDimensions(incoming);
    }

    private void ValidateIncomingVectorDimensions(Dictionary<string, int> incoming)
    {
        VectorCodecFiles.EnsureCanCreate(_config.VectorQuantisation);

        lock (_vectorDimensionLock)
        {
            EnsureVectorDimensionsMatch(incoming);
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
