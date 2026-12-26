using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index.Integration;

/// <summary>The sizes that a segment records for itself.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SegmentSizeTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory(DisplayName = "Segment size: the data files count, after a flush and after a merge")]
    [InlineData(false)]
    [InlineData(true)]
    public void Size_IsThatOfTheDataFiles(bool compound)
    {
        string path = Path.Combine(fixture.Path, $"size_{compound}");
        Directory.CreateDirectory(path);
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            DurableCommits = false,
            MergePolicy = NoMergePolicy.Instance,
            UseCompoundFile = compound,
        });
        for (int number = 0; number < 40; number++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", $"Leeds {number} York"));
            document.Add(new NumericField("number", number));
            writer.AddDocument(document);
            if (number % 20 == 19)
                writer.Commit();
        }

        AssertSizes(path, 2);
        writer.DeleteDocuments(new TermQuery("body", "7"));
        writer.Commit();
        AssertSizes(path, 2);
        writer.ForceMerge(1);
        AssertSizes(path, 1);
    }

    private static void AssertSizes(string path, int segments)
    {
        string[] metadata = Directory.GetFiles(path, "*.seg");
        Assert.Equal(segments, metadata.Length);
        foreach (string file in metadata)
        {
            var segment = SegmentInfo.ReadFrom(file);
            var expected = Directory.GetFiles(path, segment.SegmentId + ".*")
                .Where(static name => !name.EndsWith(".seg", StringComparison.Ordinal) && !name.EndsWith(".stats.json", StringComparison.Ordinal))
                .GroupBy(static name => Path.GetExtension(name))
                .ToDictionary(static group => group.Key, static group => group.Sum(static name => new FileInfo(name).Length));
            Assert.Equal(expected.OrderBy(static pair => pair.Key), segment.CodecBytes.OrderBy(static pair => pair.Key));
            Assert.Equal(expected.Values.Sum(), segment.TotalBytes);
        }
    }
}
