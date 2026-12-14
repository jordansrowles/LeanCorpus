namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>Selects the adapter that can rebuild and execute a replay.</summary>
internal enum ChaosReplayKind { Codec, Frame, Format, Storage, Recovery, TwoPhaseCommit, Restore, Publication }
