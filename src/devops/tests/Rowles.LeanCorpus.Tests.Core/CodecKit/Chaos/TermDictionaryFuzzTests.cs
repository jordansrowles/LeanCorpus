using System.Buffers;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.CodecKit;
[Category(TestCategory.Chaos)]
[Area(TestArea.CodecKit)]
[Technique(TestTechnique.PropertyBased)]
public sealed class TermDictionaryFuzzTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;
    public TermDictionaryFuzzTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(MaxTest = 200)]
    public void WriteRead_RoundTrip_SortedTerms(string[] terms)
    {
        // Text that is not valid Unicode has no UTF-8 form of its own, so it cannot be told apart once written.
        var distinct = terms
            .Where(static term => term is not null && System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(term)) == term)
            .Concat(["alpha", "beta"])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var offsets = new Dictionary<string, long>(distinct.Count, StringComparer.Ordinal);
        for (int i = 0; i < distinct.Count; i++)
            offsets[distinct[i]] = i * 100L + 16;

        string path = System.IO.Path.Combine(_fixture.Path, Guid.NewGuid().ToString("N") + ".dic");
        TermDictionaryWriter.Write(path, distinct, offsets);
        using var lookup = TermDictionaryReader.Open(path);

        foreach (string term in distinct)
        {
            Assert.True(lookup.TryGetPostingsOffset(term, out long offset), $"Term '{term}' not found");
            Assert.Equal(offsets[term], offset);
        }

        Assert.Equal(offsets.ContainsKey("alphabet"), lookup.TryGetPostingsOffset("alphabet", out _));
    }

    [Property(MaxTest = 200)]
    public void MissingTerm_ReturnsNegative(string[] terms, string missingTerm)
    {
        if (terms.Length == 0 || string.IsNullOrWhiteSpace(missingTerm)) return;

        var distinct = terms.Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .Where(t => t != missingTerm)
            .ToList();

        if (distinct.Count < 2) return;

        distinct.Sort(StringComparer.Ordinal);

        var offsets = new Dictionary<string, long>(distinct.Count, StringComparer.Ordinal);
        for (int i = 0; i < distinct.Count; i++)
            offsets[distinct[i]] = i * 100L + 16;

        string basePath = System.IO.Path.Combine(_fixture.Path, Guid.NewGuid().ToString("N"));
        TermDictionaryWriter.Write(basePath + ".dic", distinct, offsets);

        var lookup = TermDictionaryReader.Open(basePath + ".dic");
        bool ok = lookup.TryGetPostingsOffset(missingTerm, out long offset);
        Assert.False(ok, $"Missing term '{missingTerm}' was reported as found at offset {offset}");
        Assert.All(distinct, term => Assert.True(lookup.TryGetPostingsOffset(term, out long found) && found == offsets[term], term));
    }
}
