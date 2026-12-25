namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed record StrykerCommandOptions(
    string? RepositoryPath,
    bool List = false,
    string? File = null,
    bool All = false,
    bool Serial = false,
    bool DryRun = false,
    string? Area = null,
    int? Concurrency = null,
    bool Chaos = false);
