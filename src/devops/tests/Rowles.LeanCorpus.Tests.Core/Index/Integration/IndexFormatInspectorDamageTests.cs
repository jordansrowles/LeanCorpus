using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>What the inspection says about files that are damaged, misplaced or from another version.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexFormatInspectorDamageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const string Postings = "leancorpus.postings.data";
    private const string StoredFields = "leancorpus.stored-fields.data";

    #region Compound containers

    [Theory(DisplayName = "Inspect: A compound file whose header is not readable is reported")]
    [InlineData("magic", 0, IndexCheckIssueCodes.InvalidCodecMagic, CodecMagicStatus.Unknown, CodecFileErrorCode.InvalidMagic, null)]
    [InlineData("length", 0, IndexCheckIssueCodes.InvalidCodecMagic, CodecMagicStatus.Unknown, CodecFileErrorCode.InvalidMagic, null)]
    [InlineData("version", 1, IndexCheckIssueCodes.UnsupportedFutureCodecVersion, CodecMagicStatus.Valid, CodecFileErrorCode.UnsupportedFrameVersion, 1)]
    [InlineData("version", -1, IndexCheckIssueCodes.UnsupportedCodecVersion, CodecMagicStatus.Valid, CodecFileErrorCode.UnsupportedFormatVersion, -1)]
    public void CompoundHeader_IsReported(string part, int versionChange, string code, CodecMagicStatus magic, CodecFileErrorCode error, int? reportedChange)
    {
        using var directory = CreateIndex($"compound-{part}-{versionChange}", compound: true);
        string path = Assert.Single(Directory.GetFiles(directory.DirectoryPath, "*.cfs"));
        byte[] bytes = File.ReadAllBytes(path);
        if (part == "magic")
            bytes[0] ^= 0xFF;
        else if (part == "length")
            bytes = bytes[..3];
        else
            BitConverter.GetBytes(CompoundFileWriter.Version + versionChange).CopyTo(bytes, sizeof(int));
        File.WriteAllBytes(path, bytes);

        var inventory = IndexFormatInspector.Inspect(directory);

        var file = Assert.Single(Assert.Single(inventory.Segments).Files, static file => file.Extension == ".cfs");
        Assert.Equal((false, false, magic, error), (file.IsSupported, file.IsCurrent, file.MagicStatus, file.ErrorCode));
        Assert.Equal((CompoundFileWriter.Version + reportedChange, (int?)CompoundFileWriter.Version), (file.FormatVersion, file.CurrentFormatVersion));
        Assert.Equal(code == IndexCheckIssueCodes.UnsupportedFutureCodecVersion, inventory.HasUnsupportedFutureFormat);
        var issue = inventory.Issues.First(static issue => issue.FileName == "seg_0.cfs");
        Assert.Equal((code, IndexCheckSeverity.Error, "seg_0"), (issue.Code, issue.Severity, issue.SegmentId));
        Assert.False(IndexValidator.Check(directory).IsHealthy);
        Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory).Dispose());
    }

    #endregion

    #region Files of the index

    [Fact(DisplayName = "Inspect: A file that holds another file's format is reported")]
    public void OtherFormat_IsReported()
    {
        using var directory = CreateIndex("mismatch");
        string path = directory.DirectoryPath;
        File.Copy(Path.Combine(path, "seg_0.fln"), Path.Combine(path, "seg_0.nrm"), overwrite: true);

        var (file, issue) = InspectOne(directory, "seg_0.nrm", checksums: true);

        Assert.Equal((IndexCheckIssueCodes.CodecFormatMismatch, IndexCheckSeverity.Error), (issue.Code, issue.Severity));
        Assert.Contains("'leancorpus.field-lengths.data'", issue.Message);
        Assert.Contains("'leancorpus.norms.data'", issue.Message);
        Assert.Equal((CodecFileErrorCode.FormatMismatch, false, false), (file.ErrorCode, file.IsSupported, file.IsCurrent));
        // The file itself is not damaged.
        Assert.Equal((true, CodecChecksumStatus.Valid, CodecMagicStatus.Valid), (file.IsKnownFormat, file.ChecksumStatus, file.MagicStatus));
        Assert.False(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
    }

    [Theory(DisplayName = "Inspect: A file without the checksum that its format requires is reported")]
    [InlineData(CodecFileChecksumAlgorithm.None)]
    [InlineData(CodecFileChecksumAlgorithm.Crc32)]
    public void WeakerChecksum_IsReported(CodecFileChecksumAlgorithm algorithm)
    {
        using var directory = CreateIndex("algorithm-" + algorithm);
        string path = Path.Combine(directory.DirectoryPath, "seg_0.nrm");
        byte[] body = ReadBody(path);
        CodecFileWriter.WriteAtomically(path, "leancorpus.norms.data", CodecConstants.NormsVersion, durable: false,
            output => output.WriteBytes(body), checksumAlgorithm: algorithm);

        var (file, issue) = InspectOne(directory, "seg_0.nrm", checksums: false);

        Assert.Equal((IndexCheckIssueCodes.InvalidCodecFrame, IndexCheckSeverity.Error), (issue.Code, issue.Severity));
        Assert.Contains($"'{algorithm}'", issue.Message);
        Assert.Equal((CodecFileErrorCode.UnsupportedChecksumAlgorithm, algorithm, false), (file.ErrorCode, file.ChecksumAlgorithm, file.IsSupported));
        Assert.False(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
    }

    [Theory(DisplayName = "Inspect: An old file with a version that this build cannot read is reported")]
    [InlineData(".pos", Postings, 0)]
    [InlineData(".pos", Postings, 200)]
    [InlineData(".fdt", StoredFields, 200)]
    public void OldFraming_WithUnknownVersion_IsReported(string extension, string formatId, byte version)
    {
        using var directory = CreateIndex($"old-{extension[1..]}-{version}");
        File.WriteAllBytes(Path.Combine(directory.DirectoryPath, "seg_0" + extension), [version, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);

        var (file, issue) = InspectOne(directory, "seg_0" + extension, checksums: false);

        Assert.Equal(version == 0 ? IndexCheckIssueCodes.UnsupportedCodecVersion : IndexCheckIssueCodes.UnsupportedFutureCodecVersion, issue.Code);
        Assert.Equal((formatId, (int?)version, CodecFileErrorCode.UnsupportedFormatVersion, false), (file.FormatId, file.FormatVersion, file.ErrorCode, file.IsSupported));
    }

    [Fact(DisplayName = "Inspect: An empty old file is reported as cut short")]
    public void OldFraming_WithoutAnyBytes_IsReported()
    {
        using var directory = CreateIndex("old-empty");
        File.WriteAllBytes(Path.Combine(directory.DirectoryPath, "seg_0.pos"), []);

        var (file, issue) = InspectOne(directory, "seg_0.pos", checksums: false);

        Assert.Equal((IndexCheckSeverity.Error, false), (issue.Severity, file.IsSupported));
        Assert.False(IndexValidator.Check(directory).IsHealthy);
    }

    [Fact(DisplayName = "Inspect: A version that allows no old framing is refused when it has it")]
    public void OldFraming_ThatItsVersionDoesNotAllow_IsReported()
    {
        using var directory = CreateIndex("old-framing");
        var original = CodecCatalog.Default.GetFile(Postings);
        var strict = CatalogWith(original, supportedVersions: original.SupportedVersions.Select(static version => new CodecVersionDescriptor(
            version.Version, version.DiagnosticLabel, version.IsReadable, version.IsWritable,
            version.Version == 2 ? CodecLegacyFraming.CodecKitTrailer : version.LegacyFraming, migrationBehaviour: version.MigrationBehaviour)));
        // Version 2 with a header of its own, and too short for a trailer in the second case.
        foreach (byte[] content in new byte[][] { [2, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10], [2, 1, 2] })
        {
            File.WriteAllBytes(Path.Combine(directory.DirectoryPath, "seg_0.pos"), content);

            var (file, issue) = InspectOne(directory, "seg_0.pos", checksums: false, strict);

            Assert.Contains("does not support its detected legacy framing", issue.Message);
            Assert.Equal((CodecFileErrorCode.UnsupportedFormatVersion, 2, false), (file.ErrorCode, file.FormatVersion, file.IsSupported));
        }
    }

    [Theory(DisplayName = "Inspect: The content of an old file is checked by its own format")]
    [InlineData(true)]
    [InlineData(false)]
    public void OldFile_IsCheckedByItsFormat(bool damaged)
    {
        using var directory = CreateIndex("content-" + damaged);
        string path = Path.Combine(directory.DirectoryPath, "seg_0.nrm");
        byte[] body = ReadBody(path);
        byte[] old = [(byte)CodecConstants.NormsVersion, (byte)(body.Length << 1), .. body];
        Assert.True(body.Length < 64);
        File.WriteAllBytes(path, old);
        var handler = new ExpectedBody(damaged ? [.. body, 1] : body);
        var catalog = CatalogWith(CodecCatalog.Default.GetFile("leancorpus.norms.data"), handler);

        // Only a check of the content calls it.
        Assert.True(InspectFile(directory, "seg_0.nrm", checksums: false, catalog).File.IsSupported);
        Assert.Equal(0, handler.Calls);
        var (file, issues) = InspectFile(directory, "seg_0.nrm", checksums: true, catalog);

        Assert.Equal(1, handler.Calls);
        Assert.Equal((!damaged, CodecFileFrameKind.LegacyEnvelope), (file.IsSupported, file.FrameKind));
        Assert.Equal(damaged ? [IndexCheckIssueCodes.CodecSemanticValidationFailure] : [], issues.Select(static issue => issue.Code));
    }

    #endregion

    #region Files that no format claims

    [Theory(DisplayName = "Inspect: A codec file under a name that no format uses is reported with what it holds")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnclaimedFile_IsReported(bool checksums, bool damaged)
    {
        using var directory = CreateIndex($"unclaimed-{checksums}-{damaged}");
        string path = Path.Combine(directory.DirectoryPath, "seg_0.mystery");
        File.Copy(Path.Combine(directory.DirectoryPath, "seg_0.nrm"), path);
        if (damaged)
        {
            byte[] bytes = File.ReadAllBytes(path);
            bytes[BodyStart(path)] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
        }

        var inventory = IndexFormatInspector.Inspect(directory, new IndexFormatInspectionOptions { IncludeChecksums = checksums });

        var file = Assert.Single(inventory.Segments.SelectMany(static segment => segment.Files).Concat(inventory.OrphanFiles), static file => file.FileName == "seg_0.mystery");
        var issue = Assert.Single(inventory.Issues, static issue => issue.FileName == "seg_0.mystery");
        Assert.Equal(damaged ? IndexCheckIssueCodes.CodecChecksumMismatch : IndexCheckIssueCodes.CodecFormatMismatch, issue.Code);
        Assert.Equal(damaged ? CodecFileErrorCode.ChecksumMismatch : CodecFileErrorCode.FormatMismatch, file.ErrorCode);
        Assert.Equal(damaged ? CodecChecksumStatus.Invalid : checksums ? CodecChecksumStatus.Valid : CodecChecksumStatus.NotVerified, file.ChecksumStatus);
        // What the header says is known, damaged or not.
        Assert.Equal(("leancorpus.norms.data", (int?)CodecConstants.NormsVersion, (int?)CodecFileWriter.CurrentFrameVersion, CodecFileChecksumAlgorithm.XxHash64),
            (file.FormatId, file.FormatVersion, file.FrameVersion, file.ChecksumAlgorithm));
        Assert.Equal((false, false, true), (file.IsSupported, file.IsCurrent, file.IsKnownFormat));
    }

    #endregion

    #region Helpers

    private MMapDirectory CreateIndex(string name, bool compound = false)
    {
        var directory = new MMapDirectory(Path.Combine(fixture.Path, name));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = compound }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", "a boat on the river Severn"));
            writer.AddDocument(document);
            writer.Commit();
        }
        OldIndexFormat.RemoveFileRecords(directory.DirectoryPath);
        Assert.True(IndexValidator.Check(directory, new IndexCheckOptions { Deep = true }).IsHealthy);
        return directory;
    }

    private static (CodecFileInventory File, IndexCheckIssue Issue) InspectOne(MMapDirectory directory, string fileName, bool checksums, CodecCatalog? catalog = null)
    {
        var (file, issues) = InspectFile(directory, fileName, checksums, catalog);
        return (file, Assert.Single(issues));
    }

    private static (CodecFileInventory File, IndexCheckIssue[] Issues) InspectFile(MMapDirectory directory, string fileName, bool checksums, CodecCatalog? catalog = null)
    {
        var inventory = IndexFormatInspector.Inspect(directory, new IndexFormatInspectionOptions { IncludeChecksums = checksums, Catalog = catalog ?? CodecCatalog.Default });
        var file = Assert.Single(Assert.Single(inventory.Segments).Files, file => file.FileName == fileName);
        var issues = inventory.Issues.Where(issue => issue.FileName == fileName).ToArray();
        Assert.All(issues, static issue => Assert.Equal((IndexCheckSeverity.Error, "seg_0"), (issue.Severity, issue.SegmentId)));
        return (file, issues);
    }

    private static byte[] ReadBody(string path)
    {
        using var input = new IndexInput(path);
        using var frame = CodecFileReader.Open(input);
        return frame.ReadBody();
    }

    private static long BodyStart(string path)
    {
        using var input = new IndexInput(path);
        using var frame = CodecFileReader.Open(input);
        return frame.Metadata.BodyStart;
    }

    /// <summary>The built-in formats, with one of them changed.</summary>
    private static CodecCatalog CatalogWith(CodecFileDescriptor original, ICodecFileValidationHandler? handler = null, IEnumerable<CodecVersionDescriptor>? supportedVersions = null)
    {
        var changed = new CodecFileDescriptor(original.FormatId, original.FamilyId, original.DisplayName, original.FileMatcher,
            original.CurrentFormatVersion, supportedVersions ?? original.SupportedVersions, original.AccessKind, original.CurrentFraming,
            original.ChecksumPolicy, original.MigrationBehaviour, original.TemporaryFileMatchers, handler);
        var catalog = new CodecCatalogBuilder();
        foreach (var family in CodecCatalog.Default.Families)
        {
            catalog.Add(new CodecFamilyDescriptor(family.FamilyId, family.DisplayName,
                [.. family.Files.Select(file => file.FormatId == original.FormatId ? changed : file)]));
        }
        return catalog.Build();
    }

    private sealed class ExpectedBody(byte[] expected) : ICodecFileValidationHandler
    {
        internal int Calls { get; private set; }

        public void Validate(IndexInput bodyInput)
        {
            Calls++;
            byte[] body = new byte[bodyInput.Length - bodyInput.Position];
            bodyInput.ReadBytes(body);
            if (!body.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The body is not the expected one.");
        }
    }

    #endregion
}
