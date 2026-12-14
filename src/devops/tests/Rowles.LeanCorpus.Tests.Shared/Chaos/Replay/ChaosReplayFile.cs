using Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>Reads a saved replay supplied through <c>CHAOS_REPLAY_FILE</c>.</summary>
internal static class ChaosReplayFile
{
    internal const string Variable = "CHAOS_REPLAY_FILE";
    private const int MaximumFileBytes = 65_536;

    /// <summary>Only an absent variable selects the built-in regression case.</summary>
    internal static ChaosReplayEnvelope? TryRead(ChaosReplayKind kind, ChaosExecutionLimits? limits = null) =>
        Read(Environment.GetEnvironmentVariable(Variable), kind, limits);

    internal static ChaosReplayEnvelope? Read(string? path, ChaosReplayKind kind, ChaosExecutionLimits? limits = null)
    {
        if (path is null)
            return null;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException($"{Variable} must be an absolute path.");
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > MaximumFileBytes)
            throw new InvalidDataException($"{Variable} must name a regular replay file of at most 64 KiB.");
        var replay = ChaosReplayEnvelope.Parse(File.ReadAllText(path), limits ?? new());
        if (replay.Kind != kind)
            throw new InvalidDataException($"Expected {kind}, received {replay.Kind}. Use test core --replay to select the consumer.");
        return replay;
    }
}
