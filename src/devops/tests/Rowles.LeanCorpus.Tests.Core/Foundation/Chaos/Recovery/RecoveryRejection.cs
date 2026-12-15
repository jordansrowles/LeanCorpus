namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Recovery;

internal sealed record RecoveryRejection(int Generation, string Reason, string? FileName);
