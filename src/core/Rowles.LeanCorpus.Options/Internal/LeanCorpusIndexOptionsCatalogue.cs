using Microsoft.Extensions.Options;

namespace Rowles.LeanCorpus.Configuration.Internal;

/// <summary>Lists the declared indexes and creates their current settings.</summary>
internal sealed class LeanCorpusIndexOptionsCatalogue(LeanCorpusIndexOptionsSetup setup, IOptionsFactory<LeanCorpusIndexOptions> factory)
    : ILeanCorpusIndexOptionsCatalogue
{
    public IReadOnlyList<string> IndexNames => setup.IndexNames;

    public LeanCorpusIndexOptions Get(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return factory.Create(name);
    }
}
