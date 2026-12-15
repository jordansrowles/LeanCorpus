namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;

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
