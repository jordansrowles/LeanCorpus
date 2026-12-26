using System.Diagnostics;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Publication, retention and cleanup contracts for <see cref="IndexWriter.ForceMerge"/> and
/// <see cref="IndexWriter.Compact"/> (ADR036): nothing a durable commit references is deleted before the
/// next marker is published, retained commits and held snapshots stay readable, and changed state is
/// always published, including on retry.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MaintenancePublicationTests : IClassFixture<TestDirectoryFixture>
{
    private const int BatchSize = 12;
    private readonly TestDirectoryFixture _fixture;

    public MaintenancePublicationTests(TestDirectoryFixture fixture) => _fixture = fixture;

    public static TheoryData<bool, bool> Operations => new()
    {
        { true, false },
        { true, true },
        { false, false },
        { false, true },
    };

    [Theory(DisplayName = "Maintenance: Crash Image Before Publication Keeps The Previous Commit Readable")]
    [MemberData(nameof(Operations))]
    public void CrashImageBeforePublication_KeepsPreviousCommitReadable(bool forceMerge, bool compound)
    {
        string path = SubDir($"crash-{forceMerge}-{compound}");
        string image = path + "-image";
        var config = Config(compound);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        Seed(writer, batches: 4);

        bool captured = false;
        using var hooks = new WriterTestHooks(writer);
        hooks.CommitBeforePublication = _ =>
        {
            captured = true;
            CopyImage(path, image);
        };
        Maintain(writer, forceMerge);
        hooks.CommitBeforePublication = null;

        Assert.True(captured);
        Assert.Equal(Expected(48), Ids(image));
        Assert.Equal(Expected(48), Ids(path));
    }

    [Theory(DisplayName = "Maintenance: Every Retained Commit Restores With Its Exact Documents")]
    [MemberData(nameof(Operations))]
    public void RetainedCommits_RestoreWithExactDocuments(bool forceMerge, bool compound)
    {
        string path = SubDir($"retain-{forceMerge}-{compound}");
        var config = Config(compound);
        config.DeletionPolicy = new KeepLastNCommitsPolicy(3);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        Seed(writer, batches: 3);
        writer.DeleteDocuments(new TermQuery("id", "0"));
        writer.Commit();
        int before = LatestGeneration(path);

        Maintain(writer, forceMerge);

        Assert.Equal([before - 1, before, before + 1], Generations(path));
        AssertGeneration(path, before - 1, Expected(36));
        AssertGeneration(path, before, Expected(36, except: 0));
        AssertGeneration(path, before + 1, Expected(36, except: 0));
    }

    [Theory(DisplayName = "Maintenance: Held Snapshot Stays Readable And Is Reclaimed After Release")]
    [MemberData(nameof(Operations))]
    public void HeldSnapshot_StaysReadableAndIsReclaimedAfterRelease(bool forceMerge, bool compound)
    {
        string path = SubDir($"snapshot-{forceMerge}-{compound}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(compound));
        Seed(writer, batches: 2);
        var snapshot = writer.CreateSnapshot();
        writer.AddDocument(Doc(24));
        writer.Commit();

        Maintain(writer, forceMerge);

        string backup = path + "-snapshot";
        string restore = backup + "-restore";
        writer.BackupSnapshot(snapshot, backup);
        IndexBackup.Restore(backup, restore);
        Assert.Equal(Expected(24), Ids(restore));
        Assert.Equal(Expected(25), Ids(path));

        writer.ReleaseSnapshot(snapshot);
        Maintain(writer, forceMerge);
        writer.Commit();
        Assert.Equal(Expected(25), Ids(path));
        AssertPhysicalSegmentsMatchLatestCommit(path);
    }

    [Theory(DisplayName = "Maintenance: Publishes Deletion-Only Changes And Writes Nothing For A True No-Op")]
    [MemberData(nameof(Operations))]
    public void DeletionOnlyChanges_PublishAndTrueNoOpWritesNothing(bool forceMerge, bool compound)
    {
        string path = SubDir($"delete-only-{forceMerge}-{compound}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(compound));
        Seed(writer, batches: 1);
        int before = LatestGeneration(path);
        var diagnostics = writer.LastCommitDiagnostics;

        string[] files = Files();
        Maintain(writer, forceMerge);
        Assert.Equal(files, Files());
        Assert.Equal(before, LatestGeneration(path));
        Assert.Same(diagnostics, writer.LastCommitDiagnostics);

        writer.DeleteDocuments(new TermQuery("id", "0"));
        Maintain(writer, forceMerge);
        Assert.True(LatestGeneration(path) > before);
        Assert.Equal(Expected(BatchSize, except: 0), Ids(path));
        Assert.True(writer.LastCommitDiagnostics?.Succeeded);

        int published = LatestGeneration(path);
        diagnostics = writer.LastCommitDiagnostics;
        files = Files();
        Maintain(writer, forceMerge);
        Assert.Equal(files, Files());
        Assert.Equal(published, LatestGeneration(path));
        Assert.Same(diagnostics, writer.LastCommitDiagnostics);

        string[] Files() => [.. Directory.GetFiles(path).Where(static file => Path.GetFileName(file) != "write.lock").Order(StringComparer.Ordinal)
            .Select(static file => $"{Path.GetFileName(file)} {File.GetLastWriteTimeUtc(file):O} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))}")];
    }

    [Theory(DisplayName = "Maintenance: Buffered Documents Become Durable And Cannot Be Rolled Back")]
    [MemberData(nameof(Operations))]
    public void BufferedDocuments_ArePublishedAndSurviveRollback(bool forceMerge, bool compound)
    {
        string path = SubDir($"buffered-{forceMerge}-{compound}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(compound));
        Seed(writer, batches: 1);
        int before = LatestGeneration(path);
        writer.AddDocument(Doc(BatchSize));
        Assert.Equal(Expected(BatchSize), Ids(path));

        Maintain(writer, forceMerge);

        Assert.True(LatestGeneration(path) > before);
        Assert.Equal(Expected(BatchSize + 1), Ids(path));
        writer.Rollback();
        Assert.Equal(Expected(BatchSize + 1), Ids(path));
    }

    [Theory(DisplayName = "Maintenance: Buffered Documents Are Published When Nothing Merges")]
    [MemberData(nameof(Operations))]
    public void BufferedDocuments_ArePublishedWhenNothingMerges(bool forceMerge, bool compound)
    {
        string path = SubDir($"buffered-no-merge-{forceMerge}-{compound}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(compound));
        // ForceMerge(2) keeps the seeded segment and the flushed one; Compact has nothing to merge
        // when the flushed segment is the only one.
        int seeded = forceMerge ? BatchSize : 0;
        if (forceMerge)
            Seed(writer, batches: 1);
        int before = LatestGeneration(path);
        for (int id = seeded; id < seeded + 3; id++)
            writer.AddDocument(Doc(id));

        int merged = forceMerge ? writer.ForceMerge(2) : writer.Compact();

        Assert.Equal(0, merged);
        Assert.True(LatestGeneration(path) > before);
        Assert.Equal(forceMerge ? 2 : 1, LatestCommitSegments(path).Count);
        Assert.Equal(Expected(seeded + 3), Ids(path));
        writer.Rollback();
        Assert.Equal(Expected(seeded + 3), Ids(path));
    }

    [Theory(DisplayName = "Maintenance: Retry After A Failed Publication Publishes The Merged State")]
    [MemberData(nameof(Operations))]
    public void RetryAfterFailedPublication_PublishesMergedState(bool forceMerge, bool compound)
    {
        string path = SubDir($"retry-{forceMerge}-{compound}");
        var config = Config(compound);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        Seed(writer, batches: 4);
        int before = LatestGeneration(path);

        using var hooks = new WriterTestHooks(writer);
        hooks.CommitBeforePublication = _ => throw new IOException("injected before publication");
        Assert.Throws<IOException>(() => Maintain(writer, forceMerge));
        hooks.CommitBeforePublication = null;
        Assert.Equal(before, LatestGeneration(path));
        Assert.Equal(Expected(48), Ids(path));

        Maintain(writer, forceMerge);

        Assert.True(LatestGeneration(path) > before);
        Assert.Single(LatestCommitSegments(path));
        Assert.Equal(Expected(48), Ids(path));
        AssertPhysicalSegmentsMatchLatestCommit(path);
    }

    [Theory(DisplayName = "Maintenance: Commit After A Failed Publication Publishes The Merged State")]
    [MemberData(nameof(Operations))]
    public void CommitAfterFailedPublication_PublishesMergedState(bool forceMerge, bool compound)
    {
        string path = SubDir($"commit-after-failure-{forceMerge}-{compound}");
        var config = Config(compound);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        Seed(writer, batches: 4);
        int before = LatestGeneration(path);

        using var hooks = new WriterTestHooks(writer);
        hooks.CommitBeforePublication = _ => throw new IOException("injected before publication");
        Assert.Throws<IOException>(() => Maintain(writer, forceMerge));
        hooks.CommitBeforePublication = null;

        writer.Commit();

        Assert.True(LatestGeneration(path) > before);
        Assert.Single(LatestCommitSegments(path));
        Assert.Equal(Expected(48), Ids(path));
        AssertPhysicalSegmentsMatchLatestCommit(path);
    }

    [Theory(DisplayName = "Maintenance: Cleanup Failure After Publication Keeps The New Commit")]
    [MemberData(nameof(Operations))]
    public void CleanupFailureAfterPublication_KeepsNewCommit(bool forceMerge, bool compound)
    {
        string path = SubDir($"cleanup-failure-{forceMerge}-{compound}");
        var policy = new ThrowingDeletionPolicy();
        var config = Config(compound);
        config.DeletionPolicy = policy;
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        Seed(writer, batches: 4);
        int before = LatestGeneration(path);

        policy.Throw = true;
        Assert.Equal("injected cleanup failure", Assert.Throws<IOException>(() => Maintain(writer, forceMerge)).Message);

        Assert.True(LatestGeneration(path) > before);
        Assert.Equal(Expected(48), Ids(path));
        Assert.False(writer.LastCommitDiagnostics?.Succeeded);

        policy.Throw = false;
        writer.Commit();
        Assert.Equal(Expected(48), Ids(path));
    }

    [Theory(DisplayName = "Maintenance: Rejected While A Prepared Commit Is Pending")]
    [MemberData(nameof(Operations))]
    public void PreparedCommitPending_RejectsMaintenance(bool forceMerge, bool compound)
    {
        string path = SubDir($"prepared-{forceMerge}-{compound}");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(compound));
        Seed(writer, batches: 2);
        writer.AddDocument(Doc(24));
        writer.PrepareCommit();

        Assert.Throws<InvalidOperationException>(() => Maintain(writer, forceMerge));

        writer.Commit();
        Assert.Equal(Expected(25), Ids(path));
    }

    [Theory(DisplayName = "Maintenance: Publishes Adopted Background Merges And Removes Their Sources")]
    [MemberData(nameof(Operations))]
    public void AdoptedBackgroundMerges_ArePublishedAndSourcesRemoved(bool forceMerge, bool compound)
    {
        string path = SubDir($"adopted-{forceMerge}-{compound}");
        var config = Config(compound);
        config.MergePolicy = new TieredMergePolicy(2);
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        for (int batch = 0; batch < 4; batch++)
        {
            for (int i = 0; i < BatchSize; i++)
                writer.AddDocument(Doc(batch * BatchSize + i));
            writer.Commit();
            WaitForMerges(writer);
        }

        // Background merges ran and were adopted: fewer segments than batches, one of them with documents of several batches.
        Assert.True(writer.CommittedSegments.Count < 4);
        Assert.Contains(writer.CommittedSegments, static segment => segment.DocCount > BatchSize);

        Maintain(writer, forceMerge);

        Assert.Equal(Expected(48), Ids(path));
        AssertPhysicalSegmentsMatchLatestCommit(path);
    }

    private static IndexWriterConfig Config(bool compound) => new()
    {
        MergePolicy = NoMergePolicy.Instance,
        DurableCommits = true,
        UseCompoundFile = compound,
    };

    private static void Maintain(IndexWriter writer, bool forceMerge)
    {
        if (forceMerge)
            writer.ForceMerge(1);
        else
            writer.Compact();
    }

    private static void Seed(IndexWriter writer, int batches)
    {
        for (int batch = 0; batch < batches; batch++)
        {
            for (int i = 0; i < BatchSize; i++)
                writer.AddDocument(Doc(batch * BatchSize + i));
            writer.Commit();
        }
    }

    private static LeanDocument Doc(int id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture), stored: true));
        document.Add(new TextField("body", $"science common document {id}", stored: true));
        return document;
    }

    private static int[] Expected(int count, int? except = null)
        => Enumerable.Range(0, count).Where(id => id != except).ToArray();

    private static int[] Ids(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var top = searcher.Search(new MatchAllDocsQuery(), 10_000, TestContext.Current.CancellationToken);
        return top.ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], System.Globalization.CultureInfo.InvariantCulture))
            .Order()
            .ToArray();
    }

    private static int[] Generations(string path)
        => Directory.GetFiles(path, "segments_*")
            .Select(file => Path.GetFileName(file)["segments_".Length..])
            .Where(suffix => int.TryParse(suffix, out _))
            .Select(int.Parse)
            .Order()
            .ToArray();

    private static int LatestGeneration(string path)
    {
        int[] generations = Generations(path);
        return generations.Length == 0 ? 0 : generations[^1];
    }

    private static HashSet<string> LatestCommitSegments(string path)
    {
        string json = File.ReadAllText(Path.Combine(path, $"segments_{LatestGeneration(path)}")).TrimStart('﻿');
        int checksum = json.IndexOf("\n#crc32", StringComparison.Ordinal);
        if (checksum >= 0)
            json = json[..checksum];
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("Segments").EnumerateArray()
            .Select(static segment => segment.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static void AssertPhysicalSegmentsMatchLatestCommit(string path)
    {
        var physical = SegmentFileSet.FindSegmentIds(Directory.GetFiles(path).Select(Path.GetFileName).OfType<string>());
        Assert.Equal(
            LatestCommitSegments(path).Order(StringComparer.Ordinal),
            physical.Order(StringComparer.Ordinal));
    }

    private void AssertGeneration(string path, int generation, int[] expected)
    {
        string backup = Path.Combine(_fixture.Path, $"backup-{Guid.NewGuid():N}");
        string restore = backup + "-restore";
        IndexBackup.Backup(path, backup, new IndexBackupOptions { CommitGeneration = generation });
        IndexBackup.ValidateBackup(backup);
        IndexBackup.Restore(backup, restore);
        Assert.Equal(expected, Ids(restore));
    }

    private static void CopyImage(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
        {
            if (Path.GetFileName(file) != "write.lock")
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
    }

    private static void WaitForMerges(IndexWriter writer)
    {
        var stopwatch = Stopwatch.StartNew();
        while (writer.ActiveMergeCount > 0)
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "Background merge did not finish.");
            Thread.Sleep(2);
        }
    }

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class ThrowingDeletionPolicy : IIndexDeletionPolicy
    {
        public bool Throw { get; set; }

        public void OnCommit(string directoryPath, int currentGeneration)
        {
            if (Throw)
                throw new IOException("injected cleanup failure");
            new KeepLatestCommitPolicy().OnCommit(directoryPath, currentGeneration);
        }

        public void OnCommit(string directoryPath, int currentGeneration, IReadOnlySet<string> protectedSegmentIds)
        {
            if (Throw)
                throw new IOException("injected cleanup failure");
            new KeepLatestCommitPolicy().OnCommit(directoryPath, currentGeneration, protectedSegmentIds);
        }
    }
}
