using System.Text;

namespace Rowles.LeanCorpus.Index.Indexer;

/// <summary>
/// A compact delete command: field identified by ordinal (avoids repeated string
/// hashing), term stored as UTF-8 bytes, and the qualified-term prefix
/// (<c>fieldName + \0</c>) pre-encoded for direct byte-level lookup.
/// </summary>
/// <remarks>
/// <see cref="HardSequence"/> and <see cref="SoftSequence"/> are the admission numbers of the
/// latest hard and soft delete of the term (ADR061), or zero when there is none. Each applies
/// only to documents admitted before it. A hard delete always wins over a soft delete of the
/// same document.
/// </remarks>
internal readonly record struct DeleteTerm(
    int FieldOrdinal,
    byte[] TermUtf8,
    byte[] FieldPrefixUtf8,
    long HardSequence,
    long SoftSequence
)
{
    /// <summary>Whether the term carries only a soft delete.</summary>
    public bool IsSoftDelete => HardSequence == 0;

    /// <summary>Combine prefix + term into qualified UTF-8 bytes for FST lookup.</summary>
    public byte[] BuildQualifiedTermBytes()
    {
        var result = new byte[FieldPrefixUtf8.Length + TermUtf8.Length];
        FieldPrefixUtf8.CopyTo(result, 0);
        TermUtf8.CopyTo(result, FieldPrefixUtf8.Length);
        return result;
    }
}

/// <summary>A queued delete of every document matching <see cref="Query"/>, admitted before <see cref="Sequence"/>.</summary>
internal sealed record QueryDelete(Search.Query Query, long Sequence, bool IsSoftDelete);
