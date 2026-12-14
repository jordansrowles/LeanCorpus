using System.Buffers;
using System.Text.Json;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

/// <summary>
/// A versioned, executable failure description. Byte steps, segment ends, an I/O plan and a
/// command sequence are all optional so that one format covers codec, frame, storage and model
/// replays. The envelope never carries an absolute path: adapters rebuild fixtures in owned roots.
/// </summary>
internal sealed record ChaosReplayEnvelope(int Version, ChaosCaseId Id, ByteMutation[] Steps, int[] SegmentEnds)
{
    internal const int CurrentVersion = 1;

    public ChaosReplayKind Kind { get; init; } = ChaosReplayKind.Codec;

    /// <summary>The persistent format version the plan targets, when the target is versioned.</summary>
    public int? TargetVersion { get; init; }

    /// <summary>The original input. A replay against different bytes fails as a changed fixture.</summary>
    public ChaosInputIdentity? Input { get; init; }

    public ChaosIoPlan? Io { get; init; }

    public string[]? Commands { get; init; }

    internal string Serialise() => JsonSerializer.Serialize(this, ChaosJson.Default.ChaosReplayEnvelope);

    internal static ChaosReplayEnvelope Parse(string json) => Parse(json, new());

    internal static ChaosReplayEnvelope Parse(string json, ChaosExecutionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(json);
        ChaosReplayEnvelope? replay;
        try
        {
            replay = JsonSerializer.Deserialize(json, ChaosJson.Default.ChaosReplayEnvelope);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The replay is not valid JSON.", error);
        }
        if (replay is null || replay.Steps is null || replay.SegmentEnds is null)
            throw new InvalidDataException("Invalid or unsupported replay.");
        replay.Validate(limits);
        return replay;
    }

    /// <summary>Rejects unsupported versions, unbounded plans and paths that could leave an owned root.</summary>
    internal void Validate(ChaosExecutionLimits limits)
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported replay version {Version}.");
        if (!Enum.IsDefined(Kind) || string.IsNullOrWhiteSpace(Id.Format) || Id.Region is null || Id.Scenario is null)
            throw new InvalidDataException("The replay does not identify its target.");
        if (Steps.Length > limits.MaximumSteps || SegmentEnds.Length > limits.MaximumSteps)
            throw new InvalidDataException("The replay exceeds its step budget.");
        long payload = 0;
        foreach (var step in Steps)
        {
            if (step is null || step.Payload is null || !Enum.IsDefined(step.Kind) || step.Offset < 0 || step.Length < 0)
                throw new InvalidDataException("The replay contains an invalid mutation.");
            payload += step.Payload.Length;
        }
        if (payload > limits.MaximumBytes || Input is { Length: < 0 } || Input?.Length > limits.MaximumBytes ||
            Input is { Sha256.Length: not 64 })
            throw new InvalidDataException("The replay exceeds its byte budget.");
        if (Commands is { } commands && (commands.Length > limits.MaximumCommands ||
            commands.Any(command => string.IsNullOrWhiteSpace(command) || command.Length > limits.MaximumCommandLength)))
            throw new InvalidDataException("The replay exceeds its command budget.");
        if (Io is { } io)
        {
            if (io.Rules is null || io.Rules.Length > limits.MaximumSteps || io.Budget < 0)
                throw new InvalidDataException("The replay contains an invalid I/O plan.");
            foreach (var rule in io.Rules)
            {
                if (rule is null || rule.Occurrence < 1 || rule.Bytes < 0 || rule.Suffix is null ||
                    rule.Start < 0 || rule.End < rule.Start || !IsContainedRelativePath(rule.RelativePath))
                    throw new InvalidDataException("The replay contains an invalid or escaping I/O rule.");
            }
        }
    }

    internal static bool IsContainedRelativePath(string? path)
    {
        if (path is null)
            return true;
        if (path.Length == 0 || Path.IsPathRooted(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            path.Contains(':'))
            return false;
        return path.Split('/', '\\').All(part => part.Length > 0 && part is not "." and not "..");
    }

    internal ReadOnlySequence<byte> ReplaySequence(byte[] input, ChaosExecutionLimits limits) =>
        Split(Replay(input, limits), SegmentEnds);

    /// <summary>Splits bytes into a multi-segment sequence ending each segment at the given offsets.</summary>
    internal static ReadOnlySequence<byte> Split(byte[] bytes, int[] ends)
    {
        if (ends.Length == 0)
            return new ReadOnlySequence<byte>(bytes);
        var first = new Segment(bytes.AsMemory(0, ends[0]));
        var last = first;
        int offset = ends[0];
        foreach (int end in ends.AsSpan(1))
        {
            last = last.Append(bytes.AsMemory(offset, end - offset));
            offset = end;
        }
        if (offset < bytes.Length)
            last = last.Append(bytes.AsMemory(offset));
        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        internal Segment(ReadOnlyMemory<byte> bytes) => Memory = bytes;

        internal Segment Append(ReadOnlyMemory<byte> bytes)
        {
            var next = new Segment(bytes) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    internal byte[] Replay(byte[] input, ChaosExecutionLimits limits)
    {
        Validate(limits);
        if (input.Length > limits.MaximumBytes)
            throw new InvalidDataException("The replay input exceeds its byte budget.");
        if (Input is { } identity && identity != ChaosInputIdentity.Of(input))
            throw new InvalidDataException("The replay input changed since the plan was generated.");
        foreach (var step in Steps)
            input = step.Apply(input, limits.MaximumBytes);
        int previous = 0;
        foreach (int end in SegmentEnds)
        {
            if (end <= previous || end > input.Length)
                throw new InvalidDataException("Invalid segment boundary.");
            previous = end;
        }
        return input;
    }
}
