namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

internal sealed record ChaosIoPlan(long? Budget, ChaosIoRule[] Rules);
