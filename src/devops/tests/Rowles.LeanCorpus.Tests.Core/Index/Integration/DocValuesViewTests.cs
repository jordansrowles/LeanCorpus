using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class DocValuesViewTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PinnedAndOwnedViewsAgree(bool compound)
    {
        string path = Directory.CreateDirectory(Path.Combine(fixture.Path, compound.ToString())).FullName;
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = compound,
            Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }
        }))
        {
            var document = new LeanDocument();
            foreach (int value in new[] { 4, 1, 1 })
            {
                document.Add(new NumericField("price", value));
                document.Add(new Int64Field("count", value));
                document.Add(new StringField("name", value == 4 ? "four" : "one"));
                document.Add(new BinaryField("payload", new byte[] { (byte)value }));
            }
            writer.AddDocument(document);
            var missing = new LeanDocument();
            missing.Add(new StringField("other", "present"));
            writer.AddDocument(missing);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var reader = Assert.Single(searcher.GetSegmentReaders());
        CheckViews(reader);
        SegmentReader.BinaryValues borrowed;
        using (reader.AcquireQueryLease())
        {
            CheckViews(reader);
            Assert.True(reader.TryGetBinaryView("payload", 0, out borrowed));
            Assert.Equal(4, borrowed[0][0]);
        }

        try
        {
            _ = borrowed[0].Length;
            Assert.Fail("The binary view outlived its reader pin.");
        }
        catch (InvalidOperationException error)
        {
            Assert.Contains("pinned", error.Message);
        }
    }

    private static void CheckViews(SegmentReader reader)
    {
        Assert.True(reader.TryGetSortedNumericView("price", 0, out var doubles));
        Assert.True(reader.TryGetSortedInt64View("count", 0, out var integers));
        Assert.True(reader.TryGetSortedSetView("name", 0, out var names));
        Assert.True(reader.TryGetBinaryView("payload", 0, out var payloads));
        Assert.Equal(3, doubles.Count);
        Assert.Equal(3, integers.Count);
        Assert.Equal(2, names.Count);
        Assert.Equal(3, payloads.Count);
        Assert.Equal("four", names[0]);
        Assert.Equal("one", names[1]);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(i == 2 ? 4d : 1d, doubles[i]);
            Assert.Equal(i == 2 ? 4L : 1L, integers[i]);
            Assert.Equal(i == 0 ? 4 : 1, payloads[i][0]);
        }

        Assert.False(reader.TryGetSortedNumericView("price", 1, out _));
        Assert.False(reader.TryGetSortedInt64View("count", 1, out _));
        Assert.False(reader.TryGetSortedSetView("name", 1, out _));
        Assert.False(reader.TryGetBinaryView("payload", 1, out _));
    }
}
