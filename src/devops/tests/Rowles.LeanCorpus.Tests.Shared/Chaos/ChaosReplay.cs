using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos;

// Common chaos engine. It must not reference LeanCorpus, xUnit, FsCheck or the test
// platform, so that it can be extracted once a second consumer exists (#126 D1).

internal enum MutationKind { Truncate, FlipBit, Overwrite, Delete, Insert, Duplicate, Append }

/// <summary>Selects the adapter that can rebuild and execute a replay.</summary>
internal enum ChaosReplayKind { Codec, Frame, Format, Storage, Recovery, TwoPhaseCommit, Restore, Publication }

internal sealed record ChaosExecutionLimits(
    int MaximumBytes = 1_048_576,
    int MaximumSteps = 256,
    int MaximumCommands = 256,
    int MaximumCommandLength = 128,
    int MaximumDocumentBytes = 65_536);

internal readonly record struct ChaosCaseId(string Format, string Region, string Scenario);

/// <summary>Identifies the exact bytes a mutation plan was generated against.</summary>
internal sealed record ChaosInputIdentity(int Length, string Sha256)
{
    internal static ChaosInputIdentity Of(ReadOnlySpan<byte> input) =>
        new(input.Length, Convert.ToHexString(SHA256.HashData(input)));
}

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

internal sealed record ChaosIoPlan(long? Budget, ChaosIoRule[] Rules);

internal sealed record ByteMutation(MutationKind Kind, int Offset, int Length, byte[] Payload)
{
    internal byte[] Apply(ReadOnlySpan<byte> source, int maximumBytes)
    {
        if ((uint)Offset > (uint)source.Length || Length < 0 || source.Length > maximumBytes)
            throw new InvalidDataException("Mutation offset is outside the input.");
        int removed = Kind switch
        {
            MutationKind.Truncate => source.Length - Offset,
            MutationKind.FlipBit => 1,
            MutationKind.Overwrite or MutationKind.Delete => Length,
            MutationKind.Insert or MutationKind.Append or MutationKind.Duplicate => 0,
            _ => throw new InvalidDataException("Unknown mutation.")
        };
        if (removed > source.Length - Offset || (Kind == MutationKind.Append && Offset != source.Length) ||
            (Kind == MutationKind.Duplicate && Length > source.Length - Offset))
            throw new InvalidDataException("Mutation exceeds the region.");
        ReadOnlySpan<byte> replacement = Kind switch
        {
            MutationKind.FlipBit when Payload.Length == 1 && Payload[0] < 8 =>
                new byte[] { (byte)(source[Offset] ^ (1 << Payload[0])) },
            MutationKind.Overwrite when Payload.Length == Length => Payload,
            MutationKind.Insert or MutationKind.Append => Payload,
            MutationKind.Duplicate => source.Slice(Offset, Length),
            MutationKind.Delete or MutationKind.Truncate => default,
            _ => throw new InvalidDataException("Invalid mutation payload.")
        };
        int size = checked(source.Length - removed + replacement.Length);
        if (size > maximumBytes)
            throw new InvalidDataException("Mutation exceeds the byte budget.");
        var result = new byte[size];
        source[..Offset].CopyTo(result);
        replacement.CopyTo(result.AsSpan(Offset));
        source[(Offset + removed)..].CopyTo(result.AsSpan(Offset + replacement.Length));
        return result;
    }
}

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

[JsonSourceGenerationOptions(UseStringEnumConverter = true, WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ChaosReplayEnvelope))]
internal sealed partial class ChaosJson : JsonSerializerContext { }
