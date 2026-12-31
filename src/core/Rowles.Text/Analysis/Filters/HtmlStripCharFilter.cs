using System.Net;

namespace Rowles.LeanCorpus.Analysis.Filters;

/// <summary>
/// Replaces HTML/XML tags and comments by a space and HTML entities by their characters, while preserving source
/// offset corrections.
/// </summary>
/// <remarks>
/// A <c>&lt;</c> that starts no tag, as in <c>a &lt; b</c>, stays in the text. An entity with an unknown name or a
/// control character becomes a space.
/// </remarks>
public sealed class HtmlStripCharFilter : ICharFilter
{
    /// <inheritdoc/>
    public CharFilterResult Filter(ReadOnlySpan<char> input)
    {
        if (input.IndexOfAny('<', '&') < 0)
            return new CharFilterResult(input.ToString());

        var output = new CharFilterResultBuilder(input);
        // After this place there is no '>', so nothing there can be a tag.
        int lastTagEnd = input.LastIndexOf('>');
        int lastCommentEnd = input.LastIndexOf("-->");
        bool readQuotes = true;
        int copied = 0;
        int position = 0;
        while (true)
        {
            int next = input[position..].IndexOfAny('<', '&');
            if (next < 0)
                break;

            position += next;
            string replacement = " ";
            int length = 0;
            if (input[position] == '&')
                length = ReadEntity(input[position..], out replacement);
            else if (position < lastTagEnd)
                length = ReadTag(input[position..], position < lastCommentEnd, ref readQuotes);
            if (length == 0)
            {
                position++;
                continue;
            }

            output.AppendUnchanged(input[copied..position], copied);
            output.AppendReplacement(replacement, position, length);
            position += length;
            copied = position;
        }

        output.AppendUnchanged(input[copied..], copied);
        return output.Build();
    }

    /// <summary>The length of the tag or comment at the start of a text that has a '>' further on, or 0.</summary>
    private static int ReadTag(ReadOnlySpan<char> text, bool hasCommentEnd, ref bool readQuotes)
    {
        if (text.Length < 2 || !(char.IsLetter(text[1]) || text[1] is '/' or '!' or '?'))
            return 0;

        const string CommentStart = "<!--";
        if (hasCommentEnd && text.StartsWith(CommentStart, StringComparison.Ordinal))
        {
            int end = text[CommentStart.Length..].IndexOf("-->");
            if (end >= 0)
                return CommentStart.Length + end + "-->".Length;
        }

        // A '>' in a quoted attribute value does not end the tag. A quote that is never closed is no quote.
        int position = 1;
        while (readQuotes)
        {
            int next = text[position..].IndexOfAny('>', '"', '\'');
            if (next < 0)
            {
                // Every '>' looks quoted. Later tags do not read on to the end of the text again to find that out.
                readQuotes = false;
                break;
            }

            position += next;
            if (text[position] == '>')
                return position + 1;

            int closing = text[..position].TrimEnd().EndsWith('=') ? text[(position + 1)..].IndexOf(text[position]) : -1;
            position += closing < 0 ? 1 : closing + 2;
        }

        return text.IndexOf('>') + 1;
    }

    /// <summary>The length of the entity at the start of the text, or 0, and the characters it stands for.</summary>
    private static int ReadEntity(ReadOnlySpan<char> text, out string replacement)
    {
        replacement = " ";
        int end = 1;
        if (end < text.Length && text[end] == '#')
            end++;
        int nameStart = end;
        while (end < text.Length && IsWordChar(text[end]))
            end++;
        if (end == nameStart || end >= text.Length || text[end] != ';')
            return 0;

        end++;
        string entity = text[..end].ToString();
        string decoded = WebUtility.HtmlDecode(entity);
        if (decoded != entity && !decoded.Any(char.IsControl))
            replacement = decoded;
        return end;
    }

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
}
