using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Merge cancellation and disposal contracts (ADR057): disposal stops running merges at the next
/// checkpoint, partial and unpublished merge output is deleted, and <see cref="IndexWriter.WaitForMerges"/>
/// observes every running merge.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeLifecycleTests : IClassFixture<TestDirectoryFixture>
{
    private const int BatchSize = 200;
    private static readonly TimeSpan DisposeBudget = TimeSpan.FromSeconds(2);
    private readonly TestDirectoryFixture _fixture;

    public MergeLifecycleTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Theory(DisplayName = "Merge Lifecycle: Dispose Stops A Running Background Merge And Deletes Its Partial Output")]
    [InlineData("postings")]
    [InlineData("stored")]
    [InlineData("doc-values")]
    [InlineData("finalise")]
    public void Dispose_StopsRunningMergeAndDeletesPartialOutput(string stage)
    {
        string path = SubDir($"dispose-{stage}");
        using var blocked = new ManualResetEventSlim();
        var config = Config(new TieredMergePolicy(2));
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, config);
        try
        {
            using var hooks = new WriterTestHooks(writer);
            hooks.MergeCheckpoint = reached =>
            {
                if (reached != stage)
                    return;
                blocked.Set();
                // Stand-in for a long merge stage: only cancellation releases it.
                writer.MergeCts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            };
            Seed(writer, batches: 2);
            Assert.True(blocked.Wait(TimeSpan.FromSeconds(30)), $"Merge did not reach the {stage} checkpoint.");

            var stopwatch = Stopwatch.StartNew();
            writer.Dispose();
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < DisposeBudget, $"Dispose took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");
        }
        finally
        {
            writer.Dispose();
            directory.Dispose();
        }

        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: Dispose Deletes Adopted Merge Output That Was Never Published")]
    public void Dispose_DeletesAdoptedUnpublishedOutput()
    {
        string path = SubDir("dispose-adopted");
        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(new TieredMergePolicy(2))))
        {
            Seed(writer, batches: 2);
            writer.WaitForMerges(TestContext.Current.CancellationToken);
            Assert.Single(writer.CommittedSegments);
            Assert.Equal(2, LatestCommitSegments(path).Count);
        }

        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));

        using (var directory = new MMapDirectory(path))
        using (var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance)))
        {
            writer.AddDocument(Doc(2 * BatchSize));
            writer.Commit();
        }
        Assert.Equal(Expected(2 * BatchSize + 1), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: Foreground Merge After Cancellation Throws And Leaves No Output")]
    public void ForegroundMergeAfterCancellation_ThrowsAndLeavesNoOutput()
    {
        string path = SubDir("foreground-cancelled");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance));
        Seed(writer, batches: 2);

        writer.MergeCts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => writer.ForceMerge(1));
        AssertPhysicalSegmentsMatchLatestCommit(path);
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Returns Once Running Merges Finish")]
    public void WaitForMerges_ReturnsOnceRunningMergesFinish()
    {
        string path = SubDir("wait");
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, Config(new TieredMergePolicy(2)));

        writer.WaitForMerges(TestContext.Current.CancellationToken);
        Seed(writer, batches: 4);
        writer.WaitForMerges(TestContext.Current.CancellationToken);

        Assert.Equal(0, writer.ActiveMergeCount);
        writer.Commit();
        Assert.Equal(Expected(4 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Honours Cancellation Without Stopping The Merge")]
    public void WaitForMerges_HonoursCancellation()
    {
        string path = SubDir("wait-cancelled");
        using var release = new ManualResetEventSlim();
        using var blocked = new ManualResetEventSlim();
        var config = Config(new TieredMergePolicy(2));
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, config);
        using var hooks = new WriterTestHooks(writer);
        hooks.MergeCheckpoint = stage =>
        {
            if (stage != "stored")
                return;
            blocked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        Seed(writer, batches: 2);
        Assert.True(blocked.Wait(TimeSpan.FromSeconds(30)));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() => writer.WaitForMerges(cancellation.Token));
        Assert.Equal(1, writer.ActiveMergeCount);

        release.Set();
        writer.WaitForMerges(TestContext.Current.CancellationToken);
        writer.Commit();
        Assert.Single(LatestCommitSegments(path));
        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Theory(DisplayName = "Merge Lifecycle: Reserved Merge Bytes Return To Zero After Completion, Cancellation And Failure")]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("fail")]
    public void ReservedMergeBytes_ReturnToZero(string outcome)
    {
        string path = SubDir($"reserved-bytes-{outcome}");
        long observed = 0;
        var config = Config(new TieredMergePolicy(2));
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, config);
        try
        {
            using var hooks = new WriterTestHooks(writer);
            hooks.MergeCheckpoint = stage =>
            {
                if (stage != "stored")
                    return;
                Interlocked.Exchange(ref observed, Interlocked.Read(ref writer.ReservedMergeBytes));
                if (outcome == "cancel")
                    writer.MergeCts.Cancel();
                else if (outcome == "fail")
                    throw new IOException("injected merge failure");
            };
            Seed(writer, batches: 2);
            writer.WaitForMerges(TestContext.Current.CancellationToken);

            Assert.True(Interlocked.Read(ref observed) > 0, "The merge did not reserve its source bytes.");
            Assert.Equal(0, Interlocked.Read(ref writer.ReservedMergeBytes));
            Assert.False(writer.ShouldThrottleForMerge());
        }
        finally
        {
            try
            {
                writer.Dispose();
            }
            catch (Exception ex) when (outcome == "fail" && ex is IOException)
            {
                // The injected failure is reported again by disposal.
            }
            directory.Dispose();
        }

        Assert.Equal(Expected(2 * BatchSize), Ids(path));
    }

    [Fact(DisplayName = "Merge Lifecycle: WaitForMerges Rejects A Disposed Writer")]
    public void WaitForMerges_RejectsDisposedWriter()
    {
        string path = SubDir("wait-disposed");
        var directory = new MMapDirectory(path);
        var writer = new IndexWriter(directory, Config(NoMergePolicy.Instance));
        writer.Dispose();
        directory.Dispose();

        Assert.Throws<ObjectDisposedException>(() => writer.WaitForMerges(TestContext.Current.CancellationToken));
    }

    private static IndexWriterConfig Config(IMergePolicy policy) => new()
    {
        MergePolicy = policy,
        UseCompoundFile = false,
    };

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
        document.Add(new StringField("id", id.ToString(CultureInfo.InvariantCulture), stored: true));
        document.Add(new TextField("body", $"science common document {id} term{id % 97}", stored: true));
        document.Add(new Int64Field("n", id, stored: false));
        return document;
    }

    private static int[] Expected(int count) => Enumerable.Range(0, count).ToArray();

    private static int[] Ids(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var top = searcher.Search(new MatchAllDocsQuery(), 10_000, TestContext.Current.CancellationToken);
        return top.ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture))
            .Order()
            .ToArray();
    }

    private static HashSet<string> LatestCommitSegments(string path)
    {
        int generation = Directory.GetFiles(path, "segments_*")
            .Select(file => Path.GetFileName(file)["segments_".Length..])
            .Where(suffix => int.TryParse(suffix, out _))
            .Select(int.Parse)
            .Max();
        string json = File.ReadAllText(Path.Combine(path, $"segments_{generation}")).TrimStart('﻿');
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

    private string SubDir(string name)
    {
        string path = Path.Combine(_fixture.Path, name);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
        return path;
    }
}
