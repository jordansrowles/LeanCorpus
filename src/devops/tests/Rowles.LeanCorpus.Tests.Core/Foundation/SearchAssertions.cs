namespace Rowles.LeanCorpus.Tests.Core.Foundation;

/// <summary>Checks which documents a search finds, and not only how many.</summary>
internal static class SearchAssertions
{
    /// <summary>The search found exactly these documents, in any order, and returned them all.</summary>
    public static void AssertDocuments(this TopDocs results, params int[] expected)
    {
        Assert.Equal(expected.Order(), results.ScoreDocs.Select(static hit => hit.DocId).Order());
        Assert.Equal(expected.Length, results.TotalHits);
    }

    /// <summary>The search returned exactly these documents, best first.</summary>
    public static void AssertRanking(this TopDocs results, params int[] expected)
        => Assert.Equal(expected, results.ScoreDocs.Select(static hit => hit.DocId));

    /// <summary>The query finds exactly these documents.</summary>
    public static void AssertFinds(this IndexSearcher searcher, Query query, params int[] expected)
        => searcher.Search(query, 10_000, TestContext.Current.CancellationToken).AssertDocuments(expected);

    /// <summary>The first stored value of a field in every document that the query finds, in ordinal order.</summary>
    public static string[] Stored(this IndexSearcher searcher, Query query, string field)
    {
        var results = searcher.Search(query, 100_000, TestContext.Current.CancellationToken);
        Assert.Equal(results.TotalHits, results.ScoreDocs.Length);
        return [.. results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)[field][0]).Order(StringComparer.Ordinal)];
    }
}
