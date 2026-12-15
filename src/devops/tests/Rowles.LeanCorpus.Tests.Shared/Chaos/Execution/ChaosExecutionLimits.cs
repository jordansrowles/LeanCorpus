namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;

internal sealed record ChaosExecutionLimits(
    int MaximumBytes = 1_048_576,
    int MaximumSteps = 256,
    int MaximumCommands = 256,
    int MaximumCommandLength = 128,
    int MaximumDocumentBytes = 65_536);
