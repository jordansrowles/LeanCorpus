namespace Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

/// <summary>Starts a codec migration of an index's files to the current format versions.</summary>
/// <param name="IndexName">The index to migrate.</param>
/// <param name="DryRun">Only plan the migration. When false the index is taken offline while files are rewritten.</param>
public sealed record StartCodecMigrationRequest(string IndexName, bool DryRun = true);
