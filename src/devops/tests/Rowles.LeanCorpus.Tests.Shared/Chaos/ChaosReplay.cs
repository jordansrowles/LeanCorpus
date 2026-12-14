using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos;

internal enum MutationKind { Truncate, FlipBit, Overwrite, Delete, Insert, Duplicate, Append }

internal sealed record ChaosExecutionLimits(int MaximumBytes = 1_048_576, int MaximumSteps = 256);

internal readonly record struct ChaosCaseId(string Format, string Region, string Scenario);

internal sealed record ByteMutation(MutationKind Kind, int Offset, int Length, byte[] Payload)
{
    internal byte[] Apply(ReadOnlySpan<byte> source, int maximumBytes)
    {
        if ((uint)Offset > (uint)source.Length || Length < 0 || source.Length > maximumBytes)
            throw new ArgumentOutOfRangeException(nameof(Offset));
        int removed = Kind switch
        {
            MutationKind.Truncate => source.Length - Offset,
            MutationKind.FlipBit => 1,
            MutationKind.Overwrite or MutationKind.Delete => Length,
            MutationKind.Insert or MutationKind.Append or MutationKind.Duplicate => 0,
            _ => throw new InvalidDataException("Unknown mutation.")
        };
        if (removed > source.Length - Offset || (Kind == MutationKind.Append && Offset != source.Length))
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

internal sealed record ChaosReplayEnvelope(int Version, ChaosCaseId Id, ByteMutation[] Steps, int[] SegmentEnds)
{
    internal string Serialise() => JsonSerializer.Serialize(this, ChaosJson.Default.ChaosReplayEnvelope);

    internal static ChaosReplayEnvelope Parse(string json) =>
        JsonSerializer.Deserialize(json, ChaosJson.Default.ChaosReplayEnvelope) is { Version: 1, Steps: not null, SegmentEnds: not null } replay
            ? replay : throw new InvalidDataException("Invalid or unsupported replay.");

    internal ReadOnlySequence<byte> ReplaySequence(byte[] input, ChaosExecutionLimits limits)
    {
        byte[] bytes = Replay(input, limits);
        if (SegmentEnds.Length == 0)
            return new ReadOnlySequence<byte>(bytes);
        var first = new Segment(bytes.AsMemory(0, SegmentEnds[0]));
        var last = first;
        int offset = SegmentEnds[0];
        foreach (int end in SegmentEnds.AsSpan(1))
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
        if (Version != 1 || Steps.Length > limits.MaximumSteps || SegmentEnds.Length > limits.MaximumSteps || input.Length > limits.MaximumBytes)
            throw new InvalidDataException("Invalid replay or execution budget.");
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

[JsonSerializable(typeof(ChaosReplayEnvelope))]
internal sealed partial class ChaosJson : JsonSerializerContext { }
