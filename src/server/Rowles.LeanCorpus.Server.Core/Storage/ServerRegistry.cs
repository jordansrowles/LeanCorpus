namespace Rowles.LeanCorpus.Server.Core.Storage;

/// <summary>Persists the local index registrations and registry format version.</summary>
/// <summary>The persisted registry: registered indexes and the aliases that resolve to them.</summary>
/// <param name="Indices">The registered indexes.</param>
/// <param name="FormatVersion">The registry format.</param>
/// <param name="Aliases">Alias names and the index each resolves to; absent in registries written before aliases.</param>
public sealed record ServerRegistry(IReadOnlyList<IndexRegistration> Indices, int FormatVersion = 1, IReadOnlyDictionary<string, string>? Aliases = null);
