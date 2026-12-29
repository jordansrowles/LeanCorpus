namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Unit tests for <see cref="PhraseQuery"/> and <see cref="VectorQuery"/> covering
/// constructors, property defaults, equality, hash codes, and CosineSimilarity.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class PhraseVectorQueryTests
{
    #region PhraseQuery

    [Fact(DisplayName = "PhraseQuery: Ctor Sets Field And Terms")]
    public void PhraseQuery_Ctor_SetsFieldAndTerms()
    {
        var q = new PhraseQuery("body", "quick", "brown", "fox");
        Assert.Equal("body", q.Field);
        Assert.Equal(["quick", "brown", "fox"], q.Terms);
        Assert.Equal([0, 1, 2], q.Positions);
        Assert.Equal(0, q.Slop);
    }

    [Fact(DisplayName = "PhraseQuery: Constructors copy caller-owned term arrays")]
    public void PhraseQuery_ConstructorsCopyCallerOwnedTermArrays()
    {
        string[] defaultTerms = ["quick", "brown"];
        var defaultQuery = new PhraseQuery("body", defaultTerms);
        defaultTerms[0] = "slow";
        Assert.Equal("quick", defaultQuery.Terms[0]);

        string[] slopTerms = ["quick", "brown"];
        var slopQuery = new PhraseQuery("body", 1, slopTerms);
        slopTerms[0] = "slow";
        Assert.Equal("quick", slopQuery.Terms[0]);

        string[] positionedTerms = ["quick", "brown"];
        int[] positions = [0, 2];
        var positionedQuery = new PhraseQuery("body", positionedTerms, positions);
        positionedTerms[0] = "slow";
        positions[1] = 3;
        Assert.Equal("quick", positionedQuery.Terms[0]);
        Assert.Equal([0, 2], positionedQuery.Positions);
    }

    [Fact(DisplayName = "PhraseQuery: Cached terms stay consistent with the owned term state")]
    public void PhraseQuery_CachedQualifiedTermsStayConsistentAfterCallerMutation()
    {
        string[] terms = ["quick", "brown"];
        int[] positions = [0, 2];
        var query = new PhraseQuery("body", terms, positions);
        _ = query.QualifiedTerms[0];

        terms[0] = "slow";
        positions[1] = 3;

        var expected = new PhraseQuery("body", ["quick", "brown"], [0, 2]);
        Assert.Equal("quick", query.Terms[0]);
        Assert.Equal(expected, query);
        Assert.Equal(expected.GetHashCode(), query.GetHashCode());
        Assert.Equal("body\0quick", query.QualifiedTerms[0]);
        Assert.Equal("body\0brown", query.QualifiedTerms[1]);
    }

    [Fact(DisplayName = "PhraseQuery: Terms and positions expose read-only views")]
    public void PhraseQuery_TermsAndPositionsAreReadOnlyViews()
    {
        var query = new PhraseQuery("body", ["quick", "brown"], [0, 2]);
        var terms = Assert.IsAssignableFrom<IList<string>>(query.Terms);
        var positions = Assert.IsAssignableFrom<IList<int>>(query.Positions);

        Assert.True(terms.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => terms[0] = "slow");
        Assert.True(positions.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => positions[1] = 3);
        Assert.Equal("quick", query.Terms[0]);
        Assert.Equal(2, query.Positions[1]);
    }

    [Fact(DisplayName = "PhraseQuery: Qualified terms are an internal read-only view")]
    public void PhraseQuery_QualifiedTermsAreInternalReadOnlyView()
    {
        var property = typeof(PhraseQuery).GetProperty(
            nameof(PhraseQuery.QualifiedTerms),
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(property);
        Assert.False(property!.GetMethod!.IsPublic);
        Assert.Equal(typeof(ReadOnlySpan<string>), property.PropertyType);
    }

    [Fact(DisplayName = "PhraseQuery: Explicit Positions Participate In Equality")]
    public void PhraseQuery_ExplicitPositions_ParticipateInEquality()
    {
        var explicitGap = new PhraseQuery("body", ["quick", "brown"], [0, 2]);
        var adjacent = new PhraseQuery("body", ["quick", "brown"], [0, 1]);

        Assert.Equal([0, 2], explicitGap.Positions);
        Assert.NotEqual(explicitGap, adjacent);
    }

    [Fact(DisplayName = "PhraseQuery: Explicit Positions Must Match Terms")]
    public void PhraseQuery_ExplicitPositions_MustMatchTerms()
    {
        Assert.Throws<ArgumentException>(
            () => new PhraseQuery("body", ["quick", "brown"], [0]));
        Assert.Throws<ArgumentException>(
            () => new PhraseQuery("body", ["quick", "brown"], [0, 1, 2]));
    }

    [Fact(DisplayName = "PhraseQuery: Ctor With Slop Sets Slop")]
    public void PhraseQuery_CtorWithSlop_SetsSlop()
    {
        var q = new PhraseQuery("title", 2, "lazy", "dog");
        Assert.Equal("title", q.Field);
        Assert.Equal(2, q.Slop);
        Assert.Equal(["lazy", "dog"], q.Terms);
    }

    [Theory(DisplayName = "PhraseQuery: Slop is bounded by the configured maximum")]
    [InlineData(-1)]
    [InlineData(257)]
    public void PhraseQuery_Slop_RejectsValuesOutsideConfiguredRange(int slop)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PhraseQuery("body", slop, "term"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PhraseQuery("body", ["term"], [0], slop));

        var query = new PhraseQuery("body", "term");
        Assert.Throws<ArgumentOutOfRangeException>(() => query.Slop = slop);
        Assert.Equal(0, query.Slop);
    }

    [Fact(DisplayName = "PhraseQuery: Slop accepts the configured maximum")]
    public void PhraseQuery_Slop_AcceptsConfiguredMaximum()
    {
        var query = new PhraseQuery("body", PhraseQuery.MaximumSlop, "term");

        Assert.Equal(PhraseQuery.MaximumSlop, query.Slop);
    }

    [Fact(DisplayName = "MultiPhraseQuery: Slop rejects values above the configured maximum")]
    public void MultiPhraseQuery_Slop_RejectsValuesAboveConfiguredMaximum()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MultiPhraseQuery("body", [["term"]], slop: PhraseQuery.MaximumSlop + 1));
    }

    [Fact(DisplayName = "PhraseQuery: QualifiedTerms Format Is Field-NulTerm")]
    public void PhraseQuery_QualifiedTerms_FormatsCorrectly()
    {
        var q = new PhraseQuery("f", "alpha", "beta");
        // xUnit does not show the null character between the field and the term.
        Assert.Equal(["f|alpha", "f|beta"], q.QualifiedTerms.ToArray().Select(static term => term.Replace('\0', '|')));
    }

    [Fact(DisplayName = "PhraseQuery: QualifiedTerms Are Stable Across Reads")]
    public void PhraseQuery_QualifiedTerms_AreStableAcrossReads()
    {
        var q = new PhraseQuery("f", "a");
        var first = q.QualifiedTerms;
        var second = q.QualifiedTerms;
        Assert.Equal(1, first.Length);
        Assert.Equal(first[0], second[0]);
    }

    [Fact(DisplayName = "PhraseQuery: Equal When Same Field Slop And Terms")]
    public void PhraseQuery_Equals_SameFieldSlopTerms()
    {
        var a = new PhraseQuery("body", "quick", "brown");
        var b = new PhraseQuery("body", "quick", "brown");
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact(DisplayName = "PhraseQuery: Not Equal When Terms Differ")]
    public void PhraseQuery_NotEqual_WhenTermsDiffer()
    {
        var a = new PhraseQuery("body", "quick", "brown");
        var b = new PhraseQuery("body", "brown", "quick");
        Assert.NotEqual(a, b);
    }

    [Fact(DisplayName = "PhraseQuery: Not Equal When Slop Differs")]
    public void PhraseQuery_NotEqual_WhenSlopDiffers()
    {
        var a = new PhraseQuery("body", 0, "word");
        var b = new PhraseQuery("body", 1, "word");
        Assert.NotEqual(a, b);
    }

    [Fact(DisplayName = "PhraseQuery: Not Equal When Field Differs")]
    public void PhraseQuery_NotEqual_WhenFieldDiffers()
    {
        var a = new PhraseQuery("title", "word");
        var b = new PhraseQuery("body", "word");
        Assert.NotEqual(a, b);
    }

    [Fact(DisplayName = "PhraseQuery: Not Equal To Null")]
    public void PhraseQuery_NotEqualToNull()
    {
        var q = new PhraseQuery("f", "word");
        Assert.False(q.Equals((object?)null));
    }

    #endregion

    #region VectorQuery

    [Theory(DisplayName = "VectorQuery: EfSearch Defaults To max(64, 4*topK)")]
    [InlineData(5, 0, 64)]
    [InlineData(16, 0, 64)]
    [InlineData(17, 0, 68)]
    [InlineData(100, -1, 400)]
    [InlineData(100, 12, 12)]
    public void VectorQuery_EfSearch_DefaultsToFormula(int topK, int efSearch, int expected)
        => Assert.Equal(expected, new VectorQuery("vec", [1f, 0f], topK: topK, efSearch: efSearch).EfSearch);

    [Fact(DisplayName = "VectorQuery: Large defaults and oversampled shortlists are bounded safely")]
    public void VectorQuery_LargeDefaultsAndOversampledShortlists_DoNotOverflow()
    {
        var q = new VectorQuery(
            "vec",
            [1f, 0f],
            topK: int.MaxValue,
            efSearch: 0,
            oversamplingFactor: int.MaxValue);

        Assert.Equal(int.MaxValue, q.EfSearch);
        Assert.Equal(17, q.GetShortlistSize(17));
        Assert.Equal(17, q.GetEffectiveEfSearch(17));
        Assert.Equal(0, q.GetShortlistSize(0));
    }

    [Fact(DisplayName = "VectorQuery: EfSearch Uses Explicit Value When Positive")]
    public void VectorQuery_EfSearch_UsesExplicitValue()
    {
        var q = new VectorQuery("vec", [1f, 0f], topK: 5, efSearch: 200);
        Assert.Equal(200, q.EfSearch);
    }

    [Theory(DisplayName = "VectorQuery: OversamplingFactor Clamped To At Least 1")]
    [InlineData(-3, 1)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    public void VectorQuery_OversamplingFactor_ClampedToOne(int factor, int expected)
        => Assert.Equal(expected, new VectorQuery("vec", [1f, 0f], oversamplingFactor: factor).OversamplingFactor);

    [Fact(DisplayName = "VectorQuery: OversamplingFactor Preserved When Positive")]
    public void VectorQuery_OversamplingFactor_Preserved()
    {
        var q = new VectorQuery("vec", [1f, 0f], oversamplingFactor: 4);
        Assert.Equal(4, q.OversamplingFactor);
    }

    [Fact(DisplayName = "VectorQuery: Filter Property Stored")]
    public void VectorQuery_Filter_Stored()
    {
        var filter = new TermQuery("status", "active");
        var q = new VectorQuery("vec", [1f, 0f], filter: filter);
        Assert.Same(filter, q.Filter);
    }

    [Fact(DisplayName = "VectorQuery: Equal When Same Field TopK And Vector")]
    public void VectorQuery_Equals_SameFieldTopKVector()
    {
        var a = new VectorQuery("vec", [1f, 2f, 3f], topK: 5);
        var b = new VectorQuery("vec", [1f, 2f, 3f], topK: 5);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact(DisplayName = "VectorQuery: Not Equal When Vector Differs")]
    public void VectorQuery_NotEqual_WhenVectorDiffers()
    {
        var a = new VectorQuery("vec", [1f, 2f, 3f]);
        var b = new VectorQuery("vec", [1f, 2f, 4f]);
        Assert.NotEqual(a, b);
    }

    [Fact(DisplayName = "VectorQuery: Not Equal To Null")]
    public void VectorQuery_NotEqualToNull()
    {
        var q = new VectorQuery("vec", [1f]);
        Assert.False(q.Equals((object?)null));
    }

    #endregion

    #region VectorQuery.CosineSimilarity

    [Fact(DisplayName = "CosineSimilarity: Mismatched Lengths Returns Zero")]
    public void CosineSimilarity_MismatchedLengths_ReturnsZero()
    {
        var result = VectorQuery.CosineSimilarity([1f, 2f], [1f]);
        Assert.Equal(0f, result);
    }

    [Fact(DisplayName = "CosineSimilarity: Empty Vectors Returns Zero")]
    public void CosineSimilarity_Empty_ReturnsZero()
    {
        var result = VectorQuery.CosineSimilarity([], []);
        Assert.Equal(0f, result);
    }

    [Fact(DisplayName = "CosineSimilarity: Identical Vectors Returns One")]
    public void CosineSimilarity_IdenticalVectors_ReturnsOne()
    {
        var result = VectorQuery.CosineSimilarity([1f, 2f, 3f], [1f, 2f, 3f]);
        Assert.Equal(1f, result, 5);
    }

    [Fact(DisplayName = "CosineSimilarity: Orthogonal Vectors Returns Zero")]
    public void CosineSimilarity_OrthogonalVectors_ReturnsZero()
    {
        var result = VectorQuery.CosineSimilarity([1f, 0f], [0f, 1f]);
        Assert.Equal(0f, result, 5);
    }

    [Fact(DisplayName = "CosineSimilarity: Known Values Return Correct Similarity")]
    public void CosineSimilarity_KnownValues_ReturnsCorrect()
    {
        // [1,0] vs [1,1]/sqrt(2) → cos = 1/sqrt(2) ≈ 0.7071
        var result = VectorQuery.CosineSimilarity([1f, 0f], [1f, 1f]);
        Assert.Equal(1f / MathF.Sqrt(2f), result, 4);
    }

    [Fact(DisplayName = "CosineSimilarity: Zero Norm Vector Returns Zero")]
    public void CosineSimilarity_ZeroNormVector_ReturnsZero()
    {
        var result = VectorQuery.CosineSimilarity([0f, 0f], [1f, 1f]);
        Assert.Equal(0f, result);
        Assert.Equal(0f, VectorQuery.CosineSimilarity([1f, 1f], [0f, 0f]));
        Assert.Equal(0f, VectorQuery.CosineSimilarity([0f, 0f], [0f, 0f]));
    }

    [Fact(DisplayName = "CosineSimilarity: Very Small Non-Zero Vectors Match Expected Similarity")]
    public void CosineSimilarity_OnVerySmallNonZeroVectors_MatchesExpectedSimilarity()
    {
        var a = new float[] { 1e-23f, 1e-23f };
        var b = new float[] { 2e-23f, 0f };

        float result = VectorQuery.CosineSimilarity(a, b);

        Assert.Equal(1f / MathF.Sqrt(2f), result, 6);
    }

    [Fact(DisplayName = "CosineSimilarity: Very Large Finite Vectors Match Expected Similarity")]
    public void CosineSimilarity_OnVeryLargeFiniteVectors_MatchesExpectedSimilarity()
    {
        var a = new float[] { 1e23f, 1e23f };
        var b = new float[] { 2e23f, 0f };

        float result = VectorQuery.CosineSimilarity(a, b);

        Assert.Equal(1f / MathF.Sqrt(2f), result, 6);
    }

    [Fact(DisplayName = "CosineSimilarity: Long Vectors Exercise SIMD Path")]
    public void CosineSimilarity_LongVectors_MatchesScalar()
    {
        // Every length around the width of a hardware vector, and past it.
        for (int length = 1; length <= 40; length++)
        {
            float[] a = [.. Enumerable.Range(1, length).Select(static i => (float)i)];
            float[] b = [.. Enumerable.Range(1, length).Select(i => i % 3 == 0 ? -i : (float)(length + 1 - i))];
            double dot = a.Zip(b, static (x, y) => (double)x * y).Sum();
            double expected = dot / Math.Sqrt(a.Sum(static x => (double)x * x) * b.Sum(static x => (double)x * x));
            Assert.Equal(expected, VectorQuery.CosineSimilarity(a, b), 5);
        }
    }

    #endregion
}
