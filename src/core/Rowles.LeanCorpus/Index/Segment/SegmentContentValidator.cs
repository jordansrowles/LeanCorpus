using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.PackedBkd;
using Rowles.LeanCorpus.Codecs.ShapeDocValues;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Reads the whole contents of the segment files that searches read only in part, or replace with a slower route
/// when they are unreadable. A file that was written wrongly has a valid checksum, so only its contents show it.
/// </summary>
internal static class SegmentContentValidator
{
    private static readonly (string Extension, string IssueCode, Action<IndexInput, int> Validate)[] Checks =
    [
        (".nrm", IndexCheckIssueCodes.NormsReadFailure, ValidateNorms),
        (".num", IndexCheckIssueCodes.NumericIndexReadFailure, static (input, documents) => ValidateEntries(NumericIndexCodec.ReadDouble(input), documents)),
        (".numl", IndexCheckIssueCodes.NumericIndexReadFailure, static (input, documents) => ValidateEntries(NumericIndexCodec.ReadInt64(input), documents)),
        (".bkd", IndexCheckIssueCodes.NumericIndexReadFailure, ValidateDoubleTree),
        (".bkdl", IndexCheckIssueCodes.NumericIndexReadFailure, ValidateInt64Tree),
        (".pbkd", IndexCheckIssueCodes.SpatialIndexReadFailure, ValidatePackedTree),
        (".dvg", IndexCheckIssueCodes.SpatialIndexReadFailure, ValidateShapes),
        (".pbs", IndexCheckIssueCodes.CodecSemanticValidationFailure, ValidateParents),
    ];

    /// <summary>Validates norms, numeric range files, spatial trees and the marks of parent documents.</summary>
    internal static void Validate(string directoryPath, SegmentInfo info, IndexCheckResult result)
        => Run(directoryPath, info, result, Checks);

    /// <summary>Validates that the term dictionary holds as many terms as it records, in order. Returns whether it does.</summary>
    internal static bool ValidateTermDictionary(string directoryPath, SegmentInfo info, IndexCheckResult result)
        => Run(directoryPath, info, result, [(".dic", IndexCheckIssueCodes.PostingsReadFailure, static (input, _) =>
        {
            using var dictionary = TermDictionaryReader.Open(input);
            dictionary.ValidateTerms();
        })]);

    private static bool Run(string directoryPath, SegmentInfo info, IndexCheckResult result,
        ReadOnlySpan<(string Extension, string IssueCode, Action<IndexInput, int> Validate)> checks)
    {
        using var directory = new MMapDirectory(directoryPath);
        ISegmentFileSource files;
        try
        {
            files = info.IsCompoundFile
                ? new CompoundSegmentFileSource(directory, info.SegmentId)
                : new LooseSegmentFileSource(directory, info.SegmentId);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            // Another check reports a compound container that cannot be opened.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "segment content check");
            return true;
        }

        bool valid = true;
        using (files)
        {
            foreach (var (extension, issueCode, validate) in checks)
            {
                string fileName = info.SegmentId + extension;
                if (!files.FileExists(fileName))
                    continue;
                try
                {
                    using var input = files.OpenInput(fileName);
                    validate(input, info.DocCount);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // Contents that make no sense can fail in many ways, and none should stop the rest of the check.
                    valid = false;
                    result.AddIssue(IndexCheckSeverity.Error, issueCode, $"Cannot read '{fileName}': {exception.Message}",
                        info.IsCompoundFile ? info.SegmentId + ".cfs" : fileName, info.SegmentId, false);
                }
            }
        }

        return valid;
    }

    private static void ValidateNorms(IndexInput input, int documentCount)
    {
        foreach (var (field, norms) in NormsReader.Read(input).Norms)
        {
            if (norms.Length != documentCount)
                throw new InvalidDataException($"field '{field}' has norms for {norms.Length} documents, expected {documentCount}.");
        }
    }

    private static void ValidateParents(IndexInput input, int documentCount)
    {
        int length = ParentBitSet.ReadFrom(input).Length;
        if (length != documentCount)
            throw new InvalidDataException($"it marks the parents among {length} documents, expected {documentCount}.");
    }

    private static void ValidateEntries<T>(Dictionary<string, Dictionary<int, T>> fields, int documentCount)
    {
        foreach (var (field, values) in fields)
        {
            foreach (int docId in values.Keys)
                RequireDocument(field, docId, documentCount);
        }
    }

    private static void ValidateDoubleTree(IndexInput input, int documentCount)
    {
        using var reader = BKDReader.Open(input);
        foreach (string field in reader.FieldNames)
        {
            double previous = double.NaN; // The order of the tree puts NaN before every number.
            reader.VisitAll(field, (docId, value) =>
            {
                RequireDocument(field, docId, documentCount);
                RequireOrder(field, previous.CompareTo(value) <= 0);
                previous = value;
            }, split =>
            {
                // Searches go by these values, so one that is out of place hides points.
                RequireOrder(field, previous.CompareTo(split) <= 0);
                previous = split;
            });
        }
    }

    private static void ValidateInt64Tree(IndexInput input, int documentCount)
    {
        using var reader = Int64BKDReader.Open(input);
        foreach (string field in reader.FieldNames)
        {
            long previous = long.MinValue;
            reader.VisitAll(field, (docId, value) =>
            {
                RequireDocument(field, docId, documentCount);
                RequireOrder(field, previous <= value);
                previous = value;
            }, split =>
            {
                RequireOrder(field, previous <= split);
                previous = split;
            });
        }
    }

    private static void ValidatePackedTree(IndexInput input, int documentCount)
    {
        using var reader = PackedBkdReader.Open(input);
        reader.DeepValidate(documentCount);
    }

    private static void ValidateShapes(IndexInput input, int documentCount)
    {
        using var reader = ShapeDocValuesReader.Open(input);
        reader.DeepValidate();
        foreach (string field in reader.FieldNames)
        {
            int documents = reader.GetFieldMetadata(field).MaxDoc;
            if (documents != documentCount)
                throw new InvalidDataException($"field '{field}' has shapes for {documents} documents, expected {documentCount}.");
        }
    }

    private static void RequireDocument(string field, int docId, int documentCount)
    {
        if ((uint)docId >= (uint)documentCount)
            throw new InvalidDataException($"field '{field}' refers to document {docId}, but the segment has {documentCount}.");
    }

    private static void RequireOrder(string field, bool ordered)
    {
        if (!ordered)
            throw new InvalidDataException($"the values of field '{field}' are out of order.");
    }
}
