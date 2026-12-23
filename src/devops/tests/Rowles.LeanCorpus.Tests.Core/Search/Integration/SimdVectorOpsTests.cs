using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for SIMD Vector Ops.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SimdVectorOpsTests
{
    /// <summary>
    /// Verifies the Cosine: On Identical Vectors Is One scenario.
    /// </summary>
    [Fact(DisplayName = "Cosine: On Identical Vectors Is One")]
    public void Cosine_OnIdenticalVectors_IsOne()
    {
        var v = new float[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        float similarity = SimdVectorOps.CosineSimilarity(v, v);

        Assert.InRange(similarity, 0.9999f, 1.0001f);
    }

    /// <summary>
    /// Verifies the Cosine: On Orthogonal Vectors Is Zero scenario.
    /// </summary>
    [Fact(DisplayName = "Cosine: On Orthogonal Vectors Is Zero")]
    public void Cosine_OnOrthogonalVectors_IsZero()
    {
        var a = new float[] { 1, 0, 0, 0 };
        var b = new float[] { 0, 1, 0, 0 };

        float similarity = SimdVectorOps.CosineSimilarity(a, b);

        Assert.Equal(0f, similarity, 5);
    }

    /// <summary>
    /// Verifies the Cosine: On Empty Or Mismatched Inputs Returns Zero scenario.
    /// </summary>
    [Fact(DisplayName = "Cosine: On Empty Or Mismatched Inputs Returns Zero")]
    public void Cosine_OnEmptyOrMismatchedInputs_ReturnsZero()
    {
        Assert.Equal(0f, SimdVectorOps.CosineSimilarity(Array.Empty<float>(), Array.Empty<float>()));
        Assert.Equal(0f, SimdVectorOps.CosineSimilarity(new float[] { 1, 2 }, new float[] { 1, 2, 3 }));
    }

    /// <summary>
    /// Verifies the Dot Product: Matches Scalar Reference scenario.
    /// </summary>
    [Fact(DisplayName = "Dot Product: Matches Scalar Reference")]
    public void DotProduct_MatchesScalarReference()
    {
        var rng = new Random(17);
        var a = new float[37];
        var b = new float[37];
        for (int i = 0; i < a.Length; i++) { a[i] = (float)rng.NextDouble(); b[i] = (float)rng.NextDouble(); }
        float reference = 0f;
        for (int i = 0; i < a.Length; i++) reference += a[i] * b[i];

        float result = SimdVectorOps.DotProduct(a, b);

        Assert.Equal(reference, result, 4);
    }

    /// <summary>
    /// Verifies the Normalise In Place: Produces Unit Norm scenario.
    /// </summary>
    [Fact(DisplayName = "Normalise In Place: Produces Unit Norm")]
    public void NormaliseInPlace_ProducesUnitNorm()
    {
        var v = new float[] { 3, 4, 0, 0 };

        bool ok = SimdVectorOps.NormaliseInPlace(v);

        Assert.True(ok);
        Assert.Equal(1f, MathF.Sqrt(SimdVectorOps.SquaredNorm(v)), 5);
    }

    [Fact(DisplayName = "Normalise In Place: Very Small Non-Zero Vector Produces Unit Norm")]
    public void NormaliseInPlace_OnVerySmallNonZeroVector_ProducesUnitNorm()
    {
        var v = new float[] { 1e-23f, 1e-23f };

        bool ok = SimdVectorOps.NormaliseInPlace(v);

        Assert.True(ok);
        Assert.Equal(1f / MathF.Sqrt(2f), v[0], 6);
        Assert.Equal(1f / MathF.Sqrt(2f), v[1], 6);
    }

    [Fact(DisplayName = "Normalise In Place: Very Large Finite Vector Produces Unit Norm")]
    public void NormaliseInPlace_OnVeryLargeFiniteVector_ProducesUnitNorm()
    {
        var v = new float[] { 1e23f, 1e23f };

        bool ok = SimdVectorOps.NormaliseInPlace(v);

        Assert.True(ok);
        Assert.Equal(1f / MathF.Sqrt(2f), v[0], 6);
        Assert.Equal(1f / MathF.Sqrt(2f), v[1], 6);
    }

    [Fact(DisplayName = "Cosine: Very Small Non-Zero Vectors Match Expected Similarity")]
    public void Cosine_OnVerySmallNonZeroVectors_MatchesExpectedSimilarity()
    {
        var a = new float[] { 1e-23f, 1e-23f };
        var b = new float[] { 2e-23f, 0f };

        float similarity = SimdVectorOps.CosineSimilarity(a, b);

        Assert.Equal(1f / MathF.Sqrt(2f), similarity, 6);
    }

    [Fact(DisplayName = "Cosine: Very Large Finite Vectors Match Expected Similarity")]
    public void Cosine_OnVeryLargeFiniteVectors_MatchesExpectedSimilarity()
    {
        var a = new float[] { 1e23f, 1e23f };
        var b = new float[] { 2e23f, 0f };

        float similarity = SimdVectorOps.CosineSimilarity(a, b);

        Assert.Equal(1f / MathF.Sqrt(2f), similarity, 6);
    }

    /// <summary>
    /// Verifies the Normalise In Place: On Zero Vector Returns False And Leaves Input Untouched scenario.
    /// </summary>
    [Fact(DisplayName = "Normalise In Place: On Zero Vector Returns False And Leaves Input Untouched")]
    public void NormaliseInPlace_OnZeroVector_ReturnsFalseAndLeavesInputUntouched()
    {
        var v = new float[] { 0, 0, 0, 0 };

        bool ok = SimdVectorOps.NormaliseInPlace(v);

        Assert.False(ok);
        Assert.All(v, x => Assert.Equal(0f, x));
    }

    /// <summary>
    /// Verifies the Normalise: On Zero Vector Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Normalise: On Zero Vector Throws")]
    public void Normalise_OnZeroVector_Throws()
    {
        Assert.Throws<ArgumentException>(() => SimdVectorOps.Normalise(new float[] { 0, 0, 0 }));
    }

    [Fact(DisplayName = "Dot Product: Of Normalised Equals Cosine Similarity")]
    public void DotProduct_OfNormalised_EqualsCosineSimilarity()
    {
        var rng = new Random(99); // NOSONAR: S2245, a seeded generator makes the vectors reproducible; nothing here is security-sensitive.
        var a = new float[67];
        var b = new float[67];
        double dot = 0, lengthA = 0, lengthB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = (float)rng.NextDouble() - 0.3f;
            b[i] = (float)rng.NextDouble() - 0.3f;
            dot += (double)a[i] * b[i];
            lengthA += (double)a[i] * a[i];
            lengthB += (double)b[i] * b[i];
        }

        float expected = (float)(dot / Math.Sqrt(lengthA * lengthB));
        Assert.Equal(expected, SimdVectorOps.CosineSimilarity(a, b), 5);
        Assert.Equal(expected, SimdVectorOps.DotProduct(SimdVectorOps.Normalise(a), SimdVectorOps.Normalise(b)), 5);
    }
}
