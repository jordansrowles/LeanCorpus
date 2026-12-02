using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

#if !ROWLES_TEXT
using Rowles.LeanCorpus.Codecs.Fst;
#endif

namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>
/// An opened lattice-dictionary codec shared by the Japanese and Korean tokenisers, with the
/// lifetime rules of <see cref="JapaneseDictionary"/>.
/// </summary>
internal sealed class LatticeDictionary : IDisposable
{
    internal const int Version1EntrySize = 4;
    internal const int Version2EntrySize = 12;

    /// <summary>Entry flag: a compound whose components split the surface.</summary>
    internal const int CompoundFlag = 1;

    /// <summary>Entry flag: an inflected or pre-analysed form whose components keep the whole surface's offsets.</summary>
    internal const int InflectFlag = 2;

    internal const int DecompositionMask = 3;

    private readonly JapaneseLanguageCodec _codec;
#if ROWLES_TEXT
    private readonly JapaneseFstReader? _fst;
#else
    private readonly FstReader? _fst;
#endif
    private readonly int _entrySize;
    private readonly int _knownSourceCount;
    private readonly int _knownEntryCount;
    private readonly int _unknownSourceCount;
    private readonly int _unknownEntryCount;
    private readonly int _forwardCount;
    private readonly int _backwardCount;
    private readonly ReaderWriterLockSlim _lifetime = new(LockRecursionPolicy.NoRecursion);
    private bool _disposed;

    internal LatticeDictionary(string path)
        : this(OpenPath(path))
    {
    }

    /// <summary>Opens a codec and takes ownership of <paramref name="storage"/>.</summary>
    internal LatticeDictionary(LexiconStorage storage)
        : this(JapaneseLanguageCodec.Open(storage))
    {
    }

    private LatticeDictionary(JapaneseLanguageCodec codec)
    {
        _codec = codec;
        try
        {
            Version = codec.Version;
            _entrySize = Version == JapaneseLanguageCodec.Version1 ? Version1EntrySize : Version2EntrySize;

            if (Version == JapaneseLanguageCodec.Version1)
            {
#if ROWLES_TEXT
                _fst = JapaneseFstReader.Open(_codec.GetSection(JapaneseCodecSection.Fst));
#else
                _fst = FstReader.Open(_codec.GetSection(JapaneseCodecSection.Fst).ToArray());
#endif
            }

            _knownEntryCount = ValidateEntries(JapaneseCodecSection.KnownEntries);
            _knownSourceCount = ValidateOffsets(JapaneseCodecSection.KnownTargetOffsets, _knownEntryCount);
            if (_fst is not null)
            {
                if (_fst.Count != _knownSourceCount)
                    throw new InvalidDataException("Japanese FST and target map counts differ.");
            }
            else
            {
                var keys = KnownKeys;
                keys.Validate("Lattice dictionary");
                if (keys.Count != _knownSourceCount)
                    throw new InvalidDataException("Lattice dictionary key and target map counts differ.");
            }

            var characters = CharacterDefinition;
            if (Version != JapaneseLanguageCodec.Version1)
                characters.Validate();

            _unknownEntryCount = ValidateEntries(JapaneseCodecSection.UnknownEntries);
            _unknownSourceCount = ValidateOffsets(JapaneseCodecSection.UnknownTargetOffsets, _unknownEntryCount);
            if (_unknownSourceCount != characters.Classes)
                throw new InvalidDataException("Japanese unknown dictionary class count is invalid.");

            var costs = _codec.GetSection(JapaneseCodecSection.ConnectionCosts);
            if (costs.Length < 8)
                throw new InvalidDataException("Japanese connection-cost section is truncated.");

            _forwardCount = BinaryPrimitives.ReadInt32LittleEndian(costs);
            _backwardCount = BinaryPrimitives.ReadInt32LittleEndian(costs[4..]);
            if (_forwardCount <= 0 || _backwardCount <= 0)
                throw new InvalidDataException("Japanese connection-cost dimensions are invalid.");

            long expectedLength = 8 + ((long)_forwardCount * _backwardCount * sizeof(short));
            if (costs.Length != expectedLength)
                throw new InvalidDataException("Japanese connection-cost section has an invalid length.");

            ValidateEntryFields(JapaneseCodecSection.KnownEntries, _knownEntryCount);
            ValidateEntryFields(JapaneseCodecSection.UnknownEntries, _unknownEntryCount);
            Metadata = ReadMetadata();
        }
        catch
        {
            _codec.Dispose();
            throw;
        }
    }

    internal int Version { get; }

    /// <summary>The metadata a version 2 codec records, such as <c>identity</c>; empty for version 1.</summary>
    internal IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>The identity recorded by the compiler, or <see langword="null"/> for version 1.</summary>
    internal string? Identity => Metadata.TryGetValue("identity", out var identity) ? identity : null;

#if ROWLES_TEXT
    internal JapaneseFstReader.PrefixCursor CreateFstCursor() => _fst!.CreatePrefixCursor();
#else
    internal FstReader.PrefixCursor CreateFstCursor() => _fst!.CreatePrefixCursor();
#endif

    internal LexiconKeyTable KnownKeys => LexiconKeyTable.FromBytes(
        _codec.GetSection(JapaneseCodecSection.KnownKeys),
        _codec.GetSection(JapaneseCodecSection.KnownKeyOffsets));

    internal CharacterDefinition CharacterDefinition
        => new(_codec.GetSection(JapaneseCodecSection.CharacterDefinition), Version);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void GetKnownRange(int sourceId, out int start, out int count)
        => GetRange(JapaneseCodecSection.KnownTargetOffsets, sourceId, _knownSourceCount, out start, out count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void GetUnknownRange(int sourceId, out int start, out int count)
        => GetRange(JapaneseCodecSection.UnknownTargetOffsets, sourceId, _unknownSourceCount, out start, out count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LatticeEntry GetKnownEntry(int index)
        => GetEntry(JapaneseCodecSection.KnownEntries, index, _knownEntryCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LatticeEntry GetUnknownEntry(int index)
        => GetEntry(JapaneseCodecSection.UnknownEntries, index, _unknownEntryCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetConnectionCost(int forwardId, int backwardId)
    {
        if ((uint)forwardId >= (uint)_forwardCount || (uint)backwardId >= (uint)_backwardCount)
            throw new InvalidDataException("Japanese dictionary context id is outside the connection matrix.");

        var section = _codec.GetSection(JapaneseCodecSection.ConnectionCosts);
        int offset = 8 + (((backwardId * _forwardCount) + forwardId) * sizeof(short));
        return BinaryPrimitives.ReadInt16LittleEndian(section[offset..]);
    }

    /// <summary>
    /// Returns the components of a decomposable entry, as UTF-16 lengths each followed by its
    /// characters, after the leading count.
    /// </summary>
    internal ReadOnlySpan<char> GetDecomposition(int offset, out int count)
    {
        var data = MemoryMarshal.Cast<byte, char>(_codec.GetSection(JapaneseCodecSection.Decompositions));
        if ((uint)offset >= (uint)data.Length)
            throw new InvalidDataException("Lattice dictionary decomposition offset is invalid.");
        count = data[offset];
        return data[(offset + 1)..];
    }

    // Both tokenisers immediately put this lease in a using declaration. Ownership of the
    // read lock transfers to UseLease.Dispose; the rejected-entry path releases it here.
    [SuppressMessage("Reliability", "S2222:Locks should be released on all paths",
        Justification = "The returned synchronous using lease releases the read lock in Dispose, including when the token sink throws.")]
    internal UseLease EnterUse()
    {
        _lifetime.EnterReadLock();
        if (_disposed)
        {
            _lifetime.ExitReadLock();
            throw new ObjectDisposedException(nameof(JapaneseDictionary));
        }

        return new UseLease(this);
    }

    public void Dispose()
    {
        _lifetime.EnterWriteLock();
        try
        {
            if (_disposed)
                return;

            _disposed = true;
            _codec.Dispose();
        }
        finally
        {
            _lifetime.ExitWriteLock();
        }
    }

    internal readonly struct UseLease : IDisposable
    {
        private readonly LatticeDictionary _owner;

        internal UseLease(LatticeDictionary owner) => _owner = owner;

        public void Dispose() => _owner._lifetime.ExitReadLock();
    }

    private static JapaneseLanguageCodec OpenPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!LexiconFiles.Exists(fullPath))
            throw new FileNotFoundException($"Japanese language codec not found at '{fullPath}'.", fullPath);
        return JapaneseLanguageCodec.Open(fullPath);
    }

    private Dictionary<string, string> ReadMetadata()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!_codec.HasSection(JapaneseCodecSection.Metadata))
            return metadata;

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(_codec.GetSection(JapaneseCodecSection.Metadata));
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("Lattice dictionary metadata is not valid UTF-8.", exception);
        }

        foreach (var line in text.Split('\n'))
        {
            int equals = line.IndexOf('=');
            if (equals > 0)
                metadata[line[..equals]] = line[(equals + 1)..];
        }

        return metadata;
    }

    private int ValidateEntries(JapaneseCodecSection sectionId)
    {
        int length = _codec.GetSection(sectionId).Length;
        if (length == 0 || length % _entrySize != 0)
            throw new InvalidDataException($"Japanese dictionary section {sectionId} has an invalid length.");
        return length / _entrySize;
    }

    private void ValidateEntryFields(JapaneseCodecSection sectionId, int entryCount)
    {
        var decompositionBytes = Version == JapaneseLanguageCodec.Version1
            ? ReadOnlySpan<byte>.Empty
            : _codec.GetSection(JapaneseCodecSection.Decompositions);
        if (decompositionBytes.Length % sizeof(char) != 0)
            throw new InvalidDataException("Lattice dictionary decomposition section has an invalid length.");
        var decompositions = MemoryMarshal.Cast<byte, char>(decompositionBytes);
        int decompositionLength = decompositions.Length;
        var entries = _codec.GetSection(sectionId);
        for (int i = 0; i < entryCount; i++)
        {
            var entry = ReadEntry(entries, i * _entrySize);
            if (entry.LeftId >= _backwardCount || entry.RightId >= _forwardCount
                || Version == JapaneseLanguageCodec.Version1 && (entry.LeftId >= _forwardCount || entry.RightId >= _backwardCount))
            {
                throw new InvalidDataException($"Japanese dictionary section {sectionId} contains an invalid context id.");
            }

            if (entry.Decomposition >= decompositionLength || (entry.Decomposition < 0) != (entry.DecompositionKind == 0))
                throw new InvalidDataException($"Lattice dictionary section {sectionId} contains an invalid decomposition.");
            if (entry.Decomposition >= 0)
                ValidateDecomposition(decompositions, entry.Decomposition);
        }
    }

    private static void ValidateDecomposition(ReadOnlySpan<char> data, int offset)
    {
        int count = data[offset++];
        if (count == 0)
            throw new InvalidDataException("Lattice dictionary decomposition has no components.");
        for (int i = 0; i < count; i++)
        {
            if (offset >= data.Length)
                throw new InvalidDataException("Lattice dictionary decomposition is truncated.");
            int length = data[offset++];
            if (length == 0 || length > data.Length - offset)
                throw new InvalidDataException("Lattice dictionary decomposition has an invalid component length.");
            offset += length;
        }
    }

    private int ValidateOffsets(JapaneseCodecSection sectionId, int entryCount)
    {
        var offsets = _codec.GetSection(sectionId);
        if (offsets.Length < sizeof(int) * 2 || offsets.Length % sizeof(int) != 0)
            throw new InvalidDataException($"Japanese dictionary section {sectionId} has an invalid length.");

        int count = offsets.Length / sizeof(int);
        int previous = BinaryPrimitives.ReadInt32LittleEndian(offsets);
        if (previous != 0)
            throw new InvalidDataException($"Japanese dictionary section {sectionId} must start at zero.");

        for (int i = 1; i < count; i++)
        {
            int current = BinaryPrimitives.ReadInt32LittleEndian(offsets[(i * sizeof(int))..]);
            if (current < previous || current > entryCount)
                throw new InvalidDataException($"Japanese dictionary section {sectionId} is not monotonic.");
            previous = current;
        }

        if (previous != entryCount)
            throw new InvalidDataException($"Japanese dictionary section {sectionId} does not cover every entry.");

        return count - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void GetRange(JapaneseCodecSection sectionId, int sourceId, int sourceCount, out int start, out int count)
    {
        if ((uint)sourceId >= (uint)sourceCount)
            throw new InvalidDataException($"Japanese dictionary source id {sourceId} is invalid.");

        var offsets = _codec.GetSection(sectionId);
        int byteOffset = sourceId * sizeof(int);
        start = BinaryPrimitives.ReadInt32LittleEndian(offsets[byteOffset..]);
        int end = BinaryPrimitives.ReadInt32LittleEndian(offsets[(byteOffset + sizeof(int))..]);
        count = end - start;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LatticeEntry GetEntry(JapaneseCodecSection sectionId, int index, int entryCount)
    {
        if ((uint)index >= (uint)entryCount)
            throw new InvalidDataException($"Japanese dictionary entry id {index} is invalid.");

        return ReadEntry(_codec.GetSection(sectionId), index * _entrySize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LatticeEntry ReadEntry(ReadOnlySpan<byte> entries, int offset)
    {
        if (_entrySize == Version1EntrySize)
        {
            // Version 1 stores one context ID used on both sides.
            int contextId = BinaryPrimitives.ReadUInt16LittleEndian(entries[offset..]);
            return new LatticeEntry(contextId, contextId, BinaryPrimitives.ReadInt16LittleEndian(entries[(offset + 2)..]), 0, -1);
        }

        return new LatticeEntry(
            BinaryPrimitives.ReadUInt16LittleEndian(entries[offset..]),
            BinaryPrimitives.ReadUInt16LittleEndian(entries[(offset + 2)..]),
            BinaryPrimitives.ReadInt16LittleEndian(entries[(offset + 4)..]),
            BinaryPrimitives.ReadUInt16LittleEndian(entries[(offset + 6)..]) & DecompositionMask,
            BinaryPrimitives.ReadInt32LittleEndian(entries[(offset + 8)..]));
    }
}

/// <summary>One dictionary entry: context IDs, word cost and optional decomposition.</summary>
internal readonly record struct LatticeEntry(int LeftId, int RightId, int WordCost, int DecompositionKind, int Decomposition);
