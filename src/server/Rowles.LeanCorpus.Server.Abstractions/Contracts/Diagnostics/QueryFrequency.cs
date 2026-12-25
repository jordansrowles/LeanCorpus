using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Diagnostics;

/// <summary>A query and how often it was run.</summary>
public sealed record QueryFrequency(JsonElement Query, long Count);
