namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>
/// Owns an opened Japanese language codec used by one or more tokenisers.
/// </summary>
/// <remarks>
/// <para>Version 1 codecs (the IPADIC layout) and version 2 codecs written by
/// <see cref="MeCabDictionaryCompiler"/> (for example from UniDic or NAIST-jdic) are both read.</para>
/// <para>Dispose the dictionary after every tokeniser and analyser that uses it has
/// finished. Disposal waits for active tokenisation calls; later calls through
/// those tokenisers throw <see cref="ObjectDisposedException"/>.</para>
/// </remarks>
public sealed class JapaneseDictionary : IDisposable
{
    /// <summary>
    /// Opens and validates a Japanese language codec from a versioned <c>.jlc</c> file.
    /// </summary>
    /// <param name="path">Path to the Japanese language codec.</param>
    /// <exception cref="ArgumentException">The path is null, empty or whitespace.</exception>
    /// <exception cref="FileNotFoundException">The codec file does not exist.</exception>
    /// <exception cref="InvalidDataException">The codec is malformed or unsupported.</exception>
    public JapaneseDictionary(string path)
    {
        Lattice = new LatticeDictionary(path);
    }

    /// <summary>
    /// Opens and validates a Japanese language codec from a stream, which the dictionary then owns.
    /// </summary>
    /// <param name="stream">
    /// The codec. An addressable unmanaged stream, including an embedded resource, is read in place;
    /// other streams (including SafeBuffer-backed mapped views) are copied into memory.
    /// The dictionary owns the stream and disposes it after copying or when the dictionary closes.
    /// </param>
    /// <exception cref="ArgumentNullException">The stream is <see langword="null"/>.</exception>
    /// <exception cref="InvalidDataException">The codec is malformed or unsupported.</exception>
    public JapaneseDictionary(Stream stream)
    {
        Lattice = new LatticeDictionary(LexiconStorage.FromStream(stream));
    }

    internal JapaneseDictionary(LatticeDictionary lattice)
    {
        Lattice = lattice;
    }

    /// <summary>
    /// Gets the identity the compiler recorded in a version 2 codec, or <see langword="null"/> for a
    /// version 1 codec.
    /// </summary>
    public string? Identity => Lattice.Identity;

    internal LatticeDictionary Lattice { get; }

    internal LatticeDictionary.UseLease EnterUse() => Lattice.EnterUse();

    /// <summary>
    /// Waits for active tokenisation calls to finish and closes the codec resource.
    /// </summary>
    public void Dispose() => Lattice.Dispose();
}
