using Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Client;

/// <summary>Builds typed <see cref="Query"/> messages.</summary>
public static class Queries
{
    /// <summary>Parses query-string syntax, for example <c>title:search AND year:2026</c>.</summary>
    public static Query QueryString(string text, string? defaultField = null)
    {
        QueryStringQuery query = new() { Text = text };
        if (defaultField is not null)
            query.DefaultField = defaultField;
        return new Query { QueryString = query };
    }

    /// <summary>Matches an exact indexed term.</summary>
    public static Query Term(string field, string value) => new() { Term = new TermQuery { Field = field, Value = value } };

    /// <summary>Matches terms starting with <paramref name="prefix"/>.</summary>
    public static Query Prefix(string field, string prefix) => new() { Prefix = new PrefixQuery { Field = field, Prefix = prefix } };

    /// <summary>Matches a wildcard pattern (<c>*</c> and <c>?</c>).</summary>
    public static Query Wildcard(string field, string pattern) => new() { Wildcard = new WildcardQuery { Field = field, Pattern = pattern } };

    /// <summary>Matches a regular expression.</summary>
    public static Query Regexp(string field, string pattern) => new() { Regexp = new RegexpQuery { Field = field, Pattern = pattern } };

    /// <summary>Matches terms in sequence, with up to <paramref name="slop"/> positions between them.</summary>
    public static Query Phrase(string field, IEnumerable<string> terms, int slop = 0)
    {
        PhraseQuery query = new() { Field = field, Slop = slop };
        query.Terms.AddRange(terms);
        return new Query { Phrase = query };
    }

    /// <summary>Combines clauses.</summary>
    public static Query Boolean(IEnumerable<Query>? must = null, IEnumerable<Query>? should = null, IEnumerable<Query>? mustNot = null, int? minimumShouldMatch = null)
    {
        BooleanQuery query = new();
        if (must is not null) query.Must.AddRange(must);
        if (should is not null) query.Should.AddRange(should);
        if (mustNot is not null) query.MustNot.AddRange(mustNot);
        if (minimumShouldMatch is { } minimum) query.MinimumShouldMatch = minimum;
        return new Query { Boolean = query };
    }

    /// <summary>Finds the nearest vectors, optionally restricted by a filter query.</summary>
    public static Query Vector(string field, IEnumerable<float> vector, int candidateCount, Query? filter = null)
    {
        VectorQuery query = new() { Field = field, CandidateCount = candidateCount, Filter = filter };
        query.Vector.AddRange(vector);
        return new Query { Vector = query };
    }
}
