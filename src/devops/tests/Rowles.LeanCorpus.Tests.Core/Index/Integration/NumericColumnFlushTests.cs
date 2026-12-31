using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class NumericColumnFlushTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SparseAndRepeatedValuesSurviveFlushAndMerge(bool compound, bool sorted)
    {
        var path = Directory.CreateDirectory(Path.Combine(fixture.Path, $"{compound}-{sorted}")).FullName;
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig
        {
            UseCompoundFile = compound,
            IndexSort = sorted ? new IndexSort(SortField.Numeric("order")) : null,
            Schema = new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }
        });

        for (int batch = 0; batch < 2; batch++)
        {
            for (int i = 0; i < 5; i++)
            {
                var document = new LeanDocument();
                document.Add(new NumericField("order", 5 - i + batch * 5));
                if (i == 1)
                    Add(document, 0);
                if (i == 3)
                {
                    Add(document, 9);
                    Add(document, -3);
                    Add(document, -3);
                    Add(document, 5);
                }
                writer.AddDocument(document);
            }
            writer.Commit();
            if (batch == 1)
            {
                writer.ForceMerge(1);
                writer.Commit();
            }

            using var searcher = new IndexSearcher(directory);
            var reader = Assert.Single(searcher.GetSegmentReaders());
            Assert.Equal(5 * (batch + 1), reader.MaxDoc);
            Assert.True(reader.TryGetNumericDocValues("number", out var numbers));
            using var input = reader.OpenInput(".dvnl");
            var integers = Int64DocValuesReader.OpenColumns(input, reader.MaxDoc)["integer"];
            for (int doc = 0; doc < reader.MaxDoc; doc++)
            {
                int original = sorted ? 4 - doc % 5 : doc % 5;
                bool present = original is 1 or 3;
                Assert.Equal(present, numbers.TryGetValue(doc, out double number));
                Assert.Equal(present, integers.TryGetValue(doc, out long integer));
                if (!present)
                    continue;

                Assert.Equal(original == 1 ? 0d : 5d, number);
                Assert.Equal(original == 1 ? 0L : 5L, integer);
                Assert.True(reader.TryGetSortedNumericDocValues("number", doc, out var doubles));
                Assert.True(reader.TryGetSortedInt64DocValues("integer", doc, out var longs));
                Assert.Equal(original == 1 ? new double[] { 0 } : [-3, -3, 5, 9], doubles);
                Assert.Equal(original == 1 ? new long[] { 0 } : [-3, -3, 5, 9], longs);
            }
            Assert.Equal(batch + 1, searcher.Search(new RangeQuery("number", 5, 5), 10, cancellationToken: TestContext.Current.CancellationToken).TotalHits);
            Assert.Equal(batch + 1, searcher.Search(new Int64RangeQuery("integer", 5, 5), 10, cancellationToken: TestContext.Current.CancellationToken).TotalHits);
        }
    }

    private static void Add(LeanDocument document, int value)
    {
        document.Add(new NumericField("number", value, stored: false));
        document.Add(new Int64Field("integer", value, stored: false));
    }
}
