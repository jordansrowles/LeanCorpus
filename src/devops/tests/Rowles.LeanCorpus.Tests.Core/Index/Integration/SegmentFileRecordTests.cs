using System.Text.Json.Nodes;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>
/// Tests for what commits and segment metadata record about files, so that damage a file's own checksum
/// does not cover is found (ADR067).
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentFileRecordTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "File records: Every file of a segment has its format version recorded")]
    [InlineData(false)]
    [InlineData(true)]
    public void Segments_RecordTheVersionOfEveryFile(bool compound)
    {
        string path = Build(compound);

        AssertRecordsMatchFiles(path);
    }

    [Theory(DisplayName = "File records: A version number changed to another supported one is refused")]
    [InlineData(false)]
    [InlineData(true)]
    public void SupportedButWrongVersion_IsRefused(bool compound)
    {
        string path = Build(compound);
        ChangeStoredFieldsVersion(path, compound);

        using var directory = new MMapDirectory(path);
        Assert.Contains("format version", Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory)).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }));
        var issue = Assert.Single(IndexValidator.Check(directory).DetailedIssues, static issue => issue.Message.Contains("format version", StringComparison.Ordinal));
        Assert.Equal(compound ? "seg_0.cfs" : "seg_0.fdt", issue.FileName);

        // An index written before versions were recorded cannot be checked, and still opens.
        OldIndexFormat.RemoveFileRecords(path);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Stats.LiveDocCount);
    }

    [Theory(DisplayName = "File records: A version number changed to another supported one stops a backup")]
    [InlineData(false)]
    [InlineData(true)]
    public void SupportedButWrongVersion_StopsABackup(bool compound)
    {
        string source = Build(compound);
        ChangeStoredFieldsVersion(source, compound);

        var error = Assert.Throws<InvalidDataException>(() => IndexBackup.Backup(source, source + "-backup", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("format version", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(source + "-backup", IndexBackup.ManifestFileName)));
    }

    [Fact(DisplayName = "File records: A recorded file that is missing is found, and stops a backup and a restore")]
    public void MissingRecordedFile_StopsBackupAndRestore()
    {
        string source = Build(compound: false), backup = source + "-backup", target = Build(compound: false);
        IndexBackup.Backup(source, backup, cancellationToken: TestContext.Current.CancellationToken);
        string manifestPath = Path.Combine(backup, IndexBackup.ManifestFileName), manifest = File.ReadAllText(manifestPath);
        string[] before = [.. Directory.GetFiles(target).Order(StringComparer.Ordinal)];
        string[] recorded = [.. Assert.Single(IndexRecovery.RecoverLatestCommit(source, cleanupOrphans: false)!.SegmentInfos).FormatVersions!.Keys];
        Assert.Contains(".dvs", recorded);

        foreach (string file in recorded.Select(static suffix => "seg_0" + suffix))
        {
            // A backup whose manifest has lost the file as well.
            var changed = JsonNode.Parse(manifest)!;
            var files = changed["Files"]!.AsArray();
            files.Remove(files.Single(entry => (string)entry!["FileName"]! == file));
            File.WriteAllText(manifestPath, changed.ToJsonString());
            var error = Record.Exception(() => IndexBackup.Restore(backup, target, new IndexRestoreOptions { OverwriteTargetDirectory = true }, TestContext.Current.CancellationToken));
            Assert.True(error is InvalidDataException, $"{file}: {error}");
            Assert.Equal(before, Directory.GetFiles(target).Order(StringComparer.Ordinal));

            // An index that has lost the file.
            string kept = Path.Combine(source, file), away = kept + ".away";
            File.Move(kept, away);
            using (var directory = new MMapDirectory(source))
            {
                var issue = Assert.Single(IndexValidator.Check(directory).DetailedIssues, issue => issue.Code == IndexCheckIssueCodes.RequiredFileMissing);
                Assert.Equal(file, issue.FileName);
            }
            error = Record.Exception(() => IndexBackup.Backup(source, $"{source}-{file}", cancellationToken: TestContext.Current.CancellationToken));
            Assert.True(error is FileNotFoundException, $"{file}: {error}");
            File.Move(away, kept);
        }
    }

    [Fact(DisplayName = "File records: Segment metadata that still parses but has changed is refused")]
    public void ChangedMetadata_IsRefused()
    {
        string path = Build(compound: false);
        string metadata = Path.Combine(path, "seg_0.seg");
        string text = File.ReadAllText(metadata);
        File.WriteAllText(metadata, text.Replace("\"body\"", "\"bodx\"", StringComparison.Ordinal));
        Assert.Contains("bodx", SegmentInfo.ReadFrom(metadata).FieldNames);

        using var directory = new MMapDirectory(path);
        Assert.Contains("seg_0.seg", Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory)).Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet }));
        Assert.Contains(IndexValidator.Check(directory).DetailedIssues,
            static issue => issue is { Code: IndexCheckIssueCodes.SegmentMetadataUnreadable, FileName: "seg_0.seg" });

        File.WriteAllText(metadata, text);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "first"), 5).TotalHits);
    }

    [Theory(DisplayName = "File records: An older commit is opened when the newest one's segment metadata has changed")]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangedMetadata_FallsBackToTheOlderCommit(bool malformed)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        using var directory = new MMapDirectory(path);
        var config = new IndexWriterConfig { UseCompoundFile = false, MergePolicy = NoMergePolicy.Instance, DeletionPolicy = new KeepLastNCommitsPolicy(2) };
        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(CreateDocument(0, "first"));
            writer.Commit();
            writer.AddDocument(CreateDocument(1, "second"));
            writer.Commit();
        }

        string metadata = Path.Combine(path, "seg_1.seg");
        string text = File.ReadAllText(metadata);
        File.WriteAllText(metadata, malformed ? text[..(text.Length / 2)] : text.Replace("\"body\"", "\"bodx\"", StringComparison.Ordinal));

        var recovered = IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false);
        Assert.NotNull(recovered);
        Assert.True(recovered.WasFallback);
        using (var searcher = new IndexSearcher(directory))
        {
            Assert.Equal(1, searcher.Search(new TermQuery("body", "first"), 5).TotalHits);
            Assert.Equal(0, searcher.Search(new TermQuery("body", "second"), 5).TotalHits);
        }

        using (var writer = new IndexWriter(directory, config))
        {
            writer.AddDocument(CreateDocument(2, "third"));
            writer.Commit();
        }

        using var repaired = new IndexSearcher(directory);
        Assert.Equal(1, repaired.Search(new TermQuery("body", "first"), 5).TotalHits);
        Assert.Equal(1, repaired.Search(new TermQuery("body", "third"), 5).TotalHits);
    }

    [Fact(DisplayName = "File records: An older index opens, and its next commit records its metadata checksums")]
    public void OlderIndex_IsSealedByItsNextCommit()
    {
        string path = Build(compound: false);
        OldIndexFormat.RemoveFileRecords(path);
        Assert.All(RecordedChecksums(path), static checksum => Assert.Null(checksum));

        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
        {
            writer.DeleteDocuments(new TermQuery("id", "1"));
            writer.AddDocument(CreateDocument(2, "third"));
            writer.Commit();
        }

        Assert.Equal(2, RecordedChecksums(path).Count);
        Assert.All(RecordedChecksums(path), static checksum => Assert.NotNull(checksum));
        using (var searcher = new IndexSearcher(directory))
            Assert.Equal(2, searcher.Search(new MatchAllDocsQuery(), 5).TotalHits);

        File.AppendAllText(Path.Combine(path, "seg_0.seg"), " ");
        Assert.Throws<InvalidDataException>(() => new IndexSearcher(directory));
    }

    [Theory(DisplayName = "File records: Migration records the versions and checksums of the files it writes")]
    [InlineData(false)]
    [InlineData(true)]
    public void Migration_RecordsNewFiles(bool compound)
    {
        string path = Build(compound: false);
        OldIndexFormat.RemoveFileRecords(path);
        ChangeStoredFieldsVersion(path, compound: false, file: ".nrm", CodecConstants.NormsVersion - 1);
        if (compound)
        {
            var info = SegmentInfo.ReadFrom(Path.Combine(path, "seg_0.seg"));
            Assert.True(SegmentFileSet.Pack(path, "seg_0"));
            info.IsCompoundFile = true;
            info.WriteTo(Path.Combine(path, "seg_0.seg"));
        }

        using var directory = new MMapDirectory(path);
        var result = IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });

        Assert.True(result.Succeeded, string.Join("; ", result.Issues.Select(static issue => issue.Message)));
        Assert.All(RecordedChecksums(path), static checksum => Assert.NotNull(checksum));
        AssertRecordsMatchFiles(path);
    }

    #region Helpers

    private string Build(bool compound)
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, UseCompoundFile = compound });
        writer.AddDocument(CreateDocument(0, "first"));
        writer.AddDocument(CreateDocument(1, "second"));
        writer.Commit();
        return path;
    }

    private static LeanDocument CreateDocument(int id, string body)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", $"{id}"));
        document.Add(new TextField("body", body));
        document.Add(new NumericField("price", id));
        return document;
    }

    private static List<uint?> RecordedChecksums(string path)
    {
        string commit = IndexFileInspector.FindCommitFiles(path)[0].FilePath;
        return JsonNode.Parse(CommitFileFormat.ReadJson(commit))!["SegmentStates"]!.AsArray()
            .Select(static state => (uint?)state!["MetadataChecksum"]).ToList();
    }

    private static void AssertRecordsMatchFiles(string path)
    {
        var segment = Assert.Single(IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)!.SegmentInfos);
        using var directory = new MMapDirectory(path);
        using ISegmentFileSource files = segment.IsCompoundFile
            ? new CompoundSegmentFileSource(directory, segment.SegmentId)
            : new LooseSegmentFileSource(directory, segment.SegmentId);
        var expected = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (string file in files.EnumerateFiles().Where(static file => Path.GetExtension(file) is not (".seg" or ".json")))
        {
            using var input = files.OpenInput(file);
            using var frame = CodecFileReader.Open(input);
            expected[file[segment.SegmentId.Length..]] = frame.Metadata.FormatVersion;
        }

        Assert.True(expected.Count > 8, $"Only {expected.Count} files.");
        Assert.Equal(expected, new SortedDictionary<string, int>(segment.FormatVersions!, StringComparer.Ordinal));
    }

    private static void ChangeStoredFieldsVersion(string path, bool compound, string file = ".fdt", int? version = null)
    {
        string physical = Path.Combine(path, "seg_0" + (compound ? ".cfs" : file));
        byte[] bytes = File.ReadAllBytes(physical);
        int start = 0;
        if (compound)
        {
            // Find the member by its header, which starts with the marker and holds the format identifier.
            start = bytes.AsSpan().IndexOf("leancorpus.stored-fields.data"u8) - CodecFileWriter.FixedHeaderLength;
            while (BitConverter.ToUInt32(bytes, start) != CodecFileWriter.Magic)
                start = start + CodecFileWriter.FixedHeaderLength + 1
                    + bytes.AsSpan(start + CodecFileWriter.FixedHeaderLength + 1).IndexOf("leancorpus.stored-fields.data"u8) - CodecFileWriter.FixedHeaderLength;
        }

        int current = BitConverter.ToInt32(bytes, start + 6);
        BitConverter.GetBytes(version ?? current - 1).CopyTo(bytes, start + 6);
        File.WriteAllBytes(physical, bytes);
    }

    #endregion
}
