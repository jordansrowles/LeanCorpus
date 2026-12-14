using Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>Reads a saved replay supplied through <c>CHAOS_REPLAY_FILE</c>.</summary>
internal static class ChaosReplayFile
{
    internal const string Variable = "CHAOS_REPLAY_FILE";
    private const int MaximumFileBytes = 65_536;

    /// <summary>
    /// Returns the saved replay when the variable names one of the requested kind, otherwise
    /// <c>null</c>. A relative path is refused so that the working directory cannot select the input.
    /// </summary>
    internal static ChaosReplayEnvelope? TryRead(ChaosReplayKind kind, ChaosExecutionLimits? limits = null)
    {
        string? path = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException($"{Variable} must be an absolute path.");
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > MaximumFileBytes)
            throw new InvalidDataException($"{Variable} must name a regular replay file of at most 64 KiB.");
        var replay = ChaosReplayEnvelope.Parse(File.ReadAllText(path), limits ?? new());
        return replay.Kind == kind ? replay : null;
    }
}
