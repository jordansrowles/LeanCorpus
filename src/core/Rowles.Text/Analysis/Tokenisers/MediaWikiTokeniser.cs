using System.Buffers;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// Tokeniser for common MediaWiki markup including headings, links, categories,
/// emphasis markup, citations, URLs, and plain body text.
/// </summary>
public sealed class MediaWikiTokeniser : IShareableSpanTokeniser
{
    /// <summary>Token type emitted for MediaWiki categories.</summary>
    public const string CategoryType = "mediawiki.category";
    /// <summary>Token type emitted for MediaWiki internal links.</summary>
    public const string InternalLinkType = "mediawiki.internal-link";
    /// <summary>Token type emitted for MediaWiki external links.</summary>
    public const string ExternalLinkType = "mediawiki.external-link";
    /// <summary>Token type emitted for MediaWiki headings.</summary>
    public const string HeadingType = "mediawiki.heading";
    /// <summary>Token type emitted for MediaWiki bold markup.</summary>
    public const string BoldType = "mediawiki.bold";
    /// <summary>Token type emitted for MediaWiki italic markup.</summary>
    public const string ItalicType = "mediawiki.italic";
    /// <summary>Token type emitted for MediaWiki citations.</summary>
    public const string CitationType = "mediawiki.citation";

    private static readonly SearchValues<char> Openings = SearchValues.Create("[<'=");

    private readonly ISpanTokeniser _plainTokeniser;
    private readonly IcuTokeniser _icuTokeniser;

    /// <summary>
    /// Initialises a new <see cref="MediaWikiTokeniser"/>.
    /// </summary>
    /// <param name="icuTokeniser">
    /// Optional ICU tokeniser used for tokenising content within markup blocks.
    /// When null, a default parameterless <see cref="IcuTokeniser"/> is used.
    /// </param>
    /// <param name="plainTokeniser">
    /// Optional legacy compatibility wrapper used for body text between markup blocks.
    /// It does not implement UAX #29. When null, <see cref="UrlEmailTokeniser"/> is used.
    /// </param>
#pragma warning disable CS0618 // Retain the published constructor signature for compatibility.
    public MediaWikiTokeniser(
        IcuTokeniser? icuTokeniser = null,
        Uax29UrlEmailTokeniser? plainTokeniser = null)
    {
        _plainTokeniser = plainTokeniser is null
            ? (ISpanTokeniser)new UrlEmailTokeniser()
            : plainTokeniser;
        _icuTokeniser = icuTokeniser ?? new IcuTokeniser();
    }
#pragma warning restore CS0618

    /// <inheritdoc/>
    public void Tokenise(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        string text = input.ToString();
        var next = new NextOccurrences(text);
        int plainStart = 0;
        int index = 0;
        while (index < text.Length)
        {
            int distance = text.AsSpan(index).IndexOfAny(Openings);
            if (distance < 0)
                break;
            index += distance;

            // Quotes, brackets and equals signs that are not markup stay part of the plain text around them.
            Markup markup = text[index] switch
            {
                '=' => FindHeading(text, index, ref next),
                '\'' => FindQuoted(text, ref index, ref next),
                '<' => FindCitation(text, index, ref next),
                _ => FindLink(text, index, ref next),
            };
            if (markup.Type is null)
            {
                index++;
                continue;
            }

            AddPlainText(text, plainStart, index, sink);
            AddContent(text, markup, sink);
            index = plainStart = markup.End;
        }

        AddPlainText(text, plainStart, text.Length, sink);
    }

    private void AddPlainText(string text, int start, int end, ISpanTokenSink sink)
    {
        if (end > start)
            _plainTokeniser.Tokenise(text.AsSpan(start, end - start), new UnicodeTokenisation.OffsetShiftingSink(sink, start));
    }

    private void AddContent(string text, in Markup markup, ISpanTokenSink sink)
    {
        int start = markup.ContentStart;
        ISpanTokeniser tokeniser = _icuTokeniser;
        if (markup.UrlEnd > 0)
        {
            sink.Add(text.AsSpan(start, markup.UrlEnd - start), start, markup.UrlEnd, ExternalLinkType);
            start = markup.UrlEnd;
            tokeniser = _plainTokeniser;
        }

        if (markup.ContentEnd > start)
        {
            tokeniser.Tokenise(text.AsSpan(start, markup.ContentEnd - start),
                new UnicodeTokenisation.OffsetShiftingSink(sink, start, markup.Type));
        }
    }

    private static Markup FindHeading(string text, int index, ref NextOccurrences next)
    {
        if (index > 0 && text[index - 1] != '\n')
            return default;

        int markerLength = 1;
        while (index + markerLength < text.Length && text[index + markerLength] == '=' && markerLength < 6)
            markerLength++;
        if (markerLength < 2)
            return default;

        int lineEnd = next.LineEnd(index);
        int contentStart = index + markerLength;
        int closing = text.AsSpan(index, lineEnd - index).LastIndexOf(text.AsSpan(index, markerLength)) + index;
        return closing > contentStart ? new Markup(HeadingType, contentStart, closing, lineEnd) : default;
    }

    /// <summary>
    /// Finds bold and italic text, which ends on the line it starts on. Two quotes are italic, three bold and five both.
    /// Other quotes before them belong to the text, and <paramref name="index"/> moves past them.
    /// </summary>
    private static Markup FindQuoted(string text, ref int index, ref NextOccurrences next)
    {
        int length = CountQuotes(text, index);
        if (length == 1)
            return default;
        int delimiter = length switch { 2 => 2, 3 or 4 => 3, _ => 5 };
        int contentStart = index + length;
        int lineEnd = next.LineEnd(index);
        bool italicEnded = false, boldEnded = false;
        for (int at = contentStart; at < lineEnd;)
        {
            int distance = text.AsSpan(at, lineEnd - at).IndexOf('\'');
            if (distance < 0)
                break;
            at += distance;
            int closing = CountQuotes(text, at);
            italicEnded |= closing is 2 or >= 5;
            boldEnded |= closing >= 3;
            if ((italicEnded || delimiter == 3) && (boldEnded || delimiter == 2))
            {
                index = contentStart - delimiter;
                // Of four quotes, the first belongs to the text.
                return new Markup(delimiter == 2 ? ItalicType : BoldType, contentStart, closing == 4 ? at + 1 : at, at + closing);
            }

            at += closing;
        }

        index = contentStart - 1;
        return default;
    }

    private static int CountQuotes(string text, int index)
    {
        int distance = text.AsSpan(index).IndexOfAnyExcept('\'');
        return distance < 0 ? text.Length - index : distance;
    }

    private static Markup FindCitation(string text, int index, ref NextOccurrences next)
    {
        const string tag = "<ref";
        int nameEnd = index + tag.Length;
        if (!text.AsSpan(index).StartsWith(tag, StringComparison.OrdinalIgnoreCase)
            || nameEnd >= text.Length || (text[nameEnd] is not ('>' or '/') && !char.IsWhiteSpace(text[nameEnd])))
            return default;

        int tagEnd = next.TagEnd(nameEnd);
        if (tagEnd < 0)
            return default;
        int contentStart = tagEnd + 1;
        if (text[tagEnd - 1] == '/')
            return new Markup(CitationType, contentStart, contentStart, contentStart);
        int end = next.CitationEnd(contentStart);
        return end < 0 ? default : new Markup(CitationType, contentStart, end, end + "</ref>".Length);
    }

    private static Markup FindLink(string text, int index, ref NextOccurrences next)
    {
        if (index + 1 >= text.Length)
            return default;
        if (text[index + 1] != '[')
            return FindExternalLink(text, index, ref next);

        int contentStart = index + 2;
        int end = next.LinkEnd(contentStart);
        if (end < 0)
            return default;

        const string category = "Category:";
        ReadOnlySpan<char> content = text.AsSpan(contentStart, end - contentStart);
        if (content.StartsWith(category, StringComparison.OrdinalIgnoreCase))
        {
            // The part after the bar is the key that sorts the page within the category.
            int key = content.IndexOf('|');
            return new Markup(CategoryType, contentStart + category.Length, key < 0 ? end : contentStart + key, end + 2);
        }

        return new Markup(InternalLinkType, contentStart + content.LastIndexOf('|') + 1, end, end + 2);
    }

    private static Markup FindExternalLink(string text, int index, ref NextOccurrences next)
    {
        int contentStart = index + 1;
        if (!UnicodeTokenisation.TryReadUrl(text.AsSpan(), contentStart, out int urlEnd))
            return default;

        int closing = next.ClosingBracket(urlEnd);
        return closing < 0 || closing > next.LineEnd(index)
            ? default
            : new Markup(ExternalLinkType, contentStart, closing, closing + 1, urlEnd);
    }

    /// <summary>A piece of markup. Without a type, nothing was found.</summary>
    private readonly record struct Markup(string? Type, int ContentStart, int ContentEnd, int End, int UrlEnd = 0);

    /// <summary>
    /// Finds the end of markup. Each place found is kept until the search is past it, so that text with many openings and
    /// no end is not read again for each of them.
    /// </summary>
    private struct NextOccurrences(string text)
    {
        private int _lineEnd = -1, _linkEnd = -1, _closingBracket = -1, _tagEnd = -1, _citationEnd = -1;

        /// <summary>The end of the line, or of the text on the last line.</summary>
        internal int LineEnd(int from) => FindNext("\n", from, ref _lineEnd) is var end and >= 0 ? end : text.Length;

        internal int LinkEnd(int from) => FindNext("]]", from, ref _linkEnd);

        internal int ClosingBracket(int from) => FindNext("]", from, ref _closingBracket);

        internal int TagEnd(int from) => FindNext(">", from, ref _tagEnd);

        internal int CitationEnd(int from) => FindNext("</ref>", from, ref _citationEnd);

        private readonly int FindNext(string value, int from, ref int found)
        {
            if (found < from)
            {
                int distance = text.AsSpan(from).IndexOf(value, StringComparison.OrdinalIgnoreCase);
                found = distance < 0 ? int.MaxValue : from + distance;
            }

            return found == int.MaxValue ? -1 : found;
        }
    }
}
