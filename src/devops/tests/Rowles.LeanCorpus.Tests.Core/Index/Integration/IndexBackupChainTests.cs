using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using static Rowles.LeanCorpus.Tests.Core.Index.NumberedDocuments;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>What a backup and a chain of backups refuse, and what a backup says and does about each file.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class IndexBackupChainTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("chaos", "backup_chain_");

    public IndexBackupChainTests() => Directory.CreateDirectory(_root);

    [Fact(DisplayName = "Backup chain: Links that do not follow each other are refused")]
    public void Chain_WithAWrongLink_IsRefused()
    {
        string index = CreateIndex();
        string full = Backup(index, "full");
        string second = AddAndBackup(index, 10, "second", full);
        string third = AddAndBackup(index, 11, "third", second);
        Assert.Equal(4, IndexBackup.ValidateBackup([full, second, third]).CommitGeneration);

        Refused("must be a self-contained full backup", second, third);
        Refused("does not match its immediate parent", full, third);
        Refused("does not match its immediate parent", full, second, second + "-copy");
        Refused("does not match its immediate parent", full, Backup(index, "another-full"));

        void Refused(string message, params string[] chain)
        {
            if (chain[^1] == second + "-copy")
                CopyFolder(second, chain[^1]);
            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(chain)).Message, StringComparison.Ordinal);
            string target = Path.Combine(_root, "refused");
            Assert.Contains(message, Assert.Throws<InvalidDataException>(
                () => IndexBackup.Restore(chain, target, cancellationToken: TestContext.Current.CancellationToken)).Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(target));
        }
    }

    [Fact(DisplayName = "Backup chain: The same folder twice, or one inside another, is refused")]
    public void Chain_WithOverlappingFolders_IsRefused()
    {
        string index = CreateIndex();
        string full = Backup(index, "full");
        string inside = Path.Combine(full, "inside");
        CopyFolder(full, inside);

        Assert.Throws<ArgumentException>(() => IndexBackup.ValidateBackup([full, full]));
        Assert.Throws<ArgumentException>(() => IndexBackup.ValidateBackup([full, inside]));
    }

    [Theory(DisplayName = "Backup chain: A changed byte in any of the backups is found")]
    [InlineData(0)]
    [InlineData(1)]
    public void Chain_WithAChangedByte_IsRefused(int damaged)
    {
        string index = CreateIndex();
        string full = Backup(index, "full");
        string[] chain = [full, AddAndBackup(index, 10, "second", full)];
        string file = Directory.GetFiles(chain[damaged], "*.dic").Order(StringComparer.Ordinal).First();
        ChangeLastByte(file);

        string message = Assert.Throws<InvalidDataException>(() => IndexBackup.ValidateBackup(chain)).Message;

        Assert.Contains(Path.GetFileName(file), message, StringComparison.Ordinal);
        Assert.Contains("CRC-32", message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Backup: The manifest of a snapshot describes the snapshot's commit")]
    public void CreateBackupManifest_DescribesTheCommitOfTheSnapshot()
    {
        using var directory = new MMapDirectory(NewFolder("index"));
        using var writer = new IndexWriter(directory, Config());
        writer.AddDocument(NewDocument(0));
        writer.Commit();
        var snapshot = writer.CreateSnapshot();
        writer.AddDocument(NewDocument(1));
        writer.Commit();

        var manifest = writer.CreateBackupManifest(snapshot);

        Assert.Equal((1, "segments_1"), (manifest.CommitGeneration, manifest.CommitFileName));
        writer.ReleaseSnapshot(snapshot);
    }

    [Fact(DisplayName = "Backup: The file of deleted documents is one that the backup needs")]
    public void Manifest_MarksTheDeletionFileAsRequired()
    {
        string index = CreateIndex(delete: 1);
        string deletions = Path.GetFileName(Directory.GetFiles(index, "*.del").Single());

        var entry = Assert.Single(IndexBackup.CreateManifest(index).Files, file => file.FileName == deletions);

        Assert.True(entry.IsRequired);
    }

    [Fact(DisplayName = "Backup: Damaged deletions and exchanged segments cannot be listed or copied")]
    public void Backup_OfADamagedSegment_IsRefused()
    {
        string damaged = CreateIndex(delete: 1);
        string deletions = Directory.GetFiles(damaged, "*.del").Single();
        File.WriteAllBytes(deletions, File.ReadAllBytes(deletions)[..^1]);
        AssertRefused(damaged, Path.GetFileName(deletions));

        string exchanged = CreateIndex();
        string[] segments = [.. Directory.GetFiles(exchanged, "*.seg").Order(StringComparer.Ordinal)];
        File.Copy(segments[0], segments[1], overwrite: true);
        AssertRefused(exchanged, "records segment ID");

        void AssertRefused(string index, string message)
        {
            string target = Path.Combine(_root, "not-made");
            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => IndexBackup.CreateManifest(index)).Message, StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => IndexBackup.Backup(index, target, cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(target));
        }
    }

    [Fact(DisplayName = "Backup and restore: Each copied file is flushed to disk")]
    public void CopiedFiles_AreFlushedToDisk()
    {
        string index = CreateIndex();
        string place = NewFolder("place");
        string backup = Path.Combine(place, "backup");
        string[] files;
        using (var flushes = Watch())
        {
            files = [.. IndexBackup.Backup(index, backup, cancellationToken: TestContext.Current.CancellationToken).CopiedFiles];
            AssertFlushed(flushes);
        }

        using (var flushes = Watch())
        {
            IndexBackup.Restore(backup, Path.Combine(place, "restored"), cancellationToken: TestContext.Current.CancellationToken);
            AssertFlushed(flushes);
        }

        Assert.Equal(Enumerable.Range(0, 6), Ids(Path.Combine(place, "restored")));

        // Counts the flushes of files under their temporary names, and never gets as far as failing one.
        StorageFaultPlan Watch() => new(place, new StorageRule(FileOperation.Flush, StorageEffect.Fail, ".tmp", int.MaxValue));

        void AssertFlushed(StorageFaultPlan flushes)
            => Assert.InRange(flushes.HitCount(0), files.Length, int.MaxValue);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Two segments of three documents, in two commits, or three when one document is deleted.</summary>
    private string CreateIndex(int? delete = null)
    {
        string path = NewFolder("index");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config());
        for (int number = 0; number < 6; number++)
        {
            writer.AddDocument(NewDocument(number));
            if (number % 3 == 2)
                writer.Commit();
        }

        if (delete is int gone)
        {
            writer.DeleteDocuments(new TermQuery("id", gone.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)));
            writer.Commit();
        }

        return path;
    }

    private string AddAndBackup(string index, int number, string name, string previous)
    {
        using (var directory = new MMapDirectory(index))
        using (var writer = new IndexWriter(directory, Config()))
        {
            writer.AddDocument(NewDocument(number));
            writer.Commit();
        }

        return Backup(index, name, previous);
    }

    private string Backup(string index, string name, string? previous = null)
    {
        string path = Path.Combine(_root, name);
        IndexBackup.Backup(index, path, new IndexBackupOptions { PreviousBackupDirectoryPath = previous }, TestContext.Current.CancellationToken);
        return path;
    }

    private string NewFolder(string name)
        => Directory.CreateDirectory(Path.Combine(_root, $"{name}_{Guid.NewGuid():N}")).FullName;

    private static IndexWriterConfig Config() => new() { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = false };

    private static void CopyFolder(string from, string to)
    {
        string[] files = Directory.GetFiles(from);
        Directory.CreateDirectory(to);
        foreach (string file in files)
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    private static void ChangeLastByte(string file)
    {
        byte[] bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
    }
}
