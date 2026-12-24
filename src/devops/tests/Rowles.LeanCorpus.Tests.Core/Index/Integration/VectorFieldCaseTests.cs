using System.Text.Json.Nodes;
using Rowles.LeanCorpus.Codecs.Vectors;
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
/// Vector fields whose names differ only by letter case must keep separate files, because Windows and
/// macOS file systems ignore case. Before 4.2.2 both fields wrote one file there and one replaced the other.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class VectorFieldCaseTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 40;

    #region Clashing names

    [Theory(DisplayName = "Vector fields differing only by case get files that differ ignoring case")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CaseClashingFields_GetSeparateFiles(bool graph, bool compound)
    {
        string path = NewDirectory();
        WriteClashingIndex(path, graph, compound, differentSizes: false);

        foreach (SegmentInfo segment in Segments(path))
        {
            Assert.All(segment.VectorFields, static field => Assert.NotNull(field.FileStem));
            var stems = segment.VectorFields.Select(VectorFieldFiles.StemOf).ToArray();
            Assert.Equal(stems.Length, stems.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        if (!compound)
        {
            var vectorFiles = Directory.GetFiles(path).Select(Path.GetFileName).Where(static name => name!.Contains("_v_", StringComparison.Ordinal)).ToArray();
            Assert.Equal(vectorFiles.Length, vectorFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(graph ? 4 : 2, vectorFiles.Length);
        }

        AssertNearest(path, differentSizes: false);
    }

    [Fact(DisplayName = "Vector fields differing only by case keep their own sizes")]
    public void CaseClashingFields_WithDifferentSizes_KeepTheirOwnData()
    {
        string path = NewDirectory();
        WriteClashingIndex(path, graph: false, compound: false, differentSizes: true);

        AssertNearest(path, differentSizes: true);
    }

    [Fact(DisplayName = "Vector fields with distinct names keep the original file names")]
    public void DistinctFields_KeepTheOriginalFileNames()
    {
        string path = NewDirectory();
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            var document = new LeanDocument();
            document.Add(new VectorField("Embedding", new float[] { 1f, 0f }));
            document.Add(new VectorField("title_vec", new float[] { 0f, 1f }));
            writer.AddDocument(document);
            writer.Commit();
        }

        SegmentInfo segment = Assert.Single(Segments(path));
        Assert.All(segment.VectorFields, static field => Assert.Null(field.FileStem));
        Assert.True(File.Exists(Path.Combine(path, segment.SegmentId + "_v_Embedding.vec")));
        Assert.True(File.Exists(Path.Combine(path, segment.SegmentId + "_v_title_vec.vec")));
        Assert.DoesNotContain("FileStem", File.ReadAllText(Path.Combine(path, segment.SegmentId + ".seg")), StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Merging segments keeps vector fields differing only by case apart")]
    [InlineData(false)]
    [InlineData(true)]
    public void Merge_KeepsCaseClashingFieldsApart(bool graph)
    {
        string path = NewDirectory();
        var config = new IndexWriterConfig { BuildHnswOnFlush = graph, MaxBufferedDocs = 10 };
        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            AddClashingDocuments(writer, differentSizes: false);
            writer.Commit();
            Assert.True(Segments(path).Count > 1);
            writer.ForceMerge(1);
        }

        SegmentInfo merged = Assert.Single(Segments(path));
        var stems = merged.VectorFields.Select(VectorFieldFiles.StemOf).ToArray();
        Assert.Equal(2, stems.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        AssertNearest(path, differentSizes: false);
    }

    #endregion

    #region Indexes written before 4.2.2

    [Fact(DisplayName = "A segment in the 4.2.1 layout with case-clashing vector fields still opens and searches")]
    public void LegacyLayout_StillOpensSearchesAndMerges()
    {
        string path = NewDirectory();

        // Only a case-sensitive disk can hold this layout. On Windows and macOS the two fields' 4.2.1 file
        // names are one file, which is the bug 4.2.2 fixes, so check that and stop.
        File.WriteAllText(Path.Combine(path, "probe_v_Vec.vec"), "");
        bool ignoresCase = File.Exists(Path.Combine(path, "probe_v_vec.vec"));
        File.Delete(Path.Combine(path, "probe_v_Vec.vec"));
        if (ignoresCase)
        {
            Assert.True(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "Only Windows and macOS disks are expected to ignore case here.");
            return;
        }

        WriteClashingIndex(path, graph: false, compound: false, differentSizes: false);
        foreach (SegmentInfo segment in Segments(path))
            RewriteAsLegacyLayout(path, segment);

        SegmentInfo legacy = Assert.Single(Segments(path));
        Assert.All(legacy.VectorFields, static field => Assert.Null(field.FileStem));
        Assert.True(File.Exists(Path.Combine(path, legacy.SegmentId + "_v_Vec.vec")));
        Assert.True(File.Exists(Path.Combine(path, legacy.SegmentId + "_v_vec.vec")));
        AssertNearest(path, differentSizes: false);

        // Rewriting the segment moves it to the new layout.
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            var extra = new LeanDocument();
            extra.Add(new StringField("id", "extra"));
            writer.AddDocument(extra);
            writer.Commit();
            writer.ForceMerge(1);
        }

        SegmentInfo merged = Assert.Single(Segments(path));
        Assert.All(merged.VectorFields, static field => Assert.NotNull(field.FileStem));
        AssertNearest(path, differentSizes: false);
    }

    #endregion

    #region Metadata validation

    [Fact(DisplayName = "Segment metadata that gives two vector fields the same files is rejected")]
    public void Metadata_TwoFieldsWithOneStem_IsRejected()
    {
        string path = NewDirectory();
        WriteClashingIndex(path, graph: false, compound: false, differentSizes: false);
        SegmentInfo segment = Assert.Single(Segments(path));
        string segFile = Path.Combine(path, segment.SegmentId + ".seg");
        var json = JsonNode.Parse(File.ReadAllText(segFile))!.AsObject();
        var fields = json["VectorFields"]!.AsArray();
        fields[1]!["FileStem"] = fields[0]!["FileStem"]!.GetValue<string>();
        File.WriteAllText(segFile, json.ToJsonString());

        var error = Assert.Throws<InvalidDataException>(() => SegmentInfo.ReadFrom(segFile));
        Assert.Contains("same files", error.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Segment metadata with an unsafe vector file stem is rejected")]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("a b")]
    public void Metadata_UnsafeStem_IsRejected(string stem)
    {
        string path = NewDirectory();
        WriteClashingIndex(path, graph: false, compound: false, differentSizes: false);
        SegmentInfo segment = Assert.Single(Segments(path));
        string segFile = Path.Combine(path, segment.SegmentId + ".seg");
        var json = JsonNode.Parse(File.ReadAllText(segFile))!.AsObject();
        json["VectorFields"]!.AsArray()[0]!["FileStem"] = stem;
        File.WriteAllText(segFile, json.ToJsonString());

        Assert.Throws<InvalidDataException>(() => SegmentInfo.ReadFrom(segFile));
    }

    [Fact(DisplayName = "Only names whose sanitised forms differ only by case are disambiguated")]
    public void DisambiguatedStem_OnlyForCaseClashes()
    {
        Assert.Null(VectorFilePaths.DisambiguatedStem("vec", ["vec", "other"]));
        Assert.Null(VectorFilePaths.DisambiguatedStem("a-b", ["a-b", "A-B"]));
        string? upper = VectorFilePaths.DisambiguatedStem("Vec", ["Vec", "vec"]);
        string? lower = VectorFilePaths.DisambiguatedStem("vec", ["Vec", "vec"]);
        string? shout = VectorFilePaths.DisambiguatedStem("VEC", ["Vec", "vec", "VEC"]);
        Assert.NotNull(upper);
        Assert.NotNull(lower);
        Assert.NotNull(shout);
        Assert.Equal(3, new[] { upper, lower, shout }.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(VectorFilePaths.IsValidStem(upper!));
    }

    #endregion

    #region Helpers

    private string NewDirectory()
    {
        string path = Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteClashingIndex(string path, bool graph, bool compound, bool differentSizes)
    {
        using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig
        {
            BuildHnswOnFlush = graph,
            UseCompoundFile = compound,
        });
        AddClashingDocuments(writer, differentSizes);
        writer.Commit();
    }

    // Vec points along the first axis for d0, vec along the first axis for the last document.
    private static void AddClashingDocuments(IndexWriter writer, bool differentSizes)
    {
        for (int i = 0; i < DocumentCount; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", "d" + i));
            double angle = i * Math.PI / (2 * DocumentCount);
            float[] up = [(float)Math.Cos(angle), (float)Math.Sin(angle)];
            float[] down = [(float)Math.Sin(angle), (float)Math.Cos(angle)];
            document.Add(new VectorField("Vec", up));
            document.Add(new VectorField("vec", differentSizes ? [down[0], down[1], 0f] : down));
            writer.AddDocument(document);
        }
    }

    private static void AssertNearest(string path, bool differentSizes)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal("d0", NearestId(searcher, "Vec", [1f, 0f]));
        Assert.Equal("d" + (DocumentCount - 1), NearestId(searcher, "vec", differentSizes ? [1f, 0f, 0f] : [1f, 0f]));
    }

    private static string NearestId(IndexSearcher searcher, string field, float[] query)
    {
        var hits = searcher.Search(new VectorQuery(field, query, 1), 1, TestContext.Current.CancellationToken);
        return searcher.GetStoredFields(Assert.Single(hits.ScoreDocs).DocId)["id"][0];
    }

    private static List<SegmentInfo> Segments(string path)
    {
        var recovery = Rowles.LeanCorpus.Index.IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: false)
            ?? throw new InvalidDataException("The index has no commit.");
        return [.. recovery.SegmentInfos];
    }

    // Renames the field files to the sanitised field names and removes the stems from the metadata,
    // which is what a 4.2.1 writer on a case-sensitive file system produced.
    private static void RewriteAsLegacyLayout(string path, SegmentInfo segment)
    {
        OldIndexFormat.RemoveFileRecords(path);
        foreach (VectorFieldInfo field in segment.VectorFields)
        {
            foreach (string extension in new[] { "vec", "vq", "hnsw", "vgr" })
            {
                string current = VectorFilePaths.ForStem(Path.Combine(path, segment.SegmentId), VectorFieldFiles.StemOf(field), extension);
                if (File.Exists(current))
                    File.Move(current, VectorFilePaths.ForStem(Path.Combine(path, segment.SegmentId), VectorFilePaths.Sanitise(field.FieldName), extension));
            }
        }

        string segFile = Path.Combine(path, segment.SegmentId + ".seg");
        var json = JsonNode.Parse(File.ReadAllText(segFile))!.AsObject();
        foreach (JsonNode? field in json["VectorFields"]!.AsArray())
            field!.AsObject().Remove("FileStem");
        File.WriteAllText(segFile, json.ToJsonString());
    }

    #endregion
}
