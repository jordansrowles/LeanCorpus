using System.Buffers;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Maps specific characters or strings to replacements using a lookup table.
/// Useful for normalising special characters (e.g., smart quotes → straight quotes).
/// </summary>
/// <remarks>
/// The text is read once, from start to end. Where several source strings match, the longest is replaced. A
/// replacement is not mapped again, so the order of the mappings does not matter.
/// </remarks>
public sealed class MappingCharFilter : ICharFilter
{
    // The mappings by the first character of their source, the longest source first.
    private readonly Dictionary<char, (string From, string To)[]> _mappings;
    private readonly SearchValues<char> _firstCharacters;

    /// <summary>
    /// Initialises a new <see cref="MappingCharFilter"/> with the specified character mappings.
    /// </summary>
    /// <param name="mappings">A dictionary mapping source strings to their replacement strings.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="mappings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when a source string is empty.</exception>
    public MappingCharFilter(IReadOnlyDictionary<string, string> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        if (mappings.Any(static mapping => mapping.Key.Length == 0))
            throw new ArgumentException("An empty string cannot be mapped.", nameof(mappings));

        _mappings = mappings.GroupBy(static mapping => mapping.Key[0]).ToDictionary(
            static group => group.Key,
            static group => group.OrderByDescending(static mapping => mapping.Key.Length)
                .Select(static mapping => (mapping.Key, mapping.Value ?? string.Empty)).ToArray());
        _firstCharacters = SearchValues.Create([.. _mappings.Keys]);
    }

    /// <inheritdoc/>
    public CharFilterResult Filter(ReadOnlySpan<char> input)
    {
        CharFilterResultBuilder? output = null;
        int copied = 0;
        int position = 0;
        while (true)
        {
            int next = input[position..].IndexOfAny(_firstCharacters);
            if (next < 0)
                break;

            position += next;
            if (!TryMatch(input[position..], out string from, out string to))
            {
                position++;
                continue;
            }

            output ??= new CharFilterResultBuilder(input);
            output.AppendUnchanged(input[copied..position], copied);
            output.AppendReplacement(to, position, from.Length);
            position += from.Length;
            copied = position;
        }

        if (output is null)
            return new CharFilterResult(input.ToString());
        output.AppendUnchanged(input[copied..], copied);
        return output.Build();
    }

    private bool TryMatch(ReadOnlySpan<char> text, out string from, out string to)
    {
        foreach (var mapping in _mappings[text[0]])
        {
            if (text.StartsWith(mapping.From, StringComparison.Ordinal))
            {
                (from, to) = mapping;
                return true;
            }
        }

        (from, to) = (string.Empty, string.Empty);
        return false;
    }
}
