namespace Rowles.LeanCorpus.Search.Queries;

/// <summary>Matches documents containing any exact UTF-8 term in the supplied set.</summary>
public sealed class TermsQuery : Query
{
    // The field name, a zero byte and the term. Everything reads the terms from here, so that a query always finds
    // what it says it looks for.
    private readonly byte[][] _qualifiedTerms;

    /// <inheritdoc/>
    public override string Field { get; }

    /// <summary>Gets the distinct, byte-sorted UTF-8 terms.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Terms { get; }

    internal IReadOnlyList<byte[]> QualifiedTerms => _qualifiedTerms;

    /// <summary>Initialises a new <see cref="TermsQuery"/>.</summary>
    public TermsQuery(string field, params ReadOnlyMemory<byte>[] terms)
        : this(field, (IEnumerable<ReadOnlyMemory<byte>>)terms)
    {
    }

    /// <summary>Initialises a new <see cref="TermsQuery"/>.</summary>
    public TermsQuery(string field, IEnumerable<ReadOnlyMemory<byte>> terms)
    {
        if (string.IsNullOrWhiteSpace(field))
            throw new ArgumentException("Field must be a non-empty value.", nameof(field));
        ArgumentNullException.ThrowIfNull(terms);

        Field = field;
        var values = new List<byte[]>();
        foreach (var term in terms)
        {
            if (term.IsEmpty)
                throw new ArgumentException("Term values must be non-empty.", nameof(terms));
            values.Add(term.ToArray());
        }

        if (values.Count == 0)
            throw new ArgumentException("TermsQuery requires at least one term.", nameof(terms));

        values.Sort(ByteArrayComparer.Instance);
        int distinctCount = 1;
        for (int i = 1; i < values.Count; i++)
        {
            if (!values[i].AsSpan().SequenceEqual(values[distinctCount - 1]))
                values[distinctCount++] = values[i];
        }
        if (distinctCount > TermInSetQuery.MaxTermCount)
            throw new ArgumentException(
                $"TermsQuery supports at most {TermInSetQuery.MaxTermCount} distinct terms.",
                nameof(terms));

        byte[] fieldBytes = System.Text.Encoding.UTF8.GetBytes(field);
        _qualifiedTerms = new byte[distinctCount][];
        for (int i = 0; i < _qualifiedTerms.Length; i++)
            _qualifiedTerms[i] = [.. fieldBytes, 0, .. values[i]];
        Terms = Array.AsReadOnly(Array.ConvertAll(_qualifiedTerms, term => (ReadOnlyMemory<byte>)term.AsMemory(fieldBytes.Length + 1)));
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
    {
        if (obj is not TermsQuery other ||
            !string.Equals(Field, other.Field, StringComparison.Ordinal) ||
            Boost != other.Boost ||
            _qualifiedTerms.Length != other._qualifiedTerms.Length)
            return false;

        for (int i = 0; i < _qualifiedTerms.Length; i++)
        {
            if (!_qualifiedTerms[i].AsSpan().SequenceEqual(other._qualifiedTerms[i]))
                return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(nameof(TermsQuery));
        hash.Add(Field);
        foreach (var term in _qualifiedTerms)
            hash.AddBytes(term);
        return CombineBoost(hash.ToHashCode());
    }

    /// <inheritdoc/>
    public override void Visit(QueryVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        visitor.VisitLeaf(this);
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        internal static readonly ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;
            return x.AsSpan().SequenceCompareTo(y);
        }
    }
}
