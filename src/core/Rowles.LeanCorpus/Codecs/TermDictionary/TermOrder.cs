namespace Rowles.LeanCorpus.Codecs.TermDictionary;

/// <summary>
/// Term ordering shared by the term dictionary and everything that merges or compares terms in
/// dictionary order. The FST stores keys in UTF-8 byte order, so any consumer that walks
/// dictionary entries must compare terms the same way.
/// </summary>
internal static class TermOrder
{
    /// <summary>
    /// Orders two strings exactly as their UTF-8 encodings compare bytewise (Unicode scalar order),
    /// without encoding them. UTF-16 order differs only where a surrogate meets U+E000 to U+FFFF,
    /// so those code units are remapped before comparison.
    /// </summary>
    internal static int CompareUtf8Order(string left, string right)
    {
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            char a = left[i], b = right[i];
            if (a != b)
                return ScalarOrderKey(a) - ScalarOrderKey(b);
        }

        return left.Length - right.Length;
    }

    private static int ScalarOrderKey(char c)
        => c < 0xD800 ? c : c >= 0xE000 ? c - 0x800 : c + 0x2000;
}
