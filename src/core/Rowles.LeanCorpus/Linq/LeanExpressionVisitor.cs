using System.Collections;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Rowles.LeanCorpus.Codecs.Fst;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.Linq;

/// <summary>
/// Translates a LINQ predicate, typically an <c>Expression&lt;Func&lt;TDocument, bool&gt;&gt;</c>, into a
/// <see cref="Query"/> for <see cref="Search.Searcher.IndexSearcher.Search(Query, int)"/>.
/// </summary>
/// <remarks>
/// A predicate either finds the documents it would match in memory or is refused with a
/// <see cref="NotSupportedException"/>. Text is compared ordinally, as the index stores it, and a comparison
/// on an analysed text field is made against its terms.
/// </remarks>
public readonly struct LeanExpressionVisitor
{
    /// <summary>The most values a collection may hold in <c>collection.Contains(d.Field)</c>.</summary>
    private const int MaxInSetTerms = 10_000;

    private readonly Func<string, IFieldDescriptor?>? _fieldResolver;

    /// <summary>
    /// Initialises a new <see cref="LeanExpressionVisitor"/>.
    /// </summary>
    /// <param name="fieldResolver">
    /// Maps C# property names to <see cref="IFieldDescriptor"/> instances.
    /// A typical implementation is a switch expression over property names
    /// returning the corresponding <see cref="LeanField{TDoc,TVal}"/>
    /// or <see cref="LeanFieldBinding{TDoc}"/>.
    /// When <c>null</c>, every field is refused with a <see cref="NotSupportedException"/>.
    /// </param>
    public LeanExpressionVisitor(Func<string, IFieldDescriptor?>? fieldResolver)
    {
        _fieldResolver = fieldResolver;
    }

    /// <summary>
    /// Translates an expression tree into a <see cref="Query"/>.
    /// </summary>
    /// <param name="expression">A predicate lambda, or its body.</param>
    /// <returns>A <see cref="Query"/> representing the expression.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown when the index cannot answer the expression.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="expression"/> is <c>null</c>.
    /// </exception>
    public Query Translate(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return TranslateAll([expression]);
    }

    /// <summary>Translates predicates that a document must all match.</summary>
    internal Query TranslateAll(IEnumerable<Expression> predicates)
    {
        var required = new List<Query>();
        var excluded = new List<Query>();
        foreach (var predicate in predicates)
            Collect(predicate, required, excluded);

        if (excluded.Count == 0 && required.Count <= 1)
            return required.Count == 1 ? required[0] : new MatchAllDocsQuery();

        // Exclusions need something to exclude from.
        if (required.Count == 0)
            required.Add(new MatchAllDocsQuery());

        var builder = new BooleanQuery.Builder();
        foreach (var query in required)
            builder.Add(query, Occur.Must);
        foreach (var query in excluded)
            builder.Add(query, Occur.MustNot);
        return builder.Build();
    }

    /// <summary>Translates a sort key such as <c>d => d.Year</c>.</summary>
    internal SortField TranslateOrder(Expression key, bool descending)
    {
        if (DocumentMember(key) is not { } member)
            throw new NotSupportedException(
                "OrderBy and ThenBy must select a single mapped field, e.g. .OrderBy(d => d.Year).");

        var field = Resolve(member);
        if (!typeof(IComparable).IsAssignableFrom(Nullable.GetUnderlyingType(member.Type) ?? member.Type))
            throw new NotSupportedException($"Property '{member.Member.Name}' has no order, so it cannot be used for ordering.");
        var sort = field.FieldType switch
        {
            FieldType.Numeric => SortField.Numeric(field.Name, descending),
            FieldType.Int64 => SortField.Int64(field.Name, descending),
            FieldType.String or FieldType.Text => SortField.String(field.Name, descending),
            _ => throw new NotSupportedException(
                $"Field '{field.Name}' of type {field.FieldType} cannot be used for ordering. " +
                "Only Numeric, Int64, String and Text fields can."),
        };

        bool canBeNull = !member.Type.IsValueType || Nullable.GetUnderlyingType(member.Type) is not null;
        return canBeNull && !field.IsRequired ? sort.WithMissingFirst() : sort;
    }

    #region Logic

    private void Collect(Expression node, List<Query> required, List<Query> excluded)
    {
        bool negated = StripNegation(ref node);
        if (!negated && node is BinaryExpression { NodeType: ExpressionType.AndAlso } and)
        {
            Collect(and.Left, required, excluded);
            Collect(and.Right, required, excluded);
            return;
        }

        (negated ? excluded : required).Add(VisitPositive(node));
    }

    private void CollectAlternatives(Expression node, BooleanQuery.Builder builder)
    {
        if (node is BinaryExpression { NodeType: ExpressionType.OrElse } or)
        {
            CollectAlternatives(or.Left, builder);
            CollectAlternatives(or.Right, builder);
            return;
        }

        builder.Add(TranslateAll([node]), Occur.Should);
    }

    /// <summary>
    /// Unwraps lambdas and negations. A <c>!=</c> node stays in place, and is then read as an equality.
    /// </summary>
    private static bool StripNegation(ref Expression node)
    {
        bool negated = false;
        while (true)
        {
            switch (node)
            {
                case UnaryExpression { NodeType: ExpressionType.Quote } quote:
                    node = quote.Operand;
                    break;
                case LambdaExpression lambda:
                    node = lambda.Body;
                    break;
                case UnaryExpression { NodeType: ExpressionType.Not } not:
                    negated = !negated;
                    node = not.Operand;
                    break;
                case BinaryExpression { NodeType: ExpressionType.NotEqual }:
                    return !negated;
                default:
                    return negated;
            }
        }
    }

    private Query VisitPositive(Expression node)
    {
        switch (node)
        {
            case BinaryExpression { NodeType: ExpressionType.AndAlso }:
                return TranslateAll([node]);
            case BinaryExpression { NodeType: ExpressionType.OrElse }:
                var alternatives = new BooleanQuery.Builder();
                CollectAlternatives(node, alternatives);
                return alternatives.Build();
            case BinaryExpression binary:
                return VisitComparison(binary);
            case MethodCallExpression call:
                return VisitMethodCall(call);
            case MemberExpression member when DocumentMember(member) is { } flag && flag.Type == typeof(bool):
                return Compare(ResolveIndexed(flag), Comparison.Equal, true);
            default:
                throw new NotSupportedException(
                    $"Expression node type '{node.NodeType}' is not supported in LeanCorpus LINQ queries. Supported operations are: ==, !=, >, >=, <, <=, .Contains(), .StartsWith(), .EndsWith(), &&, ||, and !.");
        }
    }

    #endregion

    #region Comparisons

    private enum Comparison { Equal, Greater, GreaterOrEqual, Less, LessOrEqual }

    private Query VisitComparison(BinaryExpression binary)
    {
        var comparison = binary.NodeType switch
        {
            ExpressionType.Equal or ExpressionType.NotEqual => Comparison.Equal,
            ExpressionType.GreaterThan => Comparison.Greater,
            ExpressionType.GreaterThanOrEqual => Comparison.GreaterOrEqual,
            ExpressionType.LessThan => Comparison.Less,
            ExpressionType.LessThanOrEqual => Comparison.LessOrEqual,
            _ => throw new NotSupportedException(
                $"Binary expression '{binary.NodeType}' is not supported. Use ==, !=, >, >=, <, <=, &&, or ||."),
        };

        var left = DocumentMember(binary.Left);
        var right = DocumentMember(binary.Right);
        if (left is null == right is null)
            throw new NotSupportedException(
                "Comparisons must have a member access on the document on one side and a constant or captured variable on the other, e.g. 'd.Field == localVar'. " +
                "Two fields, nested members, and casts that change the value are not supported.");

        if (left is not null)
            return Compare(ResolveComparable(left), comparison, Evaluate(binary.Right));

        return Compare(ResolveComparable(right!), comparison switch
        {
            Comparison.Greater => Comparison.Less,
            Comparison.GreaterOrEqual => Comparison.LessOrEqual,
            Comparison.Less => Comparison.Greater,
            Comparison.LessOrEqual => Comparison.GreaterOrEqual,
            _ => comparison,
        }, Evaluate(binary.Left));
    }

    private static Query Compare(IFieldDescriptor field, Comparison comparison, object? value)
    {
        if (value is null)
            throw new NotSupportedException(
                "Null values are not supported in query predicates. Use FieldExistsQuery to find documents with or without a field.");

        switch (field.FieldType)
        {
            case FieldType.Numeric:
                return CompareNumeric(field, comparison, value);

            case FieldType.Int64:
                return CompareInt64(field, comparison, value);

            case FieldType.String or FieldType.Text when comparison == Comparison.Equal:
                return new TermQuery(field.Name, ToTerm(field, value));

            case FieldType.String or FieldType.Text:
                throw new NotSupportedException(
                    $"Range operators (>, >=, <, <=) can only be used with numeric fields. Field '{field.Name}' is of type {field.FieldType}.");

            default:
                throw new NotSupportedException(
                    $"Field '{field.Name}' of type {field.FieldType} cannot be used in query predicates.");
        }
    }

    private static Query CompareNumeric(IFieldDescriptor field, Comparison comparison, object value)
    {
        if (value is double.NaN or float.NaN)
            return new MatchNoDocsQuery();
        double number = ToStoredDouble(field, value, out int numberOrder);
        if (Adjust(ref comparison, numberOrder))
            return new MatchNoDocsQuery();

        return comparison switch
        {
            Comparison.Greater => new RangeQuery(field.Name, number, double.PositiveInfinity, includeMin: false),
            Comparison.GreaterOrEqual => new RangeQuery(field.Name, number, double.PositiveInfinity),
            Comparison.Less => new RangeQuery(field.Name, double.NegativeInfinity, number, includeMax: false),
            Comparison.LessOrEqual => new RangeQuery(field.Name, double.NegativeInfinity, number),
            _ => new RangeQuery(field.Name, number, number),
        };
    }

    private static Query CompareInt64(IFieldDescriptor field, Comparison comparison, object value)
    {
        if (value is double.NaN or float.NaN)
            return new MatchNoDocsQuery();
        long integer = ToStoredInt64(field, value, out int integerOrder);
        if (Adjust(ref comparison, integerOrder))
            return new MatchNoDocsQuery();

        return comparison switch
        {
            Comparison.Greater => integer == long.MaxValue
                ? new MatchNoDocsQuery()
                : new Int64RangeQuery(field.Name, integer + 1, long.MaxValue),
            Comparison.GreaterOrEqual => new Int64RangeQuery(field.Name, integer, long.MaxValue),
            Comparison.Less => integer == long.MinValue
                ? new MatchNoDocsQuery()
                : new Int64RangeQuery(field.Name, long.MinValue, integer - 1),
            Comparison.LessOrEqual => new Int64RangeQuery(field.Name, long.MinValue, integer),
            _ => new Int64RangeQuery(field.Name, integer, integer),
        };
    }

    /// <summary>
    /// Fits a comparison to a bound the field can hold. <paramref name="order"/> says whether that bound lies
    /// below (negative) or above (positive) the value asked for. Returns true when nothing can match.
    /// </summary>
    private static bool Adjust(ref Comparison comparison, int order)
    {
        if (order == 0)
            return false;
        if (comparison == Comparison.Equal)
            return true;

        bool upwards = comparison is Comparison.Greater or Comparison.GreaterOrEqual;
        comparison = upwards
            ? order < 0 ? Comparison.Greater : Comparison.GreaterOrEqual
            : order < 0 ? Comparison.LessOrEqual : Comparison.Less;
        return false;
    }

    #endregion

    #region Method calls

    private Query VisitMethodCall(MethodCallExpression call)
    {
        if (call.Method.DeclaringType == typeof(string) && call.Object is not null
            && call.Method.Name is nameof(string.Contains) or nameof(string.StartsWith) or nameof(string.EndsWith))
            return VisitTextCall(call);

        // Tags.Contains(value) and values.Contains(d.Field), as an instance or an extension method.
        if (call.Method.Name == "Contains")
        {
            if (call.Object is { } collection && call.Arguments.Count == 1)
                return VisitCollectionContains(collection, call.Arguments[0]);
            if (call.Object is null && (call.Method.DeclaringType == typeof(Enumerable) || call.Method.DeclaringType == typeof(MemoryExtensions))
                && (call.Arguments.Count == 2 || (call.Arguments.Count == 3 && Evaluate(call.Arguments[2]) is null)))
                return VisitCollectionContains(call.Arguments[0], call.Arguments[1]);
        }

        throw new NotSupportedException(
            $"Method '{call.Method.Name}' is not supported. Use .Contains(), .StartsWith(), or .EndsWith() with a member access on the document, or collection.Contains(d.Field).");
    }

    private Query VisitTextCall(MethodCallExpression call)
    {
        if (DocumentMember(call.Object!) is not { } member)
            throw new NotSupportedException(
                $".{call.Method.Name}() must be called on a member access on the document, e.g. d.Field.{call.Method.Name}(value).");

        var field = ResolveIndexed(member);
        if (field.FieldType is not (FieldType.String or FieldType.Text))
            throw new NotSupportedException(
                $".{call.Method.Name}() can only be used with text. Field '{field.Name}' is of type {field.FieldType}.");

        bool ordinal = call.Arguments.Count == 1
            || (call.Arguments.Count == 2 && call.Arguments[1].Type == typeof(StringComparison)
                && Evaluate(call.Arguments[1]) is StringComparison.Ordinal);
        if (!ordinal)
            throw new NotSupportedException(
                $".{call.Method.Name}() compares text ordinally in an index. Only StringComparison.Ordinal is supported.");

        string text = ToTerm(field, Evaluate(call.Arguments[0])
            ?? throw new NotSupportedException("Null values are not supported in query predicates."));
        if (text.Length == 0)
            return new WildcardQuery(field.Name, "*");

        return call.Method.Name switch
        {
            nameof(string.StartsWith) => new PrefixQuery(field.Name, text),
            nameof(string.EndsWith) => new WildcardQuery(field.Name, "*" + WildcardPattern.Escape(text)),
            _ => new WildcardQuery(field.Name, $"*{WildcardPattern.Escape(text)}*"),
        };
    }

    private Query VisitCollectionContains(Expression collection, Expression item)
    {
        collection = StripSpanConversion(collection);
        if (DocumentMember(collection) is { } values && values.Type != typeof(string))
            return Compare(ResolveIndexed(values), Comparison.Equal, Evaluate(item));

        if (DocumentMember(item) is { } member)
            return CreateSetQuery(ResolveIndexed(member), Evaluate(collection));

        throw new NotSupportedException(
            "Contains requires a member access on the document on one side, e.g. d.Tags.Contains(value) or ids.Contains(d.Field).");
    }

    /// <summary>
    /// Whether a set of numbers or dates decides in its own way which of them are equal. A sorted set is not
    /// checked, because its comparer is nearly always there for the order.
    /// </summary>
    private static bool HasOwnEquality(object collection)
        => Differs<int>(collection) || Differs<long>(collection) || Differs<double>(collection) || Differs<float>(collection)
            || Differs<decimal>(collection) || Differs<short>(collection) || Differs<ushort>(collection) || Differs<byte>(collection)
            || Differs<sbyte>(collection) || Differs<uint>(collection) || Differs<ulong>(collection) || Differs<bool>(collection)
            || Differs<DateOnly>(collection) || Differs<TimeOnly>(collection) || Differs<DateTimeOffset>(collection);

    private static bool Differs<T>(object collection)
    {
        IEqualityComparer<T>? comparer = collection switch
        {
            HashSet<T> set => set.Comparer,
            FrozenSet<T> set => set.Comparer,
            ImmutableHashSet<T> set => set.KeyComparer,
            _ => null,
        };
        return comparer?.Equals(EqualityComparer<T>.Default) == false;
    }

    private static Query CreateSetQuery(IFieldDescriptor field, object? collection)
    {
        ValidateSetCollection(collection);

        var terms = new List<string>();
        var numbers = new List<double>();
        var integers = new List<long>();
        int count = 0;
        foreach (object? value in (IEnumerable)collection!)
        {
            if (++count > MaxInSetTerms)
                throw new NotSupportedException(
                    $"Contains() collection exceeds the maximum of {MaxInSetTerms:N0} items. " +
                    "Reduce the collection size or use a different filter strategy.");
            if (value is null)
                throw new NotSupportedException("Null values are not supported in a Contains() collection.");

            int order;
            switch (field.FieldType)
            {
                case FieldType.Numeric:
                    double number = ToStoredDouble(field, Unwrap(value), out order);
                    if (!double.IsFinite(number))
                        throw new NotSupportedException("Only finite numbers are supported in a Contains() collection.");
                    if (order == 0)
                        numbers.Add(number);
                    break;
                case FieldType.Int64:
                    long integer = ToStoredInt64(field, Unwrap(value), out order);
                    if (order == 0)
                        integers.Add(integer);
                    break;
                case FieldType.String or FieldType.Text:
                    terms.Add(ToTerm(field, value));
                    break;
                default:
                    throw new NotSupportedException(
                        $"Field '{field.Name}' of type {field.FieldType} cannot be used in query predicates.");
            }
        }

        if (terms.Count > 0)
            return new TermInSetQuery(field.Name, terms);
        if (numbers.Count > 0)
            return new PointInSetQuery(field.Name, numbers);
        return integers.Count > 0 ? new Int64PointInSetQuery(field.Name, integers) : new MatchNoDocsQuery();
    }

    private static void ValidateSetCollection(object? collection)
    {
        // HashSet<T> is the one common collection without the non-generic interface.
        bool counted = collection is ICollection
            || (collection?.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(HashSet<>));
        if (!counted)
            throw new NotSupportedException(
                "Contains() requires a concrete collection such as an array, List<T>, or HashSet<T>. " +
                "Lazy enumerables (e.g. iterator methods, LINQ queries) are not supported.");

        object? comparer = collection switch
        {
            HashSet<string> set => set.Comparer,
            FrozenSet<string> set => set.Comparer,
            ImmutableHashSet<string> set => set.KeyComparer,
            SortedSet<string> set => set.Comparer,
            ImmutableSortedSet<string> set => set.KeyComparer,
            _ => null,
        };
        if (comparer is not null && !ReferenceEquals(comparer, StringComparer.Ordinal) && !comparer.Equals(EqualityComparer<string>.Default))
            throw new NotSupportedException(
                "Contains() compares text ordinally in an index. Use a set with StringComparer.Ordinal.");

        if (HasOwnEquality(collection!))
            throw new NotSupportedException(
                "Contains() compares numbers and dates by value in an index. Use a set without a comparer of its own.");
    }

    #endregion

    #region Fields

    /// <summary>
    /// Returns the member of the document that an expression reads, looking through conversions that cannot
    /// change how it compares. Members of anything else are values, whatever their name.
    /// </summary>
    private static MemberExpression? DocumentMember(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
            && (convert.Method is null || convert.Method.DeclaringType == typeof(decimal))
            && KeepsValue(convert.Operand.Type, convert.Type))
            expression = convert.Operand;

        if (expression is not MemberExpression member)
            return null;

        var receiver = member.Expression;
        while (receiver is UnaryExpression { NodeType: ExpressionType.Convert, Method: null } upcast
            && upcast.Type.IsAssignableFrom(upcast.Operand.Type))
            receiver = upcast.Operand;
        return receiver is ParameterExpression ? member : null;
    }

    private static bool KeepsValue(Type from, Type to)
    {
        if (!from.IsValueType)
            return to.IsAssignableFrom(from);

        var target = Nullable.GetUnderlyingType(to) ?? to;
        if (Nullable.GetUnderlyingType(from) is { } inner)
        {
            if (target == to)
                return false; // Unwrapping throws on a missing value.
            from = inner;
        }

        if (from == target)
            return true;
        if (target.IsEnum)
            return false;
        if (from.IsEnum)
            from = Enum.GetUnderlyingType(from); // The compiler compares enums as whole numbers.

        int bits = IntegerBits(from);
        int targetBits = IntegerBits(target);
        if (bits != 0 && targetBits != 0)
            return bits < 0 ? targetBits <= bits : targetBits >= bits || targetBits < -bits;
        if (target == typeof(double))
            return from == typeof(float) || Math.Abs(bits) is > 0 and <= 32;
        if (target == typeof(float))
            return Math.Abs(bits) is > 0 and <= 16;
        return target == typeof(decimal) && bits != 0;
    }

    /// <summary>The width of an integer type, negative when it is signed, or zero for any other type.</summary>
    private static int IntegerBits(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.SByte => -8,
        TypeCode.Byte => 8,
        TypeCode.Int16 => -16,
        TypeCode.UInt16 => 16,
        TypeCode.Int32 => -32,
        TypeCode.UInt32 => 32,
        TypeCode.Int64 => -64,
        TypeCode.UInt64 => 64,
        _ => 0,
    };

    private IFieldDescriptor Resolve(MemberExpression member)
        => _fieldResolver?.Invoke(member.Member.Name) ?? throw new NotSupportedException(
            $"Property '{member.Member.Name}' on type '{member.Member.DeclaringType?.Name ?? "?"}' is not recognised as a mapped LeanCorpus field. Ensure the property is decorated with a [LeanText], [LeanString], [LeanNumeric], or similar attribute, or add it to the field resolver delegate.");

    private IFieldDescriptor ResolveIndexed(MemberExpression member)
    {
        var field = Resolve(member);
        return field.IsIndexed ? field : throw new NotSupportedException(
            $"Field '{field.Name}' is not indexed and cannot be used in query predicates. Set IsIndexed = true on the field mapping.");
    }

    private IFieldDescriptor ResolveComparable(MemberExpression member)
    {
        var field = ResolveIndexed(member);
        if (field.FieldType is FieldType.String or FieldType.Text
            && (Nullable.GetUnderlyingType(member.Type) ?? member.Type).IsEnum)
            throw new NotSupportedException(
                $"Field '{field.Name}' stores text, so the enum '{member.Member.Name}' cannot be compared with it. Store it as a number, or compare a string property.");
        return field;
    }

    #endregion

    #region Values

    /// <summary>
    /// Evaluates a constant, a captured variable, a field, or an array of them. Properties and other calls are
    /// refused, because translating a query must not run arbitrary code.
    /// </summary>
    internal static object? Evaluate(Expression expression)
    {
        if (expression is ConstantExpression constant)
            return constant.Value;
        if (!CanEvaluate(expression))
            throw new NotSupportedException(
                $"A query predicate can only use a constant value, a captured local variable or a simple field, not '{expression.NodeType}'. " +
                "Extract the value to a local variable before the query, e.g. 'var val = obj.Prop; ... .Where(d => d.Field == val)'.");

        // The interpreter reads the closure without reflection, so this works with Native AOT.
        return Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object)))
            .Compile(preferInterpretation: true)();
    }

    private static bool CanEvaluate(Expression? expression) => expression switch
    {
        ConstantExpression => true,
        UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert => CanEvaluate(convert.Operand),
        MemberExpression { Member: FieldInfo } field => field.Expression is null || CanEvaluate(field.Expression),
        NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array => array.Expressions.All(CanEvaluate),
        _ => false,
    };

    /// <summary>Removes the conversion to a span that the compiler adds to <c>array.Contains(value)</c>.</summary>
    private static Expression StripSpanConversion(Expression expression) => expression switch
    {
        MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } call => call.Arguments[0],
        UnaryExpression { NodeType: ExpressionType.Convert, Method.Name: "op_Implicit" } convert => convert.Operand,
        _ => expression,
    };

    private static object Unwrap(object value)
        => value is Enum ? Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture) : value;

    /// <summary>Converts a value to text, when there is only one way in which a field would have stored it.</summary>
    private static string ToTerm(IFieldDescriptor field, object value)
    {
        string text = value switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            char or Guid => value.ToString()!,
            not Enum when IntegerBits(value.GetType()) != 0 => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            _ => throw UnsupportedValue(field, value),
        };

        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (i + 1 >= text.Length || !char.IsSurrogatePair(text[i], text[i + 1]))
                throw new NotSupportedException("Text with half a surrogate pair cannot be stored, so it cannot be searched for.");
            i++;
        }

        return text;
    }

    /// <summary>
    /// Converts a value to the number a field stores. <paramref name="order"/> is negative when that number is
    /// below the value, and positive when it is above.
    /// </summary>
    private static double ToStoredDouble(IFieldDescriptor field, object value, out int order)
    {
        order = 0;
        switch (value)
        {
            case double number:
                return number;
            case float number:
                return number;
            case bool flag:
                return flag ? 1 : 0;
            case DateOnly date:
                return LeanNumericEncoders.ToDayNumber(date);
            case TimeOnly time:
                return LeanNumericEncoders.ToTimeOnlyTicks(time);
            case DateTimeOffset instant:
                return ToStoredInstant(field, instant, out order);
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
                // The field was rounded in the same way, so the nearest number stands for the value.
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            default:
                throw UnsupportedValue(field, value);
        }
    }

    private static double ToStoredInstant(IFieldDescriptor field, DateTimeOffset instant, out int order)
    {
        double stored;
        switch (field.NumericEncoding)
        {
            case LeanNumericEncoding.UnixMilliseconds:
                stored = LeanNumericEncoders.ToUnixMilliseconds(instant);
                order = LeanNumericEncoders.FromUnixMilliseconds(stored).CompareTo(instant);
                return stored;
            case LeanNumericEncoding.UnixSeconds:
                stored = LeanNumericEncoders.ToUnixSeconds(instant);
                order = LeanNumericEncoders.FromUnixSeconds(stored).CompareTo(instant);
                return stored;
            case LeanNumericEncoding.UtcTicks:
                // Both sides round the same way, so the nearest number stands for the instant.
                order = 0;
                return LeanNumericEncoders.ToUtcTicks(instant);
            default:
                throw new NotSupportedException(
                    $"Field '{field.Name}' does not say how it stores a {nameof(DateTimeOffset)}. Set {nameof(IFieldDescriptor.NumericEncoding)} on its descriptor.");
        }
    }

    private static long ToStoredInt64(IFieldDescriptor field, object value, out int order)
    {
        order = 0;
        switch (value)
        {
            case bool flag:
                return flag ? 1 : 0;
            case sbyte or byte or short or ushort or int or uint or long:
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            case ulong or decimal:
                decimal exact = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                long nearest = (long)Math.Clamp(Math.Floor(exact), long.MinValue, long.MaxValue);
                order = ((decimal)nearest).CompareTo(exact);
                return nearest;
            case double or float:
                double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                const double Limit = 9223372036854775808d; // 2^63, the first number past the largest long.
                if (number is >= Limit or < -Limit)
                {
                    order = number > 0 ? -1 : 1;
                    return number > 0 ? long.MaxValue : long.MinValue;
                }
                double floor = Math.Floor(number);
                order = floor.CompareTo(number);
                return (long)floor;
            default:
                throw UnsupportedValue(field, value);
        }
    }

    private static NotSupportedException UnsupportedValue(IFieldDescriptor field, object value)
        => new($"A value of type '{value.GetType().Name}' cannot be compared with field '{field.Name}' of type {field.FieldType}.");

    #endregion
}
