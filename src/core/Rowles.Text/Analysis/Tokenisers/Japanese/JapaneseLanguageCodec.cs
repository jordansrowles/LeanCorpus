using System.Buffers.Binary;

namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>
/// Reads a lattice-dictionary codec (<c>.jlc</c>): a section table followed by checksummed sections.
/// </summary>
/// <remarks>
/// <para>Version 1 holds one context ID per entry and an FST of surface forms, the IPADIC layout.
/// Version 2 holds separate left and right context IDs, sorted UTF-16 surface keys, a character
/// definition with any number of classes, decompositions and metadata, which UniDic and
/// mecab-ko-dic need. <see cref="MeCabDictionaryCompiler"/> writes version 2; both are read.</para>
/// <para>Sections are read in place from the storage, so an embedded or mapped codec is not
/// copied.</para>
/// </remarks>
internal sealed class JapaneseLanguageCodec : IDisposable
{
    internal const int Version1 = 1;
    internal const int Version2 = 2;
    internal const int EntrySize = 32;
    internal const int HeaderSize = 12;

    internal static ReadOnlySpan<byte> Magic => "JLC1"u8;

    private readonly LexiconStorage _storage;
    private readonly SectionDescriptor?[] _sections = new SectionDescriptor?[32];
    private bool _disposed;

    private JapaneseLanguageCodec(LexiconStorage storage, SectionDescriptor[] sections, int version)
    {
        _storage = storage;
        foreach (var section in sections)
            _sections[(int)section.Id] = section;
        Version = version;
    }

    internal int Version { get; }

    internal static JapaneseLanguageCodec Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Open(LexiconStorage.OpenFile(path));
    }

    /// <summary>Opens a codec and takes ownership of <paramref name="storage"/>.</summary>
    internal static JapaneseLanguageCodec Open(LexiconStorage storage)
    {
        try
        {
            if (!BitConverter.IsLittleEndian)
                throw new PlatformNotSupportedException("Lattice dictionaries are read in place and need a little-endian platform.");
            if (storage.Length < HeaderSize)
                throw new InvalidDataException("Japanese language codec is too small.");

            var header = storage.Read(0, HeaderSize);
            if (!header[..4].SequenceEqual(Magic))
                throw new InvalidDataException("Invalid Japanese language codec magic.");

            int version = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            if (version is not (Version1 or Version2))
                throw new InvalidDataException(
                    $"Unsupported Japanese language codec version {version}; expected {Version1} or {Version2}.");

            int sectionCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            if (sectionCount <= 0 || sectionCount > 32)
                throw new InvalidDataException("Japanese language codec section count is invalid.");

            long headerLength = checked(HeaderSize + ((long)sectionCount * EntrySize));
            if (headerLength > storage.Length)
                throw new InvalidDataException("Japanese language codec table is truncated.");

            var sections = ReadSectionTable(storage, sectionCount, headerLength);
            ValidateSectionData(storage, sections, headerLength);
            ValidateRequiredSections(sections, version);
            return new JapaneseLanguageCodec(storage, sections, version);
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    private static SectionDescriptor[] ReadSectionTable(LexiconStorage storage, int sectionCount, long headerLength)
    {
        var table = storage.Read(HeaderSize, sectionCount * EntrySize);
        var sections = new SectionDescriptor[sectionCount];
        uint seen = 0;
        for (int i = 0; i < sectionCount; i++)
        {
            var entry = table.Slice(i * EntrySize, EntrySize);
            int rawId = BinaryPrimitives.ReadInt32LittleEndian(entry);
            long offset = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(entry[16..]);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]);

            if (rawId < 1 || rawId > 31)
                throw new InvalidDataException($"Japanese language codec section id {rawId} is invalid.");

            uint bit = 1u << rawId;
            if ((seen & bit) != 0)
                throw new InvalidDataException($"Japanese language codec section id {rawId} is duplicated.");
            seen |= bit;

            if (offset < headerLength || length < 0 || offset > storage.Length - length)
                throw new InvalidDataException($"Japanese language codec section id {rawId} is outside the file.");
            if (length > int.MaxValue)
                throw new InvalidDataException($"Japanese language codec section {(JapaneseCodecSection)rawId} is too large.");

            sections[i] = new SectionDescriptor((JapaneseCodecSection)rawId, offset, length, checksum);
        }

        return sections;
    }

    private static void ValidateSectionData(LexiconStorage storage, SectionDescriptor[] sections, long headerLength)
    {
        Array.Sort(sections, static (left, right) => left.Offset.CompareTo(right.Offset));
        long previousEnd = headerLength;
        foreach (var section in sections)
        {
            if (section.Offset < previousEnd)
                throw new InvalidDataException("Japanese language codec sections overlap.");
            previousEnd = section.Offset + section.Length;

            uint actual = JapaneseCrc32.Compute(storage.Read(section.Offset, (int)section.Length));
            if (actual != section.Checksum)
                throw new InvalidDataException($"Japanese language codec section {section.Id} failed its checksum.");
        }
    }

    internal bool HasSection(JapaneseCodecSection id) => _sections[(int)id] is not null;

    internal ReadOnlySpan<byte> GetSection(JapaneseCodecSection id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var section = _sections[(int)id]
            ?? throw new InvalidDataException($"Japanese language codec section {id} is missing.");
        return _storage.Read(section.Offset, (int)section.Length);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _storage.Dispose();
    }

    internal static JapaneseCodecSection[] RequiredSections(int version) => version == Version1
        ?
        [
            JapaneseCodecSection.Fst, JapaneseCodecSection.KnownTargetOffsets, JapaneseCodecSection.KnownEntries,
            JapaneseCodecSection.UnknownTargetOffsets, JapaneseCodecSection.UnknownEntries,
            JapaneseCodecSection.CharacterDefinition, JapaneseCodecSection.ConnectionCosts,
        ]
        :
        [
            JapaneseCodecSection.KnownTargetOffsets, JapaneseCodecSection.KnownEntries,
            JapaneseCodecSection.UnknownTargetOffsets, JapaneseCodecSection.UnknownEntries,
            JapaneseCodecSection.CharacterDefinition, JapaneseCodecSection.ConnectionCosts,
            JapaneseCodecSection.KnownKeys, JapaneseCodecSection.KnownKeyOffsets,
            JapaneseCodecSection.Decompositions, JapaneseCodecSection.Metadata,
        ];

    private static void ValidateRequiredSections(SectionDescriptor[] sections, int version)
    {
        foreach (var required in RequiredSections(version))
        {
            if (!Array.Exists(sections, section => section.Id == required))
                throw new InvalidDataException($"Japanese language codec section {required} is missing.");
        }
    }

    private readonly record struct SectionDescriptor(
        JapaneseCodecSection Id,
        long Offset,
        long Length,
        uint Checksum);
}

internal enum JapaneseCodecSection
{
    /// <summary>Version 1: FST from UTF-8 surface forms to key indexes.</summary>
    Fst = 1,
    KnownTargetOffsets = 2,
    KnownEntries = 3,
    UnknownTargetOffsets = 4,
    UnknownEntries = 5,
    CharacterDefinition = 6,
    ConnectionCosts = 7,

    /// <summary>Version 2: UTF-16 surface forms in ordinal order.</summary>
    KnownKeys = 8,

    /// <summary>Version 2: <c>int32</c> character offsets of each key, plus the total.</summary>
    KnownKeyOffsets = 9,

    /// <summary>Version 2: component surfaces of decomposable entries, as UTF-16 counts and strings.</summary>
    Decompositions = 10,

    /// <summary>Version 2: UTF-8 <c>key=value</c> lines, including <c>identity</c>.</summary>
    Metadata = 11,
}
