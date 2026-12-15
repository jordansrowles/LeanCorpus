namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed record CiPlanOptions(string? RepositoryPath, string Base, string Head, string Profile);
