using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>Options for <see cref="MeCabDictionaryCompiler"/>.</summary>
public sealed class MeCabCompilerOptions
{
    /// <summary>
    /// Gets the dictionary's name, recorded in its identity, such as <c>unidic-cwj</c>. Letters,
    /// digits, <c>.</c>, <c>_</c> and <c>-</c> only.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets the dictionary's upstream version, recorded in its identity, such as <c>3.1.0</c>.
    /// Letters, digits, <c>.</c>, <c>_</c> and <c>-</c> only.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>Gets the encoding of the source files. The default is UTF-8; IPADIC and NAIST-jdic use EUC-JP.</summary>
    public Encoding Encoding { get; init; } = new UTF8Encoding(false, true);

    /// <summary>
    /// Gets a value indicating whether to record mecab-ko-dic decompositions: compound, inflected and
    /// pre-analysed entries (column 9) are split into the morphemes of their expression (column 12).
    /// </summary>
    public bool Decompositions { get; init; }
}

/// <summary>
/// Compiles a MeCab-format dictionary (<c>*.csv</c>, <c>matrix.def</c>, <c>char.def</c> and
/// <c>unk.def</c>, as in UniDic, NAIST-jdic, IPADIC and mecab-ko-dic) into a version 2 lattice codec
/// for <see cref="Japanese.JapaneseDictionary"/> and <see cref="KoreanDictionary"/>.
/// </summary>
/// <remarks>
/// <para>The output is deterministic: the same sources and options give the same bytes. The codec
/// records an identity, <c>&lt;name&gt;/&lt;version&gt;+sha256:&lt;hash&gt;</c>, where the hash covers every
/// source file, the options and the compiler revision, so the analysis identity follows the
/// dictionary that produced the tokens. Empty known-surface rows are discarded, as in MeCab;
/// dictionaries with no non-empty surfaces are rejected.</para>
/// <para>Only the surface form, context IDs and word cost of each entry are kept, plus the
/// decomposition when <see cref="MeCabCompilerOptions.Decompositions"/> is set. Compiling a large
/// dictionary processes its full connection matrix, so compile once and register the result by
/// path rather than rebuilding it during application start-up.</para>
/// </remarks>
public static class MeCabDictionaryCompiler
{
    /// <summary>The compiler revision. Raise it whenever the same sources would compile differently.</summary>
    internal const int Revision = 1;

    private const int Alignment = 8;

    /// <summary>Compiles the dictionary in <paramref name="sourceDirectory"/> to a file.</summary>
    /// <param name="sourceDirectory">The directory with the dictionary's source files.</param>
    /// <param name="outputPath">The codec file to create or replace.</param>
    /// <param name="options">The dictionary's name, version and format options.</param>
    /// <returns>The identity recorded in the codec.</returns>
    /// <exception cref="ArgumentException">An argument is invalid.</exception>
    /// <exception cref="InvalidDataException">A source file is malformed.</exception>
    public static string Compile(string sourceDirectory, string outputPath, MeCabCompilerOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        using var output = LexiconFiles.Create(outputPath);
        return Compile(sourceDirectory, output, options);
    }

    /// <summary>Compiles the dictionary in <paramref name="sourceDirectory"/> to a seekable stream.</summary>
    /// <param name="sourceDirectory">The directory with the dictionary's source files.</param>
    /// <param name="output">A writable, seekable stream. It is not disposed.</param>
    /// <param name="options">The dictionary's name, version and format options.</param>
    /// <returns>The identity recorded in the codec.</returns>
    /// <exception cref="ArgumentException">An argument is invalid.</exception>
    /// <exception cref="InvalidDataException">A source file is malformed.</exception>
    public static string Compile(string sourceDirectory, Stream output, MeCabCompilerOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        if (!output.CanWrite || !output.CanSeek)
            throw new ArgumentException("The output stream must be writable and seekable.", nameof(output));
        ValidateLabel(options.Name, nameof(options));
        ValidateLabel(options.Version, nameof(options));
        if (!LexiconFiles.DirectoryExists(sourceDirectory))
            throw new DirectoryNotFoundException($"MeCab dictionary directory '{sourceDirectory}' does not exist.");

        var csvFiles = LexiconFiles.GetFiles(sourceDirectory, "*.csv");
        Array.Sort(csvFiles, static (left, right) => string.CompareOrdinal(Path.GetFileName(left), Path.GetFileName(right)));
        if (csvFiles.Length == 0)
            throw new InvalidDataException($"No *.csv files were found in '{sourceDirectory}'.");

        string matrixPath = RequireFile(sourceDirectory, "matrix.def");
        string characterPath = RequireFile(sourceDirectory, "char.def");
        string unknownPath = RequireFile(sourceDirectory, "unk.def");

        string sourceHash = HashSources(csvFiles.Append(matrixPath).Append(characterPath).Append(unknownPath), options);
        string identity = $"{options.Name}/{options.Version}+sha256:{sourceHash[..16]}";

        var matrix = ReadMatrix(matrixPath);
        var characters = ReadCharacterDefinition(characterPath, options.Encoding);
        var decompositions = new List<char>();
        var known = new List<SourceEntry>(1 << 16);
        foreach (string csv in csvFiles)
            ReadEntries(csv, options.Encoding, options.Decompositions, known, decompositions, matrix, requireClass: null);

        if (known.Count == 0)
            throw new InvalidDataException("The MeCab dictionary contains no non-empty surfaces.");

        var unknownByClass = ReadUnknownEntriesByClass(unknownPath, options, decompositions, matrix, characters);

        // Group entries by surface in ordinal order, keeping source order within a surface.
        var order = new int[known.Count];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, (left, right) =>
        {
            int comparison = string.CompareOrdinal(known[left].Surface, known[right].Surface);
            return comparison != 0 ? comparison : left.CompareTo(right);
        });

        var keys = new List<char>(known.Count * 3);
        var keyOffsets = new List<int>(known.Count + 1);
        var targetOffsets = new List<int>(known.Count + 1);
        var entries = new byte[checked(known.Count * LatticeDictionary.Version2EntrySize)];
        string? previous = null;
        for (int i = 0; i < order.Length; i++)
        {
            var entry = known[order[i]];
            if (!string.Equals(previous, entry.Surface, StringComparison.Ordinal))
            {
                keyOffsets.Add(keys.Count);
                targetOffsets.Add(i);
                keys.AddRange(entry.Surface);
                previous = entry.Surface;
            }

            WriteEntry(entries.AsSpan(i * LatticeDictionary.Version2EntrySize), entry);
        }

        keyOffsets.Add(keys.Count);
        targetOffsets.Add(order.Length);

        var unknownOffsets = new int[unknownByClass.Length + 1];
        var unknownEntries = new List<SourceEntry>();
        for (int i = 0; i < unknownByClass.Length; i++)
        {
            unknownOffsets[i] = unknownEntries.Count;
            unknownEntries.AddRange(unknownByClass[i]);
        }

        unknownOffsets[^1] = unknownEntries.Count;
        var unknownBytes = new byte[unknownEntries.Count * LatticeDictionary.Version2EntrySize];
        for (int i = 0; i < unknownEntries.Count; i++)
            WriteEntry(unknownBytes.AsSpan(i * LatticeDictionary.Version2EntrySize), unknownEntries[i]);

        string metadata = string.Join('\n',
            $"identity={identity}",
            $"name={options.Name}",
            $"version={options.Version}",
            $"source-sha256={sourceHash}",
            $"compiler=mecab/{Revision}",
            $"entries={known.Count.ToString(CultureInfo.InvariantCulture)}",
            $"surfaces={(keyOffsets.Count - 1).ToString(CultureInfo.InvariantCulture)}") + "\n";

        var writer = new CodecWriter(output);
        writer.Write(JapaneseCodecSection.KnownKeys, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(keys)));
        writer.Write(JapaneseCodecSection.KnownKeyOffsets, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(keyOffsets)));
        writer.Write(JapaneseCodecSection.KnownTargetOffsets, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(targetOffsets)));
        writer.Write(JapaneseCodecSection.KnownEntries, entries);
        writer.Write(JapaneseCodecSection.UnknownTargetOffsets, MemoryMarshal.AsBytes(unknownOffsets.AsSpan()));
        writer.Write(JapaneseCodecSection.UnknownEntries, unknownBytes);
        writer.Write(JapaneseCodecSection.CharacterDefinition, characters.Encode());
        writer.WriteMatrix(matrix);
        writer.Write(JapaneseCodecSection.Decompositions, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(decompositions)));
        writer.Write(JapaneseCodecSection.Metadata, Encoding.UTF8.GetBytes(metadata));
        writer.Finish();
        return identity;
    }

    private static List<SourceEntry>[] ReadUnknownEntriesByClass(
        string unknownPath,
        MeCabCompilerOptions options,
        List<char> decompositions,
        Matrix matrix,
        CharacterClasses characters)
    {
        var unknownByClass = new List<SourceEntry>[characters.Names.Count];
        for (int i = 0; i < unknownByClass.Length; i++)
            unknownByClass[i] = [];
        var unknown = new List<SourceEntry>();
        ReadEntries(unknownPath, options.Encoding, decompose: false, unknown, decompositions, matrix, characters.Names);
        foreach (var entry in unknown)
            unknownByClass[entry.ClassIndex].Add(entry);

        // MeCab needs an unknown-word entry for every class; a class without one uses DEFAULT's.
        if (unknownByClass[characters.DefaultClass].Count == 0)
            throw new InvalidDataException("unk.def has no DEFAULT entry.");
        for (int i = 0; i < unknownByClass.Length; i++)
        {
            if (unknownByClass[i].Count == 0)
                unknownByClass[i] = unknownByClass[characters.DefaultClass];
        }

        return unknownByClass;
    }

    private static void ValidateLabel(string? value, string parameterName)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64
            || !value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            throw new ArgumentException("Name and version must be 1 to 64 ASCII letters, digits, '.', '_' or '-'.", parameterName);
        }
    }

    private static string RequireFile(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        if (!LexiconFiles.Exists(path))
            throw new InvalidDataException($"The MeCab dictionary has no {name}.");
        return path;
    }

    private static string HashSources(IEnumerable<string> paths, MeCabCompilerOptions options)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(
            $"mecab/{Revision}\ndecompositions={options.Decompositions}\nencoding={options.Encoding.WebName}\n"));
        var buffer = new byte[1 << 16];
        foreach (string path in paths)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path) + "\n"));
            using var stream = LexiconFiles.OpenRead(path);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void WriteEntry(Span<byte> destination, in SourceEntry entry)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, (ushort)entry.LeftId);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..], (ushort)entry.RightId);
        BinaryPrimitives.WriteInt16LittleEndian(destination[4..], (short)entry.Cost);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], (ushort)entry.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], entry.Decomposition);
    }

    private static Matrix ReadMatrix(string path)
    {
        using var stream = LexiconFiles.OpenRead(path);
        var reader = new AsciiNumberReader(stream);
        if (!reader.TryReadInt(out int forward) || !reader.TryReadInt(out int backward)
            || forward <= 0 || backward <= 0 || forward > ushort.MaxValue + 1 || backward > ushort.MaxValue + 1)
        {
            throw new InvalidDataException("matrix.def has an invalid header.");
        }

        // The codec reader exposes each section as a span, including the eight-byte header.
        // Validate in 64 bits before allocating or calculating any 32-bit matrix offsets.
        long entryCount = (long)forward * backward;
        if (entryCount > (int.MaxValue - 8) / sizeof(short))
            throw new InvalidDataException("matrix.def exceeds the codec section size limit.");

        var costs = new short[(int)entryCount];
        while (reader.TryReadInt(out int left))
        {
            if (!reader.TryReadInt(out int right) || !reader.TryReadInt(out int cost))
                throw new InvalidDataException("matrix.def has a truncated line.");
            if ((uint)left >= (uint)forward || (uint)right >= (uint)backward || cost is < short.MinValue or > short.MaxValue)
                throw new InvalidDataException($"matrix.def has an out-of-range entry ({left} {right} {cost}).");
            costs[(right * forward) + left] = (short)cost;
        }

        return new Matrix(forward, backward, costs);
    }

    private static CharacterClasses ReadCharacterDefinition(string path, Encoding encoding)
    {
        var names = new List<string>();
        var attributes = new List<(byte Flags, byte Length)>();
        var mappings = new List<(int First, int Last, string Name)>();
        using var stream = LexiconFiles.OpenRead(path);
        using var reader = LexiconFiles.OpenText(stream, encoding);
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            int comment = line.IndexOf('#');
            var fields = (comment >= 0 ? line[..comment] : line)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0)
                continue;

            if (fields[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (fields.Length < 2)
                    throw new InvalidDataException($"char.def line {lineNumber} has no class.");
                var range = fields[0].Split("..");
                int first = ParseHex(range[0], lineNumber);
                int last = range.Length > 1 ? ParseHex(range[1], lineNumber) : first;
                mappings.Add((first, last, fields[1]));
                continue;
            }

            if (fields.Length < 4)
                throw new InvalidDataException($"char.def line {lineNumber} is not a class definition.");
            if (names.Contains(fields[0]))
                throw new InvalidDataException($"char.def defines class {fields[0]} twice.");

            int invoke = ParseInt(fields[1], "char.def", lineNumber);
            int group = ParseInt(fields[2], "char.def", lineNumber);
            int length = ParseInt(fields[3], "char.def", lineNumber);
            names.Add(fields[0]);
            attributes.Add(((byte)((invoke != 0 ? CharacterDefinition.InvokeFlag : 0) | (group != 0 ? CharacterDefinition.GroupFlag : 0)),
                (byte)Math.Clamp(length, 0, byte.MaxValue)));
        }

        return BuildCharacterClasses(names, attributes, mappings);
    }

    private static CharacterClasses BuildCharacterClasses(
        List<string> names,
        List<(byte Flags, byte Length)> attributes,
        List<(int First, int Last, string Name)> mappings)
    {
        int defaultClass = names.IndexOf("DEFAULT");
        if (defaultClass < 0)
            throw new InvalidDataException("char.def has no DEFAULT class.");
        if (names.Count > CharacterDefinition.MaximumClassCount)
            throw new InvalidDataException("char.def has too many classes.");

        var classes = new byte[CharacterDefinition.CharacterCount];
        Array.Fill(classes, (byte)defaultClass);
        foreach (var (first, last, name) in mappings)
        {
            int index = names.IndexOf(name);
            if (index < 0)
                throw new InvalidDataException($"char.def maps characters to the undefined class {name}.");
            for (int value = first; value <= last && value < CharacterDefinition.CharacterCount; value++)
                classes[value] = (byte)index;
        }

        return new CharacterClasses(names, attributes, defaultClass, classes);
    }

    private static void ReadEntries(
        string path,
        Encoding encoding,
        bool decompose,
        List<SourceEntry> destination,
        List<char> decompositions,
        Matrix matrix,
        IReadOnlyList<string>? requireClass)
    {
        string fileName = Path.GetFileName(path);
        using var stream = LexiconFiles.OpenRead(path);
        using var reader = LexiconFiles.OpenText(stream, encoding);
        var fields = new List<string>(16);
        string? line;
        int lineNumber = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (lineNumber == 1)
                line = line.TrimStart('﻿');
            if (line.Length == 0)
                continue;

            SplitCsv(line, fields);
            if (fields.Count < 4)
                throw new InvalidDataException($"{fileName} line {lineNumber} has fewer than four fields.");

            int left = ParseInt(fields[1], fileName, lineNumber);
            int right = ParseInt(fields[2], fileName, lineNumber);
            int cost = ParseInt(fields[3], fileName, lineNumber);
            if ((uint)left >= (uint)matrix.Backward || (uint)right >= (uint)matrix.Forward || cost is < short.MinValue or > short.MaxValue)
                throw new InvalidDataException($"{fileName} line {lineNumber} has an out-of-range context ID or cost.");

            // MeCab discards empty surface rows; UniDic 3.1.0 has one among its punctuation entries.
            if (requireClass is null && fields[0].Length == 0)
                continue;

            int classIndex = -1;
            if (requireClass is not null)
            {
                classIndex = IndexOf(requireClass, fields[0]);
                if (classIndex < 0)
                    throw new InvalidDataException($"{fileName} line {lineNumber} names the undefined class {fields[0]}.");
            }

            int kind = 0;
            int decomposition = -1;
            if (decompose && fields.Count > 11)
            {
                kind = fields[8] switch
                {
                    "Compound" => LatticeDictionary.CompoundFlag,
                    "Inflect" or "Preanalysis" => LatticeDictionary.InflectFlag,
                    _ => 0,
                };

                if (kind != 0)
                    decomposition = AddDecomposition(fields[11], decompositions);
                if (decomposition < 0)
                    kind = 0;
            }

            destination.Add(new SourceEntry(fields[0], left, right, cost, kind, decomposition, classIndex));
        }
    }

    private static int IndexOf(IReadOnlyList<string> names, string name)
    {
        for (int i = 0; i < names.Count; i++)
        {
            if (string.Equals(names[i], name, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>Records an expression such as <c>가곡/NNG/*+역/NNG/*</c>; returns -1 when it has no components.</summary>
    private static int AddDecomposition(string expression, List<char> decompositions)
    {
        if (expression.Length == 0 || expression == "*")
            return -1;

        var parts = expression.Split('+');
        var surfaces = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            int slash = part.IndexOf('/');
            string surface = slash < 0 ? part : part[..slash];
            if (surface.Length == 0 || surface.Length > ushort.MaxValue)
                return -1;
            surfaces.Add(surface);
        }

        if (surfaces.Count == 0 || surfaces.Count > ushort.MaxValue)
            return -1;

        int offset = decompositions.Count;
        decompositions.Add((char)surfaces.Count);
        foreach (var surface in surfaces)
        {
            decompositions.Add((char)surface.Length);
            decompositions.AddRange(surface);
        }

        return offset;
    }

    /// <summary>Splits a MeCab CSV line, honouring double-quoted fields.</summary>
    private static void SplitCsv(string line, List<string> fields)
    {
        fields.Clear();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char character = line[i];
            if (quoted)
            {
                if (character == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(character);
                }
            }
            else if (character == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (character == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(character);
            }
        }

        fields.Add(field.ToString());
    }

    private static int ParseInt(string value, string file, int line)
        => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int result)
            ? result
            : throw new InvalidDataException($"{file} line {line} has an invalid number '{value}'.");

    private static int ParseHex(string value, int line)
        => int.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int result)
            ? result
            : throw new InvalidDataException($"char.def line {line} has an invalid code point '{value}'.");

    private readonly record struct SourceEntry(string Surface, int LeftId, int RightId, int Cost, int Kind, int Decomposition, int ClassIndex);

    private sealed record Matrix(int Forward, int Backward, short[] Costs);

    private sealed record CharacterClasses(
        IReadOnlyList<string> Names,
        IReadOnlyList<(byte Flags, byte Length)> Attributes,
        int DefaultClass,
        byte[] Classes)
    {
        internal byte[] Encode()
        {
            var data = new byte[8 + (Names.Count * 2) + Classes.Length];
            BinaryPrimitives.WriteInt32LittleEndian(data, Names.Count);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), DefaultClass);
            for (int i = 0; i < Names.Count; i++)
            {
                data[8 + (i * 2)] = Attributes[i].Flags;
                data[9 + (i * 2)] = Attributes[i].Length;
            }

            Classes.CopyTo(data, 8 + (Names.Count * 2));
            return data;
        }
    }

    /// <summary>Reads whitespace-separated ASCII integers without allocating per line.</summary>
    private sealed class AsciiNumberReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[1 << 16];
        private int _position;
        private int _length;

        internal bool TryReadInt(out int value)
        {
            value = 0;
            int next;
            do
            {
                next = Next();
                if (next < 0)
                    return false;
            }
            while (next is ' ' or '\t' or '\r' or '\n');

            bool negative = next == '-';
            if (negative)
                next = Next();
            if (next is < '0' or > '9')
                throw new InvalidDataException("matrix.def contains a non-numeric value.");

            long result = 0;
            while (next is >= '0' and <= '9')
            {
                result = (result * 10) + (next - '0');
                if (result > int.MaxValue)
                    throw new InvalidDataException("matrix.def contains a value that is too large.");
                next = Next();
            }

            if (next >= 0 && next is not (' ' or '\t' or '\r' or '\n'))
                throw new InvalidDataException("matrix.def contains a malformed value.");

            value = negative ? (int)-result : (int)result;
            return true;
        }

        private int Next()
        {
            if (_position == _length)
            {
                _length = stream.Read(_buffer, 0, _buffer.Length);
                _position = 0;
                if (_length <= 0)
                {
                    _length = 0;
                    return -1;
                }
            }

            return _buffer[_position++];
        }
    }

    /// <summary>Writes the section table and aligned, checksummed sections.</summary>
    private sealed class CodecWriter
    {
        private readonly Stream _output;
        private readonly long _start;
        private readonly List<(JapaneseCodecSection Id, long Offset, long Length, uint Checksum)> _sections = [];
        private const int SectionCount = 10;

        internal CodecWriter(Stream output)
        {
            _output = output;
            _start = output.Position;
            output.Write(new byte[JapaneseLanguageCodec.HeaderSize + (SectionCount * JapaneseLanguageCodec.EntrySize)]);
        }

        internal void Write(JapaneseCodecSection id, ReadOnlySpan<byte> data)
        {
            long offset = Align();
            _output.Write(data);
            _sections.Add((id, offset, data.Length, JapaneseCrc32.Compute(data)));
        }

        internal void WriteMatrix(Matrix matrix)
        {
            long offset = Align();
            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, matrix.Forward);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], matrix.Backward);
            var costs = MemoryMarshal.AsBytes(matrix.Costs.AsSpan());
            _output.Write(header);
            _output.Write(costs);
            uint checksum = JapaneseCrc32.Finish(JapaneseCrc32.Update(JapaneseCrc32.Update(JapaneseCrc32.Initial, header), costs));
            _sections.Add((JapaneseCodecSection.ConnectionCosts, offset, 8L + costs.Length, checksum));
        }

        internal void Finish()
        {
            if (_sections.Count != SectionCount)
                throw new InvalidOperationException("The codec writer did not write every section.");

            long end = _output.Position;
            var header = new byte[JapaneseLanguageCodec.HeaderSize + (SectionCount * JapaneseLanguageCodec.EntrySize)];
            JapaneseLanguageCodec.Magic.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), JapaneseLanguageCodec.Version2);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), SectionCount);
            for (int i = 0; i < _sections.Count; i++)
            {
                var entry = header.AsSpan(JapaneseLanguageCodec.HeaderSize + (i * JapaneseLanguageCodec.EntrySize));
                var (id, offset, length, checksum) = _sections[i];
                BinaryPrimitives.WriteInt32LittleEndian(entry, (int)id);
                BinaryPrimitives.WriteInt64LittleEndian(entry[8..], offset - _start);
                BinaryPrimitives.WriteInt64LittleEndian(entry[16..], length);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[24..], checksum);
            }

            _output.Position = _start;
            _output.Write(header);
            _output.Position = end;
            _output.SetLength(end);
            _output.Flush();
        }

        private long Align()
        {
            long position = _output.Position;
            int padding = (int)((Alignment - ((position - _start) % Alignment)) % Alignment);
            if (padding > 0)
                _output.Write(new byte[padding]);
            return _output.Position;
        }
    }
}
