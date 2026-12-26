using System.Globalization;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>Documents known by a number in their stored <c>id</c> field, and what a search finds of them.</summary>
internal static class NumberedDocuments
{
    internal static LeanDocument NewDocument(int number)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", number.ToString("D2", CultureInfo.InvariantCulture), stored: true));
        return document;
    }

    /// <summary>The query finds exactly the documents with these numbers, and counts them.</summary>
    internal static void AssertMatches(IndexSearcher searcher, Query query, IEnumerable<int> expected)
    {
        var results = searcher.Search(query, 200);
        string[] names = [.. expected.Select(static n => n.ToString("D2", CultureInfo.InvariantCulture))];
        Assert.Equal(names, Ids(searcher, results));
        Assert.Equal(names.Length, results.TotalHits);
    }

    /// <summary>The stored ids of these results, in order of the id.</summary>
    internal static string[] Ids(IndexSearcher searcher, TopDocs results) =>
        [.. results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).Order(StringComparer.Ordinal)];

    /// <summary>The numbers of all documents in the index at this path, in order.</summary>
    internal static int[] Ids(string path)
    {
        using var directory = new MMapDirectory(path);
        using var searcher = new IndexSearcher(directory);
        var top = searcher.Search(new MatchAllDocsQuery(), 10_000, TestContext.Current.CancellationToken);
        return [.. top.ScoreDocs
            .Select(hit => int.Parse(searcher.GetStoredFields(hit.DocId)["id"][0], CultureInfo.InvariantCulture))
            .Order()];
    }
}
