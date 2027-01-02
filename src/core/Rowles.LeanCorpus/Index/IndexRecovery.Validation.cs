using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index;

public static partial class IndexRecovery
{
    private const string LiveDocsFormat = "leancorpus.deletes.live-docs";

    private static SegmentRejection? ValidateSegment(
        MMapDirectory directory,
        Segment.DirectoryListing listing,
        Segment.SegmentInfo segInfo,
        CodecCatalog catalog,
        bool structureOnly)
    {
        string currentFile = segInfo.SegmentId + ".seg";
        try
        {
            string segId = segInfo.SegmentId;
            string directoryPath = directory.DirectoryPath;
            var basePath = Path.Combine(directoryPath, segId);

            var deletions = Segment.DeletionStateValidator.Validate(basePath, segInfo);
            if (!deletions.IsValid)
                return new SegmentRejection(
                    deletions.Exception is { } unread ? Classify(unread) : RecoveryRejectionReason.InvalidData,
                    currentFile, "deletion state is invalid", deletions.Exception);

            // A refresh finds most segments as they were. ApplyTo has compared the metadata with the commit's record of it.
            DateTime startedUtc = DateTime.UtcNow;
            uint? metadataChecksum = structureOnly ? segInfo.MetadataChecksum : null;
            if (metadataChecksum is { } unchanged && directory.CheckedFiles.IsSegmentUnchanged(directoryPath, segId, unchanged))
                return null;

            using Segment.ISegmentFileSource source = segInfo.IsCompoundFile
                ? new Segment.CompoundSegmentFileSource(directory, segId, listing)
                : new Segment.LooseSegmentFileSource(directory, segId, listing);
            Segment.SegmentStructureValidator.ValidateRequiredFiles(
                new Segment.SegmentDescriptor(segInfo), source);

            // Without this, a lost doc values file only shows as wrong results.
            foreach (string suffix in Segment.SegmentFormatVersions.FindMissing(segInfo, source.EnumerateFiles().ToHashSet(StringComparer.Ordinal)))
            {
                string missing = segId + suffix;
                if (!catalog.TryMatchFile(missing, out var lost) || lost is null || !IsRecoverableQueryAccelerator(lost))
                    return new SegmentRejection(RecoveryRejectionReason.MissingFile, missing, "the segment was written with this file", null);
            }

            string? container = segInfo.IsCompoundFile ? segId + ".cfs" : null;
            var containerStamp = container is null ? default : FileStamp.Of(Path.Combine(directoryPath, container));
            bool containerChecked = container is not null;
            List<(string FileName, FileStamp Stamp)> passed = container is null ? [] : [(container, containerStamp)];
            foreach (var fileName in source.EnumerateFiles())
            {
                if (!catalog.TryMatchFile(fileName, out var descriptor) ||
                    descriptor?.CurrentFormatVersion is null)
                {
                    continue;
                }

                // Only the deletion generation this commit selects belongs to it. Superseded generations
                // are pruned after each commit, possibly while this validation runs, and are never read.
                if (Segment.SegmentFileSet.IsUnselectedGenerationFile(segId, fileName, segInfo.DelGeneration, catalog))
                    continue;

                // BKD files and vector graphs are query accelerators backed by authoritative data.
                // Their readers validate them and fall back to exact routes when corrupt.
                if (IsRecoverableQueryAccelerator(descriptor))
                {
                    containerChecked = false;
                    continue;
                }

                currentFile = fileName;
                bool isInContainer = container is not null && !directory.FileExists(fileName);
                var stamp = isInContainer ? default : FileStamp.Of(Path.Combine(directoryPath, fileName));
                using var input = source.OpenInput(fileName);
                if (Segment.SegmentFormatVersions.FindMismatch(segInfo, fileName, input) is { } mismatch)
                    return new SegmentRejection(RecoveryRejectionReason.InvalidData, fileName, mismatch, null);
                bool contentsChecked = ValidateCodecFile(input, descriptor, segInfo.DocCount, structureOnly);
                if (isInContainer)
                {
                    containerChecked &= contentsChecked;
                    continue;
                }

                if (contentsChecked)
                    directory.CheckedFiles.RecordValid(fileName, stamp);
                if (descriptor.FormatId != LiveDocsFormat)
                    passed.Add((fileName, stamp));
            }

            if (containerChecked)
                directory.CheckedFiles.RecordValid(container!, containerStamp);
            if (metadataChecksum is { } checksum)
                directory.CheckedFiles.RecordSegment(segId, checksum, passed, startedUtc);

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or UnauthorizedAccessException or JsonException)
        {
            return new SegmentRejection(Classify(ex), MappedFileName(ex) ?? currentFile, null, ex);
        }
    }

    private static string? MappedFileName(Exception exception)
        => exception is IndexInputMappingException mapping ? Path.GetFileName(mapping.FilePath) : null;

    // A Float32 vector graph (ADR052) is rebuildable: a corrupt one falls back to exact search.
    private static bool IsRecoverableQueryAccelerator(CodecFileDescriptor descriptor)
        => descriptor.FormatId is "leancorpus.numeric-structures.bkd"
            or "leancorpus.numeric-structures.int64-bkd"
            or "leancorpus.vectors.graph";

    /// <summary>Checks a file's contents in steps that the pacer controls, and disposes its input.</summary>
    internal static void CheckContents(IndexInput input, CodecFileDescriptor descriptor, int maxDoc, FileReadPacer pacer)
    {
        using var inputLifetime = input;
        if (HasCanonicalFrameMagic(input))
        {
            using var canonical = CodecFileReader.Open(input, descriptor);
            canonical.ValidateChecksum(pacer);
            return;
        }

        // Readers fall back to exact routes when a legacy accelerator does not validate, as recovery does.
        if (!IsRecoverableQueryAccelerator(descriptor))
            ValidateUnframedFile(input, descriptor, maxDoc);
    }

    /// <summary>Validates a file and returns whether its contents were read, rather than its structure only.</summary>
    private static bool ValidateCodecFile(IndexInput input, CodecFileDescriptor descriptor, int maxDoc, bool structureOnly)
    {
        using var inputLifetime = input;
        if (descriptor.FormatId == "leancorpus.field-lengths.data")
        {
            Codecs.DocValues.FieldLengthReader.Validate(input, maxDoc);
            return true;
        }
        if (HasCanonicalFrameMagic(input))
        {
            using var canonical = CodecFileReader.Open(input, descriptor);
            if (structureOnly && input.Length > FullyReadBytes)
                return false;
            canonical.ValidateChecksum();
            return true;
        }

        ValidateUnframedFile(input, descriptor, maxDoc);
        return true;
    }

    private static void ValidateUnframedFile(IndexInput input, CodecFileDescriptor descriptor, int maxDoc)
    {
        if (descriptor.SupportedVersions.Any(static version =>
                version.IsReadable && (version.LegacyFraming & CodecLegacyFraming.Headerless) != 0))
        {
            switch (descriptor.FormatId)
            {
                case "leancorpus.numeric-structures.numeric-index":
                    _ = NumericIndexCodec.ReadDouble(input);
                    return;
                case "leancorpus.numeric-structures.int64-numeric-index":
                    _ = NumericIndexCodec.ReadInt64(input);
                    return;
                case LiveDocsFormat:
                    _ = Segment.LiveDocs.Deserialise(input, maxDoc);
                    return;
                case "leancorpus.deletes.parent-bitset":
                    _ = Segment.ParentBitSet.ReadFrom(input);
                    return;
                default:
                    if (descriptor.ValidationHandler is null)
                    {
                        throw new InvalidDataException(
                            $"Headerless codec format '{descriptor.FormatId}' has no recovery validation handler.");
                    }
                    descriptor.ValidationHandler.Validate(input);
                    return;
            }
        }

        switch (descriptor.FormatId)
        {
            case "leancorpus.postings.data":
                ValidateLegacyVersion(PostingsFileHeader.ReadVersion(input), descriptor);
                return;
            case "leancorpus.stored-fields.data":
                using (var data = StoredFieldsCodecFiles.OpenData(input))
                    ValidateLegacyVersion(data.Version, descriptor);
                return;
            case "leancorpus.stored-fields.index":
                using (var index = StoredFieldsCodecFiles.OpenIndex(input))
                    ValidateLegacyVersion(index.Version, descriptor);
                return;
            default:
                using (var legacy = LegacyCodecFileReader.Open(input, descriptor))
                    ValidateLegacyVersion(legacy.Metadata.FormatVersion, descriptor);
                return;
        }
    }

    private static bool HasCanonicalFrameMagic(IndexInput input)
    {
        if (input.Length - input.Position < sizeof(int))
            return false;

        long start = input.Position;
        uint magic = unchecked((uint)input.ReadInt32());
        input.Seek(start);
        return magic == CodecFileWriter.Magic;
    }

    private static void ValidateLegacyVersion(int version, CodecFileDescriptor descriptor)
    {
        if (!descriptor.SupportedVersions.Any(candidate => candidate.Version == version && candidate.IsReadable))
        {
            throw new InvalidDataException(
                $"Codec format '{descriptor.FormatId}' uses unreadable legacy version {version}.");
        }
    }
}
