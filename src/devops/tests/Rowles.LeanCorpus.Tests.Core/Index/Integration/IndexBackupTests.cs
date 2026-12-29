using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Shared.Concurrency;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexBackupTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public IndexBackupTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "IndexBackup: Manifest Includes Commit And Segment Files")]
    public void IndexBackup_CreateManifest_IncludesCommitAndSegmentFiles()
    {
        var indexPath = CreateIndex("manifest_scope");

        var manifest = IndexBackup.CreateManifest(indexPath);

        Assert.Equal(1, manifest.CommitGeneration);
        Assert.Contains(manifest.Files, file => file.FileName == "segments_1" && file.IsCommitFile);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".seg", StringComparison.Ordinal) && file.IsRequired);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".dic", StringComparison.Ordinal) && file.IsRequired);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".pos", StringComparison.Ordinal) && file.IsRequired);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".fdt", StringComparison.Ordinal) && file.IsRequired);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".fdx", StringComparison.Ordinal) && file.IsRequired);
        Assert.Contains(manifest.Files, file => file.FileName.EndsWith(".stats.json", StringComparison.Ordinal) && file.Role == "segment-stats");
        Assert.Contains(manifest.Files, file => file.FileName == "stats_1.json" && file.Role == "commit-stats");
        Assert.Equal(manifest.Files.Select(file => file.FileName).OrderBy(file => file, StringComparer.Ordinal), manifest.Files.Select(file => file.FileName));
        Assert.All(manifest.Files, file =>
        {
            Assert.True(file.Length > 0);
            Assert.NotEqual(0u, file.Crc32);
        });
        // Nothing of the commit is left out, and nothing else is in it.
        Assert.Equal(
            Directory.GetFiles(indexPath).Select(static path => (Name: Path.GetFileName(path), new FileInfo(path).Length))
                .Where(static file => file.Name != "write.lock").OrderBy(static file => file.Name, StringComparer.Ordinal),
            manifest.Files.Select(static file => (Name: file.FileName, file.Length)));
        Assert.Contains(manifest.Files, static file => file.FileName.EndsWith(".vec", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "IndexBackup: Explicit Commit Generation Selects Old Commit")]
    public void IndexBackup_ExplicitCommitGeneration_SelectsOldCommit()
    {
        var indexPath = CreateIndexWithTwoCommits("explicit_generation");

        var manifest = IndexBackup.CreateManifest(indexPath, new IndexBackupOptions { CommitGeneration = 1 });

        Assert.Equal(1, manifest.CommitGeneration);
        Assert.Equal("segments_1", manifest.CommitFileName);
        Assert.DoesNotContain(manifest.Files, file => file.FileName == "segments_2");
    }

    [Fact(DisplayName = "IndexBackup: Retained Commit Restores Its Own Deletion State")]
    public void IndexBackup_RetainedCommitRestoresItsOwnDeletionState()
    {
        var indexPath = Path.Combine(_fixture.Path, "retained_deletion_state");
        Directory.CreateDirectory(indexPath);
        using (var directory = new MMapDirectory(indexPath))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = new KeepLastNCommitsPolicy(2),
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = 100,
            MergeThreshold = 100
        }))
        {
            writer.AddDocument(CreateDocument("survivor", 1));
            writer.AddDocument(CreateDocument("target", 2));
            writer.Commit();

            writer.DeleteDocuments(new TermQuery("body", "target"));
            writer.Commit();
        }

        var generationOneBackup = Path.Combine(_fixture.Path, "retained_deletion_state_generation_one");
        var generationTwoBackup = Path.Combine(_fixture.Path, "retained_deletion_state_generation_two");
        IndexBackup.Backup(indexPath, generationOneBackup,
            new IndexBackupOptions { CommitGeneration = 1 }, TestContext.Current.CancellationToken);
        IndexBackup.Backup(indexPath, generationTwoBackup,
            new IndexBackupOptions { CommitGeneration = 2 }, TestContext.Current.CancellationToken);

        var generationOneRestore = Path.Combine(_fixture.Path, "retained_deletion_state_restore_one");
        var generationTwoRestore = Path.Combine(_fixture.Path, "retained_deletion_state_restore_two");
        IndexBackup.Restore(generationOneBackup, generationOneRestore, cancellationToken: TestContext.Current.CancellationToken);
        IndexBackup.Restore(generationTwoBackup, generationTwoRestore, cancellationToken: TestContext.Current.CancellationToken);

        using var oldSearcher = new IndexSearcher(new MMapDirectory(generationOneRestore));
        using var newSearcher = new IndexSearcher(new MMapDirectory(generationTwoRestore));
        Assert.Equal(1, oldSearcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, newSearcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "IndexBackup: Snapshot Restores Snapshot Deletion State After Later Delete")]
    public void IndexBackup_SnapshotRestoresSnapshotDeletionStateAfterLaterDelete()
    {
        var indexPath = Path.Combine(_fixture.Path, "snapshot_deletion_state");
        Directory.CreateDirectory(indexPath);
        using var directory = new MMapDirectory(indexPath);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            DeletionPolicy = new KeepLatestCommitPolicy(),
            MergePolicy = NoMergePolicy.Instance,
            MaxBufferedDocs = 100,
            MergeThreshold = 100
        });
        writer.AddDocument(CreateDocument("survivor", 1));
        writer.AddDocument(CreateDocument("target", 2));
        writer.Commit();
        var snapshot = writer.CreateSnapshot();

        try
        {
            writer.DeleteDocuments(new TermQuery("body", "target"));
            writer.Commit();

            var backupPath = Path.Combine(_fixture.Path, "snapshot_deletion_state_backup");
            var restorePath = Path.Combine(_fixture.Path, "snapshot_deletion_state_restore");
            var backup = writer.BackupSnapshot(snapshot, backupPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(snapshot.CommitGeneration, backup.Manifest.CommitGeneration);
            IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken);

            using var restoredSearcher = new IndexSearcher(new MMapDirectory(restorePath));
            Assert.Equal(1, restoredSearcher.Search(new TermQuery("body", "target"), 10, TestContext.Current.CancellationToken).TotalHits);
        }
        finally
        {
            writer.ReleaseSnapshot(snapshot);
        }
    }

    [Fact(DisplayName = "IndexBackup: Restore Recreates Searchable Index")]
    public void IndexBackup_Restore_RecreatesSearchableIndex()
    {
        var indexPath = CreateIndex("restore_round_trip");
        var backupPath = Path.Combine(_fixture.Path, "restore_round_trip_backup");
        var restorePath = Path.Combine(_fixture.Path, "restore_round_trip_target");

        var backup = IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var restore = IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(backup.Manifest.CommitGeneration, restore.Manifest.CommitGeneration);
        Assert.NotNull(restore.ValidationResult);
        Assert.True(restore.ValidationResult.IsHealthy);
        using var directory = new MMapDirectory(restorePath);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Search(new TermQuery("body", "backup"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexBackup_Backup_RejectsAncestorAndDescendantTargets(bool targetContainsSource)
    {
        var rootPath = Path.Combine(_fixture.Path, $"backup_overlap_{targetContainsSource}");
        var indexPath = targetContainsSource ? Path.Combine(rootPath, "index") : rootPath;
        var backupPath = targetContainsSource ? rootPath : Path.Combine(rootPath, "backup");
        Directory.CreateDirectory(rootPath);
        CreateIndexAtPath(indexPath);

        var exception = Assert.Throws<ArgumentException>(() => IndexBackup.Backup(indexPath, backupPath, new IndexBackupOptions { OverwriteBackupDirectory = true }, TestContext.Current.CancellationToken));

        Assert.Contains("must not be", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(indexPath, "segments_1")));
        if (!targetContainsSource)
            Assert.False(Directory.Exists(backupPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexBackup_Restore_RejectsAncestorAndDescendantTargets(bool targetContainsBackup)
    {
        var rootPath = Path.Combine(_fixture.Path, $"restore_overlap_{targetContainsBackup}");
        var indexPath = Path.Combine(rootPath, "index");
        var backupPath = Path.Combine(rootPath, "backup");
        var targetPath = targetContainsBackup ? rootPath : Path.Combine(backupPath, "restore");
        CreateIndexAtPath(indexPath);
        IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);

        var exception = Assert.Throws<ArgumentException>(() => IndexBackup.Restore(backupPath, targetPath, new IndexRestoreOptions { OverwriteTargetDirectory = true }, TestContext.Current.CancellationToken));

        Assert.Contains("must not be", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(backupPath, IndexBackup.ManifestFileName)));
        Assert.True(File.Exists(Path.Combine(indexPath, "segments_1")));
        if (!targetContainsBackup)
            Assert.False(Directory.Exists(targetPath));
    }

    [Fact]
    public void IndexBackup_Backup_ResolvesSymlinkBeforeRelationshipCheck()
    {
        var indexPath = CreateIndex("symlink_overlap_source");
        var linkPath = Path.Combine(_fixture.Path, "symlink_overlap_alias");
        try
        {
            Directory.CreateSymbolicLink(linkPath, indexPath);
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
        {
            return; // Windows only lets administrators and developer machines create links.
        }

        var backupPath = Path.Combine(indexPath, "backup");
        Assert.Throws<ArgumentException>(() => IndexBackup.Backup(linkPath, backupPath, new IndexBackupOptions { OverwriteBackupDirectory = true }, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(Path.Combine(indexPath, "segments_1")));
    }

    [Fact]
    public void IndexBackup_Backup_RejectsParentBackupInsideSource()
    {
        var indexPath = CreateIndex("parent_backup_inside_source");
        var backupPath = Path.Combine(_fixture.Path, "parent_backup_inside_source_output");

        Assert.Throws<ArgumentException>(() => IndexBackup.Backup(indexPath, backupPath, new IndexBackupOptions
            {
                PreviousBackupDirectoryPath = Path.Combine(indexPath, "previous")
            }, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(backupPath));
    }

    [Fact]
    public void IndexBackup_Backup_RejectsTargetInsideParentBackup()
    {
        var indexPath = CreateIndex("target_inside_parent_backup_source");
        var parentBackupPath = Path.Combine(_fixture.Path, "target_inside_parent_backup");
        var backupPath = Path.Combine(parentBackupPath, "target");

        Assert.Throws<ArgumentException>(() => IndexBackup.Backup(indexPath, backupPath, new IndexBackupOptions
            {
                PreviousBackupDirectoryPath = parentBackupPath
            }, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(backupPath));
    }

    [Fact(DisplayName = "IndexBackup: Refused Backup Leaves The Existing Folder Untouched")]
    public void IndexBackup_RefusedBackup_LeavesExistingFolderUntouched()
    {
        var indexPath = CreateIndex("refused_backup_source");
        var backupPath = Path.Combine(_fixture.Path, "refused_backup_output");
        IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(backupPath, "notes"));
        File.WriteAllText(Path.Combine(backupPath, "notes", "keep.txt"), "keep");
        var before = ReadFolder(backupPath);

        Assert.Throws<InvalidOperationException>(() => IndexBackup.Backup(
            indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(before, ReadFolder(backupPath));
        IndexBackup.ValidateBackup(backupPath);
    }

    [Fact(DisplayName = "IndexBackup: Refused Restore Leaves The Existing Index Untouched")]
    public void IndexBackup_RefusedRestore_LeavesExistingIndexUntouched()
    {
        var indexPath = CreateIndex("refused_restore_source");
        var backupPath = Path.Combine(_fixture.Path, "refused_restore_backup");
        IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var targetPath = CreateIndexWithTwoCommits("refused_restore_target");
        var before = ReadFolder(targetPath);

        Assert.ThrowsAny<InvalidOperationException>(() => IndexBackup.Restore(
            backupPath, targetPath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(before, ReadFolder(targetPath));
    }

    private static string[] ReadFolder(string path)
        => [.. Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => $"{Path.GetRelativePath(path, file)} {Convert.ToHexString(File.ReadAllBytes(file))}")];

    [Fact(DisplayName = "IndexBackup: Compound Segment Restores Without Expanded Members")]
    public void IndexBackup_CompoundSegment_RestoresWithoutExpandedMembers()
    {
        var indexPath = Path.Combine(_fixture.Path, "compound_backup_source");
        var backupPath = Path.Combine(_fixture.Path, "compound_backup");
        var restorePath = Path.Combine(_fixture.Path, "compound_backup_restore");
        Directory.CreateDirectory(indexPath);

        using (var directory = new MMapDirectory(indexPath))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { UseCompoundFile = true }))
        {
            writer.AddDocument(CreateDocument("compound backup document", 1));
            writer.Commit();
        }

        var backup = IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(backup.Manifest.Files, file => file.FileName.EndsWith(".cfs", StringComparison.Ordinal) && file.IsRequired);
        Assert.Equal([".cfs", ".json", ".seg", ".stats.json", "segments_1"], backup.Manifest.Files.Select(static file => file.FileName switch
        {
            "segments_1" => file.FileName,
            var name when name.EndsWith(".stats.json", StringComparison.Ordinal) => ".stats.json",
            var name => Path.GetExtension(name)
        }).Order(StringComparer.Ordinal));

        var restored = IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(restored.ValidationResult?.IsHealthy);
        using var restoredDirectory = new MMapDirectory(restorePath);
        using var searcher = new IndexSearcher(restoredDirectory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "compound"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "IndexBackup: Incremental Backup Reuses Unchanged Files")]
    public void IndexBackup_IncrementalBackup_ReusesUnchangedFilesAndRestoresChain()
    {
        var indexPath = CreateIndex("incremental_chain");
        var fullPath = Path.Combine(_fixture.Path, "incremental_chain_full");
        var deltaPath = Path.Combine(_fixture.Path, "incremental_chain_delta");
        var restorePath = Path.Combine(_fixture.Path, "incremental_chain_restore");

        var full = IndexBackup.Backup(indexPath, fullPath, cancellationToken: TestContext.Current.CancellationToken);
        using (var directory = new MMapDirectory(indexPath))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepLastNCommitsPolicy(2) }))
        {
            writer.AddDocument(CreateDocument("third incremental document", 30));
            writer.Commit();
        }

        var delta = IndexBackup.Backup(indexPath, deltaPath, new IndexBackupOptions
        {
            PreviousBackupDirectoryPath = fullPath
        }, TestContext.Current.CancellationToken);

        Assert.Equal(IndexBackupKind.Incremental, delta.Manifest.Kind);
        Assert.Equal(2, delta.Manifest.ChainDepth);
        Assert.NotNull(delta.Manifest.ParentManifestSha256);
        Assert.Equal(64, delta.Manifest.ParentManifestSha256!.Length);
        var reusedFiles = delta.Manifest.Files.Where(static file => !file.PresentInBackup).ToArray();
        var fullFilesByName = full.Manifest.Files.ToDictionary(static file => file.FileName, StringComparer.Ordinal);
        Assert.NotEmpty(reusedFiles);
        Assert.Equal(
            delta.Manifest.Files.Where(file => fullFilesByName.TryGetValue(file.FileName, out var same) && (same.Length, same.Crc32) == (file.Length, file.Crc32)).Select(static file => file.FileName),
            reusedFiles.Select(static file => file.FileName));
        Assert.All(full.Manifest.Files.Where(static file => file.FileName.EndsWith(".dic", StringComparison.Ordinal)),
            file => Assert.Contains(reusedFiles, reused => reused.FileName == file.FileName));
        foreach (var reused in reusedFiles)
        {
            Assert.True(fullFilesByName.TryGetValue(reused.FileName, out var previous));
            Assert.Equal(previous!.Length, reused.Length);
            Assert.Equal(previous.Crc32, reused.Crc32);
        }
        Assert.Equal(
            delta.Manifest.Files.Where(static file => file.PresentInBackup).Select(static file => file.FileName).Order(StringComparer.Ordinal),
            delta.CopiedFiles.Order(StringComparer.Ordinal));
        Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(deltaPath));
        Assert.Equal(delta.Manifest.CommitGeneration, IndexBackup.ValidateBackup([fullPath, deltaPath]).CommitGeneration);
        Assert.Throws<InvalidDataException>(() => IndexBackup.Restore(deltaPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));

        var restored = IndexBackup.Restore([fullPath, deltaPath], restorePath, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(restored.ValidationResult?.IsHealthy);
        using var restoredDirectory = new MMapDirectory(restorePath);
        using var searcher = new IndexSearcher(restoredDirectory);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "incremental"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "IndexBackup: Validate Backup Rejects Checksum Mismatch")]
    public void IndexBackup_ValidateBackup_RejectsChecksumMismatch()
    {
        var indexPath = CreateIndex("checksum_mismatch");
        var backupPath = Path.Combine(_fixture.Path, "checksum_mismatch_backup");
        var backup = IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var fileToCorrupt = backup.Manifest.Files.First(file => !file.IsCommitFile);

        // The size stays as it was, so only the checksum can tell.
        string path = Path.Combine(backupPath, fileToCorrupt.FileName);
        byte[] bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);

        var error = Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(backupPath));
        Assert.Contains(fileToCorrupt.FileName, error.Message, StringComparison.Ordinal);
        Assert.Contains("has CRC-32", error.Message, StringComparison.Ordinal);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Equal(1, IndexBackup.ValidateBackup(backupPath).CommitGeneration);
    }

    [Fact(DisplayName = "IndexBackup: Restore Verifies Streaming Checksum Before Commit Publication")]
    public void IndexBackup_Restore_VerifiesStreamingChecksumBeforeCommitPublication()
    {
        var indexPath = CreateIndex("restore_streaming_checksum");
        var backupPath = Path.Combine(_fixture.Path, "restore_streaming_checksum_backup");
        var restorePath = Path.Combine(_fixture.Path, "restore_streaming_checksum_target");
        var backup = IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var fileToCorrupt = backup.Manifest.Files.First(file => !file.IsCommitFile && file.Length > 0);
        var corruptPath = Path.Combine(backupPath, fileToCorrupt.FileName);

        using (var stream = File.Open(corruptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int original = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(original ^ 0xff));
        }

        Assert.Throws<InvalidDataException>(() => IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(Directory.Exists(restorePath)
            ? Directory.GetFiles(restorePath, "segments_*")
            : []);
    }

    /// <summary>
    /// A backup can hold a damaged index and still match its own checksums, for example when an earlier version
    /// copied an index that was already damaged.
    /// </summary>
    [Theory(DisplayName = "IndexBackup: A backup of a damaged index does not replace a working one")]
    [InlineData("no files", false)]
    [InlineData("no commit", false)]
    [InlineData("no commit", true)]
    [InlineData("missing segment file", false)]
    [InlineData("missing segment file", true)]
    [InlineData("damaged commit", false)]
    [InlineData("damaged commit", true)]
    [InlineData("damaged segment file", false)]
    [InlineData("damaged segment file", true)]
    public void IndexBackup_RestoreOfDamagedIndex_KeepsTheWorkingTarget(string damage, bool chain)
    {
        string name = $"damaged_{damage.Replace(' ', '_')}_{chain}";
        string backupPath = Path.Combine(_fixture.Path, name + "_backup");
        var backup = IndexBackup.Backup(CreateIndex(name), backupPath, cancellationToken: TestContext.Current.CancellationToken);
        string targetPath = CreateIndexWithTwoCommits(name + "_target");
        var before = Directory.GetFiles(targetPath).ToDictionary(static file => file, File.ReadAllBytes);

        string manifestPath = Path.Combine(backupPath, IndexBackup.ManifestFileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        var files = manifest["Files"]!.AsArray();
        var segmentFile = files.First(static file => ((string)file!["FileName"]!).EndsWith(".dic", StringComparison.Ordinal))!;
        var commitFile = files.First(static file => (bool)file!["IsCommitFile"]!)!;
        switch (damage)
        {
            case "no files": files.Clear(); break;
            case "no commit": files.Remove(commitFile); break;
            case "missing segment file": files.Remove(segmentFile); break;
            case "damaged commit": Damage(commitFile); break;
            default: Damage(segmentFile); break;
        }
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var options = new IndexRestoreOptions { OverwriteTargetDirectory = true };
        var error = Record.Exception(() => chain
            ? IndexBackup.Restore([backupPath], targetPath, options, TestContext.Current.CancellationToken)
            : IndexBackup.Restore(backupPath, targetPath, options, TestContext.Current.CancellationToken));

        Assert.True(Directory.GetFiles(targetPath).Order().SequenceEqual(before.Keys.Order()), $"The working index was replaced by [{string.Join(' ', Directory.GetFiles(targetPath).Select(Path.GetFileName))}]");
        Assert.All(before, static file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
        Assert.IsType<InvalidDataException>(error);
        Assert.Equal(damage is not ("no files" or "no commit"), error.Data[nameof(IndexCheckResult)] is IndexCheckResult { IsHealthy: false });
        Assert.Empty(Directory.GetDirectories(_fixture.Path, name + "_target.*.tmp"));
        using var directory = new MMapDirectory(targetPath);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(2, searcher.Search(new TermQuery("body", "generation"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, backup.Manifest.CommitGeneration);

        void Damage(System.Text.Json.Nodes.JsonNode entry)
        {
            string path = Path.Combine(backupPath, (string)entry["FileName"]!);
            byte[] bytes = File.ReadAllBytes(path);
            bytes[bytes.Length / 2] ^= 0x10;
            File.WriteAllBytes(path, bytes);
            entry["Crc32"] = Crc32.Compute(bytes);
        }
    }

    [Theory(DisplayName = "IndexBackup: Restore Rejects Unsafe Manifest File Name")]
    [InlineData("../")]
    [InlineData("..\\")]
    [InlineData("/")]
    [InlineData("nested/")]
    public void IndexBackup_Restore_RejectsUnsafeManifestFileName(string prefix)
    {
        string name = "unsafe_manifest_" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(prefix));
        var indexPath = CreateIndex(name);
        var backupPath = Path.Combine(_fixture.Path, name + "_backup");
        var restorePath = Path.Combine(_fixture.Path, name + "_restore");
        var backup = IndexBackup.Backup(indexPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var manifestPath = Path.Combine(backupPath, IndexBackup.ManifestFileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["Files"]![0]!["FileName"] = prefix + backup.Manifest.Files[0].FileName;
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Matches("is rooted|is not a simple file name|is unsafe", error.Message);
        Assert.False(Directory.Exists(restorePath));
    }

    [Fact(DisplayName = "IndexBackup: A merge that removes files during the copy makes the backup start again")]
    public async Task IndexBackup_MergeDuringCopy_BacksUpTheNewCommit()
    {
        var indexPath = RepositoryTemporaryStorage.NewPath("chaos", "merge_during_copy_");
        var backupPath = Path.Combine(_fixture.Path, "merge_during_copy_backup");
        var restorePath = Path.Combine(_fixture.Path, "merge_during_copy_restore");
        Directory.CreateDirectory(indexPath);
        using var directory = new MMapDirectory(indexPath);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false });
        for (int i = 0; i < 4; i++)
        {
            await writer.AddDocumentAsync(CreateDocument("before", i), TestContext.Current.CancellationToken);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
        }

        // The backup reads each file to check it, then opens it again to copy it. Pause at that second open.
        string merged = writer.CommittedSegments[^1].SegmentId + ".fdt";
        using (var plan = new StorageFaultPlan(indexPath, new StorageRule(FileOperation.Open, StorageEffect.Block, merged, Occurrence: 2)))
        {
            await using var schedule = new DeterministicSchedule<FileOperation>(plan, TimeSpan.FromSeconds(30));
            plan.Schedule = schedule;
            schedule.Pause(new(FileOperation.Open));
            var backup = Task.Run(() => IndexBackup.Backup(indexPath, backupPath, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
            schedule.Track(backup);
            await schedule.WaitAsync(new(FileOperation.Open), TestContext.Current.CancellationToken);

            await writer.AddDocumentAsync(CreateDocument("during", 4), TestContext.Current.CancellationToken);
            writer.ForceMerge(1);
            Assert.False(File.Exists(Path.Combine(indexPath, merged)));
            schedule.Resume(new(FileOperation.Open));

            var manifest = (await backup).Manifest;
            Assert.Equal(writer.CurrentCommitGeneration, manifest.CommitGeneration);
            Assert.Equal(
                manifest.Files.Select(static file => file.FileName).Append(IndexBackup.ManifestFileName).Order(StringComparer.Ordinal),
                Directory.GetFiles(backupPath).Select(static file => Path.GetFileName(file)).Order(StringComparer.Ordinal));
        }

        IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken);
        AssertBodies(restorePath, before: 4, during: 1);
    }

    [Fact(DisplayName = "IndexWriter: A snapshot can be backed up while other segments are being merged")]
    public async Task IndexWriter_BackupSnapshot_WhileOtherSegmentsAreMerged()
    {
        var indexPath = RepositoryTemporaryStorage.NewPath("chaos", "snapshot_during_merge_");
        var duringPath = Path.Combine(_fixture.Path, "snapshot_during_merge_backup");
        var afterPath = Path.Combine(_fixture.Path, "snapshot_after_merge_backup");
        Directory.CreateDirectory(indexPath);
        using var directory = new MMapDirectory(indexPath);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false });
        for (int i = 0; i < 4; i++)
        {
            await writer.AddDocumentAsync(CreateDocument("before", i), TestContext.Current.CancellationToken);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
        }

        var snapshot = writer.CreateSnapshot();
        for (int i = 4; i < 6; i++)
        {
            await writer.AddDocumentAsync(CreateDocument("during", i), TestContext.Current.CancellationToken);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
        }

        // The merge leaves segments 0 to 3, which the snapshot holds, and joins 4 and 5 into 6. Pause it there.
        using (var plan = new StorageFaultPlan(indexPath, new StorageRule(FileOperation.Move, StorageEffect.Block, "seg_6.seg")))
        {
            await using var schedule = new DeterministicSchedule<FileOperation>(plan, TimeSpan.FromSeconds(30));
            plan.Schedule = schedule;
            schedule.Pause(new(FileOperation.Move));
            var merge = Task.Run(() => writer.ForceMerge(1), TestContext.Current.CancellationToken);
            schedule.Track(merge);
            await schedule.WaitAsync(new(FileOperation.Move), TestContext.Current.CancellationToken);
            writer.BackupSnapshot(snapshot, duringPath, cancellationToken: TestContext.Current.CancellationToken);
            schedule.Resume(new(FileOperation.Move));
            await merge;
        }

        Assert.Equal(["seg_0", "seg_1", "seg_2", "seg_3", "seg_6"], writer.CommittedSegments.Select(static segment => segment.SegmentId).Order(StringComparer.Ordinal));
        writer.BackupSnapshot(snapshot, afterPath, cancellationToken: TestContext.Current.CancellationToken);
        writer.ReleaseSnapshot(snapshot);

        foreach (string backupPath in new[] { duringPath, afterPath })
        {
            string restorePath = backupPath + "_restore";
            IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken);
            AssertBodies(restorePath, before: 4, during: 0);
        }

        AssertBodies(indexPath, before: 4, during: 2);
    }

    private static void AssertBodies(string path, int before, int during)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        Assert.Equal(before, searcher.Search(new TermQuery("body", "before"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(during, searcher.Search(new TermQuery("body", "during"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "IndexWriter: Backup Snapshot Uses Snapshot Commit")]
    public void IndexWriter_BackupSnapshot_UsesSnapshotCommit()
    {
        var indexPath = CreateIndexWithTwoCommits("snapshot_backup", out var snapshot, out var writer);
        var backupPath = Path.Combine(_fixture.Path, "snapshot_backup_output");

        try
        {
            var result = writer.BackupSnapshot(snapshot, backupPath, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(snapshot.CommitGeneration, result.Manifest.CommitGeneration);
            Assert.Equal("segments_1", result.Manifest.CommitFileName);
            Assert.DoesNotContain(result.Manifest.Files, file => file.FileName == "segments_2");
        }
        finally
        {
            writer.ReleaseSnapshot(snapshot);
            writer.Dispose();
        }
    }

    [Theory(DisplayName = "IndexWriter: A snapshot with an unpublished delete cannot be backed up")]
    [InlineData(false)]
    [InlineData(true)]
    public void BackupSnapshot_RefusesAnUnpublishedDelete(bool deletedBefore)
    {
        string path = Path.Combine(_fixture.Path, "snapshot_pending_delete_" + deletedBefore);
        Directory.CreateDirectory(path);
        string backupPath = path + "_backup";
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        writer.AddDocument(CreateDocument("first", 1));
        writer.AddDocument(CreateDocument("second", 2));
        writer.AddDocument(CreateDocument("third", 3));
        if (deletedBefore)
            writer.DeleteDocuments(new TermQuery("body", "third"));
        writer.Commit();

        // The segments are the same as in the commit; only the deleted documents differ.
        writer.DeleteDocuments(new TermQuery("body", "first"));
        var snapshot = writer.CreateSnapshot();
        Assert.Throws<InvalidOperationException>(() => writer.CreateBackupManifest(snapshot));
        Assert.Throws<InvalidOperationException>(() => writer.BackupSnapshot(snapshot, backupPath, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(backupPath));
        writer.ReleaseSnapshot(snapshot);

        writer.Commit();
        var published = writer.CreateSnapshot();
        Assert.Equal(2, writer.CreateBackupManifest(published).CommitGeneration);
        writer.BackupSnapshot(published, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        writer.ReleaseSnapshot(published);
        using var backup = new MMapDirectory(backupPath);
        using var searcher = new IndexSearcher(backup);
        Assert.Equal((0, 1), (searcher.Count(new TermQuery("body", "first")), searcher.Count(new TermQuery("body", "second"))));
    }

    [Fact(DisplayName = "IndexWriter: Backup Snapshot Follows Its Options")]
    public void BackupSnapshot_FollowsItsOptions()
    {
        CreateIndexWithTwoCommits("snapshot_backup_options", out var snapshot, out var writer);
        string backupPath = Path.Combine(_fixture.Path, "snapshot_backup_options_output");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var withStats = writer.BackupSnapshot(snapshot, backupPath, cancellationToken: token);
            Assert.Contains(withStats.Manifest.Files, static file => file.FileName == "stats_1.json");

            // The folder has a backup already.
            Assert.Throws<InvalidOperationException>(() => writer.BackupSnapshot(snapshot, backupPath, cancellationToken: token));
            var withoutStats = writer.BackupSnapshot(snapshot, backupPath,
                new IndexBackupOptions { OverwriteBackupDirectory = true, IncludeCommitStats = false }, token);
            Assert.DoesNotContain(withoutStats.Manifest.Files, static file => file.FileName == "stats_1.json");
            Assert.Equal("segments_1", withoutStats.Manifest.CommitFileName);
        }
        finally
        {
            writer.ReleaseSnapshot(snapshot);
            writer.Dispose();
        }
    }

    [Theory(DisplayName = "Restore refuses to replace an index that a writer has open")]
    [InlineData(false)]
    [InlineData(true)]
    public void Restore_WhileAWriterIsOpen_IsRefused(bool chain)
    {
        var token = TestContext.Current.CancellationToken;
        var backup = Path.Combine(_fixture.Path, "open-writer-backup-" + chain);
        IndexBackup.Backup(CreateIndex("open-writer-source-" + chain), backup, token);
        var target = CreateIndexWithTwoCommits("open-writer-target-" + chain);
        var options = new IndexRestoreOptions { OverwriteTargetDirectory = true };
        IndexRestoreResult Restore() => chain
            ? IndexBackup.Restore([backup], target, options, token)
            : IndexBackup.Restore(backup, target, options, token);

        using (var directory = new MMapDirectory(target))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            var refusal = Assert.ThrowsAny<IOException>(Restore);
            Assert.Contains(target, refusal.Message, StringComparison.Ordinal);

            // The writer still owns the index: a second one is refused, and its next commit is what a searcher sees.
            using var second = new MMapDirectory(target);
            Assert.ThrowsAny<IOException>(() => new IndexWriter(second, new IndexWriterConfig()));
            writer.AddDocument(CreateDocument("third generation", 3));
            writer.Commit();
            using var searcher = new IndexSearcher(directory);
            Assert.Equal(3, searcher.Count(new MatchAllDocsQuery()));
        }

        Assert.Empty(Directory.GetDirectories(_fixture.Path, Path.GetFileName(target) + ".re*.tmp"));
        Restore();
        Assert.False(File.Exists(Path.Combine(target, "write.lock")));
        using var restored = new MMapDirectory(target);
        using (var writer = new IndexWriter(restored, new IndexWriterConfig()))
            writer.Commit();
        using var restoredSearcher = new IndexSearcher(restored);
        Assert.Equal(2, restoredSearcher.Count(new MatchAllDocsQuery()));
    }

    private string CreateIndex(string name)
        => CreateIndexAtPath(Path.Combine(_fixture.Path, name));

    private static string CreateIndexAtPath(string path)
    {
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepLastNCommitsPolicy(2) });
        writer.AddDocument(CreateDocument("first backup document", 10));
        writer.AddDocument(CreateDocument("second backup document", 20));
        writer.Commit();
        return path;
    }

    private string CreateIndexWithTwoCommits(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepLastNCommitsPolicy(2) });
        writer.AddDocument(CreateDocument("first generation", 1));
        writer.Commit();
        writer.AddDocument(CreateDocument("second generation", 2));
        writer.Commit();
        return path;
    }

    private string CreateIndexWithTwoCommits(string name, out IndexSnapshot snapshot, out IndexWriter writer)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        writer = new IndexWriter(directory, new IndexWriterConfig { DeletionPolicy = new KeepLatestCommitPolicy() });
        writer.AddDocument(CreateDocument("first snapshot generation", 1));
        writer.Commit();
        snapshot = writer.CreateSnapshot();
        writer.AddDocument(CreateDocument("second snapshot generation", 2));
        writer.Commit();
        return path;
    }

    private static LeanDocument CreateDocument(string body, double number)
    {
        var document = new LeanDocument();
        document.Add(new TextField("body", body));
        document.Add(new StringField("category", "backup", stored: true));
        document.Add(new NumericField("number", number, stored: true));
        document.Add(new VectorField("embedding", new ReadOnlyMemory<float>([1f, 0f, 0f, 0f])));
        return document;
    }
}
