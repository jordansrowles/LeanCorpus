using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.Tests.Core.Search.Linq;

/// <summary>
/// Tests every expression → Query mapping in <see cref="LeanExpressionVisitor"/>.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Search)]
public sealed class LeanExpressionVisitorTests
{
    // Test model — mirrors what a user's [LeanDocument] class would look like.
    private sealed class TestDoc
    {
        public string? Title { get; set; }
        public string? Status { get; set; }
        public int Year { get; set; }
        public double Price { get; set; }
        public bool IsPublished { get; set; }
        public IReadOnlyList<string>? Tags { get; set; }
    }

    // Field descriptors matching the test model.
    private static readonly IFieldDescriptor TitleField = new TestFieldDescriptor("title", FieldType.Text, isStored: true, isIndexed: true, isRequired: true);
    private static readonly IFieldDescriptor StatusField = new TestFieldDescriptor("status", FieldType.String, isStored: true, isIndexed: true, isRequired: true);
    private static readonly IFieldDescriptor YearField = new TestFieldDescriptor("year", FieldType.Numeric, isStored: true, isIndexed: true, isRequired: true);
    private static readonly IFieldDescriptor PriceField = new TestFieldDescriptor("price", FieldType.Numeric, isStored: true, isIndexed: true, isRequired: true);
    private static readonly IFieldDescriptor TagsField = new TestFieldDescriptor("tags", FieldType.String, isStored: true, isIndexed: true, isRequired: false);

    private static readonly Func<string, IFieldDescriptor?> Resolver = name => name switch
    {
        "Title" => TitleField,
        "Status" => StatusField,
        "Year" => YearField,
        "Price" => PriceField,
        "Tags" => TagsField,
        _ => null,
    };

    private static readonly LeanExpressionVisitor Visitor = new(Resolver);

    // Helpers: build expression and translate.
    private static Query Translate(Expression<Func<TestDoc, bool>> predicate)
    {
        return Visitor.Translate(predicate);
    }

    #region Equality

    [Fact(DisplayName = "Equal: text field maps to TermQuery")]
    public void Equal_TextMapsToTermQuery()
    {
        var query = Translate(d => d.Title == "corpus");

        var tq = Assert.IsType<TermQuery>(query);
        Assert.Equal("title", tq.Field);
        Assert.Equal("corpus", tq.Term);
    }

    [Fact(DisplayName = "Equal: string field maps to TermQuery")]
    public void Equal_StringMapsToTermQuery()
    {
        var query = Translate(d => d.Status == "active");

        var tq = Assert.IsType<TermQuery>(query);
        Assert.Equal("status", tq.Field);
        Assert.Equal("active", tq.Term);
    }

    [Fact(DisplayName = "Equal: numeric field maps to RangeQuery with equal bounds")]
    public void Equal_NumericMapsToRangeQuery()
    {
        var query = Translate(d => d.Year == 2024);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(2024.0, rq.Min);
        Assert.Equal(2024.0, rq.Max);
    }

    [Fact(DisplayName = "Equal: constant on left side is supported")]
    public void Equal_ConstantOnLeft_SwapsSides()
    {
        int year = 2024;
        var query = Translate(d => year == d.Year);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(2024.0, rq.Min);
        Assert.Equal(Translate(d => d.Year == 2024), query);
    }

    [Fact(DisplayName = "Equal: captured local variable is supported")]
    public void Equal_CapturedLocalVariable_ResolvesValue()
    {
        var term = "corpus";
        var query = Translate(d => d.Title == term);

        var tq = Assert.IsType<TermQuery>(query);
        Assert.Equal("corpus", tq.Term);
    }

    #endregion

    #region NotEqual

    [Fact(DisplayName = "NotEqual: excludes the term from every document")]
    public void NotEqual_Text_ExcludesFromEveryDocument()
    {
        var query = Translate(d => d.Title != "corpus");

        var bq = Assert.IsType<BooleanQuery>(query);
        Assert.Equal(2, bq.Clauses.Count);
        Assert.Equal(Occur.Must, bq.Clauses[0].Occur);
        Assert.IsType<MatchAllDocsQuery>(bq.Clauses[0].Query);
        Assert.Equal(Occur.MustNot, bq.Clauses[1].Occur);
        Assert.Equal("corpus", Assert.IsType<TermQuery>(bq.Clauses[1].Query).Term);
    }

    [Fact(DisplayName = "NotEqual: excludes the number from every document")]
    public void NotEqual_Number_ExcludesFromEveryDocument()
    {
        var query = Translate(d => d.Year != 2024);

        var bq = Assert.IsType<BooleanQuery>(query);
        Assert.Equal(2, bq.Clauses.Count);
        Assert.Equal(Occur.Must, bq.Clauses[0].Occur);
        Assert.IsType<MatchAllDocsQuery>(bq.Clauses[0].Query);
        Assert.Equal(Occur.MustNot, bq.Clauses[1].Occur);
        var inner = Assert.IsType<RangeQuery>(bq.Clauses[1].Query);
        Assert.Equal(2024.0, inner.Min);
        Assert.Equal(2024.0, inner.Max);
    }

    [Fact(DisplayName = "NotEqual: beside another condition needs no match-all")]
    public void NotEqual_BesideAnotherCondition_IsAFlatExclusion()
    {
        var query = Translate(d => d.Status == "active" && d.Year != 2024);

        var bq = Assert.IsType<BooleanQuery>(query);
        Assert.Equal([Occur.Must, Occur.MustNot], bq.Clauses.Select(c => c.Occur));
        Assert.IsType<TermQuery>(bq.Clauses[0].Query);
    }

    #endregion

    #region GreaterThan / GreaterThanOrEqual

    [Fact(DisplayName = "GreaterThan: excludes a whole number")]
    public void GreaterThan_WholeNumber_IsExclusive()
    {
        var query = Translate(d => d.Year > 2020);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(2020.0, rq.Min);
        Assert.Equal(double.PositiveInfinity, rq.Max);
        Assert.Equal((false, true), (rq.IncludeMin, rq.IncludeMax));
    }

    [Fact(DisplayName = "GreaterThanOrEqual: includes the value")]
    public void GreaterThanOrEqual_IsInclusive()
    {
        var query = Translate(d => d.Year >= 2020);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(2020.0, rq.Min);
        Assert.Equal(double.PositiveInfinity, rq.Max);
        Assert.Equal((true, true), (rq.IncludeMin, rq.IncludeMax));
    }

    [Fact(DisplayName = "GreaterThan: excludes a fraction")]
    public void GreaterThan_Fraction_IsExclusive()
    {
        var query = Translate(d => d.Price > 19.99);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("price", rq.Field);
        Assert.Equal(19.99, rq.Min);
        Assert.Equal(double.PositiveInfinity, rq.Max);
        Assert.Equal((false, true), (rq.IncludeMin, rq.IncludeMax));
    }

    #endregion

    #region LessThan / LessThanOrEqual

    [Fact(DisplayName = "LessThan: excludes a whole number")]
    public void LessThan_WholeNumber_IsExclusive()
    {
        var query = Translate(d => d.Year < 2025);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(double.NegativeInfinity, rq.Min);
        Assert.Equal(2025.0, rq.Max);
        Assert.Equal((true, false), (rq.IncludeMin, rq.IncludeMax));
    }

    [Fact(DisplayName = "LessThanOrEqual: includes the value")]
    public void LessThanOrEqual_IsInclusive()
    {
        var query = Translate(d => d.Year <= 2025);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("year", rq.Field);
        Assert.Equal(double.NegativeInfinity, rq.Min);
        Assert.Equal(2025.0, rq.Max);
        Assert.Equal((true, true), (rq.IncludeMin, rq.IncludeMax));
    }

    [Fact(DisplayName = "LessThan: excludes a fraction")]
    public void LessThan_Fraction_IsExclusive()
    {
        var query = Translate(d => d.Price < 100.0);

        var rq = Assert.IsType<RangeQuery>(query);
        Assert.Equal("price", rq.Field);
        Assert.Equal(double.NegativeInfinity, rq.Min);
        Assert.Equal(100.0, rq.Max);
        Assert.Equal((true, false), (rq.IncludeMin, rq.IncludeMax));
    }

    #endregion

    #region Range operator on non-numeric field

    [Fact(DisplayName = "GreaterThan: on string field throws NotSupportedException")]
    public void Range_OnNonNumericField_ThrowsNotSupported()
    {
        // d.Title > "x" doesn't compile in C#, so test via d.Status which is a string field
        // but > on string doesn't compile either. Test the error path differently:
        // Use a resolver that returns a String-type field for a numeric comparison.
        var resolver = new Func<string, IFieldDescriptor?>(_ => StatusField);
        var visitor = new LeanExpressionVisitor(resolver);

        var ex = Assert.Throws<NotSupportedException>(() =>
            visitor.Translate((Expression<Func<TestDoc, bool>>)(d => d.Year > 2020)));
        Assert.Contains("numeric", ex.Message);
    }

    #endregion

    #region AndAlso / OrElse

    [Fact(DisplayName = "AndAlso: combines with BooleanQuery Must clauses")]
    public void AndAlso_CombinesWithMust()
    {
        var query = Translate(d => d.Title == "corpus" && d.Status == "active");

        AssertClauses(query, (Occur.Must, new TermQuery("title", "corpus")), (Occur.Must, new TermQuery("status", "active")));
    }

    [Fact(DisplayName = "OrElse: combines with BooleanQuery Should clauses")]
    public void OrElse_CombinesWithShould()
    {
        var query = Translate(d => d.Title == "corpus" || d.Status == "active");

        AssertClauses(query, (Occur.Should, new TermQuery("title", "corpus")), (Occur.Should, new TermQuery("status", "active")));
    }

    [Fact(DisplayName = "AndAlso: three conditions produce three Must clauses")]
    public void AndAlso_ThreeConditions_ProducesThreeClauses()
    {
        var query = Translate(d => d.Title == "a" && d.Status == "b" && d.Year >= 2020);

        AssertClauses(query, (Occur.Must, new TermQuery("title", "a")), (Occur.Must, new TermQuery("status", "b")),
            (Occur.Must, new RangeQuery("year", 2020, double.PositiveInfinity)));
    }

    #endregion

    #region Not

    [Fact(DisplayName = "Not: excludes from every document, and twice is no change")]
    public void Not_ExcludesFromEveryDocument()
    {
        var query = Translate(d => !(d.Title == "corpus"));

        var bq = Assert.IsType<BooleanQuery>(query);
        Assert.Equal(2, bq.Clauses.Count);
        Assert.Equal(Occur.Must, bq.Clauses[0].Occur);
        Assert.IsType<MatchAllDocsQuery>(bq.Clauses[0].Query);
        Assert.Equal(Occur.MustNot, bq.Clauses[1].Occur);
        Assert.IsType<TermQuery>(bq.Clauses[1].Query);
        Assert.IsType<TermQuery>(Translate(d => !(d.Title != "corpus")));
    }

    #endregion

    #region string.Contains

    [Fact(DisplayName = "Contains: maps to WildcardQuery with surrounding wildcards")]
    public void Contains_MapsToWildcardQuery()
    {
        var query = Translate(d => d.Title!.Contains("corp"));

        var wq = Assert.IsType<WildcardQuery>(query);
        Assert.Equal("title", wq.Field);
        Assert.Equal("*corp*", wq.Pattern);
    }

    #endregion

    #region string.StartsWith

    [Fact(DisplayName = "StartsWith: maps to PrefixQuery")]
    public void StartsWith_MapsToPrefixQuery()
    {
        var query = Translate(d => d.Title!.StartsWith("corp"));

        var pq = Assert.IsType<PrefixQuery>(query);
        Assert.Equal("title", pq.Field);
        Assert.Equal("corp", pq.Prefix);
    }

    #endregion

    #region string.EndsWith

    [Fact(DisplayName = "EndsWith: maps to WildcardQuery with leading wildcard")]
    public void EndsWith_MapsToWildcardQuery()
    {
        var query = Translate(d => d.Title!.EndsWith("pus"));

        var wq = Assert.IsType<WildcardQuery>(query);
        Assert.Equal("title", wq.Field);
        Assert.Equal("*pus", wq.Pattern);
    }

    #endregion

    #region Error cases

    [Fact(DisplayName = "Translate: null expression throws ArgumentNullException")]
    public void Translate_NullExpression_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => Visitor.Translate(null!));
    }

    [Fact(DisplayName = "Translate: standalone member access treated as implicit == true")]
    public void Translate_StandaloneMember_TreatedAsImplicitTrue()
    {
        // Test that a boolean member used as a standalone predicate
        // (e.g. .Where(d => d.IsPublished)) is treated as TermQuery("published", "true").
        var isPublishedDesc = new TestFieldDescriptor("published", FieldType.String, true, true, true);
        var resolver = new Func<string, IFieldDescriptor?>(name => name switch
        {
            "IsPublished" => isPublishedDesc,
            _ => null,
        });
        var visitor = new LeanExpressionVisitor(resolver);

        // Simulate a bool-returning expression that is just a member access.
        // In C#, .Where(d => d.IsPublished) produces a MemberExpression where
        // the member type is bool.
        Expression<Func<TestDoc, bool>> expr = d => d.Status == "active"; // dummy lambda shape
        // Build the member access manually via expression API.
        var param = Expression.Parameter(typeof(TestDoc), "d");
        var memberAccess = Expression.Property(param, nameof(TestDoc.IsPublished));
        var boolLambda = Expression.Lambda<Func<TestDoc, bool>>(memberAccess, param);

        var query = visitor.Translate(boolLambda);
        var tq = Assert.IsType<TermQuery>(query);
        Assert.Equal("published", tq.Field);
        Assert.Equal("true", tq.Term);
    }

    [Fact(DisplayName = "Translate: unresolvable property throws NotSupportedException")]
    public void Translate_UnresolvableProperty_ThrowsNotSupported()
    {
        var resolver = new Func<string, IFieldDescriptor?>(_ => null);
        var visitor = new LeanExpressionVisitor(resolver);

        var ex = Assert.Throws<NotSupportedException>(() =>
            visitor.Translate((Expression<Func<TestDoc, bool>>)(d => d.Title == "x")));
        Assert.Contains("Title", ex.Message);
    }

    [Fact(DisplayName = "Translate: unindexed field throws NotSupportedException")]
    public void Translate_UnindexedField_ThrowsNotSupported()
    {
        var desc = new TestFieldDescriptor("notes", FieldType.Text, isStored: true, isIndexed: false, isRequired: false);
        var resolver = new Func<string, IFieldDescriptor?>(_ => desc);
        var visitor = new LeanExpressionVisitor(resolver);

        var ex = Assert.Throws<NotSupportedException>(() =>
            visitor.Translate((Expression<Func<TestDoc, bool>>)(d => d.Title == "x")));
        Assert.Contains("not indexed", ex.Message);
    }

    [Fact(DisplayName = "Contains: searching fixed text for a field's value is refused")]
    public void Contains_OnConstantText_Throws()
        => Assert.Throws<NotSupportedException>(() => _ = Translate(d => "corpus".Contains(d.Title!)));

    [Fact(DisplayName = "Contains: wildcard characters in the text are literal")]
    public void Contains_WildcardCharacters_AreLiteral()
    {
        Assert.Equal(@"*\\*", Assert.IsType<WildcardQuery>(Translate(d => d.Title!.Contains(@"\"))).Pattern);
        Assert.Equal(@"*a\*b\?", Assert.IsType<WildcardQuery>(Translate(d => d.Title!.EndsWith("a*b?"))).Pattern);
    }

    #endregion

    #region string.Contains(string, StringComparison)

    [Fact(DisplayName = "Contains: ordinal comparison is what the index does")]
    public void Contains_Ordinal_IsSupported()
    {
        var query = Translate(d => d.Title!.Contains("corp", StringComparison.Ordinal));
        var wq = Assert.IsType<WildcardQuery>(query);
        Assert.Equal("title", wq.Field);
        Assert.Equal("*corp*", wq.Pattern);
    }

    [Theory(DisplayName = "Contains: any other comparison is refused")]
    [InlineData(StringComparison.OrdinalIgnoreCase)]
    [InlineData(StringComparison.CurrentCulture)]
    [InlineData(StringComparison.InvariantCultureIgnoreCase)]
    public void Contains_OtherComparison_Throws(StringComparison comparison)
        => Assert.Throws<NotSupportedException>(() => _ = Translate(d => d.Status!.Contains("act", comparison)));

    #endregion

    #region Captured collection.Contains(d.Field) → TermInSetQuery

    [Fact(DisplayName = "Contains: captured array produces TermInSetQuery (real compiler)")]
    public void Contains_CapturedArray_ProducesTermInSetQuery()
    {
        // The .NET 9+ compiler optimises T[].Contains to MemoryExtensions.Contains
        // with an op_Implicit conversion. Test via the real compiler, not manual
        // expression construction.
        var statuses = new[] { "active", "archived" };
        var query = Translate(d => statuses.Contains(d.Status!));

        var tq = Assert.IsType<TermInSetQuery>(query);
        Assert.Equal("status", tq.Field);
        Assert.Equal(["active", "archived"], tq.Terms);
    }

    [Fact(DisplayName = "Contains: Enumerable.Contains with captured List produces TermInSetQuery")]
    public void Contains_EnumerableContains_ProducesTermInSetQuery()
    {
        var param = Expression.Parameter(typeof(TestDoc), "d");
        var list = System.Linq.Expressions.Expression.Constant(
            new List<string> { "active", "draft" });

        var convert = System.Linq.Expressions.Expression.Convert(
            list, typeof(IEnumerable<string>));

        var member = System.Linq.Expressions.Expression.Property(param, nameof(TestDoc.Status));

        var containsMethod = typeof(Enumerable).GetMethods()
            .First(m => m.Name == "Contains" && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(string));
        var call = System.Linq.Expressions.Expression.Call(containsMethod, convert, member);
        var lambda = System.Linq.Expressions.Expression.Lambda<Func<TestDoc, bool>>(call, param);

        var query = Visitor.Translate(lambda);
        var tq = Assert.IsType<TermInSetQuery>(query);
        Assert.Equal("status", tq.Field);
        Assert.Equal(["active", "draft"], tq.Terms);
    }

    #endregion

    #region Collection field .Contains() (d.Tags.Contains("foo"))

    [Fact(DisplayName = "Contains: on collection field produces TermQuery")]
    public void Contains_OnCollectionField_ProducesTermQuery()
    {
        var query = Translate(d => d.Tags!.Contains("corpus"));
        var tq = Assert.IsType<TermQuery>(query);
        Assert.Equal("tags", tq.Field);
        Assert.Equal("corpus", tq.Term);
    }

    #endregion

    #region Captured variables

    [Fact(DisplayName = "Translate: captured local variables are evaluated correctly")]
    public void CapturedLocals_EvaluatedCorrectly()
    {
        var term = "corpus";
        var year = 2024;
        var query = Translate(d => d.Title == term && d.Year >= year);

        AssertClauses(query, (Occur.Must, new TermQuery("title", "corpus")), (Occur.Must, new RangeQuery("year", 2024, double.PositiveInfinity)));
    }

    [Fact(DisplayName = "Translate: two captured variables in one predicate")]
    public void TwoCapturedLocals_AreBothRead()
    {
        var lo = 10.0;
        var hi = 100.0;
        var query = Translate(d => d.Price > lo && d.Price < hi);
        var bq = Assert.IsType<BooleanQuery>(query);
        Assert.Equal(2, bq.Clauses.Count);
    }

    [Fact(DisplayName = "Translate: static property access throws NotSupportedException")]
    public void Translate_StaticProperty_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(() =>
            Translate(d => d.Year == Environment.ProcessorCount));
        Assert.Contains("captured local", ex.Message);
    }

    [Fact(DisplayName = "Translate: captured object property access throws NotSupportedException")]
    public void Translate_CapturedObjectProperty_ThrowsNotSupported()
    {
        var obj = new Captured { Value = 42 };
        var ex = Assert.Throws<NotSupportedException>(() =>
            Translate(d => d.Year == obj.Value));
        Assert.Contains("captured local", ex.Message);
    }

    [Fact(DisplayName = "Translate: chained property access on captured object throws NotSupportedException")]
    public void Translate_ChainedPropertyOnCaptured_ThrowsNotSupported()
    {
        var wrapper = new Captured { Inner = new Captured { Value = 99 } };
        var ex = Assert.Throws<NotSupportedException>(() =>
            Translate(d => d.Year == wrapper.Inner!.Value));
        Assert.Contains("captured local", ex.Message);
    }

    [Fact(DisplayName = "Translate: unsupported method throws NotSupportedException")]
    public void Translate_UnsupportedMethod_ThrowsNotSupported()
    {
        var ex = Assert.Throws<NotSupportedException>(() =>
            Translate(d => d.Title!.ToUpper() == "CORPUS"));
        // The left side is a MethodCallExpression (ToUpper), which is not a member access.
        Assert.Contains("member access", ex.Message);
    }

    #endregion

    #region Combine (static helper) edge

    [Fact(DisplayName = "Combine: only exclusions start from every document")]
    public void Combine_OnlyExclusions_StartFromEveryDocument()
    {
        AssertClauses(Translate(d => !(d.Title == "a") && !(d.Status == "b")),
            (Occur.Must, new MatchAllDocsQuery()), (Occur.MustNot, new TermQuery("title", "a")), (Occur.MustNot, new TermQuery("status", "b")));
    }

    #endregion

    #region IFieldDescriptor stub

    private sealed class TestFieldDescriptor : IFieldDescriptor
    {
        public string Name { get; }
        public FieldType FieldType { get; }
        public bool IsStored { get; }
        public bool IsIndexed { get; }
        public bool IsRequired { get; }

        public TestFieldDescriptor(string name, FieldType fieldType, bool isStored, bool isIndexed, bool isRequired)
        {
            Name = name;
            FieldType = fieldType;
            IsStored = isStored;
            IsIndexed = isIndexed;
            IsRequired = isRequired;
        }
    }

    private sealed class Captured
    {
        public int Value { get; set; }
        public Captured? Inner { get; set; }
    }

    private static void AssertClauses(Query query, params (Occur, Query)[] expected)
        => Assert.Equal(expected, Assert.IsType<BooleanQuery>(query).Clauses.Select(static clause => (clause.Occur, clause.Query)));

    #endregion
}
