using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>Describes the physical files owned by one segment.</summary>
internal sealed class SegmentFileSet
{
    private const string SegmentMetadataFormatId = "leancorpus.segment-store.metadata";
    private const string SegmentStatisticsFormatId = "leancorpus.segment-store.statistics";
    private const string CompoundSegmentFormatId = "leancorpus.segment-store.compound";
    private const string LiveDocsFormatId = "leancorpus.deletes.live-docs";
    private const string ParentBitSetFormatId = "leancorpus.deletes.parent-bitset";
    private const string VectorFamilyId = "leancorpus.vectors";

    private static readonly IReadOnlyDictionary<string, string> BackupRoles =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["leancorpus.term-dictionary.data"] = "term-dictionary",
            ["leancorpus.postings.data"] = "postings",
            ["leancorpus.norms.data"] = "norms",
            ["leancorpus.field-lengths.data"] = "field-length",
            ["leancorpus.numeric-structures.numeric-index"] = "numeric-field-index",
            ["leancorpus.numeric-structures.bkd"] = "bkd",
            ["leancorpus.doc-values.numeric"] = "numeric-doc-values",
            ["leancorpus.doc-values.sorted"] = "sorted-doc-values",
            ["leancorpus.doc-values.sorted-set"] = "sorted-set-doc-values",
            ["leancorpus.doc-values.sorted-numeric"] = "sorted-numeric-doc-values",
            ["leancorpus.doc-values.binary"] = "binary-doc-values",
            ["leancorpus.stored-fields.data"] = "stored-fields",
            ["leancorpus.stored-fields.index"] = "stored-fields",
            ["leancorpus.term-vectors.data"] = "term-vector-data",
            ["leancorpus.term-vectors.index"] = "term-vector-index",
            [ParentBitSetFormatId] = "parent-bitset",
            [LiveDocsFormatId] = "live-docs",
            ["leancorpus.vectors.float32"] = "vector",
            ["leancorpus.vectors.hnsw"] = "hnsw",
            ["leancorpus.vectors.graph"] = "vector-graph",
            [SegmentMetadataFormatId] = "segment-metadata",
            [CompoundSegmentFormatId] = "compound-segment",
            [SegmentStatisticsFormatId] = "segment-stats",
        };

    private SegmentFileSet(string segmentId, SegmentFileEntry[] files)
    {
        SegmentId = segmentId;
        Files = Array.AsReadOnly(files);
    }

    internal string SegmentId { get; }

    internal IReadOnlyList<SegmentFileEntry> Files { get; }

    internal IEnumerable<string> FileNames => Files.Select(static file => file.FileName);

    internal IEnumerable<string> ImmutableCodecFileNames
        => Files.Where(static file => file.IsImmutableCodec).Select(static file => file.FileName);

    /// <summary>Packs the segment's immutable codec members using the Store container writer.</summary>
    internal static bool Pack(
        string directoryPath,
        string segmentId,
        CodecCatalog? catalog = null,
        Diagnostics.CompoundPackOrigin origin = Diagnostics.CompoundPackOrigin.Flush,
        Diagnostics.CompoundPackAccumulator? statistics = null,
        Diagnostics.IStoreCheckpointSink? checkpoints = null)
        => CompoundFileWriter.Pack(
            directoryPath,
            segmentId + ".cfs",
            Enumerate(directoryPath, segmentId, catalog, includeTemporary: false).ImmutableCodecFileNames,
            origin,
            statistics,
            checkpoints);

    internal static SegmentFileSet Enumerate(
        string directoryPath,
        string segmentId,
        CodecCatalog? catalog = null,
        bool includeTemporary = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        return FromFileNames(
            segmentId,
            FileOpenRetry.EnumerateFiles(directoryPath, EnumerationPattern(segmentId)),
            catalog,
            includeTemporary);
    }

    /// <summary>
    /// Returns the search pattern used to enumerate a segment's files.
    /// </summary>
    /// <remarks>
    /// Every owned name starts with the segment ID (see <see cref="IsOwnedFileName"/>), so a
    /// prefix pattern lets the enumerator reject other segments' entries before building a
    /// path for each. The enumerator still reads every directory entry. FromFileNames applies
    /// the exact ownership rule, so wider matches (<c>seg_1*</c> matches <c>seg_10.pos</c>) and
    /// platform short-name matches are filtered out. A segment ID read from a damaged commit
    /// can contain wildcards, directory separators or a root, which would change the
    /// directory searched or be rejected as a pattern; such IDs enumerate every file, as
    /// before, and own none of them.
    /// </remarks>
    internal static string EnumerationPattern(string segmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        bool plainName = segmentId.AsSpan().IndexOfAny('*', '?') < 0
            && segmentId.AsSpan().IndexOfAny('/', '\\') < 0
            && !Path.IsPathRooted(segmentId)
            && string.Equals(Path.GetFileName(segmentId), segmentId, StringComparison.Ordinal);
        return plainName ? segmentId + "*" : "*";
    }

    internal static SegmentFileSet FromFileNames(
        string segmentId,
        IEnumerable<string> fileNames,
        CodecCatalog? catalog = null,
        bool includeTemporary = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        ArgumentNullException.ThrowIfNull(fileNames);
        catalog ??= CodecCatalog.Default;

        var files = new List<SegmentFileEntry>();
        foreach (string pathOrName in fileNames)
        {
            string fileName = Path.GetFileName(pathOrName);
            if (string.IsNullOrEmpty(fileName) || !IsOwnedFileName(segmentId, fileName))
                continue;
            if (!includeTemporary && IsTemporaryFileName(fileName, catalog))
                continue;

            files.Add(Classify(segmentId, fileName, catalog));
        }

        files.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.FileName, right.FileName));
        return new SegmentFileSet(segmentId, files.ToArray());
    }

    /// <summary>Returns whether a physical name falls on a segment sidecar boundary.</summary>
    internal static bool IsOwnedFileName(string segmentId, string fileName)
    {
        // Runs for every file and segment, so it builds no strings.
        if (!fileName.StartsWith(segmentId, StringComparison.Ordinal))
            return false;
        ReadOnlySpan<char> rest = fileName.AsSpan(segmentId.Length);
        return rest.StartsWith('.') || rest.StartsWith("_v_") || rest.StartsWith("_gen_");
    }

    internal static bool IsOwnedByAnySegment(string fileName, IReadOnlySet<string> segmentIds)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(segmentIds);

        return TryGetOwnerCandidate(fileName, out string? candidate)
            && segmentIds.Contains(candidate)
            && IsOwnedFileName(candidate, fileName);
    }

    internal static bool IsSnapshotFile(string segmentId, string fileName, CodecCatalog? catalog = null)
        => IsSnapshotFile(fileName, IsOwnedFileName(segmentId, fileName), catalog);

    internal static bool IsSnapshotFile(
        string fileName,
        IReadOnlySet<string> segmentIds,
        CodecCatalog? catalog = null)
        => IsSnapshotFile(fileName, IsOwnedByAnySegment(fileName, segmentIds), catalog);

    private static bool IsSnapshotFile(string fileName, bool isOwned, CodecCatalog? catalog)
        => isOwned && !IsTemporaryFileName(fileName, catalog);

    /// <summary>
    /// Returns whether a snapshot of the given segments, at their selected deletion generations, should
    /// lease a file. Deletion and statistics generations the selection does not use are excluded.
    /// </summary>
    internal static bool IsSnapshotFile(
        string fileName,
        IReadOnlyDictionary<string, int?> selectedGenerations,
        CodecCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(selectedGenerations);
        return TryGetOwnerCandidate(fileName, out string? segmentId)
            && selectedGenerations.TryGetValue(segmentId, out int? selectedGeneration)
            && IsSnapshotFile(segmentId, fileName, catalog)
            && !IsUnselectedGenerationFile(segmentId, fileName, selectedGeneration, catalog);
    }

    /// <summary>
    /// Returns whether a file is a deletion generation or statistics cache that the segment's selected
    /// deletion generation does not use: exactly the files <see cref="PruneDeletionFiles"/> may delete
    /// once no commit or held snapshot selects them. Readers of the selection never open such a file.
    /// </summary>
    internal static bool IsUnselectedGenerationFile(
        string segmentId,
        string fileName,
        int? selectedGeneration,
        CodecCatalog? catalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        ArgumentNullException.ThrowIfNull(fileName);
        fileName = Path.GetFileName(fileName);
        if (!MayBeGenerationFile(fileName))
            return false;
        if (!IsOwnedFileName(segmentId, fileName))
            return false;

        SegmentFileEntry file = Classify(segmentId, fileName, catalog ?? CodecCatalog.Default);
        return file.Kind is SegmentFileKind.DeletionGeneration
                or SegmentFileKind.LegacyDeletionFile
                or SegmentFileKind.Statistics
            && file.DeletionGeneration != selectedGeneration;
    }

    /// <summary>Whether a file name has the ending of a deletion file or a statistics cache.</summary>
    internal static bool MayBeGenerationFile(string fileName)
        => fileName.EndsWith(".del", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".stats.json", StringComparison.OrdinalIgnoreCase);

    internal static bool TryGetOwnerCandidate(string fileName, [NotNullWhen(true)] out string? segmentId)
    {
        int boundary = fileName.Length;
        int dot = fileName.IndexOf('.');
        int vectorMarker = fileName.IndexOf("_v_", StringComparison.Ordinal);
        int deletionMarker = fileName.IndexOf("_gen_", StringComparison.Ordinal);
        if (dot >= 0)
            boundary = Math.Min(boundary, dot);
        if (vectorMarker >= 0)
            boundary = Math.Min(boundary, vectorMarker);
        if (deletionMarker >= 0)
            boundary = Math.Min(boundary, deletionMarker);
        segmentId = boundary > 0 ? fileName[..boundary] : null;
        return segmentId is not null;
    }

    internal static bool IsTemporaryFileName(string fileName, CodecCatalog? catalog = null)
    {
        if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return true;
        return IsRegisteredTemporaryFileName(fileName, catalog);
    }

    internal static bool IsRegisteredTemporaryFileName(string fileName, CodecCatalog? catalog = null)
    {
        catalog ??= CodecCatalog.Default;
        return catalog.TryMatchTemporaryFile(fileName, out _);
    }

    /// <summary>Finds segment IDs from metadata and known sidecars, including files left without a .seg.</summary>
    internal static IReadOnlyList<string> FindSegmentIds(IEnumerable<string> fileNames, CodecCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(fileNames);
        catalog ??= CodecCatalog.Default;
        var segmentIds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string pathOrName in fileNames)
        {
            string fileName = Path.GetFileName(pathOrName);
            if (string.IsNullOrEmpty(fileName) || IsTemporaryFileName(fileName, catalog))
                continue;
            if (TryGetSegmentId(fileName, catalog, out string? segmentId) && segmentId is not null)
                segmentIds.Add(segmentId);
        }

        return segmentIds.ToArray();
    }

    internal static bool TryGetSegmentId(string fileName, CodecCatalog catalog, out string? segmentId)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(catalog);
        fileName = Path.GetFileName(fileName);
        segmentId = null;
        if (!catalog.TryMatchFile(fileName, out CodecFileDescriptor? descriptor) || descriptor is null)
            return false;

        if (descriptor.FamilyId == "leancorpus.segment-store"
            && descriptor.FormatId is not (SegmentMetadataFormatId or SegmentStatisticsFormatId or CompoundSegmentFormatId))
        {
            return false;
        }

        if (descriptor.FamilyId == VectorFamilyId)
        {
            int vectorMarker = fileName.IndexOf("_v_", StringComparison.Ordinal);
            if (vectorMarker <= 0)
                return false;
            segmentId = fileName[..vectorMarker];
            return true;
        }

        if (descriptor.FormatId == SegmentStatisticsFormatId
            && TryGetStatisticsGeneration(fileName, out _, out int statisticsGenerationMarker))
        {
            segmentId = fileName[..statisticsGenerationMarker];
            return segmentId.Length > 0;
        }

        if (descriptor.FormatId == LiveDocsFormatId)
        {
            if (fileName.EndsWith(".del", StringComparison.OrdinalIgnoreCase))
            {
                int generationMarker = fileName.IndexOf("_gen_", StringComparison.Ordinal);
                if (generationMarker > 0)
                    segmentId = fileName[..generationMarker];
                else
                    segmentId = fileName[..^".del".Length];
                return segmentId.Length > 0;
            }
            return false;
        }

        int suffixStart = FindMatchingSuffixStart(fileName, descriptor.FileMatcher);
        if (suffixStart <= 0)
            return false;
        segmentId = fileName[..suffixStart];
        return true;
    }

    /// <summary>Deletes every physical file owned by this segment, including unknown sidecars and generations.</summary>
    internal void DeleteAllOwnedFiles(LeanDirectory directory, string operation)
    {
        ArgumentNullException.ThrowIfNull(directory);
        foreach (SegmentFileEntry file in Files)
            TryDelete(directory, file.FileName, operation);
    }

    /// <summary>Deletes deletion generations and statistics caches not selected by active commits or held snapshots.</summary>
    internal void PruneDeletionFiles(
        LeanDirectory directory,
        IReadOnlySet<int?> protectedGenerations,
        string operation)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(protectedGenerations);
        foreach (SegmentFileEntry file in Files)
        {
            bool unprotectedGeneration = file.Kind == SegmentFileKind.DeletionGeneration
                && !protectedGenerations.Contains(file.DeletionGeneration);
            bool unprotectedLegacy = file.Kind == SegmentFileKind.LegacyDeletionFile
                && !protectedGenerations.Contains(null);
            bool unprotectedStatistics = file.Kind == SegmentFileKind.Statistics
                && !protectedGenerations.Contains(file.DeletionGeneration);
            if (unprotectedGeneration || unprotectedLegacy || unprotectedStatistics)
                TryDelete(directory, file.FileName, operation);
        }
    }

    /// <summary>Returns the stable manifest role for a file using the supplied codec catalogue.</summary>
    internal static string GetBackupRole(string fileName, CodecCatalog? catalog = null)
    {
        catalog ??= CodecCatalog.Default;
        return catalog.TryMatchFile(fileName, out CodecFileDescriptor? descriptor)
            && descriptor is not null
            && BackupRoles.TryGetValue(descriptor.FormatId, out string? role)
                ? role
                : "sidecar";
    }

    private static SegmentFileEntry Classify(string segmentId, string fileName, CodecCatalog catalog)
    {
        if (!catalog.TryMatchFile(fileName, out CodecFileDescriptor? descriptor) || descriptor is null)
            return new SegmentFileEntry(fileName, null, SegmentFileKind.Unknown, null);

        if (descriptor.FormatId == LiveDocsFormatId)
        {
            if (TryParseDeletionGeneration(fileName, segmentId, out int generation))
                return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.DeletionGeneration, generation);
            if (fileName.Equals(segmentId + ".del", StringComparison.Ordinal))
                return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.LegacyDeletionFile, null);
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.Unknown, null);
        }

        if (descriptor.FormatId == SegmentMetadataFormatId)
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.Metadata, null);
        if (descriptor.FormatId == SegmentStatisticsFormatId)
        {
            int? generation = TryGetStatisticsGeneration(fileName, segmentId, out int parsedGeneration)
                ? parsedGeneration
                : null;
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.Statistics, generation);
        }
        if (descriptor.FormatId == CompoundSegmentFormatId)
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.CompoundContainer, null);
        if (descriptor.FormatId == ParentBitSetFormatId)
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.ImmutableCodec, null);
        if (descriptor.FamilyId == VectorFamilyId)
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.VectorCodec, null);
        if (descriptor.FamilyId == "leancorpus.segment-store" || descriptor.FamilyId == "leancorpus.deletes")
            return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.Unknown, null);
        return new SegmentFileEntry(fileName, descriptor, SegmentFileKind.ImmutableCodec, null);
    }

    private static bool TryParseDeletionGeneration(string fileName, string segmentId, out int generation)
    {
        generation = 0;
        string prefix = segmentId + "_gen_";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(".del", StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> value = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - ".del".Length);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out generation);
    }

    private static bool TryGetStatisticsGeneration(string fileName, out int generation, out int marker)
    {
        marker = fileName.IndexOf("_gen_", StringComparison.Ordinal);
        if (marker <= 0)
        {
            generation = 0;
            return false;
        }

        return TryGetStatisticsGeneration(fileName, fileName[..marker], out generation);
    }

    private static bool TryGetStatisticsGeneration(string fileName, string segmentId, out int generation)
    {
        generation = 0;
        string prefix = segmentId + "_gen_";
        const string suffix = ".stats.json";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> value = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out generation);
    }

    private static int FindMatchingSuffixStart(string fileName, CodecFileMatcher matcher)
    {
        for (int i = 0; i < fileName.Length; i++)
        {
            if (fileName[i] == '.' && matcher.IsMatch(fileName[i..]))
                return i;
        }
        return -1;
    }

    private static void TryDelete(LeanDirectory directory, string fileName, string operation)
    {
        try
        {
            directory.DeleteFile(fileName);
        }
        catch (Exception ex)
        {
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, operation);
        }
    }
}

internal enum SegmentFileKind
{
    ImmutableCodec,
    VectorCodec,
    DeletionGeneration,
    LegacyDeletionFile,
    Metadata,
    Statistics,
    CompoundContainer,
    Unknown,
}

internal readonly record struct SegmentFileEntry(
    string FileName,
    CodecFileDescriptor? Descriptor,
    SegmentFileKind Kind,
    int? DeletionGeneration)
{
    internal bool IsImmutableCodec => Kind is SegmentFileKind.ImmutableCodec or SegmentFileKind.VectorCodec;
}
