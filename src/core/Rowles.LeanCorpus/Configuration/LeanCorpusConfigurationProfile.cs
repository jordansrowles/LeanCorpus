using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus;

/// <summary>
/// An immutable, validated set of engine settings for one index or one group of indexes. Unlike
/// <see cref="LeanCorpusDefaults"/>, a profile is never published process-wide: each index can use its own profile
/// without affecting any other configuration.
/// </summary>
/// <remarks>
/// <para>
/// Every <c>Create…</c> method returns a new configuration object, and factory settings (merge policy, similarity,
/// analysers and diagnostics) are invoked again for each one, so no mutable object is shared between indexes.
/// </para>
/// <para>
/// Layer settings with <see cref="With"/>: for example, shared application defaults first, then one index's overrides.
/// </para>
/// </remarks>
public sealed class LeanCorpusConfigurationProfile
{
    private readonly LeanCorpusDefaultSnapshot _snapshot;

    private LeanCorpusConfigurationProfile(LeanCorpusDefaultSnapshot snapshot) => _snapshot = snapshot;

    /// <summary>Gets a profile with the engine's built-in settings, ignoring any process-wide defaults.</summary>
    public static LeanCorpusConfigurationProfile BuiltIn { get; } = new(LeanCorpusDefaultSnapshot.BuiltIn);

    /// <summary>Captures the process-wide defaults currently published through <see cref="LeanCorpusDefaults"/>.</summary>
    public static LeanCorpusConfigurationProfile CaptureProcessDefaults() => new(LeanCorpusDefaults.GetSnapshot());

    /// <summary>Creates a profile from the built-in settings and the supplied overrides.</summary>
    /// <param name="configure">Sets overrides on a private builder.</param>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public static LeanCorpusConfigurationProfile Create(Action<LeanCorpusDefaultOptions> configure) => BuiltIn.With(configure);

    /// <summary>Creates a new profile from this one and the supplied overrides. This profile is not changed.</summary>
    /// <param name="configure">Sets overrides on a private builder that starts from this profile's settings.</param>
    /// <exception cref="ArgumentException">A setting is invalid.</exception>
    public LeanCorpusConfigurationProfile With(Action<LeanCorpusDefaultOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new LeanCorpusDefaultOptions(_snapshot);
        configure(options);
        LeanCorpusDefaultSnapshot candidate = options.ToSnapshot();
        LeanCorpusDefaults.ValidateCandidate(candidate);
        return new LeanCorpusConfigurationProfile(candidate);
    }

    /// <summary>Creates a new index writer configuration from this profile.</summary>
    public IndexWriterConfig CreateWriterConfig() => new(_snapshot, applyFactories: true);

    /// <summary>Creates a new index searcher configuration from this profile.</summary>
    public IndexSearcherConfig CreateSearcherConfig() => new(_snapshot, applyFactories: true);

    /// <summary>Creates a new searcher manager configuration, with its searcher configuration, from this profile.</summary>
    public SearcherManagerConfig CreateSearcherManagerConfig() => new(_snapshot, applyFactories: true);

    /// <summary>Creates new JSON mapping options from this profile.</summary>
    public JsonMappingOptions CreateJsonMappingOptions() => new(_snapshot);

    /// <summary>Creates per-query search options carrying this profile's resource limits.</summary>
    public SearchOptions CreateSearchOptions() => new(_snapshot);

    /// <summary>Creates per-query vector search options carrying this profile's limits.</summary>
    public HnswSearchOptions CreateHnswSearchOptions() => new(_snapshot);
}
