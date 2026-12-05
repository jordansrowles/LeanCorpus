using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf;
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

/// <summary>Converts documents to and from the UTF-8 JSON bytes the API carries.</summary>
public static class DocumentJson
{
    /// <summary>Wraps a JSON object string.</summary>
    public static ByteString FromJson(string json) => ByteString.CopyFromUtf8(json);

    /// <summary>Serialises a value with source-generated metadata (Native AOT safe).</summary>
    public static ByteString From<T>(T value, JsonTypeInfo<T> typeInfo) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    /// <summary>Deserialises a document with source-generated metadata (Native AOT safe).</summary>
    public static T? To<T>(ByteString json, JsonTypeInfo<T> typeInfo) => json.IsEmpty ? default : JsonSerializer.Deserialize(json.Span, typeInfo);

    /// <summary>Returns the document as a JSON string, or an empty string when the hit carried none.</summary>
    public static string ToJson(ByteString json) => json.IsEmpty ? string.Empty : Encoding.UTF8.GetString(json.Span);

    /// <summary>Creates an index operation.</summary>
    public static DocumentOperation Index(string documentId, string json) =>
        new() { Kind = DocumentOperationKind.DocumentOperationIndex, DocumentId = documentId, DocumentJson = FromJson(json) };

    /// <summary>Creates a delete operation.</summary>
    public static DocumentOperation Delete(string documentId) =>
        new() { Kind = DocumentOperationKind.DocumentOperationDelete, DocumentId = documentId };
}
