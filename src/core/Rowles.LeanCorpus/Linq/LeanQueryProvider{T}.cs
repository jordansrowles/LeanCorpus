using System.Linq.Expressions;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Linq;

/// <summary>
/// Executes LINQ expression trees against a LeanCorpus <see cref="IndexSearcher"/>.
/// Translates predicates into <see cref="Query"/> objects via <see cref="LeanExpressionVisitor"/>, and creates
/// the documents through <see cref="LeanDocumentMap{TDocument}.FromStoredDocument"/>.
/// </summary>
/// <remarks>
/// A query gives the answer it would give in memory, or is refused with a <see cref="NotSupportedException"/>.
/// It never returns part of an answer: with <see cref="SearchOptions"/>, a cancelled query throws
/// <see cref="OperationCanceledException"/>, and one that runs out of time throws <see cref="TimeoutException"/>.
/// </remarks>
/// <typeparam name="TDocument">The mapped document model type.</typeparam>
public sealed class LeanQueryProvider<TDocument> : IQueryProvider, ILinqListProvider
{
    /// <summary>Above this many results, matches are counted first so that the search reserves no more than it needs.</summary>
    private const int CountFirstAbove = 10_000;

    private readonly IndexSearcher _searcher;
    private readonly LeanDocumentMap<TDocument> _map;
    private readonly LeanExpressionVisitor _translator;
    private readonly SearchOptions? _searchOptions;
    private readonly HashSet<string>? _storedFieldNames;
    private readonly bool _hasBinaryFields;

    /// <summary>
    /// Initialises a new <see cref="LeanQueryProvider{TDocument}"/>.
    /// </summary>
    public LeanQueryProvider(
        IndexSearcher searcher,
        LeanDocumentMap<TDocument> map,
        Func<string, IFieldDescriptor?>? fieldResolver,
        SearchOptions? searchOptions = null)
    {
        _searcher = searcher;
        _map = map;
        _translator = new LeanExpressionVisitor(fieldResolver);
        _searchOptions = searchOptions;

        // Load only the mapped fields.
        var names = map.Fields.Where(static field => field.IsStored).Select(static field => field.Name).ToHashSet(StringComparer.Ordinal);
        _storedFieldNames = names.Count > 0 ? names : null;
        _hasBinaryFields = map.Fields.Any(static field => field.IsStored && field.FieldType == FieldType.Binary);
    }

    #region IQueryProvider

    /// <inheritdoc/>
    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
    {
        if (typeof(TElement) == typeof(TDocument))
            return (IQueryable<TElement>)(object)new LeanQueryable<TDocument>(this, expression);

        return new LeanProjectedQueryable<TElement>(this, expression);
    }

    /// <inheritdoc/>
    public IQueryable CreateQuery(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!expression.Type.IsAssignableTo(typeof(IEnumerable<TDocument>)))
            throw new NotSupportedException(
                $"Use CreateQuery<TElement> for a query that does not return {typeof(TDocument).Name}.");
        return CreateQuery<TDocument>(expression);
    }

    /// <inheritdoc/>
    public TResult Execute<TResult>(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression is not MethodCallExpression call || !IsTerminal(call.Method.Name))
            return Sequence<TResult>(Parse(expression), asArray: false);

        RequireLinqMethod(call);
        string name = call.Method.Name;
        var plan = Parse(call.Arguments[0]);
        switch (name)
        {
            case "ToList":
            case "ToArray":
                return Sequence<TResult>(plan, asArray: name == "ToArray");
            case "ElementAt":
            case "ElementAtOrDefault":
                return ElementAt<TResult>(plan, call.Arguments[1], orDefault: name == "ElementAtOrDefault");
        }

        TResult fallback = default!;
        foreach (var argument in call.Arguments.Skip(1))
        {
            if (argument.Type.IsAssignableTo(typeof(LambdaExpression)))
                plan.AddFilter(GetLambda(argument), name);
            else if (name.EndsWith("OrDefault", StringComparison.Ordinal))
                fallback = (TResult)LeanExpressionVisitor.Evaluate(argument)!;
            else
                throw Unsupported(name);
        }

        return name switch
        {
            "Count" => (TResult)(object)checked((int)Count(plan)),
            "LongCount" => (TResult)(object)Count(plan),
            "Any" => (TResult)(object)(Count(plan) > 0),
            "First" => First(plan, NoElements<TResult>),
            "FirstOrDefault" => First(plan, () => fallback),
            "Single" => Single(plan, NoElements<TResult>),
            "SingleOrDefault" => Single(plan, () => fallback),
            "Last" => Last(plan, NoElements<TResult>),
            _ => Last(plan, () => fallback),
        };
    }

    /// <inheritdoc/>
    public object? Execute(Expression expression) => Execute<object?>(expression);

    /// <inheritdoc/>
    List<TElement> ILinqListProvider.ExecuteList<TElement>(Expression expression) => ExecuteList<TElement>(expression);

    /// <summary>Runs a query and returns every element of it.</summary>
    internal List<TElement> ExecuteList<TElement>(Expression expression)
    {
        var plan = Parse(expression);
        return Materialise<TElement>(plan, Find(plan));
    }

    private static bool IsTerminal(string name) => name is "ToList" or "ToArray" or "Count" or "LongCount" or "Any"
        or "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "Last" or "LastOrDefault"
        or "ElementAt" or "ElementAtOrDefault";

    #endregion

    #region Parsing

    private LinqPlan Parse(Expression expression)
    {
        if (expression is ConstantExpression { Value: IQueryable source })
        {
            if (!ReferenceEquals(source.Provider, this))
                throw new NotSupportedException("A LeanCorpus LINQ query cannot be combined with another source.");
            return source.Expression is ConstantExpression ? new LinqPlan() : Parse(source.Expression);
        }

        if (expression is not MethodCallExpression call)
            throw new NotSupportedException($"Expression '{expression.NodeType}' is not a LeanCorpus LINQ query.");

        RequireLinqMethod(call);
        var plan = Parse(call.Arguments[0]);
        string name = call.Method.Name;
        switch (name)
        {
            case "Where":
                plan.AddFilter(GetLambda(call.Arguments[1]), name);
                break;
            case "Select":
                plan.AddProjection(GetLambda(call.Arguments[1]));
                break;
            case "OrderBy":
            case "OrderByDescending":
                plan.OrderBy(TranslateOrder(plan, call));
                break;
            case "ThenBy":
            case "ThenByDescending":
                plan.ThenBy(TranslateOrder(plan, call));
                break;
            case "Skip" when LeanExpressionVisitor.Evaluate(call.Arguments[1]) is int count:
                plan.AddSkip(count);
                break;
            case "Take" when LeanExpressionVisitor.Evaluate(call.Arguments[1]) is int count:
                plan.AddTake(count);
                break;
            default:
                throw Unsupported(name);
        }

        return plan;
    }

    private SortField TranslateOrder(LinqPlan plan, MethodCallExpression call)
    {
        string name = call.Method.Name;
        plan.RequireNoWindow(name);
        if (call.Arguments.Count == 3
            && LeanExpressionVisitor.Evaluate(call.Arguments[2]) is { } comparer
            && !ReferenceEquals(comparer, StringComparer.Ordinal))
            throw new NotSupportedException(
                $"'{name}' sorts by the values in the index. The only comparer it supports is StringComparer.Ordinal.");

        return _translator.TranslateOrder(
            plan.OverDocument(GetLambda(call.Arguments[1])),
            name.EndsWith("Descending", StringComparison.Ordinal));
    }

    private static void RequireLinqMethod(MethodCallExpression call)
    {
        if (call.Method.DeclaringType != typeof(Queryable) && call.Method.DeclaringType != typeof(Enumerable))
            throw Unsupported(call.Method.Name);
    }

    private static NotSupportedException Unsupported(string method) => new(
        $"The LINQ operator '{method}' is not supported on a LeanCorpus query in this form. " +
        "Call .AsEnumerable() before it to run it in memory.");

    private static LambdaExpression GetLambda(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Quote } quote)
            expression = quote.Operand;

        return expression as LambdaExpression
            ?? LeanExpressionVisitor.Evaluate(expression) as LambdaExpression
            ?? throw new NotSupportedException(
                $"Expected a lambda expression but found '{expression.NodeType}'. Pass a lambda such as 'd => d.Field == value'.");
    }

    #endregion

    #region Searching

    /// <summary>Finds the documents in the window of a plan, or the first <paramref name="limit"/> of them.</summary>
    private ArraySegment<ScoreDoc> Find(LinqPlan plan, long limit = long.MaxValue)
    {
        var query = _translator.TranslateAll(plan.Filters);
        long take = Math.Min(plan.Take, limit);
        long needed = take > long.MaxValue - plan.Skip ? long.MaxValue : plan.Skip + take;
        if (needed > CountFirstAbove)
            needed = Math.Min(needed, CountMatches(query));
        if (take == 0 || needed <= plan.Skip)
            return [];

        int topN = (int)needed;
        var found = (_searchOptions, plan.Sorts.Count) switch
        {
            (null, 0) => _searcher.Search(query, topN),
            (null, _) => _searcher.Search(query, topN, plan.Sorts, SearchOptions.Default),
            (_, 0) => _searcher.Search(query, topN, _searchOptions),
            _ => _searcher.Search(query, topN, plan.Sorts, _searchOptions),
        };
        RequireWhole(found);

        int skip = (int)Math.Min(plan.Skip, found.ScoreDocs.Length);
        return new ArraySegment<ScoreDoc>(found.ScoreDocs, skip, found.ScoreDocs.Length - skip);
    }

    private long Count(LinqPlan plan)
        => Math.Clamp(CountMatches(_translator.TranslateAll(plan.Filters)) - plan.Skip, 0, plan.Take);

    private int CountMatches(Query query)
    {
        if (_searchOptions is null)
            return _searcher.Count(query);

        var counted = _searcher.Search(query, 0, _searchOptions);
        RequireWhole(counted);
        return counted.TotalHits;
    }

    private void RequireWhole(TopDocs found)
    {
        if (!found.IsPartial || found.HasWholePage)
            return;
        _searchOptions?.CancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException("The query ran out of time before it had searched the whole index.");
    }

    #endregion

    #region Results

    private T First<T>(LinqPlan plan, Func<T> none)
    {
        var found = Find(plan, limit: 1);
        return found.Count == 0 ? none() : Materialise<T>(plan, found)[0];
    }

    private T Single<T>(LinqPlan plan, Func<T> none)
    {
        var found = Find(plan, limit: 2);
        if (found.Count > 1)
            throw new InvalidOperationException("The source sequence contains more than one element.");
        return found.Count == 0 ? none() : Materialise<T>(plan, found)[0];
    }

    private T Last<T>(LinqPlan plan, Func<T> none)
    {
        long count = Count(plan);
        if (count == 0)
            return none();
        plan.AddSkip(count - 1);
        return First(plan, none);
    }

    private T ElementAt<T>(LinqPlan plan, Expression position, bool orDefault)
    {
        if (LeanExpressionVisitor.Evaluate(position) is not int index)
            throw new NotSupportedException("ElementAt with a System.Index is not supported in a LeanCorpus LINQ query. Use a whole number.");

        if (index >= 0)
        {
            plan.AddSkip(index);
            var found = Find(plan, limit: 1);
            if (found.Count > 0)
                return Materialise<T>(plan, found)[0];
        }

        return orDefault ? default! : throw new ArgumentOutOfRangeException(nameof(index), "ElementAt index is out of range.");
    }

    private static T NoElements<T>() => throw new InvalidOperationException("The source sequence is empty.");

    /// <summary>
    /// Returns a whole sequence to a caller that asked the provider for it directly. The element type is only
    /// known at run time here, and Native AOT cannot create a list of just any type.
    /// </summary>
    private TResult Sequence<TResult>(LinqPlan plan, bool asArray)
    {
        var element = plan.Projections.Count == 0 ? typeof(TDocument) : plan.Projections[^1].ReturnType;
        object result = element switch
        {
            _ when element == typeof(TDocument) => Collect<TDocument>(),
            _ when element == typeof(string) => Collect<string>(),
            _ when element == typeof(int) => Collect<int>(),
            _ when element == typeof(long) => Collect<long>(),
            _ when element == typeof(double) => Collect<double>(),
            _ when element == typeof(float) => Collect<float>(),
            _ when element == typeof(bool) => Collect<bool>(),
            _ when element == typeof(DateTime) => Collect<DateTime>(),
            _ when element == typeof(DateTimeOffset) => Collect<DateTimeOffset>(),
            _ when element == typeof(Guid) => Collect<Guid>(),
            _ when element == typeof(decimal) => Collect<decimal>(),
            _ when element == typeof(short) => Collect<short>(),
            _ when element == typeof(byte) => Collect<byte>(),
            _ when element == typeof(DateOnly) => Collect<DateOnly>(),
            _ when element == typeof(TimeOnly) => Collect<TimeOnly>(),
            _ when !asArray && typeof(TResult) == typeof(object) => Collect<object?>(),
            _ => throw new NotSupportedException(
                $"Executing a projection to '{element.Name}' through the provider is not AOT-compatible. " +
                "Enumerate the query instead, for example with .ToList()."),
        };
        return (TResult)result;

        object Collect<T>()
        {
            var list = Materialise<T>(plan, Find(plan));
            return asArray ? list.ToArray() : list;
        }
    }

    private List<T> Materialise<T>(LinqPlan plan, ArraySegment<ScoreDoc> found)
    {
        var results = new List<T>(found.Count);
        if (found.Count == 0)
            return results;

        var project = CompileProjection<T>(plan);
        foreach (var hit in found)
        {
            _searchOptions?.CancellationToken.ThrowIfCancellationRequested();
            var stored = StoredDocument.Create(
                _searcher.GetStoredFields(hit.DocId, _storedFieldNames),
                _hasBinaryFields ? _searcher.GetStoredBinaryFields(hit.DocId, _storedFieldNames) : null);
            results.Add(project(_map.FromStoredDocument(stored)));
        }

        return results;
    }

    private static Func<TDocument, T> CompileProjection<T>(LinqPlan plan)
    {
        if (plan.Projections.Count == 0)
            return static document => (T)(object)document!;

        var document = Expression.Parameter(typeof(TDocument), "document");
        Expression value = document;
        foreach (var projection in plan.Projections)
            value = Expression.Invoke(projection, value);
        if (value.Type != typeof(T))
            value = Expression.Convert(value, typeof(T));
        return Expression.Lambda<Func<TDocument, T>>(value, document).Compile(preferInterpretation: true);
    }

    #endregion
}

/// <summary>Lets a projected query ask for a list whose element type is known where it is enumerated.</summary>
internal interface ILinqListProvider
{
    List<TElement> ExecuteList<TElement>(Expression expression);
}
