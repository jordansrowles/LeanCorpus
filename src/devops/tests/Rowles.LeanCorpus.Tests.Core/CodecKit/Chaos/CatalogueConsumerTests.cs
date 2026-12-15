using Rowles.LeanCorpus.Codecs.CodecKit.Enums;
using Rowles.LeanCorpus.Codecs.CodecKit.Exceptions;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Search.Geo;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Fixtures;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit.Chaos;

/// <summary>
/// Catalogue coverage through the production consumers rather than the shared frame reader:
/// a body corruption in each catalogued file of a rich current index, and of older readable
/// fixtures, must be reported by deep validation. Formats the sources cannot produce are
/// exempt only with a reason, and each exemption is asserted to be still needed.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
public sealed class CatalogueConsumerTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    // Formats with no writer in this release, or that wrap other catalogued files.
    private static readonly Dictionary<string, string> Exemptions = new(StringComparer.Ordinal)
    {
        ["leancorpus.segment-store.migration-state"] = "Written only while a codec migration is interrupted.",
    };

    // Externally framed JSON whose consumers cannot tell every flip apart from valid content.
    private static readonly Dictionary<string, string> Tolerated = new(StringComparer.Ordinal)
    {
        ["leancorpus.segment-store.statistics"] =
            "Advisory scoring statistics without a checksum: implausible values are rejected and recomputed, plausible ones cannot be told apart.",
        ["leancorpus.segment-store.commit-statistics"] =
            "Advisory commit statistics without a checksum, read under the same rules as segment statistics.",
        // Recorded as an unresolved #126 risk: adding integrity to this file is an on-disk format change.
        ["leancorpus.segment-store.metadata"] =
            "Segment metadata is JSON without a checksum: structural and range validation reject most damage, not every plausible value.",
    };

    // On 5.0 the current sources write postings version 5 (ADR058); "current-postings" adds enough
    // documents per term for compact skip data next to inline singletons. The 4.1.0 fixtures hold version 4.
    private static readonly string[] Sources =
    [
        "current-loose", "current-compound", "current-postings", "3.1.1-loose", "3.1.1-compound", "3.1.1-int8-loose",
        "4.1.0-postings-loose", "4.1.0-postings-compound"
    ];

    [Fact]
    public void DeepValidationReportsBodyCorruptionInEveryCataloguedFile()
    {
        var undetected = new List<string>();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (string source in Sources)
            Check(source, covered, undetected);

        // Every catalogued format is produced by some source and checked, or exempt with a reason.
        var missing = CodecCatalog.Default.Files.Select(file => file.FormatId)
            .Where(id => !covered.Contains(id) && !Exemptions.ContainsKey(id)).Order(StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "Uncovered formats: " + string.Join(", ", missing));
        var stale = Exemptions.Keys.Where(covered.Contains).ToArray();
        Assert.True(stale.Length == 0, "Exemptions no longer needed: " + string.Join(", ", stale));
        Assert.True(undetected.Count == 0, "Corruption not reported: " + string.Join("; ", undetected));
    }

    private void Check(string source, HashSet<string> covered, List<string> undetected)
    {
        string template = Prepare(source);
        using (var healthy = new MMapDirectory(template))
            Assert.True(IndexValidator.Check(healthy, new IndexCheckOptions { Deep = true }).IsHealthy, source);

        // The validator is read-only. Reuse one private copy and restore the damaged file between probes.
        string copy = ChaosRoots.CopyFlat(template, Path.Combine(fixture.Path, Guid.NewGuid().ToString("N")));
        foreach (string path in Directory.EnumerateFiles(template).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            if (!CodecCatalog.Default.TryMatchFile(name, out var descriptor) || descriptor is null)
                continue;
            long length = new FileInfo(path).Length;
            if (length == 0)
                continue;
            covered.Add(descriptor.FormatId);
            byte[] original = File.ReadAllBytes(path);
            string target = Path.Combine(copy, name);
            foreach (long offset in new[] { length / 2, length - 1 }.Distinct())
            {
                var mutation = new ByteMutation(MutationKind.FlipBit, (int)offset, 1, [0]);
                byte[] damaged = mutation.Apply(original, 1 << 26);
                File.WriteAllBytes(target, damaged);
                if (Detect(copy) is null && !Tolerates(descriptor, damaged, offset))
                    undetected.Add($"{source} {descriptor.FormatId} {name} @{offset}");
                File.WriteAllBytes(target, original);
            }
        }
        Assert.Null(Detect(copy));
    }

    private static bool Tolerates(CodecFileDescriptor descriptor, byte[] damaged, long offset)
    {
        if (Tolerated.ContainsKey(descriptor.FormatId))
        {
            Assert.Equal(CodecAccessKind.External, descriptor.AccessKind);
            return true;
        }
        // The commit's CRC-32 trailer is parsed as hexadecimal that permits trailing white space, so
        // turning the final newline into other white space leaves the commit's content unchanged.
        return descriptor.FormatId == "leancorpus.segment-store.commit" && offset == damaged.Length - 1 &&
            char.IsWhiteSpace((char)damaged[offset]);
    }

    private static string? Detect(string root)
    {
        try
        {
            using var directory = new MMapDirectory(root);
            var result = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true });
            return result.IsHealthy ? null : string.Join(" | ", result.Issues.Take(3));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or CodecException)
        {
            return error.GetType().Name;
        }
    }

    private string Prepare(string source)
    {
        string root = Path.Combine(fixture.Path, "source-" + source);
        if (Directory.Exists(root))
            return root;
        switch (source)
        {
            case "3.1.1-loose":
                return HistoricalIndexFixtures.Extract(HistoricalIndexFixture.Version311ReleaseLoose, root);
            case "3.1.1-compound":
                return HistoricalIndexFixtures.Extract(HistoricalIndexFixture.Version311ReleaseCompound, root);
            case "3.1.1-int8-loose":
                return Path.Combine(HistoricalIndexFixtures.Extract(HistoricalIndexFixture.Version311SparseHnsw, root), "int8-loose");
            case "4.1.0-postings-loose":
                return HistoricalIndexFixtures.Extract(HistoricalIndexFixture.Version410PostingsLoose, root);
            case "4.1.0-postings-compound":
                return HistoricalIndexFixtures.Extract(HistoricalIndexFixture.Version410PostingsCompound, root);
            case "current-postings":
                return CreatePostings(root);
        }

        Directory.CreateDirectory(root);
        bool compound = source == "current-compound";
        using var writer = new IndexWriter(new MMapDirectory(root), new IndexWriterConfig
        {
            UseCompoundFile = compound,
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = true,
            StoreTermVectors = true,
            // 5.0 writes doc values from declared field usage rather than per field instance.
            Schema = FieldUsageSchemas.SortAndFacet,
            BuildHnswOnFlush = true,
            HnswSeed = 7
        });
        for (int i = 0; i < 24; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"doc-{i:D2}", stored: true));
            document.Add(new TextField("body", $"chaos catalogue body {i} term{i % 5}", stored: true));
            document.Add(new StoredField("note", $"stored {i}"));
            document.Add(new NumericField("score", i * 1.5));
            document.Add(new Int64Field("tick", 1_000_000_000_000L + i));
            document.Add(new Int64Field("ticks", i));
            document.Add(new Int64Field("ticks", -i));
            document.Add(new StringField("category", $"c{i % 3}"));
            document.Add(new BinaryField("payload", new byte[] { (byte)i, 1, 2 }));
            document.Add(new VectorField("embedding", new float[] { i % 4, 1, (i * 7) % 5 }));
            document.Add(new GeoPointField("location", 51 + i / 100.0, -1 + i / 100.0));
            document.Add(new LatLonShapeField("area", new GeoPoint(52 + i / 100.0, i / 100.0)));
            writer.AddDocument(document);
        }
        writer.AddDocumentBlock([
            Child("child-a"), Child("child-b"), Parent("parent")
        ]);
        writer.Commit();
        writer.DeleteDocuments(new TermQuery("id", "doc-03"));
        writer.Commit();
        return root;
    }

    private static string CreatePostings(string root)
    {
        Directory.CreateDirectory(root);
        using var writer = new IndexWriter(new MMapDirectory(root), new IndexWriterConfig
        {
            MergePolicy = NoMergePolicy.Instance,
            DurableCommits = true
        });
        for (int i = 0; i < 300; i++)
        {
            var document = new LeanDocument();
            document.Add(new StringField("id", $"p{i:D3}", stored: true));
            document.Add(new TextField("body", $"shared shared common{i % 3} unique{i}", stored: false));
            writer.AddDocument(document);
        }
        writer.Commit();
        return root;
    }

    private static LeanDocument Child(string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, stored: true));
        document.Add(new StringField("kind", "child"));
        return document;
    }

    private static LeanDocument Parent(string id)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id, stored: true));
        document.Add(new StringField("kind", "parent"));
        return document;
    }
}
