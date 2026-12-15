namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>An engine-neutral I/O rule. Adapters map the names onto their own vocabulary.</summary>
internal sealed record ChaosIoRule(
    string Operation,
    string Effect,
    string Suffix,
    int Occurrence = 1,
    int Bytes = 0,
    string? After = null,
    string? RelativePath = null,
    long? Start = null,
    long? End = null);
