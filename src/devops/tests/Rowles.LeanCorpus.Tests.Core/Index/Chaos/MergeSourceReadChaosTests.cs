using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

/// <summary>
/// A merge reads the point trees of its sources. When a field has several values in one document, they can be the only
/// copy of the earlier ones, so a merge that cannot read them must fail and leave its sources (ADR065).
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class MergeSourceReadChaosTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    [Theory(DisplayName = "Merges: Points that cannot be read for a moment are not dropped")]
    [InlineData(".bkd", false)]
    [InlineData(".bkdl", false)]
    [InlineData(".bkd", true)]
    [InlineData(".bkdl", true)]
    public void UnreadablePoints_StopTheMerge(string suffix, bool missing)
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;
        using (var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config()))
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "several"));
            foreach (int value in new[] { 5, 50 })
            {
                document.Add(new NumericField("price", value, false, 1, storeDocValues: false));
                document.Add(new Int64Field("tick", value, false, 1, storeDocValues: false));
            }
            writer.AddDocument(document);
            writer.Commit();
            ChaosIndexes.Add(writer, "other");
            writer.Commit();

            if (missing)
            {
                string points = Path.Combine(root, "seg_0" + suffix);
                File.Move(points, points + ".away");
                Assert.ThrowsAny<IOException>(() => writer.ForceMerge(1));
                File.Move(points + ".away", points);
            }
            else
            {
                using var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.Open, StorageEffect.Fail, suffix));
                Assert.ThrowsAny<IOException>(() => writer.ForceMerge(1));
                Assert.True(plan.HitCount(0) > 0);
            }
        }

        using (var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config()))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(root));
        Assert.Equal(1, searcher.Search(new RangeQuery("price", 5, 5), 10).TotalHits);
        Assert.Equal(1, searcher.Search(new Int64RangeQuery("tick", 5, 5), 10).TotalHits);
    }
}
