using Rowles.LeanCorpus.Codecs.CodecKit;
using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Migration;

public static partial class IndexCodecMigrator
{
    private static void ExecuteRewrite(
        string targetDirectory,
        IndexCodecMigrationAction action,
        CodecCatalog catalog,
        HashSet<string> rewrittenCoordinatedFamilies,
        IReadOnlyDictionary<string, string> segmentIdMap,
        HashSet<string> rewrittenTargetPaths)
    {
        if (action.Kind is not (IndexCodecMigrationActionKind.Reframe or
            IndexCodecMigrationActionKind.Rewrite or
            IndexCodecMigrationActionKind.CoordinatedRewrite))
            return;

        if (action.FormatId is null || !catalog.TryGetFile(action.FormatId, out var descriptor) || descriptor is null)
            throw new InvalidDataException($"Migration action for '{action.SourcePath}' has no registered codec descriptor.");

        var sourceFileName = action.SourcePath;
        var targetFileName = GetTargetFileName(sourceFileName, action.SegmentId, segmentIdMap);
        var sourcePath = Path.Combine(targetDirectory, sourceFileName);
        var targetPath = Path.Combine(targetDirectory, targetFileName);
        rewrittenTargetPaths.Add(targetPath);

        var behaviour = GetMigrationBehaviour(descriptor, action.FromVersion);
        if (behaviour == CodecMigrationBehaviour.CoordinatedRewrite && action.SegmentId is not null)
        {
            var segmentKey = segmentIdMap.TryGetValue(action.SegmentId, out var newId) ? newId : action.SegmentId;
            if (!rewrittenCoordinatedFamilies.Add($"{descriptor.FamilyId}:{segmentKey}"))
                return;
        }

        var context = new MigrationRewriteContext(
            targetDirectory,
            sourcePath,
            targetPath,
            action,
            descriptor,
            catalog,
            segmentIdMap,
            rewrittenTargetPaths);
        if (behaviour == CodecMigrationBehaviour.CoordinatedRewrite &&
            catalog.TryGetFamily(descriptor.FamilyId, out var family) &&
            family?.MigrationCoordinator is not null)
        {
            RewriteWithFamilyCoordinator(context, family);
            return;
        }

        if (descriptor.MigrationHandler is not null)
        {
            RewriteWithDescriptorHandler(context);
            return;
        }

        if (behaviour == CodecMigrationBehaviour.Reframe)
        {
            ReframeWithLifecycleChecks(context);
            return;
        }

        if (BuiltInMigrationWriters.TryGetValue(descriptor.FormatId, out var writer))
        {
            writer(context);
            return;
        }

        throw new InvalidDataException($"No migration writer is registered for codec format '{descriptor.FormatId}'.");
    }

    private static void ReframeWithLifecycleChecks(MigrationRewriteContext context)
    {
        CodecRepresentationIdentity? sourceIdentity = null;
        CodecRepresentationIdentity? targetIdentity = null;
        if (context.Descriptor.LifecyclePolicy is not null)
        {
            using var vector = QuantisedVectorReader.Open(context.SourcePath);
            sourceIdentity = vector.LifecycleIdentity;
            targetIdentity = QuantisedVectorLifecyclePolicy.Identity(
                context.Descriptor.WritableFormatVersion ?? throw new InvalidDataException("Quantised vector codec has no writable target version."),
                vector.StorageKind);
            var decision = context.Descriptor.Evaluate(CodecLifecycleOperation.Migrate, sourceIdentity, targetIdentity);
            if (!decision.IsAllowed)
                throw new InvalidOperationException($"{decision.ReasonCode}: {decision.Explanation}");
        }
        ReframeCodecFile(context.SourcePath, context.TargetPath, context.Descriptor, sourceIdentity, targetIdentity);
    }

    private static byte[] ReconstructVectorPresence(string directoryPath, IndexCodecMigrationAction action,
        Func<string, IndexInput> openInput)
    {
        string segmentId = action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata.");
        var info = SegmentInfo.ReadFrom(Path.Combine(directoryPath, segmentId + ".seg"));
        var field = info.VectorFields.SingleOrDefault(field =>
            Path.GetFileName(action.SourcePath) == Path.GetFileName(action.FormatId == "leancorpus.vectors.float32"
                ? VectorFieldFiles.VectorFile(segmentId, field)
                : VectorFieldFiles.QuantisedVectorFile(segmentId, field)))
            ?? throw new InvalidDataException("Vector migration cannot resolve owning field metadata.");
        if (!field.HasHnsw)
            throw new InvalidDataException($"UnsupportedMigrationPath: v1 vector field '{field.FieldName}' has no persisted HNSW presence; dense contents cannot reconstruct presence.");

        using (var input = openInput(action.SourcePath))
        using (var frame = CodecFileReader.OpenSupported(input, action.FormatId == "leancorpus.vectors.float32" ? VectorCodecFiles.Float32 : VectorCodecFiles.Quantised))
            frame.ValidateChecksum();
        using (var input = openInput(VectorFieldFiles.HnswFile(segmentId, field)))
        using (var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Hnsw))
            frame.ValidateChecksum();

        using var vector = action.FormatId == "leancorpus.vectors.float32" ? VectorReader.Open(openInput(action.SourcePath)) : null;
        using var quantised = action.FormatId == "leancorpus.vectors.quantised" ? QuantisedVectorReader.Open(openInput(action.SourcePath)) : null;
        int docCount = vector?.VectorCount ?? quantised!.DocCount;
        int dimension = vector?.Dimension ?? quantised!.Dimension;
        if (docCount != info.DocCount || dimension != field.Dimension ||
            (quantised is not null && quantised.Quantisation != field.Quantisation))
            throw new InvalidDataException("Vector body does not match owning segment metadata.");
        IVectorSource source = vector is not null ? new VectorReaderSource(vector) : new QuantisedVectorSource(quantised!);
        using var graph = Codecs.Hnsw.HnswReader.Read(openInput(VectorFieldFiles.HnswFile(segmentId, field)),
            source, field.Normalised, docIdRemap: null);
        int[] docIds = graph.GetNodesAtLevel(0).ToArray();
        if (docIds.Length != graph.NodeCount)
            throw new InvalidDataException("HNSW base membership does not match its declared node count.");
        byte[] presence = VectorPresence.Create(docCount, docIds);
        for (int level = 1; level < graph.LevelCount; level++)
            foreach (int docId in graph.GetNodesAtLevel(level))
                if ((uint)docId >= (uint)docCount || !graph.ContainsNode(docId))
                    throw new InvalidDataException("HNSW upper-level membership is outside vector presence.");
        return presence;
    }

    private static void RewriteVectorPresence(MigrationRewriteContext context)
    {
        byte[] presence = ReconstructVectorPresence(context.TargetDirectory, context.Action,
            name => new IndexInput(Path.Combine(context.TargetDirectory, name)));
        using var input = new IndexInput(context.SourcePath);
        using var frame = CodecFileReader.OpenSupported(input, context.Descriptor);
        frame.ValidateChecksum();
        if (frame.FormatVersion != 1)
            throw new InvalidDataException("Vector presence rewrite requires a v1 body.");
        using var body = frame.OpenBodyInput();
        byte[] header = new byte[9];
        body.ReadBytes(header);
        CodecFileWriter.WriteAtomically(context.TargetPath, context.Descriptor, durable: true, output =>
        {
            output.WriteBytes(header, 0, header.Length);
            output.WriteBytes(presence, 0, presence.Length);
            byte[] buffer = new byte[64 * 1024];
            while (body.Position < body.Length)
            {
                int length = (int)Math.Min(buffer.Length, body.Length - body.Position);
                body.ReadBytes(buffer.AsSpan(0, length));
                output.WriteBytes(buffer, 0, length);
            }
        });
    }

    private static void ValidateQuantisedVectorV2(
        string directoryPath,
        IndexCodecMigrationAction action,
        Func<string, IndexInput> openInput)
    {
        string segmentId = action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata.");
        SegmentInfo info = SegmentInfo.ReadFrom(Path.Combine(directoryPath, segmentId + ".seg"));
        string fileName = Path.GetFileName(action.SourcePath);
        VectorFieldInfo field = info.VectorFields.SingleOrDefault(candidate =>
            fileName == Path.GetFileName(VectorFieldFiles.QuantisedVectorFile(segmentId, candidate)))
            ?? throw new InvalidDataException("Vector migration cannot resolve owning field metadata.");

        using (var input = openInput(action.SourcePath))
        using (var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Quantised))
        {
            frame.ValidateChecksum();
            if (frame.FormatVersion != 2)
                throw new InvalidDataException("Quantised vector v2 migration preflight requires a v2 body.");
        }

        using var quantised = QuantisedVectorReader.Open(openInput(action.SourcePath));
        if (!quantised.HasPersistedPresence || quantised.DocCount != info.DocCount ||
            quantised.Dimension != field.Dimension || quantised.Quantisation != field.Quantisation)
            throw new InvalidDataException("Quantised vector body does not match owning segment metadata.");
    }

    private static void RewriteQuantisedVector(MigrationRewriteContext context)
    {
        using var input = new IndexInput(context.SourcePath);
        using var frame = CodecFileReader.OpenSupported(input, context.Descriptor);
        frame.ValidateChecksum();
        if (frame.FormatVersion is not (1 or 2) || context.Action.FromVersion != frame.FormatVersion)
            throw new InvalidDataException("Tagged quantised vector migration requires a v1 or v2 source body.");

        using var body = frame.OpenBodyInput();
        byte[] header = new byte[9];
        body.ReadBytes(header);
        int docCount = BinaryPrimitives.ReadInt32LittleEndian(header);
        int dimension = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(sizeof(int)));
        var quantisation = (VectorQuantisation)header[8];
        if (docCount < 0 || dimension <= 0)
            throw new InvalidDataException("Quantised vector file contains an invalid document count or dimension.");
        QuantisedVectorStorageKind storageKind = quantisation switch
        {
            VectorQuantisation.Int8 => QuantisedVectorStorageKind.LegacyInt8,
            VectorQuantisation.BBQ => QuantisedVectorStorageKind.LegacyBbqSign,
            _ => throw new InvalidDataException($"Unsupported quantisation type {quantisation} in .vq file.")
        };

        byte[] presence;
        if (frame.FormatVersion == 1)
        {
            presence = ReconstructVectorPresence(context.TargetDirectory, context.Action,
                name => new IndexInput(Path.Combine(context.TargetDirectory, name)));
        }
        else
        {
            long position = body.Position;
            presence = VectorPresence.Read(body, docCount, ref position, body.Length);
            body.Seek(position);
        }

        using (var quantised = QuantisedVectorReader.Open(new IndexInput(context.SourcePath)))
        {
            if (quantised.DocCount != docCount || quantised.Dimension != dimension || quantised.Quantisation != quantisation)
                throw new InvalidDataException("Quantised vector source body is internally inconsistent.");
        }

        CodecFileWriter.WriteMigratedAtomically(context.TargetPath, context.Descriptor,
            QuantisedVectorLifecyclePolicy.Identity(frame.FormatVersion, storageKind),
            QuantisedVectorLifecyclePolicy.Identity(context.Descriptor.CurrentFormatVersion!.Value, storageKind),
            durable: true, output =>
        {
            output.WriteBytes(header, 0, header.Length);
            output.WriteBytes(presence, 0, presence.Length);
            output.WriteByte((byte)storageKind);
            byte[] buffer = new byte[64 * 1024];
            while (body.Position < body.Length)
            {
                int length = (int)Math.Min(buffer.Length, body.Length - body.Position);
                body.ReadBytes(buffer.AsSpan(0, length));
                output.WriteBytes(buffer, 0, length);
            }
        });
    }

    private static void RewriteTermDictionary(string sourcePath, string targetPath)
    {
        List<(string Term, long Offset)> allTerms;
        using (var reader = TermDictionaryReader.Open(sourcePath))
            allTerms = reader.EnumerateAllTerms();

        var offsets = new Dictionary<string, long>(allTerms.Count, StringComparer.Ordinal);
        foreach (var (term, offset) in allTerms)
            offsets[term] = offset;

        var sorted = new List<string>(offsets.Keys);
        sorted.Sort(StringComparer.Ordinal);
        try
        {
            TermDictionaryWriter.Write(targetPath, sorted, offsets, durable: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot rewrite term dictionary '{sourcePath}': {ex.Message}", ex);
        }
    }

    private static void RewritePostings(string targetDirectory, IndexCodecMigrationAction action, IReadOnlyDictionary<string, string> segmentIdMap, CodecCatalog catalog)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Postings action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);

        var normsData = NormsReader.Read(sourceBase + ".nrm");

        var posPath = targetBase + ".pos";
        var dicPath = targetBase + ".dic";
        var temporaryPosPath = posPath + ".tmp";
        var temporaryDicPath = dicPath + ".tmp";

        var postingsOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        var termList = new List<string>();

        try
        {
            // Open input and output together so lazy enumeration can stream.
            using (var dictionary = TermDictionaryReader.Open(sourceBase + ".dic"))
            using (var input = new IndexInput(sourceBase + ".pos"))
            {
                _ = PostingsEnum.ValidateFileHeader(input);

                using var output = new IndexOutput(temporaryPosPath, durable: true);
                var descriptor = catalog.GetFile("leancorpus.postings.data");
                using var frame = CodecFileWriter.Begin(output, descriptor);
                var bodyOutput = frame.Output;
                using var blockWriter = new BlockPostingsWriter(bodyOutput);

                foreach (var (term, offset) in dictionary.EnumerateTerms())
                {
                    var postings = ReadPostingRows(input, offset);
                    termList.Add(term);

                    bool hasFreqs = postings.Any(static p => p.Frequency != 1);
                    bool hasPositions = postings.Any(static p => p.Positions.Length > 0);
                    bool hasPayloads = postings.Any(static p => p.Payloads.Any(static pl => pl.Length > 0));

                    string fieldName = QualifiedTermHelpers.GetFieldName(term).ToString();
                    normsData.Norms.TryGetValue(fieldName, out var fieldNormBytes);

                    long bodyOffset = bodyOutput.Position;
                    blockWriter.StartTerm();
                    foreach (var posting in postings)
                    {
                        int docId = posting.DocId;
                        byte norm = fieldNormBytes is not null && (uint)docId < (uint)fieldNormBytes.Length
                            ? fieldNormBytes[docId]
                            : (byte)0;
                        blockWriter.AddPosting(docId, hasFreqs ? posting.Frequency : 1, norm);
                    }
                    var metadata = blockWriter.FinishTerm();

                    if (hasPositions)
                        WritePositionRows(bodyOutput, postings, hasPayloads);

                    long metadataOffset = bodyOutput.Position;
                    postingsOffsets[term] = metadataOffset;
                    bodyOutput.WriteInt64(bodyOffset);
                    bodyOutput.WriteInt32(metadata.DocFreq);
                    bodyOutput.WriteInt64(metadata.SkipOffset);
                    bodyOutput.WriteBoolean(hasFreqs);
                    bodyOutput.WriteBoolean(hasPositions);
                    bodyOutput.WriteBoolean(hasPayloads);
                }
                frame.Complete();
            }
            // dictionary and input are now disposed, MMF handles released.

            // Terms are in FST sorted byte order; TermDictionaryWriter re-encodes + re-sorts.
            TermDictionaryWriter.Write(temporaryDicPath, termList, postingsOffsets);
            FileOpenRetry.Move(temporaryPosPath, posPath, overwrite: true);
            FileOpenRetry.Move(temporaryDicPath, dicPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPosPath);
            TryDeleteTemporaryFile(temporaryDicPath);
            throw;
        }
    }

    private static int? ExpectedSegmentDocumentCount(MigrationRewriteContext context)
    {
        if (context.Action.SegmentId is not string segmentId)
            return null;

        string segmentInfoPath = Path.Combine(context.TargetDirectory, segmentId + ".seg");
        return FileOpenRetry.FileExists(segmentInfoPath)
            ? SegmentInfo.ReadFrom(segmentInfoPath).DocCount
            : null;
    }

    private static void RewriteNorms(string sourcePath, string targetPath)
    {
        // Single pass: enumerate once into memory, so the MMF handle releases
        // before the Move. Two-pass enumeration opens IndexInput twice on the
        // same file, causing LLIDX040 on Windows.
        // Written even without a field, as in a segment without text, because every segment must have this file.
        var allFields = NormsReader.EnumerateFields(sourcePath);
        int maxDocCount = 0;
        foreach (var (_, normBytes, _) in allFields)
            if (normBytes.Length > maxDocCount) maxDocCount = normBytes.Length;

        var fieldNorms = new Dictionary<string, float[]>(allFields.Count, StringComparer.Ordinal);
        var fieldBoosts = new Dictionary<string, float[]>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, normBytes, boosts) in allFields)
        {
            var norms = new float[normBytes.Length];
            for (int i = 0; i < normBytes.Length; i++)
                norms[i] = normBytes[i] / 255f;
            fieldNorms.Add(fieldName, norms);
            if (boosts is not null)
                fieldBoosts.Add(fieldName, boosts);
        }

        NormsWriter.Write(
            targetPath,
            fieldNorms,
            fieldBoosts.Count == 0 ? null : fieldBoosts,
            docCount: maxDocCount,
            durable: true);
    }

    private static void ReframeCodecFile(
        string sourcePath,
        string targetPath,
        CodecFileDescriptor descriptor,
        CodecRepresentationIdentity? sourceIdentity,
        CodecRepresentationIdentity? targetIdentity)
    {
        string temporaryPath = targetPath + ".tmp";
        try
        {
            using var input = new IndexInput(sourcePath);
            if (SupportsLegacyFraming(descriptor, CodecLegacyFraming.Headerless))
            {
                WriteReframedFile(temporaryPath, descriptor, sourceIdentity, targetIdentity, bodyOutput =>
                {
                    long remaining = input.Length;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        bodyOutput.WriteBytes(input.BorrowSpan(count));
                        remaining -= count;
                    }
                });
            }
            else
            {
                using var frame = CodecFileReader.OpenSupported(input, descriptor);
                WriteReframedFile(temporaryPath, descriptor, sourceIdentity, targetIdentity, bodyOutput =>
                {
                    long remaining = frame.BodyLength;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        bodyOutput.WriteBytes(input.BorrowSpan(count));
                        remaining -= count;
                    }
                });
            }

            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void WriteReframedFile(
        string path,
        CodecFileDescriptor descriptor,
        CodecRepresentationIdentity? sourceIdentity,
        CodecRepresentationIdentity? identity,
        Action<CodecBodyOutput> writeBody)
    {
        if (sourceIdentity is { } source && identity is { } targetIdentity)
            CodecFileWriter.WriteMigratedAtomically(path, descriptor, source, targetIdentity, durable: true, writeBody);
        else if (identity is { } createIdentity)
            CodecFileWriter.WriteAtomically(path, descriptor, createIdentity, durable: true, writeBody);
        else
            CodecFileWriter.WriteAtomically(path, descriptor, durable: true, writeBody);
    }

    private static bool SupportsLegacyFraming(
        CodecFileDescriptor descriptor,
        CodecLegacyFraming framing)
        => descriptor.SupportedVersions.Any(version => (version.LegacyFraming & framing) != 0);

    private static void RewriteFieldLengths(string sourcePath, string targetPath, int expectedDocumentCount)
    {
        if (!FileOpenRetry.FileExists(sourcePath))
            return;

        var allFields = FieldLengthReader.EnumerateFields(sourcePath, expectedDocumentCount);
        var fields = new Dictionary<string, int[]>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, lengths) in allFields)
            fields.Add(fieldName, lengths);
        FieldLengthWriter.Write(targetPath, fields, durable: true);
    }

    private static List<PostingRow> ReadPostingRows(IndexInput input, long offset)
    {
        using var postings = PostingsEnum.CreateWithPositions(input, offset);
        var rows = new List<PostingRow>(postings.DocFreq);
        while (postings.MoveNext())
        {
            var positions = postings.GetCurrentPositions().ToArray();
            var payloads = new byte[positions.Length][];
            for (int i = 0; i < positions.Length; i++)
                payloads[i] = postings.GetPayload(i).ToArray();
            rows.Add(new PostingRow(postings.DocId, postings.Freq, positions, payloads));
        }

        return rows;
    }

    private static void WritePositionRows(ISequentialIndexOutput output, List<PostingRow> postings, bool hasPayloads)
    {
        foreach (var posting in postings)
        {
            output.WriteVarInt(posting.Positions.Length);
            int previousPosition = 0;
            for (int i = 0; i < posting.Positions.Length; i++)
            {
                output.WriteVarInt(posting.Positions[i] - previousPosition);
                previousPosition = posting.Positions[i];

                if (hasPayloads)
                {
                    var payload = posting.Payloads[i];
                    output.WriteVarInt(payload.Length);
                    if (payload.Length > 0)
                        output.WriteBytes(payload);
                }
            }
        }
    }

    private static void RewriteStoredFields(
        string targetDirectory,
        IndexCodecMigrationAction action,
        IReadOnlyDictionary<string, string> segmentIdMap,
        CodecCatalog catalog)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Stored fields action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);

        var info = SegmentInfo.ReadFrom(sourceBase + ".seg");
        var fdtPath = targetBase + ".fdt";
        var fdxPath = targetBase + ".fdx";
        var temporaryFdtPath = fdtPath + ".tmp";
        var temporaryFdxPath = fdxPath + ".tmp";

        try
        {
            using (var reader = StoredFieldsReader.OpenForMigration(
                sourceBase + ".fdt", sourceBase + ".fdx", catalog))
            {
                StoredFieldsWriter.Write(
                    temporaryFdtPath,
                    temporaryFdxPath,
                    info.DocCount,
                    reader.ReadDocumentValues,
                    compression: reader.Compression,
                    catalog: catalog);
            }

            FileOpenRetry.Move(temporaryFdtPath, fdtPath, overwrite: true);
            FileOpenRetry.Move(temporaryFdxPath, fdxPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryFdtPath);
            TryDeleteTemporaryFile(temporaryFdxPath);
            throw;
        }
    }

    private static void RewriteTermVectors(string targetDirectory, IndexCodecMigrationAction action, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Term vectors action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);
        var tvdPath = targetBase + ".tvd";
        var tvxPath = targetBase + ".tvx";
        var temporaryTvdPath = tvdPath + ".tmp";
        var temporaryTvxPath = tvxPath + ".tmp";

        try
        {
            using (var reader = TermVectorsReader.OpenForMigration(sourceBase + ".tvd", sourceBase + ".tvx"))
            using (var writer = new TermVectorsStreamWriter(temporaryTvdPath, temporaryTvxPath))
            {
                for (int docId = 0; docId < reader.DocCount; docId++)
                    writer.AddDocument(reader.GetTermVector(docId));
            }

            FileOpenRetry.Move(temporaryTvdPath, tvdPath, overwrite: true);
            FileOpenRetry.Move(temporaryTvxPath, tvxPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryTvdPath);
            TryDeleteTemporaryFile(temporaryTvxPath);
            throw;
        }
    }

    private static void RewriteParentBitSet(string sourcePath, string targetPath)
    {
        var bitSet = ParentBitSet.ReadFrom(sourcePath);
        RewriteSidecar(targetPath, bitSet.WriteTo);
    }

    private static void RewriteLiveDocs(MigrationRewriteContext context)
    {
        if (context.Action.SegmentId is null)
            throw new InvalidDataException($"Live-docs action for '{context.Action.SourcePath}' has no segment ID.");

        var segmentPath = Path.Combine(context.TargetDirectory, context.Action.SegmentId + ".seg");
        var segmentInfo = SegmentInfo.ReadFrom(segmentPath);
        var liveDocs = LiveDocs.Deserialise(context.SourcePath, segmentInfo.DocCount);
        LiveDocs.Serialise(context.TargetPath, liveDocs, durable: true);
    }

    private static void RewriteSidecar(string targetPath, Action<string> write)
    {
        string temporaryPath = targetPath + ".tmp";
        try
        {
            write(temporaryPath);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            FileOpenRetry.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void RewriteWithDescriptorHandler(MigrationRewriteContext context)
    {
        var temporaryBodyPath = context.TargetPath + ".body.tmp";
        try
        {
            using (var source = new IndexInput(context.SourcePath))
            using (var frame = CodecFileReader.OpenSupported(source, context.Descriptor))
            using (var body = new IndexInput(context.SourcePath, frame.BodyStart, frame.BodyLength))
            using (var targetBody = new IndexOutput(temporaryBodyPath, durable: true))
            {
                context.Descriptor.MigrationHandler!.Migrate(body, targetBody);
            }

            CodecFileWriter.WriteAtomically(context.TargetPath, context.Descriptor, durable: true, target =>
            {
                using var body = new IndexInput(temporaryBodyPath);
                long remaining = body.Length;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(64 * 1024, remaining);
                    target.WriteBytes(body.BorrowSpan(count));
                    remaining -= count;
                }
            });
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryBodyPath);
        }
    }

    private static void RewriteWithFamilyCoordinator(
        MigrationRewriteContext context,
        CodecFamilyDescriptor family)
    {
        var sourceBodies = new Dictionary<string, IndexInput>(StringComparer.Ordinal);
        var targetBodies = new Dictionary<string, IndexOutput>(StringComparer.Ordinal);
        var targetFiles = new Dictionary<string, (string Path, string BodyPath, CodecFileDescriptor Descriptor)>(StringComparer.Ordinal);
        try
        {
            foreach (var sourceFileName in context.Action.SourcePaths)
            {
                if (!context.Catalog.TryMatchFile(sourceFileName, out var descriptor) ||
                    descriptor is null ||
                    descriptor.FamilyId != family.FamilyId)
                {
                    throw new InvalidDataException(
                        $"Coordinated migration for family '{family.FamilyId}' cannot resolve source file '{sourceFileName}'.");
                }

                var sourcePath = Path.Combine(context.TargetDirectory, sourceFileName);
                using var source = new IndexInput(sourcePath);
                using var frame = CodecFileReader.OpenSupported(source, descriptor);
                if (!sourceBodies.TryAdd(descriptor.FormatId, frame.OpenBodyInput()))
                {
                    throw new InvalidDataException(
                        $"Coordinated migration family '{family.FamilyId}' has multiple files for format '{descriptor.FormatId}'.");
                }

                var targetFileName = GetTargetFileName(sourceFileName, context.Action.SegmentId, context.SegmentIdMap);
                var targetPath = Path.Combine(context.TargetDirectory, targetFileName);
                var bodyPath = targetPath + ".family-body.tmp";
                targetFiles.Add(descriptor.FormatId, (targetPath, bodyPath, descriptor));
                targetBodies.Add(descriptor.FormatId, new IndexOutput(bodyPath, durable: true));
            }

            family.MigrationCoordinator!.Migrate(sourceBodies, targetBodies);
            foreach (var output in targetBodies.Values)
                output.Dispose();
            targetBodies.Clear();

            foreach (var target in targetFiles.Values)
            {
                CodecFileWriter.WriteAtomically(target.Path, target.Descriptor, durable: true, output =>
                {
                    using var body = new IndexInput(target.BodyPath);
                    long remaining = body.Length;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        output.WriteBytes(body.BorrowSpan(count));
                        remaining -= count;
                    }
                });
                context.RewrittenTargetPaths.Add(target.Path);
            }
        }
        finally
        {
            foreach (var input in sourceBodies.Values)
                input.Dispose();
            foreach (var output in targetBodies.Values)
                output.Dispose();
            foreach (var target in targetFiles.Values)
                TryDeleteTemporaryFile(target.BodyPath);
        }
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private sealed record PostingRow(int DocId, int Frequency, int[] Positions, byte[][] Payloads);

    private sealed record MigrationRewriteContext(
        string TargetDirectory,
        string SourcePath,
        string TargetPath,
        IndexCodecMigrationAction Action,
        CodecFileDescriptor Descriptor,
        CodecCatalog Catalog,
        IReadOnlyDictionary<string, string> SegmentIdMap,
        HashSet<string> RewrittenTargetPaths);
}
