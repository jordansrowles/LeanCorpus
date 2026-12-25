using System.Text.Json;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.HistoricalFixtures;

/// <summary>
/// Writes a 4.x postings corpus with the published package: positions, frequencies above one, docs-only terms,
/// single-posting terms, a term with positions in some documents only, full 128-document blocks with skip data,
/// default side structures, deletions, and loose and compound layouts. The manifest records the package's own
/// query results and exact score bits, so a later format migration can be checked against the writer that made it.
/// </summary>
internal static class PostingsScenario
{
    private const int Seed = 410146;
    private static readonly int[] SegmentSizes = [200, 200, 50];
    private static readonly string[] Vocabulary =
    [
        "quick", "brown", "fox", "jumps", "over", "lazy", "dog", "river", "stone", "bridge",
        "lantern", "harbour", "meadow", "copper", "signal", "orchard", "thunder", "velvet", "willow", "zenith",
    ];

    public static void Generate(string outputRoot, string packageVersion)
    {
        var documents = BuildDocuments();
        string[] deleted = ["doc-0007", "doc-0213", "doc-0420"];

        foreach (bool compound in new[] { false, true })
        {
            string layout = compound ? "compound" : "loose";
            string path = Path.Combine(outputRoot, layout);
            Directory.CreateDirectory(path);
            using (var directory = new MMapDirectory(path))
            using (var writer = new IndexWriter(directory, new IndexWriterConfig
            {
                MaxBufferedDocs = 1000, MergePolicy = NoMergePolicy.Instance,
                UseCompoundFile = compound, DurableCommits = true,
            }))
            {
                int next = 0;
                foreach (int size in SegmentSizes)
                {
                    for (int i = 0; i < size; i++)
                        writer.AddDocument(ToDocument(documents[next++]));
                    writer.Commit();
                }

                foreach (string id in deleted)
                    writer.DeleteDocuments(new TermQuery("id", id));
                writer.Commit();
            }

            var queries = new (string Name, Query Query)[]
            {
                ("term-common", new TermQuery("body", "common")),
                ("term-rare", new TermQuery("body", "zenith")),
                ("term-repeated", new TermQuery("body", "echo")),
                ("term-unique", new TermQuery("body", "unique0119")),
                ("phrase", new PhraseQuery("body", "quick", "brown")),
                ("phrase-slop", new PhraseQuery("body", 2, "lazy", "dog")),
                ("phrase-repeated", new PhraseQuery("body", "echo", "echo")),
                ("boolean", Boolean(("body", "river", Occur.Must), ("body", "stone", Occur.Should), ("tag", "tag-2", Occur.MustNot))),
                ("prefix", new PrefixQuery("body", "har")),
                ("fuzzy", new FuzzyQuery("body", "lanterm", 1)),
                ("docs-only", new TermQuery("tag", "tag-3")),
                ("mixed-term", new TermQuery("mixed", "alpha")),
                ("mixed-phrase", new PhraseQuery("mixed", "alpha", "beta")),
                ("id", new TermQuery("id", "doc-0042")),
                ("int64-range", new Int64RangeQuery("year", 1990, 2005)),
            };

            object[] results;
            using (var directory = new MMapDirectory(path))
            using (var searcher = new IndexSearcher(directory))
            {
                results = queries.Select(entry =>
                {
                    var hits = searcher.Search(entry.Query, 1000).ScoreDocs;
                    return (object)new
                    {
                        entry.Name,
                        Hits = hits.Select(hit => new
                        {
                            Id = searcher.GetStoredFields(hit.DocId)["id"].Single(),
                            ScoreBits = BitConverter.SingleToInt32Bits(hit.Score),
                        }).ToArray(),
                    };
                }).ToArray();
            }

            var manifest = new
            {
                FixtureFormatVersion = 1, LeanCorpusPackageVersion = packageVersion, GenerationSeed = Seed,
                GeneratorFramework = "net10.0", Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                Layout = layout, IsCompound = compound, SegmentSizes, DeletedIds = deleted,
                LogicalDocumentCount = documents.Length,
                Documents = documents.Select(document => new
                {
                    document.Id, document.Body, document.Tag, document.Mixed, document.MixedAnalysed, document.Year, document.Price,
                }).ToArray(),
                Queries = results,
                Files = Directory.GetFiles(path).Order(StringComparer.Ordinal).Select(file => new
                {
                    Name = Path.GetFileName(file), Length = new FileInfo(file).Length, Sha256 = FixtureOutput.Sha256(File.ReadAllBytes(file)),
                }).ToArray(),
            };
            File.WriteAllText(Path.Combine(outputRoot, $"{packageVersion}-postings-{layout}.manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Console.WriteLine($"Generated {layout}: {documents.Length} documents in {SegmentSizes.Length} segments, {deleted.Length} deletions.");
        }
    }

    private static PostingsDocument[] BuildDocuments()
    {
        var random = new Random(Seed); // NOSONAR S2245: seeded for a reproducible fixture, not for security.
        int total = SegmentSizes.Sum();
        var documents = new PostingsDocument[total];
        for (int i = 0; i < total; i++)
        {
            var words = new List<string> { "common" };
            int length = 4 + random.Next(12);
            for (int w = 0; w < length; w++)
                words.Add(Vocabulary[random.Next(Vocabulary.Length)]);
            if (i % 5 == 0) words.AddRange(["echo", "echo", "echo"]);
            if (i % 17 == 0) words.Add($"unique{i:0000}");
            documents[i] = new PostingsDocument(
                $"doc-{i:0000}",
                string.Join(' ', words),
                $"tag-{i % 4}",
                i % 2 == 0 ? "alpha beta gamma" : "alpha",
                i % 2 == 0,
                1980 + i % 40,
                Math.Round(random.NextDouble() * 100, 2));
        }

        return documents;
    }

    private static LeanDocument ToDocument(PostingsDocument expected)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", expected.Id, stored: true));
        document.Add(new TextField("body", expected.Body, stored: true));
        document.Add(new StringField("tag", expected.Tag, stored: false, boost: 1f, storeDocValues: true, indexOptions: FieldIndexOptions.DocsOnly));
        // The same field name with and without positions gives the term "alpha" positions in some documents only.
        if (expected.MixedAnalysed)
            document.Add(new TextField("mixed", expected.Mixed, stored: false));
        else
            document.Add(new StringField("mixed", expected.Mixed, stored: false));
        document.Add(new Int64Field("year", expected.Year));
        document.Add(new NumericField("price", expected.Price));
        return document;
    }

    private static BooleanQuery Boolean(params (string Field, string Term, Occur Occur)[] clauses)
    {
        var query = new BooleanQuery();
        foreach (var (field, term, occur) in clauses)
            query.Add(new TermQuery(field, term), occur);
        return query;
    }

    private sealed record PostingsDocument(string Id, string Body, string Tag, string Mixed, bool MixedAnalysed, long Year, double Price);
}
