using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// Owns an opened Korean lattice dictionary (a version 2 codec compiled from mecab-ko-dic by
/// <see cref="MeCabDictionaryCompiler"/>) used by one or more <see cref="KoreanTokeniser"/> instances.
/// </summary>
/// <remarks>
/// Dispose the dictionary after every tokeniser and analyser that uses it has finished. Disposal
/// waits for active tokenisation calls; later calls through those tokenisers throw
/// <see cref="ObjectDisposedException"/>.
/// </remarks>
public sealed class KoreanDictionary : IDisposable
{
    /// <summary>Opens and validates a Korean lattice codec from a file.</summary>
    /// <param name="path">Path to the codec.</param>
    /// <exception cref="ArgumentException">The path is null, empty or whitespace.</exception>
    /// <exception cref="FileNotFoundException">The codec file does not exist.</exception>
    /// <exception cref="InvalidDataException">The codec is malformed or unsupported.</exception>
    public KoreanDictionary(string path)
    {
        Lattice = new LatticeDictionary(path);
    }

    /// <summary>Opens and validates a Korean lattice codec from a stream, which the dictionary then owns.</summary>
    /// <param name="stream">
    /// The codec. An addressable unmanaged stream, including an embedded resource, is read in place;
    /// other streams (including SafeBuffer-backed mapped views) are copied into memory.
    /// The dictionary owns the stream and disposes it after copying or when the dictionary closes.
    /// </param>
    /// <exception cref="ArgumentNullException">The stream is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The codec is malformed or unsupported.</exception>
    public KoreanDictionary(Stream stream)
    {
        Lattice = new LatticeDictionary(LexiconStorage.FromStream(stream));
    }

    internal KoreanDictionary(LatticeDictionary lattice)
    {
        Lattice = lattice;
    }

    /// <summary>Gets the identity the compiler recorded in the codec, or <see langword="null"/>.</summary>
    public string? Identity => Lattice.Identity;

    internal LatticeDictionary Lattice { get; }

    /// <summary>Waits for active tokenisation calls to finish and closes the codec resource.</summary>
    public void Dispose() => Lattice.Dispose();
}

/// <summary>
/// Korean morphological tokeniser: a least-cost lattice search over a mecab-ko-dic dictionary,
/// with compounds and inflected forms decomposed into their morphemes.
/// </summary>
/// <remarks>
/// <para>Each whitespace-separated run is segmented separately. Punctuation is dropped. A compound
/// is replaced by its components, each with its own offsets; an inflected or pre-analysed form is
/// replaced by its morphemes, which keep the whole form's offsets. This matches the
/// <c>discard</c> decompounding mode of Lucene's Nori analyser. Other modes, part-of-speech
/// attributes and user dictionaries are not provided.</para>
/// <para>The tokeniser does not own the dictionary; keep it alive until tokenisation has finished.</para>
/// </remarks>
public sealed class KoreanTokeniser : IShareableSpanTokeniser
{
    /// <summary>Token type emitted for Korean dictionary tokens.</summary>
    public const string KoreanType = "korean";

    private readonly KoreanDictionary _dictionary;

    /// <summary>Initialises a non-owning tokeniser over an application-owned dictionary.</summary>
    /// <param name="dictionary">The dictionary used for tokenisation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="dictionary"/> is <see langword="null"/>.</exception>
    public KoreanTokeniser(KoreanDictionary dictionary)
    {
        _dictionary = dictionary ?? throw new ArgumentNullException(nameof(dictionary));
    }

    /// <inheritdoc/>
    public void Tokenise(ReadOnlySpan<char> input, ISpanTokenSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        using var use = _dictionary.Lattice.EnterUse();
        int i = 0;
        while (i < input.Length)
        {
            if (UnicodeTokenisation.IsWhiteSpaceAt(input, i, out int width))
            {
                i += width;
                continue;
            }

            int start = i;
            while (i < input.Length && !UnicodeTokenisation.IsWhiteSpaceAt(input, i, out width))
                i += UnicodeTokenisation.GetScalarUnitWidth(input, i);

            JapaneseViterbi.Tokenise(input[start..i], start, _dictionary.Lattice, sink, KoreanType, decompound: true);
        }
    }
}
