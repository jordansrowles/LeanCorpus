using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// A refresh checks the segments that are new to it, and only looks at the size and time of the other files. Anything
/// that happened to those must lead to the same answer as a full look.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class RefreshChecksTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    private static readonly string[] Suffixes = [".dic", ".pos", ".fdt", ".fln", ".nrm", ".num", ".dvs", ".cfs"];

    [Theory(DisplayName = "Refresh: The files of unchanged segments are not opened again")]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_OpensOnlyTheFilesOfNewSegments(bool compound)
    {
        int[] withOneOld = OpensDuringRefresh(oldSegments: 1, compound);
        int[] withManyOld = OpensDuringRefresh(oldSegments: 8, compound);

        Assert.Equal(withOneOld, withManyOld);
        Assert.True(withOneOld[Array.IndexOf(Suffixes, compound ? ".cfs" : ".dic")] > 0, "The new segment was not opened at all.");
    }

    [Theory(DisplayName = "Refresh: A file of an old segment that was damaged since is found like on first opening")]
    [InlineData(false)]
    [InlineData(true)]
    public void DamageSinceTheLastCheck_IsFound(bool compound)
    {
        string original = NewPath();
        using (var writer = NewWriter(original, compound))
        {
            AddSegment(writer, 0);
            writer.DeleteDocuments(new TermQuery("id", "0-2"));
            writer.Commit();
            AddSegment(writer, 1);
        }
        MakeOlder(original);

        string[] files = Directory.GetFiles(original).Select(static path => Path.GetFileName(path)!)
            .Where(static name => name.StartsWith("seg_", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        Assert.Contains(files, static name => name.EndsWith(".del", StringComparison.Ordinal));
        int refused = 0;
        foreach (string file in files)
        {
            foreach (var damage in new Action<string>[] { File.Delete, Empty, CutOff, ChangeFirstByte, ChangeMiddleByte })
            {
                string path = Copy(original);
                using var directory = new MMapDirectory(path);
                string healthy = Outcome(path);
                Assert.StartsWith("commit", healthy, StringComparison.Ordinal);

                string target = Path.Combine(path, file);
                damage(target);
                if (File.Exists(target))
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddSeconds(5));

                // Nothing is remembered about a copy in another folder, so all its files are checked.
                string expected = Outcome(Copy(path));
                Assert.Equal($"{file} {damage.Method.Name}: {expected}", $"{file} {damage.Method.Name}: {Outcome(path)}");
                if (expected != healthy)
                    refused++;
            }
        }

        // Most of these make the commit unusable. Otherwise the comparison would say little.
        Assert.True(refused > files.Length * 2, $"Only {refused} of {files.Length * 5} were refused.");
    }

    [Fact(DisplayName = "Refresh: A healthy file put back in place of a damaged one is accepted again")]
    public void RepairedFile_IsAccepted()
    {
        string path = NewPath();
        using (var writer = NewWriter(path, compound: false))
            AddSegment(writer, 0);
        MakeOlder(path);
        using var directory = new MMapDirectory(path);
        string healthy = Outcome(path);
        string file = Directory.GetFiles(path, "*.pos").Single();
        byte[] good = File.ReadAllBytes(file);

        Empty(file);
        Assert.NotEqual(healthy, Outcome(path));
        File.WriteAllBytes(file, good);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(healthy, Outcome(path));
    }

    [Theory(DisplayName = "Refresh: A file that was only just written is checked again, because its time cannot show another change")]
    [InlineData(false)]
    [InlineData(true)]
    public void NewFile_IsCheckedAgain(bool compound)
    {
        string path = NewPath();
        using (var writer = NewWriter(path, compound))
            AddSegment(writer, 0);
        using var directory = new MMapDirectory(path);
        string file = Assert.Single(Directory.GetFiles(path, compound ? "*.cfs" : "*.pos"));
        // Later than any check in this test, however slowly it runs.
        DateTime written = DateTime.UtcNow.AddHours(1);
        File.SetLastWriteTimeUtc(file, written);
        string healthy = Outcome(path);
        Assert.StartsWith("commit", healthy, StringComparison.Ordinal);

        ChangeFirstByte(file);
        File.SetLastWriteTimeUtc(file, written);
        Assert.NotEqual(healthy, Outcome(path));
    }

    [Fact(DisplayName = "Refresh: The same files with other metadata, or a file that is written again, count as changed")]
    public void OtherMetadataOrRewrittenFile_CountsAsChanged()
    {
        string path = NewPath();
        using (var writer = NewWriter(path, compound: false))
            AddSegment(writer, 0);
        MakeOlder(path);
        using var directory = new MMapDirectory(path);
        Outcome(path);
        var segment = Assert.Single(IndexRecovery.RecoverForSearch(path, CodecCatalog.Default, FileCheckMode.Off)!.SegmentInfos);
        uint checksum = segment.MetadataChecksum!.Value;

        Assert.True(directory.CheckedFiles.IsSegmentUnchanged(path, segment.SegmentId, checksum));
        Assert.False(directory.CheckedFiles.IsSegmentUnchanged(path, segment.SegmentId, checksum + 1));
        Assert.False(directory.CheckedFiles.IsSegmentUnchanged(path, "seg_none", checksum));

        // The writer forgets a file before it writes it, even if size and time then turn out the same.
        directory.CheckedFiles.Forget(segment.SegmentId + ".pos");
        Assert.False(directory.CheckedFiles.IsSegmentUnchanged(path, segment.SegmentId, checksum));
    }

    [Fact(DisplayName = "Refresh: Segments that merges removed are forgotten")]
    public void RemovedSegments_AreForgotten()
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = NewWriter(path, compound: false);
        for (int round = 0; round < 6; round++)
        {
            for (int segment = 0; segment < 4; segment++)
                AddSegment(writer, round * 4 + segment);
            MakeOlder(path);
            Outcome(path);
            Assert.True(directory.CheckedFiles.SegmentCount >= 4);
            writer.ForceMerge(1);
            writer.Commit();
            MakeOlder(path);
            Outcome(path);
        }

        int current = IndexRecovery.RecoverForSearch(path, CodecCatalog.Default, FileCheckMode.Off)!.SegmentIds.Count;
        Assert.InRange(directory.CheckedFiles.SegmentCount, 1, 2 * current);
    }

    private int[] OpensDuringRefresh(int oldSegments, bool compound)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = NewWriter(path, compound);
        for (int segment = 0; segment < oldSegments; segment++)
            AddSegment(writer, segment);
        MakeOlder(path);

        using var searchers = new SearcherManager(directory, new SearcherManagerConfig
        {
            RefreshInterval = TimeSpan.FromHours(1),
            SearcherConfig = new IndexSearcherConfig { FileCheckMode = FileCheckMode.Off },
        });
        AddSegment(writer, oldSegments);
        // A file that was written a moment ago is read twice, and one that is a little older once.
        MakeOlder(path);

        // A rule whose occurrence never arrives counts matching opens without failing any.
        using var plan = new StorageFaultPlan(path, Suffixes
            .Select(static suffix => new StorageRule(FileOperation.Open, StorageEffect.Fail, suffix, int.MaxValue)).ToArray());
        Assert.True(searchers.MaybeRefresh());
        int[] opened = [.. Enumerable.Range(0, Suffixes.Length).Select(plan.HitCount)];
        Assert.Equal((oldSegments + 1) * 5, searchers.UsingSearcher(static searcher => searcher.Search(new TermQuery("body", "kettle"), 10).TotalHits));
        return opened;
    }

    private static string Outcome(string path)
    {
        try
        {
            var result = IndexRecovery.RecoverForSearch(path, CodecCatalog.Default, FileCheckMode.Off);
            return result is null ? "no commit" : $"commit {result.Generation} with {string.Join(",", result.SegmentIds)}";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
        {
            return $"{exception.GetType().Name}: {exception.Message.Replace(path, "", StringComparison.Ordinal)}";
        }
    }

    private static IndexWriter NewWriter(string path, bool compound) => new(new MMapDirectory(path), new IndexWriterConfig
    {
        MergePolicy = NoMergePolicy.Instance,
        UseCompoundFile = compound,
        DurableCommits = false,
    });

    private static void AddSegment(IndexWriter writer, int segment)
    {
        for (int i = 0; i < 5; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"{segment}-{i}"));
            document.Add(new TextField("body", $"kettle {segment} teapot {i}"));
            document.Add(new NumericField("weight", segment + i));
            writer.AddDocument(document);
        }
        writer.Commit();
    }

    private string NewPath()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private string Copy(string source)
    {
        string target = NewPath();
        foreach (string file in Directory.GetFiles(source).Where(static file => !file.EndsWith(".lock", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        return target;
    }

    // Files that were written a moment ago are never remembered. Those that are older already keep their time.
    private static void MakeOlder(string path)
    {
        foreach (string file in Directory.GetFiles(path, "seg_*"))
        {
            DateTime written = File.GetLastWriteTimeUtc(file);
            if (written > DateTime.UtcNow.AddHours(-1))
                File.SetLastWriteTimeUtc(file, written.AddHours(-2));
        }
    }

    private static void Empty(string path) => File.WriteAllBytes(path, []);

    private static void CutOff(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
    }

    private static void ChangeFirstByte(string path) => ChangeByte(path, 0);

    private static void ChangeMiddleByte(string path) => ChangeByte(path, (int)new FileInfo(path).Length / 2);

    private static void ChangeByte(string path, int offset)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bytes[offset] ^= 0x15;
        File.WriteAllBytes(path, bytes);
    }
}
