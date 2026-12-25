using System.IO.Compression;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Documents added on their own can sit beside document blocks, in one buffer or after merging. They are never children of
/// a block that happens to follow them.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
[Scope(TestScope.Mutation)]
public sealed class BlockBoundaryTests : IDisposable
{
    private readonly TestDirectoryFixture _fixture = new();
    private int _indexes;

    public void Dispose() => _fixture.Dispose();

    [Theory(DisplayName = "Document blocks: Deleting a parent never removes documents added on their own")]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletingAParent_KeepsDocumentsOutsideItsBlock(bool separateSegments)
    {
        string path = NewPath();
        using var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        Add("before");
        Add("child1", "parent1");
        Add("between");
        Add("child2", "parent2");
        Add("after");
        writer.Commit();
        writer.ForceMerge(1);
        Assert.Equal("after before between child1 child2 parent1 parent2", Visible(path));
        Assert.Equal("parent1 parent2", Parents(path, new TermQuery("kind", "red")));

        writer.DeleteDocuments(new TermQuery("id", "parent1"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("after before between child2 parent2", Visible(path));
        Assert.Equal("parent2", Parents(path, new TermQuery("kind", "red")));

        // Blocks added later do not take the documents that are left.
        Add("child3", "parent3");
        writer.DeleteDocuments(new TermQuery("id", "parent2"));
        writer.ForceMerge(1);
        writer.Compact();
        writer.DeleteDocuments(new TermQuery("id", "parent3"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("after before between", Visible(path));

        void Add(params string[] ids)
        {
            if (ids.Length == 1)
                writer.AddDocument(Book(ids[0], "red"));
            else
                writer.AddDocumentBlock([.. ids.Select(id => Book(id, "red"))]);
            if (separateSegments)
                writer.Commit();
        }
    }

    [Fact(DisplayName = "Document blocks: Random documents and blocks keep their own children through merging")]
    public void RandomLayouts_KeepTheirChildren()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed); // NOSONAR: S2245, repeatable test data, not security.
            string path = NewPath();
            using var directory = new MMapDirectory(path);
            using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance, UseCompoundFile = seed % 2 == 0 });
            var books = new List<Entry>();
            for (int step = 0; step < 40; step++)
            {
                switch (random.Next(10))
                {
                    case < 3:
                        books.Add(new Entry(books.Count, null, Kind()));
                        writer.AddDocument(Book($"{books[^1].Id:D3}", books[^1].Kind));
                        break;
                    case < 6:
                        int size = random.Next(1, 4), parent = books.Count + size;
                        var block = Enumerable.Range(books.Count, size + 1).Select(id => new Entry(id, id == parent ? null : parent, Kind())).ToArray();
                        books.AddRange(block);
                        writer.AddDocumentBlock([.. block.Select(entry => Book($"{entry.Id:D3}", entry.Kind))]);
                        break;
                    case < 8 when books.Count > 0:
                        var gone = books[random.Next(books.Count)];
                        gone.Deleted = true;
                        writer.DeleteDocuments(new TermQuery("id", $"{gone.Id:D3}"));
                        break;
                    case 8:
                        writer.Commit();
                        break;
                    default:
                        writer.ForceMerge(1);
                        writer.Compact();
                        // Merging drops the children of a deleted parent.
                        foreach (var entry in books.Where(entry => entry.Parent is { } id && books[id].Deleted))
                            entry.Deleted = true;
                        break;
                }
            }

            writer.Commit();
            Assert.Equal((seed, Names(books.Where(entry => !entry.Deleted))), (seed, Visible(path)));
            foreach (string kind in new[] { "red", "blue" })
            {
                var parents = books.Where(entry => !entry.Deleted && entry.Kind == kind && entry.Parent is { } id && !books[id].Deleted)
                    .Select(entry => books[entry.Parent!.Value]).Distinct();
                string expected = Names(parents.OrderBy(entry => entry.Id));
                Assert.Equal((seed, kind, expected), (seed, kind, Parents(path, new TermQuery("kind", kind))));
                var both = new BooleanQuery.Builder().Add(new TermQuery("kind", kind), Occur.Must).Add(new MatchAllDocsQuery(), Occur.Must).Build();
                Assert.Equal((seed, kind, expected), (seed, kind, Parents(path, both)));
            }

            string Kind() => random.Next(2) == 0 ? "red" : "blue";
        }

        static string Names(IEnumerable<Entry> entries) => string.Join(' ', entries.Select(entry => $"{entry.Id:D3}"));
    }

    [Fact(DisplayName = "Document blocks: Merging an index from 4.2 keeps every live document beside a deleted parent")]
    public void OlderIndex_KeepsDocumentsThatMayStandAlone()
    {
        string path = NewPath();
        Directory.CreateDirectory(path);
        using (var archive = new ZipArchive(new MemoryStream(Convert.FromBase64String(IndexFrom422))))
            archive.ExtractToDirectory(path);

        using var directory = new MMapDirectory(path);
        Assert.True(IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false }).Succeeded);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        writer.DeleteDocuments(new TermQuery("id", "parent1"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("alone1 alone2 child1 child2 parent2", Visible(path));
        Assert.Equal("parent2", Parents(path, new TermQuery("id", "child2")));
        Assert.Equal("", Parents(path, new TermQuery("id", "child1")));

        // Merging with a new segment does not make the older blocks certain, and the new ones stay exact.
        writer.AddDocument(Book("alone3", "red"));
        writer.AddDocumentBlock([Book("child3", "red"), Book("parent3", "red")]);
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("parent3", Parents(path, new TermQuery("id", "child3")));
        Assert.Equal("", Parents(path, new TermQuery("id", "alone3")));
        writer.DeleteDocuments(new TermQuery("id", "parent2"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("alone1 alone2 alone3 child1 child2 child3 parent3", Visible(path));

        // Once no block is left there is nothing uncertain, and later blocks are removed whole again.
        writer.DeleteDocuments(new TermQuery("id", "parent3"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("alone1 alone2 alone3 child1 child2 child3", Visible(path));
        writer.AddDocumentBlock([Book("child4", "red"), Book("parent4", "red")]);
        writer.ForceMerge(1);
        writer.Compact();
        writer.DeleteDocuments(new TermQuery("id", "parent4"));
        writer.ForceMerge(1);
        writer.Compact();
        Assert.Equal("alone1 alone2 alone3 child1 child2 child3", Visible(path));
    }

    #region Helpers

    /// <summary>
    /// A zipped index written by the LeanCorpus 4.2.2 package: "alone1", the block "child1" and "parent1", "alone2", and
    /// the block "child2" and "parent2", in one compound segment.
    /// </summary>
    private const string IndexFrom422 =
        "UEsDBBQAAAAIAAAAmF031V4FMQMAAAgHAAAJAAAAc2VnXzAuY2ZzlVRdSBRRFL4zs6uuiG6moGSaIBrFbLub9WBRmbKVaFxTjCiQ2b1Xd3ScWWZGsYei7Acq" +
        "H4KSfNAMshDqSX0WKxOMgoQeBKOHqEAy+qWnhO7MvbuO24J22Y+zc745f9+ZmfqaUBMHAMgk8Bi4vdXvQ3LEa7nIGaUmwRjGJGMWkpiecD/PXFwSY/QL1DOw" +
        "NqYNmaUu6hlLZnrnGIOSGEUV3dRTvZZR9S6VMXvXMrGwMcoYmMRoxi/G5LGu62tqQlwJuwACULCkRjQ91m34TKx3iUQcU9ZUST/rQ5IphZqaAy3p08AbALEg" +
        "KIaYh6oHallQyYGIh0o+lAtgdAs0ib8U4jKoV0Bph1fK9UeK98diYi8Efoj2QQQgroZ6LQRHIKqDagOUoV8+sCvW2fSFw6ybyexPE7fzmlW7x218qh6RFhF7" +
        "JKUbGz5D002MRAOb1p28jNKIsSEpmooD1ATTIlFZQQFqgukxSceqGWA2GN8nbxcCwNqKO57HInkXJ7hdnbJqp7duFXSM1g2zzyCzB/XPfdmeN1P2XEXrzRWW" +
        "LfUdM22kmGWzCDYTFBKUEJQTUCmoBGx0KguVg6mQmG8jpQT238NK5hDkEhBZkn4zLKLoo/R7bs/ySTq/sKG9svmBo/j/7FXwTvD2VPEEic2dYuUDeQ2Hzk0N" +
        "P7Cb2upO1ZRhaiRCbJOxggz7dfBamljplgkOs5gKguMEPQTDBNbYkfAFEPI+n52evjl4a+ROR8b7Pr+wWxBqGjsyr45/6H85lPfnxUJhQUFm7o0TP+u+Pbq0" +
        "2OEa33T5++L11sKnLVndoJNlf3a3+vxK88C83WfxBvokQ+NeLxubZ5CRtUpLEEuIIMtSzqx48Vp6Y1rJK6pFygfUTi4qWG03o1QLwJ4P60y++3Fm5eHXKjtB" +
        "fsoNq5rexQLjX59ohXuxbqxyib7vKb9JCCvYJA8FXasYlk3yvsf3WcYivMwO1c7PjlSe7rfzFbhS5SNfRFNW22kjrOJ2dqN1uRMkDkfHCDnYYw6WBiMH2+5g" +
        "afE+B3vFwVKF7znY+w6W7njKwT5ZZdNIZY7jVh1vEwQAS/+6Xz/OmFmqOpr5F1BLAwQUAAAACAAAAJhdWu5bwvoAAACDAQAACQAAAHNlZ18wLnNlZ22Pz0oD" +
        "MRDG32XOoey6UCRHt1YKWoQtXopITKYlmEzW7Ky0lD6ZBx/JV3B2q1LBU+D3/Zkvn+8fB2hwG5F44UBDh9unAhTMkq1TTwx6quDWv+EfsEpswtWesQN9UU4r" +
        "BXVyaL/JASZ2I295WRQKJlIJuppWR2nFgOwTzZA6z3vQxZCM0fMNEmYzaCNcdIJbuefmPiBozj0quE+SEkudiLOxsqVUMPcY3NLE4fIavJPxL54cPEoLOdw1" +
        "KfPoEZ36EBQ8oOWUf9hajE0rp004RzL1fNMpeeepwdceyeKyj8+YfwWz+1+4Njl47LhJGx5/jysvU9nE9mQ5fgFQSwMEFAAAAAgAAACYXXKiDHqlAAAA2AAA" +
        "AAoAAABzZWdtZW50c18xTU7LCoJAFN37GbftLMrAQGgR9kBop7uImMarXBpnwrkGIX5Ziz6pX2jEipbnfV6PZwcZVjUadhAfwGF1msJRfMmMJeOg/GxpAfHH" +
        "JmCNeocGG8lkDcSm1VrAnm64tiqxrWGIIwEb2WhCx5kt2SeQMafaY1lfx0zvB/97ZgISa9iv5faCI7El1MXKSH135NLCa8Q0XOv6PpioRs3D5UJFZXgOZfAG" +
        "UEsBAhQDFAAAAAgAAACYXTfVXgUxAwAACAcAAAkAAAAAAAAAAAAAAIABAAAAAHNlZ18wLmNmc1BLAQIUAxQAAAAIAAAAmF1a7lvC+gAAAIMBAAAJAAAAAAAA" +
        "AAAAAACAAVgDAABzZWdfMC5zZWdQSwECFAMUAAAACAAAAJhdcqIMeqUAAADYAAAACgAAAAAAAAAAAAAAgAF5BAAAc2VnbWVudHNfMVBLBQYAAAAAAwADAKYA" +
        "AABGBQAAAAA=";

    private sealed record Entry(int Id, int? Parent, string Kind)
    {
        public bool Deleted { get; set; }
    }

    private string NewPath() => Path.Combine(_fixture.Path, $"index-{_indexes++}");

    private static LeanDocument Book(string id, string kind)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new StringField("kind", kind));
        return document;
    }

    private static string Visible(string path) => Find(path, new MatchAllDocsQuery());

    private static string Parents(string path, Query child) => Find(path, new BlockJoinQuery(child));

    private static string Find(string path, Query query)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        return string.Join(' ', searcher.Search(query, 1_000, TestContext.Current.CancellationToken).ScoreDocs
            .Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).Order(StringComparer.Ordinal));
    }

    #endregion
}
