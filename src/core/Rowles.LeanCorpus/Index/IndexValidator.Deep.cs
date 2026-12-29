using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index;

public static partial class IndexValidator
{
    private static void RunDeepChecks(
        string directoryPath,
        string basePath,
        SegmentInfo info,
        IndexCheckOptions options,
        IndexCheckResult result)
    {
        if (options.Deep || options.VerifyDocValues)
            ValidateDocValuesDeep(basePath, info, result);
        if (options.Deep || options.VerifyStoredFields)
            ValidateStoredFieldsDeep(basePath, info, options.Catalog, result);
        if (options.Deep || options.VerifyPostings)
        {
            // Postings are found through the dictionary, so there is no use reading them through a damaged one.
            if (SegmentContentValidator.ValidateTermDictionary(directoryPath, info, result))
                ValidatePostingsDeep(directoryPath, info, result);
        }
        if (options.Deep || options.VerifyVectors)
            ValidateVectorsDeep(basePath, info, result);
        if (options.Deep || options.VerifyHnsw)
        {
            ValidateHnswDeep(basePath, info, result);
            ValidateVectorGraphsDeep(Path.GetDirectoryName(basePath)!, info, info.SegmentId + "_v_*.vgr", result);
        }
        if (options.Deep)
        {
            SegmentContentValidator.Validate(directoryPath, info, result);
            ValidateTermVectorsDeep(directoryPath, info, result);
        }
    }

    private static void RunCompoundDeepChecks(
        string directoryPath,
        SegmentInfo info,
        IndexCheckOptions options,
        IndexCheckResult result)
    {
        if (options.Deep || options.VerifyDocValues)
            ValidateCompoundDocValuesDeep(directoryPath, info, result);
        if (options.Deep || options.VerifyStoredFields)
            ValidateCompoundStoredFieldsDeep(directoryPath, info, options.Catalog, result);
        if (options.Deep || options.VerifyPostings)
        {
            // Postings are found through the dictionary, so there is no use reading them through a damaged one.
            if (SegmentContentValidator.ValidateTermDictionary(directoryPath, info, result))
                ValidatePostingsDeep(directoryPath, info, result);
        }
        if (options.Deep || options.VerifyVectors)
            ValidateCompoundVectorsDeep(directoryPath, info, result);
        if (options.Deep || options.VerifyHnsw)
        {
            ValidateCompoundHnswDeep(directoryPath, info, result);
            ValidateVectorGraphsDeep(directoryPath, info, info.SegmentId + ".cfs", result);
        }
        if (options.Deep)
        {
            SegmentContentValidator.Validate(directoryPath, info, result);
            ValidateTermVectorsDeep(directoryPath, info, result);
        }
    }

    private static void ValidateCompoundDocValuesDeep(
        string directoryPath,
        SegmentInfo info,
        IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info);
            reader.ValidateDocValuesDocumentCounts();
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.DocValuesReadFailure,
                $"Cannot read compound DocValues for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".cfs",
                info.SegmentId,
                false);
        }
    }

    private static void ValidateCompoundStoredFieldsDeep(
        string directoryPath,
        SegmentInfo info,
        CodecCatalog catalog,
        IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info, catalog);
            for (int docId = 0; docId < info.DocCount; docId++)
                reader.GetStoredFieldValues(docId);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.StoredFieldsReadFailure,
                $"Cannot read compound stored fields for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".cfs",
                info.SegmentId,
                false);
        }
    }

    private static void ValidateCompoundVectorsDeep(
        string directoryPath,
        SegmentInfo info,
        IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info);
            foreach (var vectorField in info.VectorFields)
            {
                for (int docId = 0; docId < info.DocCount; docId++)
                {
                    var vector = reader.GetVector(vectorField.FieldName, docId);
                    if (vector is not null && vector.Length != vectorField.Dimension)
                        throw new InvalidDataException($"Vector dimension {vector.Length} does not match declared dimension {vectorField.Dimension}.");
                }
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.VectorReadFailure,
                $"Cannot read compound vectors for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".cfs",
                info.SegmentId,
                false);
        }
    }

    private static void ValidateCompoundHnswDeep(
        string directoryPath,
        SegmentInfo info,
        IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info);
            foreach (var vectorField in info.VectorFields)
            {
                if (vectorField.HasHnsw && reader.GetHnswGraph(vectorField.FieldName) is null)
                    throw new InvalidDataException($"HNSW graph for field '{vectorField.FieldName}' is missing.");
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.HnswReadFailure,
                $"Cannot read compound HNSW data for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".cfs",
                info.SegmentId,
                false);
        }
    }

    /// <summary>
    /// Opens every declared Float32 vector graph through the segment reader, which applies the full
    /// structural validation (ADR052). A failure is an error even though queries fall back to exact
    /// search, so operators learn that the accelerator needs rebuilding.
    /// </summary>
    private static void ValidateVectorGraphsDeep(string directoryPath, SegmentInfo info, string location, IndexCheckResult result)
    {
        if (!info.VectorFields.Any(static field => field.HasGraph))
            return;

        try
        {
            using var directory = new MMapDirectory(directoryPath);

            // A declared graph that is absent stops the segment opening at all, so report it as
            // missing (loose segments already were, by the shallow check) instead of as unusable.
            bool missing = false;
            using (ISegmentFileSource source = info.IsCompoundFile
                ? new CompoundSegmentFileSource(directory, info.SegmentId)
                : new LooseSegmentFileSource(directory, info.SegmentId))
            {
                foreach (var vectorField in info.VectorFields)
                {
                    string graphFileName = Path.GetFileName(VectorFieldFiles.GraphFile(info.SegmentId, vectorField));
                    if (!vectorField.HasGraph || source.FileExists(graphFileName))
                        continue;
                    missing = true;
                    if (info.IsCompoundFile)
                        result.AddIssue(
                            IndexCheckSeverity.Error,
                            IndexCheckIssueCodes.VectorGraphFileMissing,
                            $"Vector field '{vectorField.FieldName}' declares missing vector graph file '{graphFileName}'.",
                            location,
                            info.SegmentId,
                            true);
                }
            }
            if (missing)
                return;

            using var reader = new SegmentReader(directory, info);
            foreach (var vectorField in info.VectorFields)
            {
                if (!vectorField.HasGraph || reader.TryValidateVectorGraph(vectorField.FieldName, out _, out string? reason))
                    continue;
                string fileName = Path.GetFileName(VectorFieldFiles.GraphFile(info.SegmentId, vectorField));
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.VectorGraphReadFailure,
                    $"Cannot use vector graph '{fileName}' for field '{vectorField.FieldName}': {reason ?? "the graph is unavailable"}",
                    info.IsCompoundFile ? location : fileName,
                    info.SegmentId,
                    false);
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.VectorGraphReadFailure,
                $"Cannot read vector graphs for segment '{info.SegmentId}': {ex.Message}",
                location,
                info.SegmentId,
                false);
        }
    }

    private static void ValidateTermVectorsDeep(
        string directoryPath,
        SegmentInfo info,
        IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info);
            for (int docId = 0; docId < info.DocCount; docId++)
                reader.GetTermVectors(docId);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.TermVectorsReadFailure,
                $"Cannot read term vectors for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".tvd",
                info.SegmentId,
                false);
        }
    }

    private static void ValidateDocValuesDeep(string basePath, SegmentInfo info, IndexCheckResult result)
    {
        TryReadDocValues(basePath + ".fln", info, result, path => FieldLengthReader.TryRead(path, info.DocCount)!.Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dvn", info, result, path => NumericDocValuesReader.Read(path, info.DocCount).Values.Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dvs", info, result, path => SortedDocValuesReader.Read(path, info.DocCount).Values.Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dss", info, result, path => SortedSetDocValuesReader.Read(path, info.DocCount).Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dsn", info, result, path => SortedNumericDocValuesReader.Read(path, info.DocCount).Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dvb", info, result, path => BinaryDocValuesReader.Read(path, info.DocCount).Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dvnl", info, result, path => Int64DocValuesReader.Read(path, info.DocCount).Values.Values.Select(static values => values.Length));
        TryReadDocValues(basePath + ".dsnl", info, result, path => Int64SortedNumericDocValuesReader.Read(path, info.DocCount).Values.Select(static values => values.Length));
    }

    private static void TryReadDocValues(
        string path,
        SegmentInfo info,
        IndexCheckResult result,
        Func<string, IEnumerable<int>> readLengths)
    {
        if (!FileOpenRetry.FileExists(path))
            return;

        string fileName = Path.GetFileName(path);
        try
        {
            foreach (int length in readLengths(path))
            {
                if (length != info.DocCount)
                {
                    result.AddIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.DocValuesDocCountMismatch,
                        $"DocValues file '{fileName}' has field length {length}, expected {info.DocCount}.",
                        fileName,
                        info.SegmentId,
                        false);
                }
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.DocValuesReadFailure,
                $"Cannot read DocValues file '{fileName}': {ex.Message}",
                fileName,
                info.SegmentId,
                false);
        }
    }

    private static void ValidateStoredFieldsDeep(
        string basePath,
        SegmentInfo info,
        CodecCatalog catalog,
        IndexCheckResult result)
    {
        string fileName = Path.GetFileName(basePath + ".fdt");
        try
        {
            using var reader = StoredFieldsReader.Open(basePath + ".fdt", basePath + ".fdx", catalog);
            for (int docId = 0; docId < info.DocCount; docId++)
                reader.ReadDocument(docId);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.StoredFieldsReadFailure,
                $"Cannot read stored fields for segment '{info.SegmentId}': {ex.Message}",
                fileName,
                info.SegmentId,
                false);
        }
    }

    private static void ValidatePostingsDeep(string directoryPath, SegmentInfo info, IndexCheckResult result)
    {
        try
        {
            using var directory = new MMapDirectory(directoryPath);
            using var reader = new SegmentReader(directory, info);
            foreach (var fieldName in info.FieldNames)
            {
                var terms = reader.GetAllTermsForField(fieldName + '\0');
                foreach (var (_, offset) in terms)
                {
                    using var postings = reader.GetPostingsEnumAtOffset(offset);
                    int previous = -1;
                    while (postings.MoveNext())
                    {
                        int docId = postings.DocId;
                        if (docId <= previous || docId < 0 || docId >= info.DocCount)
                            throw new InvalidDataException($"Invalid postings doc ID {docId} in segment '{info.SegmentId}'.");
                        previous = docId;
                    }
                }
            }
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.PostingsReadFailure,
                $"Cannot validate postings for segment '{info.SegmentId}': {ex.Message}",
                info.SegmentId + ".pos",
                info.SegmentId,
                false);
        }
    }

    private static void ValidateVectorsDeep(string basePath, SegmentInfo info, IndexCheckResult result)
    {
        foreach (var vectorField in info.VectorFields)
        {
            var vectorPath = vectorField.Quantisation == VectorQuantisation.None
                ? VectorFieldFiles.VectorFile(basePath, vectorField)
                : VectorFieldFiles.QuantisedVectorFile(basePath, vectorField);
            string fileName = Path.GetFileName(vectorPath);
            try
            {
                using var directory = new MMapDirectory(Path.GetDirectoryName(basePath)!);
                using var reader = new SegmentReader(directory, info);
                for (int docId = 0; docId < info.DocCount; docId++)
                    if (reader.HasVector(vectorField.FieldName, docId))
                        _ = reader.GetVector(vectorField.FieldName, docId);
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.VectorReadFailure,
                    $"Cannot read vector file '{fileName}': {ex.Message}",
                    fileName,
                    info.SegmentId,
                    false);
            }
        }
    }

    private static void ValidateHnswDeep(string basePath, SegmentInfo info, IndexCheckResult result)
    {
        foreach (var vectorField in info.VectorFields)
        {
            if (!vectorField.HasHnsw)
                continue;

            var hnswPath = VectorFieldFiles.HnswFile(basePath, vectorField);
            string fileName = Path.GetFileName(hnswPath);
            try
            {
                using var directory = new MMapDirectory(Path.GetDirectoryName(basePath)!);
                using var reader = new SegmentReader(directory, info);
                if (reader.GetHnswGraph(vectorField.FieldName) is null)
                    throw new InvalidDataException("Declared HNSW graph is missing.");
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.HnswReadFailure,
                    $"Cannot read HNSW file '{fileName}': {ex.Message}",
                    fileName,
                    info.SegmentId,
                    false);
            }
        }
    }
}
