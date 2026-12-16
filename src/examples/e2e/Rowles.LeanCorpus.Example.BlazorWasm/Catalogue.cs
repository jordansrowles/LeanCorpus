using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Example.BlazorWasm;

[SupportedOSPlatform("browser")]
public static partial class Catalogue
{
    [JSExport]
    public static void Build()
    {
        using var directory = new MMapDirectory("/catalogue");
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        foreach (string title in new[] { "Browser search guide", "Browser indexing guide", "Desktop search guide" })
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", title));
            writer.AddDocument(document);
        }
        writer.Commit();
    }

    [JSExport]
    public static string Search(string word)
    {
        using var directory = new MMapDirectory("/catalogue");
        using var searcher = new IndexSearcher(directory);
        var results = searcher.Search(new TermQuery("body", word.Trim().ToLowerInvariant()), 10);
        return string.Join("\n", results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["body"][0]));
    }
}
