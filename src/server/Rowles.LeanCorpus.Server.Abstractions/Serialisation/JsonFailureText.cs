using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Serialisation;

/// <summary>Says what is wrong with a caller's JSON without the type names <see cref="JsonException"/> messages contain.</summary>
public static class JsonFailureText
{
    /// <summary>Describes a syntax error by its position, and a value of the wrong shape by its path.</summary>
    /// <param name="exception">The exception from reading the caller's JSON.</param>
    public static string Describe(JsonException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // The reader's own errors have no path and quote at most one character of the caller's text.
        if (exception.Path is null)
            return exception.Message;
        string problem = exception.InnerException is JsonException { Path: null } syntax ? syntax.Message : "The value is not one this request accepts.";
        return exception.Path is "" or "$" ? problem : $"At '{exception.Path}': {problem}";
    }
}
