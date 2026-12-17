using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Configuration.Settings;

/// <summary>Bindable <see cref="SearcherManagerConfig"/> settings. Unset values keep the baseline.</summary>
public sealed class LeanCorpusSearcherManagerSettings
{
    /// <summary>Gets or sets <see cref="SearcherManagerConfig.RefreshInterval"/>, for example <c>00:00:02</c>.</summary>
    public TimeSpan? RefreshInterval { get; set; }
}
