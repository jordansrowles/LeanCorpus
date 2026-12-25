using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;

/// <summary>One document read by identifier.</summary>
/// <param name="DocumentId">The requested identifier.</param>
/// <param name="Found">Whether the document is in the latest visible snapshot.</param>
/// <param name="Document">The document as it was indexed, when found.</param>
public sealed record DocumentResponse(string DocumentId, bool Found, JsonElement? Document);
