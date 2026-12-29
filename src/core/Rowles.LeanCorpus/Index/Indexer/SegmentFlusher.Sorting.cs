using System.Buffers;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Index.Indexer.Postings;
namespace Rowles.LeanCorpus.Index.Indexer;

internal static partial class SegmentFlusher
{
    private sealed class PostingSortDocComparer : Comparer<PostingSortDoc>
    {
        internal static readonly PostingSortDocComparer Instance = new();

        public override int Compare(PostingSortDoc x, PostingSortDoc y)
            => x.NewDocId.CompareTo(y.NewDocId);
    }

    internal static int[] ComputeSortPermutation(DwptFlushSnapshot buffer, IndexSort sort)
    {
        int n = buffer.DocCount;
        var perm = new int[n];
        for (int i = 0; i < n; i++) perm[i] = i;

        var fieldCount = sort.Fields.Count;
        var numericKeys = new double[fieldCount][];
        var int64Keys = new long[fieldCount][];
        var stringKeys = new string?[fieldCount][];
        var sortTypes = new SortFieldType[fieldCount];
        var descFlags = new bool[fieldCount];

        for (int f = 0; f < fieldCount; f++)
        {
            var field = sort.Fields[f];
            sortTypes[f] = field.Type;
            descFlags[f] = field.Descending;

            switch (field.Type)
            {
                case SortFieldType.Numeric:
                    var numArr = new double[n];
                    for (int i = 0; i < n; i++)
                        numArr[i] = ResolveNumericSortValue(buffer, field, i);
                    numericKeys[f] = numArr;
                    break;

                case SortFieldType.Int64:
                    var int64Arr = new long[n];
                    for (int i = 0; i < n; i++)
                        int64Arr[i] = ResolveInt64SortValue(buffer, field, i);
                    int64Keys[f] = int64Arr;
                    break;

                case SortFieldType.String:
                    var strArr = new string?[n];
                    for (int i = 0; i < n; i++)
                        strArr[i] = ResolveStringSortValue(buffer, field, i);
                    stringKeys[f] = strArr;
                    break;
            }
        }

        // Fast path: single numeric ascending sort; use keyed sort to avoid delegate per compare.
        if (fieldCount == 1 && sortTypes[0] == SortFieldType.Numeric && !descFlags[0])
        {
            Array.Sort(numericKeys[0], perm);

            // Equal numbers stay in the order they were added, as in the general sort below.
            for (int start = 0, end; start < n; start = end)
            {
                end = start + 1;
                while (end < n && numericKeys[0][end].CompareTo(numericKeys[0][start]) == 0)
                    end++;
                Array.Sort(perm, start, end - start);
            }

            return perm;
        }
        Array.Sort(perm, (a, b) =>
        {
            for (int f = 0; f < fieldCount; f++)
            {
                int cmp = sortTypes[f] switch
                {
                    SortFieldType.Numeric => numericKeys[f][a].CompareTo(numericKeys[f][b]),
                    SortFieldType.Int64 => int64Keys[f][a].CompareTo(int64Keys[f][b]),
                    SortFieldType.String => string.Compare(stringKeys[f][a], stringKeys[f][b], StringComparison.Ordinal),
                    SortFieldType.DocId => a.CompareTo(b),
                    _ => 0
                };
                if (descFlags[f]) cmp = -cmp;
                if (cmp != 0) return cmp;
            }
            return a.CompareTo(b);
        });

        return perm;
    }

    private static void RemapExtraPoints<T>(Dictionary<string, List<(int DocId, T Value)>> extras, int[] inversePerm)
    {
        foreach (var points in extras.Values)
        {
            for (int i = 0; i < points.Count; i++)
            {
                var (oldDoc, value) = points[i];
                points[i] = (oldDoc < inversePerm.Length ? inversePerm[oldDoc] : oldDoc, value);
            }
        }
    }

    private static double ResolveNumericSortValue(DwptFlushSnapshot source, SortField field, int docId)
    {
        if (source.SortedNumericDocValues.TryGetValue(field.FieldName, out var sortedValues)
            && sortedValues.TryGetValue(docId, out var multiValues)
            && multiValues.Count > 0)
        {
            return SelectNumericValue(multiValues, field.Selector);
        }

        if (source.NumericIndex.TryGetValue(field.FieldName, out var indexedValues)
            && indexedValues.TryGetValue(docId, out var indexedValue))
            return indexedValue;

        // Whole numbers have columns of their own, which a search by decimals also reads.
        return TryGetInt64SortValue(source, field, docId, out long whole)
            ? whole
            : ResolveStoredDouble(source, field.FieldName, docId);
    }

    private static long ResolveInt64SortValue(DwptFlushSnapshot source, SortField field, int docId)
        => TryGetInt64SortValue(source, field, docId, out long value)
            ? value
            : ResolveStoredInt64(source, field.FieldName, docId);

    private static bool TryGetInt64SortValue(DwptFlushSnapshot source, SortField field, int docId, out long value)
    {
        if (source.Int64SortedDocValues.TryGetValue(field.FieldName, out var sortedValues)
            && sortedValues.TryGetValue(docId, out var multiValues)
            && multiValues.Count > 0)
        {
            value = SelectInt64Value(multiValues, field.Selector);
            return true;
        }

        value = 0;
        return source.Int64Index.TryGetValue(field.FieldName, out var indexedValues)
            && indexedValues.TryGetValue(docId, out value);
    }

    private static string? ResolveStringSortValue(DwptFlushSnapshot source, SortField field, int docId)
    {
        if (source.SortedSetDocValues.TryGetValue(field.FieldName, out var sortedValues)
            && sortedValues.TryGetValue(docId, out var multiValues)
            && multiValues.Count > 0)
        {
            return field.Selector == SortValueSelector.Max
                ? multiValues.Max(StringComparer.Ordinal)
                : multiValues.Min(StringComparer.Ordinal);
        }

        if (source.SortedDocValues.TryGetValue(field.FieldName, out var values)
            && docId < values.Count
            && values[docId] is { } single)
            return single;

        if (source.BinaryDocValues.TryGetValue(field.FieldName, out var binaryValues)
            && binaryValues.TryGetValue(docId, out var binaryValuesForDoc)
            && binaryValuesForDoc.Count > 0)
            return System.Text.Encoding.UTF8.GetString(binaryValuesForDoc[0]);

        return ResolveStoredString(source, field.FieldName, docId);
    }

    internal static double SelectNumericValue(IReadOnlyList<double> values, SortValueSelector selector)
    {
        double selected = values[0];
        for (int i = 1; i < values.Count; i++)
        {
            // CompareTo puts NaN before every number, as the sorted column and a search do.
            int comparison = values[i].CompareTo(selected);
            if (selector == SortValueSelector.Max ? comparison > 0 : comparison < 0)
                selected = values[i];
        }
        return selected;
    }

    internal static long SelectInt64Value(IReadOnlyList<long> values, SortValueSelector selector)
    {
        long selected = values[0];
        for (int i = 1; i < values.Count; i++)
        {
            if (selector == SortValueSelector.Max ? values[i] > selected : values[i] < selected)
                selected = values[i];
        }
        return selected;
    }

    private static double ResolveStoredDouble(DwptFlushSnapshot source, string fieldName, int docId)
    {
        if (!TryGetStoredValue(source, fieldName, docId, out var value))
            return 0;
        if (value.IsLong)
            return value.LongValue;
        return value.StringValue is not null
            && double.TryParse(value.StringValue, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static long ResolveStoredInt64(DwptFlushSnapshot source, string fieldName, int docId)
    {
        if (!TryGetStoredValue(source, fieldName, docId, out var value))
            return 0;
        if (value.IsLong)
            return value.LongValue;
        return value.StringValue is not null
            && long.TryParse(value.StringValue, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static string? ResolveStoredString(DwptFlushSnapshot source, string fieldName, int docId)
    {
        return TryGetStoredValue(source, fieldName, docId, out var value)
            ? value.StringValue
            : null;
    }

    private static bool TryGetStoredValue(
        DwptFlushSnapshot source,
        string fieldName,
        int docId,
        out Codecs.StoredFields.StoredFieldValue value)
    {
        value = default;
        if ((uint)docId >= (uint)source.StoredDocStarts.Count)
            return false;

        int start = source.StoredDocStarts[docId];
        int end = docId + 1 < source.StoredDocStarts.Count
            ? source.StoredDocStarts[docId + 1]
            : source.StoredFieldIds.Count;
        for (int i = start; i < end; i++)
        {
            int fieldId = source.StoredFieldIds[i];
            if ((uint)fieldId < (uint)source.StoredFieldIdToName.Count
                && string.Equals(source.StoredFieldIdToName[fieldId], fieldName, StringComparison.Ordinal))
            {
                value = source.StoredValues[i];
                return true;
            }
        }

        return false;
    }

    internal static void ApplySortPermutation(DwptFlushSnapshot buffer, int[] sortPerm, int[] inversePerm)
    {
        int n = buffer.DocCount;

        // The postings store is immutable after snapshot capture. Its document
        // IDs are remapped while each term is materialised for output.
        RemapStoredFields(buffer, sortPerm, n);
        RemapDocTokenCounts(buffer, sortPerm, n);

        foreach (var field in buffer.FieldBoosts.Keys.ToArray())
        {
            var docMap = buffer.FieldBoosts[field];
            var remapped = new Dictionary<int, float>(docMap.Count);
            foreach (var (oldDoc, boost) in docMap)
            {
                if (oldDoc < inversePerm.Length)
                    remapped[inversePerm[oldDoc]] = boost;
            }
            buffer.FieldBoosts[field] = remapped;
        }

        foreach (var field in buffer.NumericDocValues.Keys.ToArray())
        {
            var list = buffer.NumericDocValues[field];
            var reordered = new List<double>(n);
            for (int i = 0; i < n; i++)
            {
                int old = sortPerm[i];
                reordered.Add(old < list.Count ? list[old] : 0);
            }
            buffer.NumericDocValues[field] = reordered;
        }

        foreach (var field in buffer.Int64DocValues.Keys.ToArray())
        {
            var list = buffer.Int64DocValues[field];
            var reordered = new List<long>(n);
            for (int i = 0; i < n; i++)
            {
                int old = sortPerm[i];
                reordered.Add(old < list.Count ? list[old] : 0);
            }
            buffer.Int64DocValues[field] = reordered;
        }

        foreach (var field in buffer.SortedDocValues.Keys.ToArray())
        {
            var list = buffer.SortedDocValues[field];
            var reordered = new List<string?>(n);
            for (int i = 0; i < n; i++)
            {
                int old = sortPerm[i];
                reordered.Add(old < list.Count ? list[old] : null);
            }
            buffer.SortedDocValues[field] = reordered;
        }

        RemapMultiValuedDocValues(buffer.SortedSetDocValues, sortPerm, n);
        RemapMultiValuedDocValues(buffer.SortedNumericDocValues, sortPerm, n);
        RemapMultiValuedDocValues(buffer.Int64SortedDocValues, sortPerm, n);
        RemapMultiValuedDocValues(buffer.BinaryDocValues, sortPerm, n);

        foreach (var field in buffer.NumericIndex.Keys.ToArray())
        {
            var docMap = buffer.NumericIndex[field];
            var remapped = new Dictionary<int, double>(docMap.Count);
            foreach (var (oldDoc, val) in docMap)
            {
                if (oldDoc < inversePerm.Length)
                    remapped[inversePerm[oldDoc]] = val;
            }
            buffer.NumericIndex[field] = remapped;
        }

        RemapExtraPoints(buffer.NumericExtraPoints, inversePerm);
        RemapExtraPoints(buffer.Int64ExtraPoints, inversePerm);

        foreach (var field in buffer.Int64Index.Keys.ToArray())
        {
            var docMap = buffer.Int64Index[field];
            var remapped = new Dictionary<int, long>(docMap.Count);
            foreach (var (oldDoc, val) in docMap)
            {
                if (oldDoc < inversePerm.Length)
                    remapped[inversePerm[oldDoc]] = val;
            }
            buffer.Int64Index[field] = remapped;
        }

        foreach (var packedField in buffer.PackedBkdFields.Values)
            packedField.RemapDocumentIds(inversePerm);

        foreach (ShapeDocValuesFieldBuffer field in buffer.ShapeDocValuesFields.Values)
            field.RemapDocumentIds(inversePerm);

        if (buffer.Vectors.Count > 0)
        {
            var newOuter = new Dictionary<string, Dictionary<int, ReadOnlyMemory<float>>>(
                buffer.Vectors.Count, StringComparer.Ordinal);
            foreach (var (fieldName, docMap) in buffer.Vectors)
            {
                var remapped = new Dictionary<int, ReadOnlyMemory<float>>(docMap.Count);
                foreach (var (oldDoc, vec) in docMap)
                {
                    if (oldDoc < inversePerm.Length)
                        remapped[inversePerm[oldDoc]] = vec;
                }
                newOuter[fieldName] = remapped;
            }
            buffer.Vectors.Clear();
            foreach (var (fieldName, docMap) in newOuter)
                buffer.Vectors[fieldName] = docMap;
        }
    }

    private static void RemapStoredFields(DwptFlushSnapshot buffer, int[] sortPerm, int n)
    {
        int totalEntries = buffer.StoredFieldIds.Count;
        var newFieldIds = new List<int>(totalEntries);
        var newValues = new List<Codecs.StoredFields.StoredFieldValue>(totalEntries);
        var newDocStarts = new List<int>(n);

        for (int newDoc = 0; newDoc < n; newDoc++)
        {
            int oldDoc = sortPerm[newDoc];
            newDocStarts.Add(newFieldIds.Count);

            int start = oldDoc < buffer.StoredDocStarts.Count ? buffer.StoredDocStarts[oldDoc] : totalEntries;
            int end = (oldDoc + 1) < buffer.StoredDocStarts.Count ? buffer.StoredDocStarts[oldDoc + 1] : totalEntries;

            for (int j = start; j < end; j++)
            {
                newFieldIds.Add(buffer.StoredFieldIds[j]);
                newValues.Add(buffer.StoredValues[j]);
            }
        }

        buffer.StoredFieldIds.Clear();
        buffer.StoredFieldIds.AddRange(newFieldIds);
        buffer.StoredValues.Clear();
        buffer.StoredValues.AddRange(newValues);
        buffer.StoredDocStarts.Clear();
        buffer.StoredDocStarts.AddRange(newDocStarts);
    }

    private static void RemapDocTokenCounts(DwptFlushSnapshot buffer, int[] sortPerm, int n)
    {
        if (buffer.DocTokenCounts.Count == 0) return;
        var keysBuf = ArrayPool<string>.Shared.Rent(buffer.DocTokenCounts.Count);
        try
        {
            int k = 0;
            foreach (var key in buffer.DocTokenCounts.Keys) keysBuf[k++] = key;
            for (int idx = 0; idx < k; idx++)
            {
                var field = keysBuf[idx];
                var old = buffer.DocTokenCounts[field];
                // A field that only early documents have is shorter than the segment.
                var reordered = new int[n];
                for (int i = 0; i < n; i++)
                {
                    int oldDoc = sortPerm[i];
                    reordered[i] = oldDoc < old.Length ? old[oldDoc] : 0;
                }
                buffer.DocTokenCounts[field] = reordered;
            }
        }
        finally
        {
            ArrayPool<string>.Shared.Return(keysBuf, clearArray: true);
        }
    }

    private static void RemapMultiValuedDocValues<T>(
        Dictionary<string, Dictionary<int, List<T>>> source,
        int[] sortPerm,
        int docCount)
    {
        foreach (var (field, docMap) in source)
        {
            var remapped = new Dictionary<int, List<T>>(docMap.Count);
            for (int newDocId = 0; newDocId < docCount; newDocId++)
            {
                int oldDocId = sortPerm[newDocId];
                if (docMap.TryGetValue(oldDocId, out var values))
                    remapped[newDocId] = values;
            }

            source[field] = remapped;
        }
    }
}
