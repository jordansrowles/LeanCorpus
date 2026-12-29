using System.Text.Json;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Unit tests for <see cref="IndexRecovery"/> decision logic. Commit files are hand-crafted
/// with a valid CRC trailer; no index is built, so segment references are intentionally missing
/// where the test only exercises commit selection, promotion, or rejection.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class IndexRecoveryTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public IndexRecoveryTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string SubDir(string name) => Path.Combine(_fixture.Path, $"{name}_{Guid.NewGuid():N}");

    private static void WriteCommit(
        string directory,
        string fileName,
        int generation,
        string[] segments,
        long contentToken = 0)
    {
        var json = JsonSerializer.Serialize(
            new { Segments = segments, Generation = generation, ContentToken = contentToken });
        File.WriteAllText(Path.Combine(directory, fileName), CommitFileFormat.Wrap(json));
    }

    [Fact]
    public void RecoverLatestCommit_NonExistentDirectory_ReturnsNull()
    {
        var dir = SubDir("does-not-exist");

        var result = IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false);

        Assert.Null(result);
    }

    [Fact]
    public void RecoverLatestCommit_AllCommitsInvalid_ThrowsInvalidData()
    {
        var dir = SubDir("all-invalid");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "segments_1"), "not a commit");

        var exception = Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false));

        Assert.Contains("corrupt", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoverLatestCommit_CommitReferencesMissingSegment_ThrowsInvalidData()
    {
        var dir = SubDir("missing-segment");
        Directory.CreateDirectory(dir);
        WriteCommit(dir, "segments_1", 1, ["seg_missing"]);

        var exception = Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false));

        Assert.Contains("corrupt", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecoverLatestCommit_CommitGenerationMismatch_ThrowsInvalidData()
    {
        var dir = SubDir("generation-mismatch");
        Directory.CreateDirectory(dir);
        // File is named segments_2 but records Generation = 1.
        WriteCommit(dir, "segments_2", 1, ["seg_missing"]);

        var exception = Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false));

        Assert.Contains("corrupt", exception.Message, StringComparison.Ordinal);
        Assert.Contains("commit records generation 1", exception.Message, StringComparison.Ordinal);

        // The same commit under its own name is read.
        WriteCommit(dir, "segments_1", 1, []);
        File.Delete(Path.Combine(dir, "segments_2"));
        Assert.Equal(1, IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false)!.Generation);
    }

    [Fact]
    public void DiscardPendingCommits_OrphanedPending_IsDiscardedNotPublished()
    {
        var dir = SubDir("discard-pending");
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(
            new { Segments = new[] { "seg_missing" }, Generation = 1, ContentToken = 0L });
        File.WriteAllText(Path.Combine(dir, "segments_1.pending"), CommitFileFormat.Wrap(json));

        // A prepared commit that was never committed is abandoned: the index has no commit.
        Assert.Null(IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: true));

        Assert.False(File.Exists(Path.Combine(dir, "segments_1.pending")));
        Assert.False(File.Exists(Path.Combine(dir, "segments_1")));
    }

    [Fact]
    public void DiscardPendingCommits_OrphanedPending_KeepsTheEarlierCommit()
    {
        var dir = SubDir("discard-pending-keeps-earlier");
        Directory.CreateDirectory(dir);
        WriteCommit(dir, "segments_1", 1, ["seg_missing"]);
        var json = JsonSerializer.Serialize(
            new { Segments = new[] { "seg_other" }, Generation = 2, ContentToken = 0L });
        File.WriteAllText(Path.Combine(dir, "segments_2.pending"), CommitFileFormat.Wrap(json));

        // The earlier commit is still the one recovery reads; the marker is never renamed into place.
        Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: true));

        Assert.True(File.Exists(Path.Combine(dir, "segments_1")));
        Assert.False(File.Exists(Path.Combine(dir, "segments_2")));
        Assert.False(File.Exists(Path.Combine(dir, "segments_2.pending")));
    }

    [Fact]
    public void DiscardPendingCommits_StalePending_WhenFinalExists_IsDeleted()
    {
        var dir = SubDir("stale-pending");
        Directory.CreateDirectory(dir);
        WriteCommit(dir, "segments_1", 1, ["seg_missing"]);
        File.WriteAllText(Path.Combine(dir, "segments_1.pending"), "stale pending");

        Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: true));

        Assert.True(File.Exists(Path.Combine(dir, "segments_1")));
        Assert.False(File.Exists(Path.Combine(dir, "segments_1.pending")));
    }

    [Fact]
    public void RecoverLatestCommit_CleanupOrphansFalse_DoesNotMutateDirectory()
    {
        var dir = SubDir("no-mutate");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "segments_1"), "not a commit");
        File.WriteAllText(Path.Combine(dir, "segments_9.tmp"), "temp");
        File.WriteAllText(Path.Combine(dir, "segments_5.pending"), "pending");
        File.WriteAllText(Path.Combine(dir, "orphan_99.seg"), "fake");
        File.WriteAllText(Path.Combine(dir, "orphan_99.dic"), "fake");

        string[] before = Contents();

        Assert.Throws<InvalidDataException>(
            () => IndexRecovery.RecoverLatestCommit(dir, cleanupOrphans: false));

        Assert.Equal(before, Contents());

        string[] Contents() => [.. Directory.GetFiles(dir).Order(StringComparer.Ordinal).Select(static file => $"{Path.GetFileName(file)}: {File.ReadAllText(file)} {File.GetLastWriteTimeUtc(file):O}")];
    }
}
