namespace Rowles.Text.Tests.Stemmers;

/// <summary>Tests that every stemmer keeps to <see cref="ISpanStemmer.Stem"/> for buffers of any size.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Stemmers)]
public sealed class StemmerBufferTests
{
    private static readonly string[] s_words =
    [
        "a", "running", "carried", "happily", "parlo", "parlando", "größen", "ßßßß", "maisons", "continuellement", "casas",
        "радость", "возможность", "الكتاب", "domami", "najkrajšie", "東京", "가곡역에서", "Tests",
    ];

    private static readonly Dictionary<Type, Func<ISpanStemmer>> s_factories = new()
    {
        [typeof(KStemmer)] = static () => new KStemmer(KStemLexicon.From(["run", "carry", "happy", "test"])),
        [typeof(HunspellStemmerAdapter)] = static () => new HunspellStemmerAdapter(
            HunspellDictionary.Parse("SFX A Y 2\nSFX A are o are\nSFX A are ando are\n", "1\nparlare/A\n")),
    };

    public static TheoryData<string> Stemmers =>
        [.. typeof(ISpanStemmer).Assembly.GetTypes().Where(static type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(ISpanStemmer)))
            .Select(static type => type.Name).Order(StringComparer.Ordinal)];

    [Theory(DisplayName = "Stemmers: A buffer that is too small is refused and left alone")]
    [MemberData(nameof(Stemmers))]
    public void TooSmallBuffer_IsRefused(string name)
    {
        Type type = typeof(ISpanStemmer).Assembly.GetTypes().Single(type => type.Name == name && type.IsAssignableTo(typeof(ISpanStemmer)));
        ISpanStemmer stemmer = s_factories.TryGetValue(type, out var create) ? create() : (ISpanStemmer)Activator.CreateInstance(type)!;
        foreach (string word in s_words)
        {
            // This much room is enough for every stemmer, as the contract says.
            char[] room = new char[8 * word.Length + 64];
            int length = stemmer.Stem(word, room);
            Assert.InRange(length, 1, room.Length);
            string stem = new(room, 0, length);

            for (int size = 0; size <= Math.Max(length, word.Length) + 1; size++)
            {
                char[] buffer = new char[size];
                Array.Fill(buffer, '\uFFFF');
                int written = stemmer.Stem(word, buffer);
                if (written < 0)
                {
                    Assert.True(written == -1 && size <= Math.Max(length, word.Length), $"{word}, {size}: {written}");
                    Assert.All(buffer, static character => Assert.Equal('\uFFFF', character));
                }
                else
                    Assert.Equal(stem, new string(buffer, 0, written));
            }
        }
    }
}
