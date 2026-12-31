using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Search.Aggregations;

/// <summary>Describes the numeric DocValues representation used by a field.</summary>
internal readonly record struct NumericFieldAccessor(
    bool IsInt64,
    bool IsSortedNumeric,
    bool IsSingleNumeric);

/// <summary>Contains the values read for one numeric document.</summary>
internal readonly ref struct NumericDocumentValues
{
    private NumericDocumentValues(
        bool isInt64,
        long int64Value,
        DocValuesView<long> int64Values,
        double doubleValue,
        DocValuesView<double> doubleValues)
    {
        IsInt64 = isInt64;
        Int64Value = int64Value;
        Int64Values = int64Values;
        DoubleValue = doubleValue;
        DoubleValues = doubleValues;
    }

    public bool IsInt64 { get; }

    public long Int64Value { get; }

    public DocValuesView<long> Int64Values { get; }

    public double DoubleValue { get; }

    public DocValuesView<double> DoubleValues { get; }

    public static NumericDocumentValues Single(long value)
        => new(isInt64: true, int64Value: value, int64Values: default, doubleValue: 0, doubleValues: default);

    public static NumericDocumentValues Multiple(IReadOnlyList<long> values)
        => Multiple(new DocValuesView<long>(values));

    public static NumericDocumentValues Multiple(DocValuesView<long> values)
        => new(isInt64: true, int64Value: 0, int64Values: values, doubleValue: 0, doubleValues: default);

    public static NumericDocumentValues Single(double value)
        => new(isInt64: false, int64Value: 0, int64Values: default, doubleValue: value, doubleValues: default);

    public static NumericDocumentValues Multiple(IReadOnlyList<double> values)
        => Multiple(new DocValuesView<double>(values));

    public static NumericDocumentValues Multiple(DocValuesView<double> values)
        => new(isInt64: false, int64Value: 0, int64Values: default, doubleValue: 0, doubleValues: values);
}

/// <summary>Shares numeric field representation and document-value access logic.</summary>
internal static class NumericFieldValues
{
    public static NumericFieldAccessor ResolveFieldAccessor(
        string fieldName,
        IReadOnlyList<SegmentReader> readers)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        ArgumentNullException.ThrowIfNull(readers);
        NumericFieldAccessor? resolved = null;
        foreach (var reader in readers)
        {
            // One pin covers every question about the segment, instead of a read lease for each.
            var current = reader.WithQueryPin(fieldName, static (pinned, field) => DetermineSegmentAccessor(pinned, field));
            if (current is null)
            {
                if (!reader.Info.FieldNames.Contains(fieldName, StringComparer.Ordinal))
                    continue;
                throw new InvalidOperationException(
                    $"Numeric field '{fieldName}' has an incompatible non-numeric representation in segment '{reader.Info.SegmentId}'.");
            }

            if (resolved is null)
                resolved = current;
            else if (resolved.Value != current.Value)
                throw new InvalidOperationException(
                    $"Numeric field '{fieldName}' has incompatible DocValues representations across segments.");
        }

        return resolved ?? default;
    }

    /// <summary>Returns how a segment holds the numbers of a field, or null when it has none.</summary>
    private static NumericFieldAccessor? DetermineSegmentAccessor(SegmentReader reader, string fieldName)
    {
        bool hasSortedInt64 = reader.HasSortedInt64DocValues(fieldName);
        bool hasSortedDouble = reader.HasSortedNumericDocValues(fieldName);
        bool hasInt64 = hasSortedInt64 || reader.HasInt64Index(fieldName) || reader.HasInt64DocValues(fieldName);
        bool hasDouble = hasSortedDouble || reader.HasNumericIndex(fieldName) || reader.HasNumericDocValues(fieldName);
        // A merge can put both in one segment. Reading only one of them would leave documents out without a word.
        if (hasInt64 && hasDouble)
            throw new InvalidOperationException(
                $"Numeric field '{fieldName}' has both Int64 and floating-point values in segment '{reader.Info.SegmentId}'.");

        // Sorted-numeric takes priority because it is the multi-value form.
        if (hasSortedDouble)
            return new NumericFieldAccessor(IsInt64: false, IsSortedNumeric: true, IsSingleNumeric: false);
        if (hasSortedInt64)
            return new NumericFieldAccessor(IsInt64: true, IsSortedNumeric: true, IsSingleNumeric: false);

        if (hasInt64)
            return new NumericFieldAccessor(IsInt64: true, IsSortedNumeric: false, IsSingleNumeric: true);
        if (hasDouble)
            return new NumericFieldAccessor(IsInt64: false, IsSortedNumeric: false, IsSingleNumeric: true);

        return null;
    }

    public static bool TryRead(
        SegmentReader reader,
        string fieldName,
        int localDocId,
        NumericFieldAccessor accessor,
        out NumericDocumentValues values)
    {
        var segment = default(NumericSegmentAccessor);
        return segment.TryRead(reader, fieldName, localDocId, accessor, out values);
    }

    /// <summary>
    /// Resolves one segment's representation of <paramref name="fieldName"/> and checks it against
    /// the collection-wide <paramref name="accessor"/>. Returns <see langword="false"/> when the
    /// segment has no numeric values for the field.
    /// </summary>
    internal static bool TryResolveSegment(
        SegmentReader reader,
        string fieldName,
        NumericFieldAccessor accessor,
        out NumericFieldAccessor segmentAccessor)
    {
        // One query pin covers the several facade lookups below instead of a read lease each.
        var resolved = reader.WithQueryPin(fieldName, static (pinned, field) => DetermineSegmentAccessor(pinned, field));
        segmentAccessor = resolved.GetValueOrDefault();
        if (resolved is null)
            return false;

        // Segment layouts may legitimately differ when old and new segments coexist.
        // Do not let the first segment's representation silently discard values from a
        // later segment with an incompatible numeric shape.
        if (segmentAccessor.IsInt64 != accessor.IsInt64
            || segmentAccessor.IsSortedNumeric != accessor.IsSortedNumeric)
        {
            throw new InvalidOperationException(
                $"Numeric field '{fieldName}' has incompatible DocValues representations across segments.");
        }

        return true;
    }

    internal static bool TryReadCore(
        SegmentReader reader,
        string fieldName,
        int localDocId,
        NumericFieldAccessor accessor,
        out NumericDocumentValues values)
    {
        if (accessor.IsInt64)
        {
            // Keep the single-value path scalar and borrow a view for repeated values.
            if (accessor.IsSortedNumeric)
            {
                if (reader.TryGetSingleSortedInt64Value(fieldName, localDocId, out long single, out bool multiValued))
                {
                    values = NumericDocumentValues.Single(single);
                    return true;
                }

                if (multiValued && reader.TryGetSortedInt64View(fieldName, localDocId, out var int64Values))
                {
                    values = NumericDocumentValues.Multiple(int64Values);
                    return true;
                }
            }

            if (accessor.IsSingleNumeric
                && reader.TryGetInt64Value(fieldName, localDocId, out long int64Value))
            {
                values = NumericDocumentValues.Single(int64Value);
                return true;
            }
        }
        else
        {
            if (accessor.IsSortedNumeric)
            {
                if (reader.TryGetSingleSortedNumericValue(fieldName, localDocId, out double single, out bool multiValued))
                {
                    values = NumericDocumentValues.Single(single);
                    return true;
                }

                if (multiValued && reader.TryGetSortedNumericView(fieldName, localDocId, out var doubleValues))
                {
                    values = NumericDocumentValues.Multiple(doubleValues);
                    return true;
                }
            }

            if (accessor.IsSingleNumeric
                && reader.TryGetNumericValue(fieldName, localDocId, out double doubleValue))
            {
                values = NumericDocumentValues.Single(doubleValue);
                return true;
            }
        }

        values = default;
        return false;
    }
}

/// <summary>
/// Caches one field's segment-level resolution for a collector, so the representation check runs
/// once per segment rather than once per matching document.
/// </summary>
/// <remarks>
/// Only the representation descriptor is cached, never a segment state, value or view, so nothing
/// outlives the lease under which the reader is used (ADR011, ADR027). A collector keeps one per
/// field and passes it by reference.
/// </remarks>
internal struct NumericSegmentAccessor
{
    private SegmentReader? _reader;
    private bool _hasValues;
    private NumericFieldAccessor _segmentAccessor;

    public bool TryRead(
        SegmentReader reader,
        string fieldName,
        int localDocId,
        NumericFieldAccessor accessor,
        out NumericDocumentValues values)
    {
        if (!ReferenceEquals(_reader, reader))
        {
            _hasValues = NumericFieldValues.TryResolveSegment(reader, fieldName, accessor, out _segmentAccessor);
            _reader = reader;
        }

        if (!_hasValues)
        {
            values = default;
            return false;
        }

        return NumericFieldValues.TryReadCore(reader, fieldName, localDocId, _segmentAccessor, out values);
    }
}
