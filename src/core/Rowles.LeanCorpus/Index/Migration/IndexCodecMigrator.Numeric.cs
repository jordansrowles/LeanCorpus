using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Migration;

public static partial class IndexCodecMigrator
{
    private static void RewriteNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        // Single pass: enumerate once into memory, so the MMF handle releases
        // before the Move. Two-pass enumeration opens IndexInput twice on the
        // same file, causing LLIDX040 on Windows.
        var allFields = NumericDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values, _) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = new Dictionary<string, double[]>(allFields.Count, StringComparer.Ordinal);
        var presence = new Dictionary<string, IReadOnlyCollection<int>>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, fieldValues, fieldPresence) in allFields)
        {
            fields.Add(fieldName, fieldValues);
            if (fieldPresence is not null)
                presence.Add(fieldName, fieldPresence.ToHashSet());
        }

        NumericDocValuesWriter.Write(targetPath, fields, maxDocCount, presence, durable: true);
    }

    private static void RewriteSortedDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteSortedSetDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedSetDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedSetDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteSortedNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedNumericDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedNumericDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteBinaryDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = BinaryDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        BinaryDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteInt64DocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var (fields, bitmaps) = Int64DocValuesReader.Read(sourcePath, expectedDocumentCount);
        if (fields.Count == 0)
            return;

        int maxDocCount = fields.Values.Max(static values => values.Length);
        var presence = new Dictionary<string, IReadOnlyCollection<int>>(bitmaps.Count, StringComparer.Ordinal);
        foreach (var (fieldName, bitmap) in bitmaps)
        {
            if (bitmap is not null)
                presence.Add(fieldName, bitmap.ToHashSet());
        }

        Int64DocValuesWriter.Write(targetPath, fields, maxDocCount, presence, durable: true);
    }

    private static void RewriteInt64SortedNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var values = Int64SortedNumericDocValuesReader.Read(sourcePath, expectedDocumentCount);
        if (values.Count == 0)
            return;

        int maxDocCount = values.Values.Max(static fieldValues => fieldValues.Length);
        var fields = values.ToDictionary(
            static field => field.Key,
            static field => field.Value.Select(static docValues => (IReadOnlyList<long>?)docValues).ToArray(),
            StringComparer.Ordinal);
        Int64SortedNumericDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteBkd(string sourcePath, string targetPath)
    {
        var fields = new Dictionary<string, List<(double Value, int DocId)>>(StringComparer.Ordinal);
        using (var reader = BKDReader.Open(sourcePath))
        {
            foreach (string field in reader.FieldNames)
            {
                var points = new List<(double Value, int DocId)>();
                reader.VisitAll(field, (docId, value) => points.Add((value, docId)));
                fields.Add(field, points);
            }
        }

        string temporaryPath = targetPath + ".tmp";
        try
        {
            BKDWriter.Write(temporaryPath, fields);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void RewriteInt64Bkd(string sourcePath, string targetPath)
    {
        var fields = new Dictionary<string, List<(long Value, int DocId)>>(StringComparer.Ordinal);
        using (var reader = Int64BKDReader.Open(sourcePath))
        {
            foreach (string field in reader.FieldNames)
            {
                var points = new List<(long Value, int DocId)>();
                reader.VisitAll(field, (docId, value) => points.Add((value, docId)));
                fields.Add(field, points);
            }
        }

        string temporaryPath = targetPath + ".tmp";
        try
        {
            Int64BKDWriter.Write(temporaryPath, fields);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void RewriteNumericIndex(string sourcePath, string targetPath)
    {
        Dictionary<string, Dictionary<int, double>> fields;
        using (var input = new IndexInput(sourcePath))
            fields = NumericIndexCodec.ReadDouble(input);
        RewriteSidecar(targetPath, temporaryPath => NumericIndexCodec.WriteDouble(temporaryPath, fields));
    }

    private static void RewriteInt64NumericIndex(string sourcePath, string targetPath)
    {
        Dictionary<string, Dictionary<int, long>> fields;
        using (var input = new IndexInput(sourcePath))
            fields = NumericIndexCodec.ReadInt64(input);
        RewriteSidecar(targetPath, temporaryPath => NumericIndexCodec.WriteInt64(temporaryPath, fields));
    }
}
