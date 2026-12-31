using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

/// <summary>How suggestions are produced.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SuggestMode>))]
public enum SuggestMode
{
    /// <summary>Spelling corrections for each analysed token, from indexed terms within an edit distance.</summary>
    Term,

    /// <summary>Completions of the last analysed token, from indexed terms with that prefix.</summary>
    Completion,
}
