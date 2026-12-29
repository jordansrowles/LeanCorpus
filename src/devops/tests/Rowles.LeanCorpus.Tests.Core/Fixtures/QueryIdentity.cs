namespace Rowles.LeanCorpus.Tests.Core.Fixtures;

/// <summary>Checks which queries count as the same query.</summary>
internal static class QueryIdentity
{
    /// <summary>Two queries made the same way are equal, and none of the others equals them.</summary>
    public static void AssertEquality(Func<Query> make, params Query[] others)
    {
        Query query = make();
        Assert.Equal(query, make());
        Assert.Equal(query.GetHashCode(), make().GetHashCode());
        Assert.All(others, other =>
        {
            Assert.NotEqual(query, other);
            Assert.NotEqual(other, query);
        });
    }

    /// <summary>A result stored for a query is found by one made the same way, and by none of the others.</summary>
    public static void AssertCached(Func<Query> make, params Query[] others)
    {
        var cache = new QueryCache(50);
        cache.Put(make(), 5, new TopDocs(1, [new ScoreDoc(7, 0.5f)]));

        Assert.Equal(7, Assert.Single(cache.TryGet(make(), 5)!.ScoreDocs).DocId);
        Assert.All(others, other => Assert.Null(cache.TryGet(other, 5)));
        Assert.Null(cache.TryGet(make(), 6));
    }
}
