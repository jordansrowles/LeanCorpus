using Rowles.LeanCorpus.Configuration.Settings;
using Rowles.LeanCorpus.Index;

namespace Rowles.LeanCorpus.Configuration;

/// <summary>
/// Settings for one named local index, bound from <c>LeanCorpus:Defaults</c> and then <c>LeanCorpus:Indices:{name}</c>.
/// A setting left unset keeps the engine's built-in value.
/// </summary>
/// <remarks>
/// Only plain values are bound. Analysers, similarities, codecs, merge and deletion policies and diagnostics
/// collectors are chosen in code through the <c>baseline</c> profile passed to <see cref="CreateProfile"/>.
/// Settings are read when an index is opened; a configuration reload never changes an index that is already open.
/// </remarks>
public sealed class LeanCorpusIndexOptions
{
    /// <summary>Gets or sets the index directory. Not allowed in <c>Defaults</c>.</summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets whether the index opens with a writer.</summary>
    public LeanCorpusIndexOpenMode? OpenMode { get; set; }

    /// <summary>Gets or sets whether opening may create the index.</summary>
    public LeanCorpusIndexCreation? Creation { get; set; }

    /// <summary>Gets or sets the index writer settings.</summary>
    public LeanCorpusIndexWriterSettings Writer { get; set; } = new();

    /// <summary>Gets or sets the index searcher settings.</summary>
    public LeanCorpusIndexSearcherSettings Searcher { get; set; } = new();

    /// <summary>Gets or sets the searcher manager settings.</summary>
    public LeanCorpusSearcherManagerSettings SearcherManager { get; set; } = new();

    /// <summary>Gets or sets the per-query defaults.</summary>
    public LeanCorpusSearchSettings Search { get; set; } = new();

    /// <summary>Gets or sets the JSON document mapping settings.</summary>
    public LeanCorpusJsonMappingSettings JsonMapping { get; set; } = new();

    /// <summary>
    /// Creates the engine settings for this index: <paramref name="baseline"/> with every bound setting applied, then
    /// validated by the engine.
    /// </summary>
    /// <param name="baseline">The code-owned starting point. Defaults to <see cref="LeanCorpusConfigurationProfile.BuiltIn"/>.</param>
    /// <returns>A profile that creates fresh engine configurations.</returns>
    /// <exception cref="ArgumentException">A setting is out of range.</exception>
    public LeanCorpusConfigurationProfile CreateProfile(LeanCorpusConfigurationProfile? baseline = null)
        => (baseline ?? LeanCorpusConfigurationProfile.BuiltIn).With(Apply);

    /// <summary>Creates options for <see cref="LeanCorpusIndexHandle.Open"/> from these settings.</summary>
    /// <param name="baseline">The code-owned starting point. Defaults to <see cref="LeanCorpusConfigurationProfile.BuiltIn"/>.</param>
    /// <returns>Fresh open options; nothing in them is shared with another index.</returns>
    /// <exception cref="ArgumentException">A setting is out of range.</exception>
    public LeanCorpusIndexOpenOptions CreateOpenOptions(LeanCorpusConfigurationProfile? baseline = null)
    {
        LeanCorpusConfigurationProfile profile = CreateProfile(baseline);
        LeanCorpusIndexOpenMode mode = OpenMode ?? LeanCorpusIndexOpenMode.ReadWrite;
        return new LeanCorpusIndexOpenOptions
        {
            Mode = mode,
            Creation = Creation ?? LeanCorpusIndexCreation.OpenExisting,
            WriterConfig = mode == LeanCorpusIndexOpenMode.ReadWrite ? profile.CreateWriterConfig() : null,
            SearcherConfig = profile.CreateSearcherManagerConfig(),
        };
    }

    private void Apply(LeanCorpusDefaultOptions options)
    {
        Writer.Apply(options.IndexWriter);
        Searcher.Apply(options.IndexSearcher);
        options.SearcherManager.RefreshInterval = SearcherManager.RefreshInterval ?? options.SearcherManager.RefreshInterval;
        Search.Apply(options.Search);
        JsonMapping.Apply(options.JsonMapping);
    }
}
