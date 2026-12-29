using System.Security.Cryptography;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;
using Rowles.LeanCorpus.Tests.Analysis;
using Rowles.LeanCorpus.Tests.Shared.Infrastructure;
using Xunit;

namespace Rowles.Text.Tests;

/// <summary>
/// The language packs' data: identities, in-place reads and tokens (ADR056). These tests need the
/// pack data, which <c>./devops lexicon build</c> writes; without it they fail rather than skip.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Analysers)]
public sealed class LanguagePackTests
{
    public static TheoryData<string> Languages() => new(LexiconFixtures.Languages);

    [Theory]
    [MemberData(nameof(Languages))]
    public void PackData_MatchesThePackIdentity(string code)
    {
        string identity = LexiconFixtures.PackIdentity(code);
        using var stream = LexiconFixtures.OpenPack(code);

        // Embedded data is read in place from the assembly image.
        Assert.IsAssignableFrom<UnmanagedMemoryStream>(stream);
        // The whole file, as the manifest records it.
        using (var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(RepositoryTemporaryStorage.RepositoryRoot, "src", "core", "langs", "lexicons.json"))))
        {
            var resource = Assert.Single(manifest.RootElement.GetProperty("packs").EnumerateArray()
                .SelectMany(static pack => pack.GetProperty("resources").EnumerateArray()), item => item.GetProperty("language").GetString() == code);
            Assert.Equal(resource.GetProperty("identity").GetString(), identity);
            Assert.Equal(resource.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(stream)));
            stream.Position = 0;
        }

        if (code is "ja" or "ko")
        {
            using var dictionary = new JapaneseDictionary(stream);
            Assert.Equal(identity, dictionary.Identity);
        }
        else
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            Assert.EndsWith($"+sha256:{hash[..16]}", identity, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PackIdentities_MatchTheManifest()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.RepositoryRoot, "src", "core", "langs", "lexicons.json");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var recorded = document.RootElement.GetProperty("packs").EnumerateArray()
            .SelectMany(static pack => pack.GetProperty("resources").EnumerateArray())
            .ToDictionary(static resource => resource.GetProperty("language").GetString()!, static resource => resource.GetProperty("identity").GetString()!);

        Assert.Equal(LexiconFixtures.Languages.Order(StringComparer.Ordinal), recorded.Keys.Order(StringComparer.Ordinal));
        foreach (var code in LexiconFixtures.Languages)
            Assert.Equal(recorded[code], LexiconFixtures.PackIdentity(code));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void PackPipeline_ProducesTheRecordedTokens(string code)
    {
        var (_, text, expected) = LexiconFixtures.PackCases.Single(item => item.Code == code);
        var lexicon = LexiconFixtures.Pack(code);
        var analyser = AnalyserFactory.CreateWithLexicon(code, lexicon);

        var sink = new MaterialisingTokenSink();
        analyser.Analyse(text, sink);

        Assert.Equal(expected, sink.Tokens.Select(static token => $"{token.Text} {token.StartOffset} {token.EndOffset}"));
        Assert.Equal($"{AnalysisIdentity.Of(analyser)}", AnalyserFactory.GetAnalysisId(code, lexicon));
        Assert.EndsWith("+" + LexiconFixtures.PackIdentity(code), AnalyserFactory.GetAnalysisId(code, lexicon), StringComparison.Ordinal);
        // A dropped word leaves a gap in the positions, and no token spans several of them.
        Assert.Equal(code switch { "zh" => "2 1 1 1 1 3 2 1 1 1", "ja" => "3 2 2 2 2 2", "ko" => "1 1 2 2 2 1 1 1 1 1 1", _ => string.Join(' ', Enumerable.Repeat(1, sink.Tokens.Count)) }, string.Join(' ', sink.Tokens.Select(static token => token.PositionIncrement)));
        Assert.All(sink.Tokens, static token => Assert.Equal(1, token.PositionLength));
    }
}
