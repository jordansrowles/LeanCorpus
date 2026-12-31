using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;

/// <summary>Names one document, for calls whose only argument is a document identifier.</summary>
/// <param name="DocumentId">The document identifier.</param>
public sealed record DocumentInput(string DocumentId);

/// <summary>Names one search session, for calls whose only argument is its identifier.</summary>
/// <param name="SessionId">The session identifier returned when the session was opened.</param>
public sealed record SessionInput(string SessionId);

/// <summary>Names one index, for calls whose only argument is an index name.</summary>
/// <param name="IndexName">The index name.</param>
public sealed record IndexInput(string IndexName);

/// <summary>Names one long-running operation.</summary>
/// <param name="OperationId">The operation identifier.</param>
public sealed record OperationInput(string OperationId);

/// <summary>Source-generated serialisation for the workbench's own single-value requests.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DocumentInput))]
[JsonSerializable(typeof(SessionInput))]
[JsonSerializable(typeof(OperationInput))]
[JsonSerializable(typeof(IndexInput))]
internal sealed partial class WorkbenchJsonContext : JsonSerializerContext;
