using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

/// <summary>The precision a DateTime field keeps; finer parts of a value are truncated when indexed and queried.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DateResolution>))]
public enum DateResolution
{
    /// <summary>Milliseconds (the default).</summary>
    Milliseconds,
    /// <summary>Whole seconds.</summary>
    Seconds,
    /// <summary>Whole minutes.</summary>
    Minutes,
    /// <summary>Whole hours.</summary>
    Hours,
    /// <summary>Whole UTC days.</summary>
    Days,
}
