namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>Gives access to the indexes registered with <see cref="LeanCorpusServiceCollectionExtensions.AddLeanCorpus"/>.</summary>
public interface ILeanCorpusIndexProvider
{
    /// <summary>Gets the registered index names.</summary>
    IReadOnlyCollection<string> Names { get; }

    /// <summary>
    /// Returns the registered index called <paramref name="name"/>, opening it on first use. Every caller shares one
    /// open index; the provider closes it when the provider is disposed.
    /// </summary>
    /// <param name="name">The registered index name.</param>
    /// <param name="cancellationToken">Stops waiting for the index. An open already started still completes.</param>
    /// <returns>A reference to the shared index.</returns>
    /// <exception cref="KeyNotFoundException">No index called <paramref name="name"/> is registered.</exception>
    ValueTask<LeanCorpusIndexReference> AcquireAsync(string name, CancellationToken cancellationToken = default);
}
