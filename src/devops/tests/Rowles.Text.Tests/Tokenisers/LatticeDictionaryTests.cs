using Rowles.LeanCorpus.Analysis.Analysers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Tokenisers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// The MeCab dictionary compiler, the version 2 lattice codec and the Korean tokeniser (ADR056).
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Tokenisers)]
public sealed class LatticeDictionaryTests
{
    [Theory]
    [InlineData("ja", "日本語の窓から", "日本語|窓")]
    [InlineData("ko", "가곡역", "가곡|역")]
    public void Review_MappedViewStreamsUseTheCopyFallback(string code, string text, string expected)
    {
        byte[] bytes = LexiconFixtures.Codec(code);
        using var mapping = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, bytes.Length);
        using (var output = mapping.CreateViewStream())
            output.Write(bytes);
        using var view = mapping.CreateViewStream(0, bytes.Length, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        var lexicon = LanguageLexicon.FromStream(code, () => view, "mapped-fixture");
        var sink = new MaterialisingTokenSink();
        AnalyserFactory.CreateWithLexicon(code, lexicon).Analyse(text, sink);
        Assert.Equal(expected.Split('|'), sink.Tokens.Select(static token => token.Text));
        Assert.False(view.CanRead);
    }

    [Theory]
    [InlineData("zh", "")]
    [InlineData("zh", "# comment\n  \n")]
    [InlineData("th", "")]
    [InlineData("th", "# comment\n  \n")]
    public void Review_EmptyStreamDataIsInvalidData(string code, string content)
    {
        var lexicon = LanguageLexicon.FromStream(code,
            () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)), "empty-fixture");
        Assert.Throws<InvalidDataException>(() => AnalyserFactory.CreateWithLexicon(code, lexicon));
    }

    [Theory]
    [InlineData("count")]
    [InlineData("empty-component")]
    [InlineData("truncated-component")]
    [InlineData("odd-section")]
    public void Review_CrcValidMalformedDecompositionsAreRejectedAtOpen(string corruption)
    {
        byte[] bytes = (byte[])LexiconFixtures.Codec("ko").Clone();
        int sections = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        for (int i = 0; i < sections; i++)
        {
            var descriptor = bytes.AsSpan(JapaneseLanguageCodec.HeaderSize + i * JapaneseLanguageCodec.EntrySize,
                JapaneseLanguageCodec.EntrySize);
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(descriptor) != (int)JapaneseCodecSection.Decompositions)
                continue;
            int offset = checked((int)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(descriptor[8..]));
            int length = checked((int)System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(descriptor[16..]));
            if (corruption == "odd-section")
            {
                length--;
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(descriptor[16..], length);
            }
            else
            {
                int field = corruption == "count" ? offset : offset + sizeof(char);
                ushort value = corruption == "truncated-component" ? ushort.MaxValue : (ushort)0;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(field), value);
            }
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(descriptor[24..],
                JapaneseCrc32.Compute(bytes.AsSpan(offset, length)));
        }
        using var stream = new MemoryStream(bytes);
        var error = Assert.Throws<InvalidDataException>(() => new KoreanDictionary(stream));
        Assert.Contains("decomposition", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Review_LoadFailuresAreCached_AndAFreshInstanceCanRetry()
    {
        int opens = 0;
        Stream Open()
        {
            if (++opens == 1)
                throw new IOException("Transient fixture failure.");
            return new MemoryStream("狗 1\n"u8.ToArray());
        }
        var first = LanguageLexicon.FromStream("zh", Open, "retry-fixture");
        Assert.Throws<IOException>(() => AnalyserFactory.CreateWithLexicon("zh", first));
        Assert.Throws<IOException>(() => AnalyserFactory.CreateWithLexicon("zh", first));
        Assert.Equal(1, opens);
        var retry = LanguageLexicon.FromStream("zh", Open, "retry-fixture");
        Assert.NotNull(AnalyserFactory.CreateWithLexicon("zh", retry));
        Assert.Equal(2, opens);
    }

    [Fact]
    public void EmbeddedStorage_RejectsAPositionBeyondTheStream_AndClosesIt()
    {
        var stream = Assert.IsAssignableFrom<UnmanagedMemoryStream>(LexiconFixtures.OpenPack("ja"));
        stream.Position = stream.Length + 1;
        Assert.Throws<InvalidDataException>(() => LexiconStorage.FromStream(stream));
        Assert.False(stream.CanRead);
    }

    [Theory]
    [InlineData(65536, 65536)]
    [InlineData(32768, 32768)]
    [InlineData(65536, 16384)]
    [InlineData(16384, 65536)]
    public void Compiler_RejectsMatrixDimensionsThatExceedTheCodecLimit(int forward, int backward)
    {
        string temporary = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"matrix_limit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(LexiconFixtures.Root, "ja-mecab")))
                File.Copy(file, Path.Combine(temporary, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(temporary, "matrix.def"), $"{forward} {backward}\n");
            using var output = new MemoryStream();
            var error = Assert.Throws<InvalidDataException>(() =>
                MeCabDictionaryCompiler.Compile(temporary, output, LexiconFixtures.CompilerOptions("ja")));
            Assert.Contains("matrix.def", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedStorage_RejectsReadsAfterDisposal()
    {
        var stream = Assert.IsAssignableFrom<UnmanagedMemoryStream>(LexiconFixtures.OpenPack("ja"));
        using var storage = LexiconStorage.FromStream(stream);
        Assert.Equal("JLC1"u8.ToArray(), storage.Read(0, 4).ToArray());
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.Read(0, 4));
    }

    [Theory]
    [InlineData(-1L, 1)]
    [InlineData(0L, -1)]
    [InlineData(long.MaxValue, 1)]
    [InlineData(0L, int.MaxValue)]
    public void EmbeddedStorage_RejectsOutOfBoundsReads(long offset, int count)
    {
        using var storage = LexiconStorage.FromStream(LexiconFixtures.OpenPack("ja"));
        Assert.Throws<EndOfStreamException>(() => storage.Read(offset, count));
        Assert.Empty(storage.Read(storage.Length, 0).ToArray());
        Assert.Throws<EndOfStreamException>(() => storage.Read(storage.Length, 1));
    }

    [Fact]
    public async Task DictionaryLease_ReleasesTheLockWhenATokenSinkThrows()
    {
        using var dictionary = new JapaneseDictionary(new MemoryStream(LexiconFixtures.Codec("ja")));
        var tokeniser = new JapaneseTokeniser(dictionary);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Task.Run(() => tokeniser.Tokenise("日本語", new ThrowingSink()), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await Task.Run(dictionary.Dispose, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            Task.Run(() => tokeniser.Tokenise("日本語", new ThrowingSink()), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        // The failed entry on a disposed dictionary must also release its read lock.
        await Task.Run(dictionary.Dispose, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private sealed class ThrowingSink : ISpanTokenSink
    {
        public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset,
            string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null)
            => throw new InvalidOperationException("Test sink failure.");
    }

    [Fact]
    public void Compiler_IsDeterministic_AndRecordsItsIdentity()
    {
        string source = Path.Combine(LexiconFixtures.Root, "ja-mecab");
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        string identity = MeCabDictionaryCompiler.Compile(source, first, LexiconFixtures.CompilerOptions("ja"));
        string again = MeCabDictionaryCompiler.Compile(source, second, LexiconFixtures.CompilerOptions("ja"));

        Assert.Equal(identity, again);
        Assert.Equal(first.ToArray(), second.ToArray());
        Assert.Matches("^fixture-ja/1\\+sha256:[0-9a-f]{16}$", identity);
        Assert.Equal("JLC1"u8.ToArray(), first.ToArray()[..4]);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(first.ToArray().AsSpan(4)));

        using var dictionary = new JapaneseDictionary(new MemoryStream(first.ToArray()));
        Assert.Equal(identity, dictionary.Identity);

        // The same bytes in both builds and on every platform (LeanCorpus checks the same hashes).
        Assert.Equal(LexiconFixtures.JapaneseFixtureCodecSha256, Convert.ToHexStringLower(SHA256.HashData(first.ToArray())));
        Assert.Equal(LexiconFixtures.KoreanFixtureCodecSha256, Convert.ToHexStringLower(SHA256.HashData(LexiconFixtures.Codec("ko"))));
    }

    [Fact]
    public void Compiler_IdentityFollowsTheSourcesAndOptions()
    {
        string source = Path.Combine(LexiconFixtures.Root, "ja-mecab");
        string plain = MeCabDictionaryCompiler.Compile(source, new MemoryStream(), LexiconFixtures.CompilerOptions("ja"));
        string decomposed = MeCabDictionaryCompiler.Compile(source, new MemoryStream(), new MeCabCompilerOptions
        {
            Name = "fixture-ja",
            Version = "1",
            Decompositions = true,
        });

        Assert.NotEqual(plain, decomposed);
        // The folder does not matter, but what is in the files does.
        Assert.Equal(plain, CompileCopy(static _ => { }));
        foreach (string file in new[] { "words.csv", "matrix.def", "char.def", "unk.def" })
            Assert.NotEqual(plain, CompileCopy(folder => File.AppendAllText(Path.Combine(folder, file), "\n")));
    }

    [Fact]
    public void Compiler_DiscardsEmptySurfaceRows_AsMeCabDoes()
    {
        string source = Path.Combine(LexiconFixtures.Root, "ja-mecab");
        string temporary = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"empty_surface_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(temporary, Path.GetFileName(file)));
            // UniDic 3.1.0 contains an empty surface among its punctuation entries.
            File.WriteAllText(Path.Combine(temporary, "empty.csv"), ",1,2,100,ignored\n");
            using var output = new MemoryStream();
            MeCabDictionaryCompiler.Compile(temporary, output, LexiconFixtures.CompilerOptions("ja"));
            using var dictionary = new JapaneseDictionary(new MemoryStream(output.ToArray()));
            using var original = new JapaneseDictionary(new MemoryStream(LexiconFixtures.Codec("ja")));

            Assert.Equal(original.Lattice.KnownKeys.Count, dictionary.Lattice.KnownKeys.Count);
            Assert.Equal(original.Lattice.Metadata["entries"], dictionary.Lattice.Metadata["entries"]);
            Assert.Equal(Texts(new JapaneseTokeniser(original), "日本語の窓から"),
                Texts(new JapaneseTokeniser(dictionary), "日本語の窓から"));
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [Fact]
    public void Version2Codec_KeepsSeparateContextIds_AndQuotedSurfaces()
    {
        using var dictionary = new JapaneseDictionary(new MemoryStream(LexiconFixtures.Codec("ja")));
        var lattice = dictionary.Lattice;

        Assert.Equal(JapaneseLanguageCodec.Version2, lattice.Version);
        var tea = lattice.GetKnownEntry(FindEntry(lattice, "お茶"));
        Assert.Equal(1, tea.LeftId);
        Assert.Equal(2, tea.RightId);
        Assert.Equal(900, tea.WordCost);
        // A CSV surface in double quotes may contain a comma.
        Assert.True(FindEntry(lattice, "一,二") >= 0);
    }

    [Fact]
    public void Version2Codec_Tokenises()
    {
        using var dictionary = new JapaneseDictionary(new MemoryStream(LexiconFixtures.Codec("ja")));
        var tokeniser = new JapaneseTokeniser(dictionary);

        Assert.Equal(["日本語", "の", "窓", "から"], Texts(tokeniser, "日本語の窓から"));
        // NUMERIC has no unk.def entry, so it uses DEFAULT's; the group keeps the digits together.
        Assert.Equal(["2024"], Texts(tokeniser, "2024"));
        // KANJI has LENGTH 2 and no grouping, so unknown kanji form words of one or two characters.
        var cats = Texts(tokeniser, "猫猫猫");
        Assert.Equal(2, cats.Length);
        Assert.Equal("猫猫猫", string.Concat(cats));
    }

    [Fact]
    public void KoreanTokeniser_DecomposesCompoundsAndInflections()
    {
        using var dictionary = new KoreanDictionary(new MemoryStream(LexiconFixtures.Codec("ko")));
        var tokeniser = new KoreanTokeniser(dictionary);

        var tokens = Tokens(tokeniser, "가곡역에서 친구를 만났습니다. 스타트렉");
        Assert.Equal(
            ["가곡 0 2", "역 2 3", "에서 3 5", "친구 6 8", "를 8 9", "만나 10 12", "았 10 12", "습니다 12 15", "스타 17 21", "트렉 17 21"],
            tokens.Select(static token => $"{token.Text} {token.StartOffset} {token.EndOffset}"));
        Assert.All(tokens, static token => Assert.Equal(KoreanTokeniser.KoreanType, token.Type));
        Assert.StartsWith("fixture-ko/1+sha256:", dictionary.Identity, StringComparison.Ordinal);
    }

    [Fact]
    public void Codec_RejectsCorruptionAndUnknownVersions()
    {
        byte[] codec = LexiconFixtures.Codec("ja");

        byte[] corrupt = (byte[])codec.Clone();
        corrupt[^20] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(new MemoryStream(corrupt)));

        byte[] future = (byte[])codec.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(future.AsSpan(4), 3);
        var exception = Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(new MemoryStream(future)));
        Assert.Contains("version 3", exception.Message, StringComparison.Ordinal);
        // One wrong byte in any part is found.
        int sections = BinaryPrimitives.ReadInt32LittleEndian(codec.AsSpan(8));
        Assert.Equal(JapaneseLanguageCodec.RequiredSections(2).Length, sections);
        for (int section = 0; section < sections; section++)
        {
            var entry = codec.AsSpan(JapaneseLanguageCodec.HeaderSize + (section * JapaneseLanguageCodec.EntrySize), JapaneseLanguageCodec.EntrySize);
            int offset = (int)BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            if (BinaryPrimitives.ReadInt64LittleEndian(entry[16..]) == 0)
            {
                // Only the Korean dictionary has these.
                Assert.Equal(JapaneseCodecSection.Decompositions, (JapaneseCodecSection)BinaryPrimitives.ReadInt32LittleEndian(entry));
                continue;
            }

            corrupt = (byte[])codec.Clone();
            corrupt[offset] ^= 0x01;
            exception = Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(new MemoryStream(corrupt)));
            Assert.Contains($"section {(JapaneseCodecSection)BinaryPrimitives.ReadInt32LittleEndian(entry)} failed its checksum", exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("unk.def", "SPACE,3,3,100", "unk.def has no DEFAULT entry.")]
    [InlineData("char.def", "SPACE 0 1 0", "char.def has no DEFAULT class.")]
    [InlineData("char.def", "DEFAULT 0 1 0\n0x0020 SPACE", "char.def maps characters to the undefined class SPACE.")]
    public void Compiler_RejectsIncompleteClassDefinitions(string file, string content, string message)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            CompileCopy(folder => File.WriteAllText(Path.Combine(folder, file), content)));
        Assert.Equal(message, error.Message);
    }

    [Theory]
    [InlineData(0, 0, "section id 0 is invalid")]
    [InlineData(8, -1, "outside the file")]
    [InlineData(16, -1, "outside the file")]
    public void Codec_RejectsInvalidSectionFields(int field, long value, string message)
    {
        byte[] codec = (byte[])LexiconFixtures.Codec("ja").Clone();
        BinaryPrimitives.WriteInt64LittleEndian(codec.AsSpan(JapaneseLanguageCodec.HeaderSize + field), value);

        var error = Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(new MemoryStream(codec)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "duplicated")]
    [InlineData(8, "overlap")]
    public void Codec_RejectsRepeatedSectionIdsOrOffsets(int field, string message)
    {
        byte[] codec = (byte[])LexiconFixtures.Codec("ja").Clone();
        var table = codec.AsSpan(JapaneseLanguageCodec.HeaderSize);
        table.Slice(field, 8).CopyTo(table[(JapaneseLanguageCodec.EntrySize + field)..]);

        var error = Assert.Throws<InvalidDataException>(() => new JapaneseDictionary(new MemoryStream(codec)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compiler_RejectsIncompleteSourcesAndBadLabels()
    {
        string source = Path.Combine(LexiconFixtures.Root, "ja-mecab");
        Assert.Throws<ArgumentException>(() => MeCabDictionaryCompiler.Compile(source, new MemoryStream(), new MeCabCompilerOptions
        {
            Name = "bad name",
            Version = "1",
        }));
        Assert.Throws<DirectoryNotFoundException>(() => MeCabDictionaryCompiler.Compile(
            Path.Combine(LexiconFixtures.Root, "missing"), new MemoryStream(), LexiconFixtures.CompilerOptions("ja")));
        Assert.Throws<InvalidDataException>(() => MeCabDictionaryCompiler.Compile(
            LexiconFixtures.Root, new MemoryStream(), LexiconFixtures.CompilerOptions("ja")));
        foreach (string file in new[] { "matrix.def", "char.def", "unk.def" })
        {
            var missing = Assert.Throws<InvalidDataException>(() => CompileCopy(folder => File.Delete(Path.Combine(folder, file))));
            Assert.Contains(file, missing.Message, StringComparison.Ordinal);
        }
        Assert.Throws<InvalidDataException>(() => CompileCopy(static folder => File.Delete(Path.Combine(folder, "words.csv"))));
    }

    [Fact]
    public void Version1Codec_StillReads()
    {
        using var dictionary = new JapaneseDictionary(JapaneseTokeniser.DefaultDictionaryPath);

        Assert.Equal(JapaneseLanguageCodec.Version1, dictionary.Lattice.Version);
        Assert.Null(dictionary.Identity);
        Assert.Equal(["私", "は", "学生", "です"], Texts(new JapaneseTokeniser(dictionary), "私は学生です"));
    }

    /// <summary>Compiles a changed copy of the Japanese test dictionary and returns its identity.</summary>
    private static string CompileCopy(Action<string> change)
    {
        string folder = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), $"lattice_copy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (string file in Directory.GetFiles(Path.Combine(LexiconFixtures.Root, "ja-mecab")))
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            change(folder);
            return MeCabDictionaryCompiler.Compile(folder, new MemoryStream(), LexiconFixtures.CompilerOptions("ja"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static int FindEntry(LatticeDictionary lattice, string surface)
    {
        var cursor = lattice.KnownKeys.CreateCursor();
        foreach (char character in surface)
        {
            if (!cursor.Move(character))
                return -1;
        }

        if (!cursor.TryGetMatch(out int sourceId))
            return -1;
        lattice.GetKnownRange(sourceId, out int start, out _);
        return start;
    }

    private static List<Token> Tokens(ISpanTokeniser tokeniser, string text)
    {
        var sink = new MaterialisingTokenSink();
        tokeniser.Tokenise(text, sink);
        return sink.Tokens;
    }

    private static string[] Texts(ISpanTokeniser tokeniser, string text)
        => Tokens(tokeniser, text).Select(static token => token.Text).ToArray();
}
