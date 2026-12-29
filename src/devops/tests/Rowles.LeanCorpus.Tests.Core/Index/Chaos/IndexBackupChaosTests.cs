using Rowles.LeanCorpus.Tests.Core.Fixtures;
using System.Text.Json;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class IndexBackupChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public IndexBackupChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Fact]
    public void InterruptedBackup_PartialDirectoryWithoutOverwrite_Throws()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "backup_partial_reject");
        var backupPath = CreatePath("backup_partial_reject_target");
        var manifest = IndexBackup.CreateManifest(sourceDirectory.DirectoryPath);
        CopyOnlyFirstDataFile(sourceDirectory.DirectoryPath, backupPath, manifest);

        string[] before = Contents(backupPath);
        var exception = Assert.Throws<InvalidOperationException>(
            () => IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Backup directory", exception.Message, StringComparison.Ordinal);
        Assert.Contains("is not empty", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Contents(backupPath));
    }

    [Fact]
    public void InterruptedBackup_PartialDirectoryWithOverwrite_RewritesBackup()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "backup_partial_overwrite");
        var backupPath = CreatePath("backup_partial_overwrite_target");
        var manifest = IndexBackup.CreateManifest(sourceDirectory.DirectoryPath);
        CopyOnlyFirstDataFile(sourceDirectory.DirectoryPath, backupPath, manifest);
        Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(backupPath));

        var result = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, new IndexBackupOptions { OverwriteBackupDirectory = true }, TestContext.Current.CancellationToken);

        // The index has one segment and one commit, so a complete backup holds every index file there is.
        string[] sourceFiles = [.. Directory.GetFiles(sourceDirectory.DirectoryPath)
            .Select(static path => Path.GetFileName(path))
            .Where(static name => name != "write.lock")
            .Order(StringComparer.Ordinal)];
        Assert.Contains(sourceFiles, static name => name.EndsWith(".dic", StringComparison.Ordinal));
        Assert.Equal(sourceFiles, result.CopiedFiles.Order(StringComparer.Ordinal));
        Assert.Equal(sourceFiles, IndexBackup.ValidateBackup(backupPath).Files.Select(static file => file.FileName).Order(StringComparer.Ordinal));
        Assert.All(sourceFiles, name => Assert.Equal(
            File.ReadAllBytes(Path.Combine(sourceDirectory.DirectoryPath, name)),
            File.ReadAllBytes(Path.Combine(backupPath, name))));
    }

    [Fact]
    public void InterruptedRestore_PartialTargetWithoutOverwrite_Throws()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "restore_partial_reject");
        var backupPath = CreatePath("restore_partial_reject_backup");
        var restorePath = CreatePath("restore_partial_reject_target");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        CopyFirstDataFile(backupPath, restorePath, backup.Manifest);

        string[] before = Contents(restorePath);
        var exception = Assert.Throws<InvalidOperationException>(
            () => IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Restore target directory", exception.Message, StringComparison.Ordinal);
        Assert.Contains("is not empty", exception.Message, StringComparison.Ordinal);
        Assert.Equal(before, Contents(restorePath));
    }

    [Fact]
    public void InterruptedRestore_PartialTargetWithOverwrite_RewritesAndSearches()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "restore_partial_overwrite");
        var backupPath = CreatePath("restore_partial_overwrite_backup");
        var restorePath = CreatePath("restore_partial_overwrite_target");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        CopyFirstDataFile(backupPath, restorePath, backup.Manifest);

        var result = IndexBackup.Restore(backupPath, restorePath, new IndexRestoreOptions { OverwriteTargetDirectory = true }, TestContext.Current.CancellationToken);

        Assert.NotNull(result.ValidationResult);
        Assert.True(result.ValidationResult.IsHealthy);
        AssertSearchable(restorePath);
        Assert.Equal(
            Contents(backupPath).Where(static file => !file.StartsWith(IndexBackup.ManifestFileName, StringComparison.Ordinal)),
            Contents(restorePath));
        Assert.Equal(IndexDescription.OfOneSegment(sourceDirectory), IndexDescription.OfOneSegment(new MMapDirectory(restorePath)));
    }

    [Fact]
    public void ManifestWithNoDataFiles_ValidateBackupAndRestore_ThrowMissingFile()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "backup_manifest_only");
        var backupPath = CreatePath("backup_manifest_only_source");
        var restorePath = CreatePath("backup_manifest_only_restore");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var firstFileName = backup.Manifest.Files[0].FileName;
        foreach (var entry in backup.Manifest.Files)
            File.Delete(Path.Combine(backupPath, entry.FileName));

        var validateException = Assert.Throws<InvalidDataException>(
            () => IndexBackup.ValidateBackup(backupPath));
        var restoreException = Assert.Throws<InvalidDataException>(
            () => IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(firstFileName, validateException.Message, StringComparison.Ordinal);
        Assert.Contains("missing", validateException.Message, StringComparison.Ordinal);
        Assert.Contains(firstFileName, restoreException.Message, StringComparison.Ordinal);
        Assert.Contains("missing", restoreException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TruncatedFile_ValidateBackup_FailsLengthBeforeCrc()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "backup_truncated_file");
        var backupPath = CreatePath("backup_truncated_file_source");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var entry = FirstDataFile(backup.Manifest);
        TruncateFile(Path.Combine(backupPath, entry.FileName), entry.Length - 1);

        var exception = Assert.Throws<InvalidDataException>(
            () => IndexBackup.ValidateBackup(backupPath));

        Assert.Contains(entry.FileName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("length", exception.Message, StringComparison.Ordinal);
        Assert.Contains("expected", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CRC-32", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_InvalidBackupWithOverwrite_DoesNotClearTarget()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "restore_invalid_preserve");
        var backupPath = CreatePath("restore_invalid_preserve_backup");
        var restorePath = CreatePath("restore_invalid_preserve_target");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var entry = FirstDataFile(backup.Manifest);
        TruncateFile(Path.Combine(backupPath, entry.FileName), entry.Length - 1);
        Directory.CreateDirectory(restorePath);
        var sentinelPath = Path.Combine(restorePath, "sentinel.txt");
        File.WriteAllText(sentinelPath, "keep");

        Assert.Throws<InvalidDataException>(
            () => IndexBackup.Restore(backupPath, restorePath, new IndexRestoreOptions { OverwriteTargetDirectory = true }, TestContext.Current.CancellationToken));

        Assert.True(File.Exists(sentinelPath));
        Assert.Equal("keep", File.ReadAllText(sentinelPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedRollbackIdentifiesBothPathsAndPreservesPreviousIndex(bool failMove)
    {
        string parent = Directory.CreateDirectory(CreatePath(Guid.NewGuid().ToString("N"))).FullName;
        string target = Directory.CreateDirectory(Path.Combine(parent, "target")).FullName;
        ChaosIndexes.Create(target, ChaosIndexes.Config(), "previous");
        using var source = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "rollback");
        string backup = CreatePath(Guid.NewGuid().ToString("N"));
        var token = TestContext.Current.CancellationToken;
        IndexBackup.Backup(source.DirectoryPath, backup, cancellationToken: token);

        using var plan = new StorageFaultPlan(parent,
            new StorageRule(FileOperation.MoveDirectory, StorageEffect.Fail, "", 2),
            failMove ? new StorageRule(FileOperation.MoveDirectory, StorageEffect.Fail, "", 3)
                : new StorageRule(FileOperation.SyncDirectory, StorageEffect.Fail, Path.GetFileName(parent)));
        var error = Assert.Throws<IOException>(() => IndexBackup.Restore(backup, target,
            new IndexRestoreOptions { OverwriteTargetDirectory = true }, token));
        var failures = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal(2, failures.InnerExceptions.Count);
        Assert.Contains(target, error.Message, StringComparison.Ordinal);
        Assert.Contains("target.retired.", error.Message, StringComparison.Ordinal);
        string previous = failMove ? Assert.Single(Directory.EnumerateDirectories(parent, "target.retired.*")) : target;
        Assert.Equal(1, ChaosIndexes.Hits(previous, "previous"));
        // After a failed move the previous index is only where the message says it is.
        if (failMove)
            Assert.Contains(previous, error.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, int> PublicationFaults => new()
    {
        { nameof(FileOperation.MoveDirectory), 1 },
        { nameof(FileOperation.MoveDirectory), 2 },
        { nameof(FileOperation.DeleteDirectory), 1 },
        { nameof(FileOperation.SyncDirectory), 2 },
    };

    /// <summary>
    /// An overwriting restore over a valid index fails at each directory operation of its
    /// publication. The target must hold either the previous index or the restored one, never neither.
    /// </summary>
    [Theory]
    [MemberData(nameof(PublicationFaults))]
    public void Restore_PublicationFaultKeepsThePreviousOrRestoredIndex(string operation, int occurrence)
    {
        string parent = CreatePath("restore_publication_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(parent);
        string target = Path.Combine(parent, "restored");
        string source = CreatePath("restore_publication_source_" + Guid.NewGuid().ToString("N"));
        string backupPath = CreatePath("restore_publication_backup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(source);
        ChaosIndexes.Create(target, ChaosIndexes.Config(), "previous");
        ChaosIndexes.Create(source, ChaosIndexes.Config(), "restored");
        IndexBackup.Backup(source, backupPath, cancellationToken: TestContext.Current.CancellationToken);

        var rule = new StorageRule(Enum.Parse<FileOperation>(operation), StorageEffect.Fail, "", occurrence);
        Exception? failure = null;
        using (var plan = new StorageFaultPlan(parent, rule))
        {
            new ChaosEvidence().Plan(plan).Run(() =>
            {
                try
                {
                    IndexBackup.Restore(backupPath, target, new IndexRestoreOptions { OverwriteTargetDirectory = true },
                        TestContext.Current.CancellationToken);
                }
                catch (IOException error) { failure = error; }
                Assert.True(plan.HitCount(0) >= occurrence, "The restore never reached the operation that should fail.");
            });
        }

        string outcome = $"{operation} #{occurrence}: {failure?.Message ?? "restored"}; entries [" +
            string.Join(", ", Directory.EnumerateFileSystemEntries(parent).Select(Path.GetFileName)) + "]";
        Assert.True(Directory.Exists(target), outcome);
        Assert.Equal(failure is null ? 0 : 1, ChaosIndexes.Hits(target, "previous"));
        Assert.Equal(failure is null ? 1 : 0, ChaosIndexes.Hits(target, "restored"));
        // The staging copy never survives; a retired copy may only remain when its own clean-up failed.
        Assert.DoesNotContain(Directory.EnumerateDirectories(parent), path => path.Contains(".restore.", StringComparison.Ordinal));
    }

    [Fact]
    public void Restore_ChecksumMismatch_DoesNotCreateTarget()
    {
        using var sourceDirectory = ChaosIndexFactory.CreateSimpleIndex(_fixture.Path, "restore_checksum_mismatch");
        var backupPath = CreatePath("restore_checksum_mismatch_backup");
        var restorePath = CreatePath("restore_checksum_mismatch_target");
        var backup = IndexBackup.Backup(sourceDirectory.DirectoryPath, backupPath, cancellationToken: TestContext.Current.CancellationToken);
        var entry = FirstDataFile(backup.Manifest);
        FlipByte(Path.Combine(backupPath, entry.FileName));

        var exception = Assert.Throws<InvalidDataException>(
            () => IndexBackup.Restore(backupPath, restorePath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(entry.FileName, exception.Message, StringComparison.Ordinal);
        Assert.Contains("CRC-32", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(restorePath));
    }

    private static string[] Contents(string path)
        => [.. Directory.GetFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => $"{Path.GetRelativePath(path, file)} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))}")];

    private string CreatePath(string name)
        => Path.Combine(_fixture.Path, $"{name}_{Guid.NewGuid():N}");

    private static IndexBackupFileEntry FirstDataFile(IndexBackupManifest manifest)
        => manifest.Files
            .Where(static entry => !entry.IsCommitFile)
            .OrderBy(static entry => entry.FileName, StringComparer.Ordinal)
            .First();

    private static void CopyOnlyFirstDataFile(string sourceDirectory, string targetDirectory, IndexBackupManifest manifest)
    {
        Directory.CreateDirectory(targetDirectory);
        CopyFirstDataFile(sourceDirectory, targetDirectory, manifest);
        var manifestJson = JsonSerializer.Serialize(manifest, LeanCorpusJsonContext.Default.IndexBackupManifest);
        File.WriteAllText(Path.Combine(targetDirectory, IndexBackup.ManifestFileName), manifestJson);
    }

    private static void CopyFirstDataFile(string sourceDirectory, string targetDirectory, IndexBackupManifest manifest)
    {
        Directory.CreateDirectory(targetDirectory);
        var entry = FirstDataFile(manifest);
        File.Copy(Path.Combine(sourceDirectory, entry.FileName), Path.Combine(targetDirectory, entry.FileName));
    }

    private static void AssertSearchable(string indexPath)
    {
        using var directory = new MMapDirectory(indexPath);
        using var searcher = new IndexSearcher(directory);

        var results = searcher.Search(new TermQuery("body", "hello"), 10);

        Assert.True(results.TotalHits > 0);
    }

    private static void TruncateFile(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.SetLength(Math.Max(0, length));
    }

    private static void FlipByte(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var value = stream.ReadByte();
        Assert.NotEqual(-1, value);
        stream.Position = 0;
        stream.WriteByte((byte)(value ^ 0x5A));
    }
}
