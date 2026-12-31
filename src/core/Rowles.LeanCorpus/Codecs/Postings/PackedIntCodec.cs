using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Rowles.LeanCorpus.Codecs.Postings;

/// <summary>
/// Frame-of-Reference bit-packing codec for blocks of 128 integers.
/// Packs values using the minimum number of bits needed for the largest value in the block.
/// <para>
/// Output format: <c>[numBits : 1 byte][packed data : numBits × 16 bytes]</c>.
/// When <c>numBits</c> is 0 (all values are zero) the output is a single byte.
/// </para>
/// </summary>
public static class PackedIntCodec
{
    /// <summary>Number of integers processed per block.</summary>
    public const int BlockSize = 128;

    /// <summary>
    /// Computes the number of bits needed to represent the maximum value in the span.
    /// Returns 0 if all values are 0.
    /// </summary>
    public static int BitsRequired(ReadOnlySpan<int> values)
    {
#if NET11_0_OR_GREATER
        // .NET 11 guarantees SSE4.2/POPCNT — use unconditional Vector128 path.
        // Try Vector256 (AVX2) first for 8 ints per iteration.
        if (Vector256.IsHardwareAccelerated && values.Length >= Vector256<int>.Count)
        {
            ref int valuesRef = ref MemoryMarshal.GetReference(values);
            var orVec = Vector256<int>.Zero;
            int i = 0;

            for (; i + Vector256<int>.Count <= values.Length; i += Vector256<int>.Count)
            {
                var v = Vector256.LoadUnsafe(ref valuesRef, (nuint)i);
                orVec = Vector256.BitwiseOr(orVec, v);
            }

            // Reduce 256 → scalar via two 128-bit halves
            var lo = orVec.GetLower();
            var hi = orVec.GetUpper();
            var combined = Vector128.BitwiseOr(lo, hi);
            int ored = combined[0] | combined[1] | combined[2] | combined[3];

            for (; i < values.Length; i++)
                ored |= values[i];

            return ored == 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)ored);
        }

        // Fallback to Vector128 (unconditional on .NET 11)
        if (values.Length >= Vector128<int>.Count)
        {
            ref int valuesRef = ref MemoryMarshal.GetReference(values);
            var orVec = Vector128<int>.Zero;
            int i = 0;

            for (; i + Vector128<int>.Count <= values.Length; i += Vector128<int>.Count)
            {
                var v = Vector128.LoadUnsafe(ref valuesRef, (nuint)i);
                orVec = Vector128.BitwiseOr(orVec, v);
            }

            int ored = orVec[0] | orVec[1] | orVec[2] | orVec[3];

            for (; i < values.Length; i++)
                ored |= values[i];

            return ored == 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)ored);
        }
#else
        // .NET 10: runtime check before using SIMD
        if (Vector128.IsHardwareAccelerated && values.Length >= Vector128<int>.Count)
        {
            ref int valuesRef = ref MemoryMarshal.GetReference(values);
            var orVec = Vector128<int>.Zero;
            int i = 0;

            for (; i + Vector128<int>.Count <= values.Length; i += Vector128<int>.Count)
            {
                var v = Vector128.LoadUnsafe(ref valuesRef, (nuint)i);
                orVec = Vector128.BitwiseOr(orVec, v);
            }

            int ored = orVec[0] | orVec[1] | orVec[2] | orVec[3];

            for (; i < values.Length; i++)
                ored |= values[i];

            return ored == 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)ored);
        }
#endif

        // Scalar fallback
        int or = 0;
        for (int i = 0; i < values.Length; i++)
            or |= values[i];

        return or == 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)or);
    }

    /// <summary>
    /// Packs <see cref="BlockSize"/> values into minimum-width bit-packed format.
    /// Returns the number of bytes written to <paramref name="output"/>.
    /// </summary>
    /// <remarks>
    /// The first byte of <paramref name="output"/> contains <c>numBits</c>.
    /// Remaining bytes hold the tightly packed data (<c>numBits × 16</c> bytes).
    /// When all values are zero, only 1 byte is written.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int Pack(ReadOnlySpan<int> values, Span<byte> output)
    {
        if (values.Length < BlockSize)
            throw new ArgumentException($"Input must contain at least {BlockSize} values.", nameof(values));

        int numBits = BitsRequired(values[..BlockSize]);
        output[0] = (byte)numBits;

        if (numBits == 0)
            return 1;

        int totalDataBytes = numBits * 16; // numBits × 128 / 8
        if (output.Length < 1 + totalDataBytes)
            throw new ArgumentException("Output buffer is too small.", nameof(output));

        if (Vector128.IsHardwareAccelerated && numBits == 8)
        {
            Pack8(values, output);
            return 1 + totalDataBytes;
        }

        ulong buffer = 0;
        int bufferedBits = 0;
        int pos = 1;

        for (int i = 0; i < BlockSize; i++)
        {
            buffer |= ((ulong)(uint)values[i]) << bufferedBits;
            bufferedBits += numBits;

            // Flush complete bytes from the accumulator.
            while (bufferedBits >= 8)
            {
                output[pos++] = (byte)buffer;
                buffer >>= 8;
                bufferedBits -= 8;
            }
        }

        // 128 × numBits is always a multiple of 8, so no trailing bits remain.
        return 1 + totalDataBytes;
    }

    /// <summary>
    /// Unpacks bit-packed data into <see cref="BlockSize"/> integer values.
    /// <paramref name="numBits"/> is the bit width per value (0–32).
    /// </summary>
    /// <remarks>
    /// The <paramref name="input"/> span must point past the 1-byte header written by
    /// <see cref="Pack"/>; the caller is responsible for reading that header to obtain
    /// <paramref name="numBits"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Unpack(ReadOnlySpan<byte> input, int numBits, Span<int> output)
    {
        if (output.Length < BlockSize)
            throw new ArgumentException($"Output must have space for at least {BlockSize} values.", nameof(output));

        if (numBits == 0)
        {
            output[..BlockSize].Clear();
            return;
        }

        if (numBits is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(numBits), "Bit width must be between 1 and 32.");
        // The vector routes read a whole block without looking at the length again.
        if (input.Length < numBits * (BlockSize / 8))
            throw new ArgumentException($"Input must hold {numBits * (BlockSize / 8)} bytes for {BlockSize} values of {numBits} bits.", nameof(input));

        if (Vector128.IsHardwareAccelerated)
        {
            if (numBits == 8) { Unpack8(input, output); return; }
            if (numBits == 16) { Unpack16(input, output); return; }
            if (numBits == 32) { Unpack32(input, output); return; }
        }

        if (BitConverter.IsLittleEndian && numBits <= MaxGroupedBits)
            UnpackGroups(input[..(numBits * (BlockSize / 8))], numBits, output);
        else
            UnpackEach(input, numBits, output);
    }

    /// <summary>The widest values of which two fit in eight bytes, wherever in the first byte they start.</summary>
    private const int MaxGroupedBits = 30;

    /// <summary>
    /// Unpacks eight values at a time. Such a group fills a whole number of bytes, so it can be read without keeping bits
    /// from the one before.
    /// </summary>
    private static void UnpackGroups(ReadOnlySpan<byte> input, int numBits, Span<int> output)
    {
        // The last reads would go past the input, so they come from a copy with room behind it.
        Span<byte> end = stackalloc byte[MaxGroupedBits + 2 * sizeof(ulong)];
        int valuesPerRead = numBits switch
        {
            <= 8 => 8,
            <= 15 => 4,
            _ => 2
        };
        int group = 0;
        int direct = Math.Max(0, (input.Length - sizeof(ulong)) / numBits);
        UnpackGroups(input, ref group, Math.Min(direct, BlockSize / 8), 0, numBits, valuesPerRead, output);
        while (group < BlockSize / 8)
        {
            var rest = input.Slice(group * numBits, numBits);
            end.Clear();
            rest.CopyTo(end);
            UnpackGroups(end, ref group, group + 1, group, numBits, valuesPerRead, output);
        }
    }

    /// <summary>Unpacks the groups up to <paramref name="limit"/>. The input starts with group <paramref name="first"/>.</summary>
    private static void UnpackGroups(ReadOnlySpan<byte> input, ref int group, int limit, int first, int numBits, int valuesPerRead,
        Span<int> output)
    {
        ref byte source = ref MemoryMarshal.GetReference(input);
        ref int target = ref MemoryMarshal.GetReference(output);
        uint mask = (uint)((1UL << numBits) - 1);
        int two = 2 * numBits, three = 3 * numBits;
        for (; group < limit; group++)
        {
            int start = (group - first) * numBits;
            ref int values = ref Unsafe.Add(ref target, group * 8);
            if (valuesPerRead == 8)
            {
                ulong bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, start));
                Unsafe.Add(ref values, 0) = (int)((uint)bits & mask);
                Unsafe.Add(ref values, 1) = (int)((uint)(bits >> numBits) & mask);
                Unsafe.Add(ref values, 2) = (int)((uint)(bits >> two) & mask);
                Unsafe.Add(ref values, 3) = (int)((uint)(bits >> three) & mask);
                bits >>= 2 * two;
                Unsafe.Add(ref values, 4) = (int)((uint)bits & mask);
                Unsafe.Add(ref values, 5) = (int)((uint)(bits >> numBits) & mask);
                Unsafe.Add(ref values, 6) = (int)((uint)(bits >> two) & mask);
                Unsafe.Add(ref values, 7) = (int)((uint)(bits >> three) & mask);
            }
            else if (valuesPerRead == 4)
            {
                ulong bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, start));
                Unsafe.Add(ref values, 0) = (int)((uint)bits & mask);
                Unsafe.Add(ref values, 1) = (int)((uint)(bits >> numBits) & mask);
                Unsafe.Add(ref values, 2) = (int)((uint)(bits >> two) & mask);
                Unsafe.Add(ref values, 3) = (int)((uint)(bits >> three) & mask);
                bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, start + (numBits >> 1))) >> ((numBits & 1) * 4);
                Unsafe.Add(ref values, 4) = (int)((uint)bits & mask);
                Unsafe.Add(ref values, 5) = (int)((uint)(bits >> numBits) & mask);
                Unsafe.Add(ref values, 6) = (int)((uint)(bits >> two) & mask);
                Unsafe.Add(ref values, 7) = (int)((uint)(bits >> three) & mask);
            }
            else
            {
                for (int i = 0; i < 8; i += 2)
                {
                    int bit = i * numBits;
                    ulong bits = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, start + (bit >> 3))) >> (bit & 7);
                    Unsafe.Add(ref values, i) = (int)((uint)bits & mask);
                    Unsafe.Add(ref values, i + 1) = (int)((uint)(bits >> numBits) & mask);
                }
            }
        }
    }

    private static void UnpackEach(ReadOnlySpan<byte> input, int numBits, Span<int> output)
    {
        ulong mask = (1UL << numBits) - 1;
        ulong buffer = 0;
        int bufferedBits = 0;
        int inputPos = 0;

        for (int i = 0; i < BlockSize; i++)
        {
            // Fill the accumulator until we have enough bits for one value.
            while (bufferedBits < numBits)
            {
                buffer |= (ulong)input[inputPos++] << bufferedBits;
                bufferedBits += 8;
            }

            output[i] = (int)(buffer & mask);
            buffer >>= numBits;
            bufferedBits -= numBits;
        }
    }

    /// <summary>
    /// Packs <see cref="BlockSize"/> sorted values using delta encoding.
    /// Each value is stored as the difference from the previous value;
    /// <paramref name="offset"/> is subtracted from the first value.
    /// Returns (<c>numBits</c>, <c>bytesWritten</c>). The caller must store
    /// <c>numBits</c> and <c>offset</c> separately.
    /// </summary>
    public static (int numBits, int bytesWritten) PackDelta(
        ReadOnlySpan<int> sortedValues, int offset, Span<byte> output)
    {
        if (sortedValues.Length < BlockSize)
            throw new ArgumentException($"Input must contain at least {BlockSize} values.", nameof(sortedValues));

        // Validate monotonic non-negative input so deltas don't wrap.
        if (sortedValues[0] < offset)
            throw new ArgumentOutOfRangeException(
                nameof(sortedValues), "First value must be >= offset for delta encoding.");
        for (int i = 1; i < BlockSize; i++)
        {
            if (sortedValues[i] < sortedValues[i - 1])
                throw new ArgumentException(
                    "Values must be monotonically non-decreasing for delta encoding.",
                    nameof(sortedValues));
        }

        Span<int> deltas = stackalloc int[BlockSize];
        deltas[0] = sortedValues[0] - offset;

        for (int i = 1; i < BlockSize; i++)
            deltas[i] = sortedValues[i] - sortedValues[i - 1];

        int bytesWritten = Pack(deltas, output);
        int numBits = output[0];
        return (numBits, bytesWritten);
    }

    /// <summary>
    /// Unpacks delta-encoded packed data and integrates (prefix sum)
    /// to recover the original absolute values.
    /// </summary>
    public static void UnpackDelta(
        ReadOnlySpan<byte> input, int numBits, int offset, Span<int> output)
    {
        Unpack(input, numBits, output);

        // Prefix-sum integration to restore absolute values from deltas.
        if (Vector128.IsHardwareAccelerated)
        {
            // SIMD path: Hillis-Steele 4-wide prefix sum with inter-block carry.
            // Two shuffle-and-add steps produce [a, a+b, a+b+c, a+b+c+d] per vector,
            // then the carry from the previous block is broadcast-added.
            ref int outRef = ref MemoryMarshal.GetReference(output);
            int carry = offset;
            var signs = Vector128<int>.Zero;

            for (int i = 0; i < BlockSize; i += Vector128<int>.Count)
            {
                var v = Vector128.LoadUnsafe(ref outRef, (nuint)i);
                signs |= v;

                v += Vector128.Shuffle(v, Vector128.Create(4, 0, 1, 2));
                v += Vector128.Shuffle(v, Vector128.Create(4, 4, 0, 1));

                v += Vector128.Create(carry);
                signs |= v;
                Vector128.StoreUnsafe(v, ref outRef, (nuint)i);
                carry = v.GetElement(3);
            }

            // Adding a non-negative delta to a non-negative sum can only wrap to a negative one,
            // so a sign bit anywhere means corrupt postings, even if later sums wrap back.
            if (signs.ExtractMostSignificantBits() != 0)
                throw new InvalidDataException(
                    "Postings data is corrupt: doc ID delta overflow during prefix-sum integration.");
        }
        else
        {
            // Scalar fallback with checked arithmetic for platforms without SIMD.
            try
            {
                output[0] = checked(output[0] + offset);
                for (int i = 1; i < BlockSize; i++)
                    output[i] = checked(output[i] + output[i - 1]);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException(
                    "Postings data is corrupt: doc ID delta overflow during prefix-sum integration.", ex);
            }
        }
    }

    private static void Unpack8(ReadOnlySpan<byte> input, Span<int> output)
    {
        ref byte inRef = ref MemoryMarshal.GetReference(input);
        ref int outRef = ref MemoryMarshal.GetReference(output);

        for (int i = 0; i < BlockSize; i += 16)
        {
            Vector128<byte> v = Vector128.LoadUnsafe(ref inRef, (nuint)i);

            Vector128<ushort> w0 = Vector128.WidenLower(v);
            Vector128<ushort> w1 = Vector128.WidenUpper(v);

            Vector128<uint> u0 = Vector128.WidenLower(w0);
            Vector128<uint> u1 = Vector128.WidenUpper(w0);
            Vector128<uint> u2 = Vector128.WidenLower(w1);
            Vector128<uint> u3 = Vector128.WidenUpper(w1);

            u0.AsInt32().StoreUnsafe(ref outRef, (nuint)i);
            u1.AsInt32().StoreUnsafe(ref outRef, (nuint)(i + 4));
            u2.AsInt32().StoreUnsafe(ref outRef, (nuint)(i + 8));
            u3.AsInt32().StoreUnsafe(ref outRef, (nuint)(i + 12));
        }
    }

    private static void Unpack16(ReadOnlySpan<byte> input, Span<int> output)
    {
        ref ushort inRef = ref Unsafe.As<byte, ushort>(ref MemoryMarshal.GetReference(input));
        ref int outRef = ref MemoryMarshal.GetReference(output);

        for (int i = 0; i < BlockSize; i += 8)
        {
            Vector128<ushort> v = Vector128.LoadUnsafe(ref inRef, (nuint)i);

            Vector128<uint> u0 = Vector128.WidenLower(v);
            Vector128<uint> u1 = Vector128.WidenUpper(v);

            u0.AsInt32().StoreUnsafe(ref outRef, (nuint)i);
            u1.AsInt32().StoreUnsafe(ref outRef, (nuint)(i + 4));
        }
    }

    private static void Unpack32(ReadOnlySpan<byte> input, Span<int> output)
    {
        ref uint inRef = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(input));
        ref int outRef = ref MemoryMarshal.GetReference(output);

        for (int i = 0; i < BlockSize; i += 4)
        {
            Vector128<uint> v = Vector128.LoadUnsafe(ref inRef, (nuint)i);
            v.AsInt32().StoreUnsafe(ref outRef, (nuint)i);
        }
    }

    private static void Pack8(ReadOnlySpan<int> values, Span<byte> output)
    {
        ref int valRef = ref MemoryMarshal.GetReference(values);
        ref byte outRef = ref output[1];

        for (int i = 0; i < BlockSize; i += 16)
        {
            Vector128<int> v0 = Vector128.LoadUnsafe(ref valRef, (nuint)i);
            Vector128<int> v1 = Vector128.LoadUnsafe(ref valRef, (nuint)(i + 4));
            Vector128<int> v2 = Vector128.LoadUnsafe(ref valRef, (nuint)(i + 8));
            Vector128<int> v3 = Vector128.LoadUnsafe(ref valRef, (nuint)(i + 12));

            Vector128<ushort> s01 = Vector128.Narrow(v0.AsUInt32(), v1.AsUInt32());
            Vector128<ushort> s23 = Vector128.Narrow(v2.AsUInt32(), v3.AsUInt32());
            Vector128<byte> b = Vector128.Narrow(s01, s23);

            b.StoreUnsafe(ref outRef, (nuint)i);
        }
    }
}
