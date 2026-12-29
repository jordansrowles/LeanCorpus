using System.Text;
namespace Rowles.LeanCorpus.Codecs.Fst;

/// <summary>
/// Accepts any byte sequence that starts with a given UTF-8 prefix.
/// States: 0..prefix.Length-1 = matching prefix bytes, prefix.Length = accepted (sink).
/// </summary>
public sealed class PrefixAutomaton : IAutomaton
{
    private readonly byte[] _prefix;

    /// <summary>
    /// Initialises a new <see cref="PrefixAutomaton"/> from a string prefix, converted to UTF-8.
    /// </summary>
    /// <param name="prefix">The string prefix to match.</param>
    public PrefixAutomaton(string prefix)
    {
        _prefix = Encoding.UTF8.GetBytes(prefix);
    }

    /// <summary>
    /// Initialises a new <see cref="PrefixAutomaton"/> from a raw UTF-8 byte prefix.
    /// </summary>
    /// <param name="prefixUtf8">The UTF-8 byte prefix to match.</param>
    public PrefixAutomaton(ReadOnlySpan<byte> prefixUtf8)
    {
        _prefix = prefixUtf8.ToArray();
    }

    /// <inheritdoc/>
    public int Start => 0;

    /// <inheritdoc/>
    public int Step(int state, byte input)
    {
        if (state < 0) return -1;
        if (state >= _prefix.Length)
            return state; // Already past prefix — accept everything
        return input == _prefix[state] ? state + 1 : -1;
    }

    /// <inheritdoc/>
    public bool IsAccept(int state) => state >= _prefix.Length;

    /// <inheritdoc/>
    public bool CanMatch(int state) => state >= 0;
}
