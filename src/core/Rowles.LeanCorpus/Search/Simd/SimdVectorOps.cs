using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace Rowles.LeanCorpus.Util;

/// <summary>
/// SIMD vector primitives used by HNSW graph operations and vector candidate scoring.
/// Built around <see cref="Vector{T}"/>, which the .NET JIT lowers to AVX2 or AVX-512
/// instructions automatically on capable hardware.
/// </summary>
/// <remarks>
/// All methods assume the inputs have equal length and treat empty inputs as a similarity of zero.
/// </remarks>
internal static class VectorMath
{
    private const float MinNormalFloat = 1.17549435E-38f;

    // A float cannot hold a small product next to a large sum, so sums are moved to a double after
    // this many registers.
    private const int BlockLength = 32;

    // Below this, products that a float rounds to zero could matter to the result.
    private const float SmallestReliableDot = 1e-30f;

    /// <summary>
    /// Computes cosine similarity between two vectors. Returns zero for empty or
    /// length-mismatched inputs; never throws.
    /// </summary>
    public static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0f;

        double dot = 0d, normA = 0d, normB = 0d;
        int simdEnd = SimdLength(a.Length);
        var spanA = MemoryMarshal.Cast<float, Vector<float>>(a[..simdEnd]);
        var spanB = MemoryMarshal.Cast<float, Vector<float>>(b[..simdEnd]);
        for (int start = 0; start < spanA.Length; start += BlockLength)
        {
            var blockA = spanA.Slice(start, Math.Min(BlockLength, spanA.Length - start));
            var blockB = spanB.Slice(start, blockA.Length);
            Vector<float> vDot = Vector<float>.Zero, vNormA = Vector<float>.Zero, vNormB = Vector<float>.Zero;
            for (int j = 0; j < blockA.Length; j++)
            {
                vDot += blockA[j] * blockB[j];
                vNormA += blockA[j] * blockA[j];
                vNormB += blockB[j] * blockB[j];
            }

            dot += Vector.Sum(vDot);
            normA += Vector.Sum(vNormA);
            normB += Vector.Sum(vNormB);
        }

        for (int i = simdEnd; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        // An overflow leaves an infinity or a NaN, and neither passes these comparisons.
        if (!(normA >= MinNormalFloat && normB >= MinNormalFloat && normA <= double.MaxValue && normB <= double.MaxValue
              && Math.Abs(dot) >= SmallestReliableDot && Math.Abs(dot) <= double.MaxValue))
        {
            return CosineSimilarityWide(a, b);
        }

        return (float)(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }

    /// <summary>
    /// Computes the dot product of two equal-length vectors. For pre-normalised vectors
    /// this is equivalent to cosine similarity at roughly two thirds of the cost.
    /// </summary>
    public static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0f;

        double dot = 0d;
        int simdEnd = SimdLength(a.Length);
        var spanA = MemoryMarshal.Cast<float, Vector<float>>(a[..simdEnd]);
        var spanB = MemoryMarshal.Cast<float, Vector<float>>(b[..simdEnd]);
        for (int start = 0; start < spanA.Length; start += BlockLength)
        {
            var blockA = spanA.Slice(start, Math.Min(BlockLength, spanA.Length - start));
            var blockB = spanB.Slice(start, blockA.Length);
            var vDot = Vector<float>.Zero;
            for (int j = 0; j < blockA.Length; j++)
                vDot += blockA[j] * blockB[j];
            dot += Vector.Sum(vDot);
        }

        for (int i = simdEnd; i < a.Length; i++)
            dot += (double)a[i] * b[i];

        return (float)dot;
    }

    /// <summary>
    /// Computes the dot product of two equal-length vectors times <paramref name="scale"/>, including products that
    /// are too small for a float.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ScaledDotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b, double scale)
    {
        float dot = DotProduct(a, b);
        return MathF.Abs(dot) >= SmallestReliableDot ? (float)(dot * scale) : (float)(SumWide(a, b).Dot * scale);
    }

    /// <summary>
    /// Computes the squared L2 norm of a vector (sum of squared elements).
    /// </summary>
    public static float SquaredNorm(ReadOnlySpan<float> a) => DotProduct(a, a);

    /// <summary>
    /// L2-normalises a vector in place. Returns false when the input has zero norm
    /// (cosine is undefined in that case); the buffer is left untouched.
    /// </summary>
    public static bool NormaliseInPlace(Span<float> vector)
    {
        float sq = SquaredNorm(vector);
        if (sq < MinNormalFloat || !float.IsFinite(sq))
            return NormaliseInPlaceScaled(vector);

        float invNorm = 1f / MathF.Sqrt(sq);
        int i = 0;
        if (vector.Length >= Vector<float>.Count)
        {
            int simdEnd = vector.Length - (vector.Length % Vector<float>.Count);
            var span = MemoryMarshal.Cast<float, Vector<float>>(vector[..simdEnd]);
            var scale = new Vector<float>(invNorm);
            for (int j = 0; j < span.Length; j++)
                span[j] *= scale;
            i = simdEnd;
        }
        for (; i < vector.Length; i++)
            vector[i] *= invNorm;
        return true;
    }

    // Without hardware support, a Vector is slower than plain floats.
    private static int SimdLength(int length)
        => Vector.IsHardwareAccelerated ? length - (length % Vector<float>.Count) : 0;

    private static float CosineSimilarityWide(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        // The squares and products of any finite float fit in a double, so only a NaN or an infinity in the
        // vectors can make a sum that is not finite.
        var (dot, normA, normB) = SumWide(a, b);
        if (!double.IsFinite(normA) || !double.IsFinite(normB) || normA <= 0d || normB <= 0d)
            return 0f;

        return (float)(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)));
    }

    private static (double Dot, double NormA, double NormB) SumWide(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int simdEnd = SimdLength(a.Length);
        var spanA = MemoryMarshal.Cast<float, Vector<float>>(a[..simdEnd]);
        var spanB = MemoryMarshal.Cast<float, Vector<float>>(b[..simdEnd]);
        var vDot = Vector<double>.Zero;
        var vNormA = Vector<double>.Zero;
        var vNormB = Vector<double>.Zero;
        for (int j = 0; j < spanA.Length; j++)
        {
            Vector.Widen(spanA[j], out var lowA, out var highA);
            Vector.Widen(spanB[j], out var lowB, out var highB);
            vDot += lowA * lowB + highA * highB;
            vNormA += lowA * lowA + highA * highA;
            vNormB += lowB * lowB + highB * highB;
        }

        double dot = Vector.Sum(vDot);
        double normA = Vector.Sum(vNormA);
        double normB = Vector.Sum(vNormB);
        for (int i = simdEnd; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }

        return (dot, normA, normB);
    }

    private static bool NormaliseInPlaceScaled(Span<float> vector)
    {
        double maxMagnitude = 0d;
        for (int i = 0; i < vector.Length; i++)
        {
            float value = vector[i];
            if (!float.IsFinite(value))
                return false;
            maxMagnitude = Math.Max(maxMagnitude, Math.Abs((double)value));
        }

        if (maxMagnitude == 0d)
            return false;

        double scaledSquaredNorm = 0d;
        for (int i = 0; i < vector.Length; i++)
        {
            double scaled = vector[i] / maxMagnitude;
            scaledSquaredNorm += scaled * scaled;
        }

        double inverseNorm = 1d / Math.Sqrt(scaledSquaredNorm);
        for (int i = 0; i < vector.Length; i++)
            vector[i] = (float)((vector[i] / maxMagnitude) * inverseNorm);

        return true;
    }

    /// <summary>
    /// Allocates a normalised copy of the input vector. Throws when the input has zero norm.
    /// </summary>
    public static float[] Normalise(ReadOnlySpan<float> vector)
    {
        var copy = vector.ToArray();
        if (!NormaliseInPlace(copy))
            throw new ArgumentException("Cannot normalise a zero-norm vector.", nameof(vector));
        return copy;
    }
}
