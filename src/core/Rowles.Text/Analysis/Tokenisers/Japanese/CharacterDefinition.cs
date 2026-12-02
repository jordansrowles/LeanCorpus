using System.Buffers.Binary;

namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>
/// The character classes of a lattice dictionary (MeCab <c>char.def</c>), which decide how unknown
/// words are formed.
/// </summary>
/// <remarks>
/// <para>Version 1 has the twelve IPADIC classes in a fixed order: 65,536 class bytes, then one flag
/// byte per class (bit 0 invoke, bit 1 group).</para>
/// <para>Version 2 starts with the class count and the default class (two <c>int32</c>), then two
/// bytes per class (flags, then the MeCab <c>LENGTH</c>), then the 65,536 class bytes. Characters
/// outside the Basic Multilingual Plane take the default class.</para>
/// </remarks>
internal readonly ref struct CharacterDefinition
{
    internal const int CharacterCount = 0x10000;
    internal const int ClassCount = 12;
    internal const byte Ngram = 0;
    internal const byte Default = 1;
    internal const byte Space = 2;
    internal const byte Symbol = 3;
    internal const byte Numeric = 4;
    internal const byte Alpha = 5;
    internal const byte Cyrillic = 6;
    internal const byte Greek = 7;
    internal const byte Hiragana = 8;
    internal const byte Katakana = 9;
    internal const byte Kanji = 10;
    internal const byte KanjiNumeric = 11;

    internal const byte InvokeFlag = 1;
    internal const byte GroupFlag = 2;
    internal const int MaximumClassCount = 255;

    private readonly ReadOnlySpan<byte> _classes;
    private readonly ReadOnlySpan<byte> _attributes;
    private readonly int _stride;

    internal CharacterDefinition(ReadOnlySpan<byte> data)
        : this(data, JapaneseLanguageCodec.Version1)
    {
    }

    internal CharacterDefinition(ReadOnlySpan<byte> data, int version)
    {
        if (version == JapaneseLanguageCodec.Version1)
        {
            if (data.Length != CharacterCount + ClassCount)
                throw new InvalidDataException("Japanese character definition section has an invalid length.");

            _classes = data[..CharacterCount];
            _attributes = data[CharacterCount..];
            _stride = 1;
            Classes = ClassCount;
            DefaultClass = Default;
            return;
        }

        if (data.Length < 8)
            throw new InvalidDataException("Character definition section is truncated.");

        int classes = BinaryPrimitives.ReadInt32LittleEndian(data);
        int defaultClass = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (classes <= 0 || classes > MaximumClassCount || defaultClass < 0 || defaultClass >= classes)
            throw new InvalidDataException("Character definition class count or default class is invalid.");
        if (data.Length != 8 + (classes * 2) + CharacterCount)
            throw new InvalidDataException("Character definition section has an invalid length.");

        _attributes = data.Slice(8, classes * 2);
        _classes = data[(8 + (classes * 2))..];
        _stride = 2;
        Classes = classes;
        DefaultClass = (byte)defaultClass;
    }

    internal int Classes { get; }

    internal byte DefaultClass { get; }

    internal byte GetClass(char value) => _classes[value];

    internal bool IsInvoke(char value) => (Flags(GetClass(value)) & InvokeFlag) != 0;

    internal bool IsGroup(char value) => (Flags(GetClass(value)) & GroupFlag) != 0;

    /// <summary>The MeCab <c>LENGTH</c> of a class: unknown words of 1 to this many characters are also formed.</summary>
    internal int GetLength(byte characterClass) => _stride == 2 ? _attributes[(characterClass * 2) + 1] : 0;

    /// <summary>Checks that every character maps to a declared class.</summary>
    internal void Validate()
    {
        foreach (byte value in _classes)
        {
            if (value >= Classes)
                throw new InvalidDataException("Character definition maps a character to an undeclared class.");
        }
    }

    private byte Flags(byte characterClass) => _attributes[characterClass * _stride];
}
