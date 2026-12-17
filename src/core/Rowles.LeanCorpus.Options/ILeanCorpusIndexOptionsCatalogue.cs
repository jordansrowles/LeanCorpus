namespace Rowles.LeanCorpus.Configuration;

/// <summary>Lists the indexes declared under <c>Indices</c> and returns their validated settings.</summary>
/// <remarks>Both members read the current configuration, so a reload is visible to the next call.</remarks>
public interface ILeanCorpusIndexOptionsCatalogue
{
    /// <summary>Gets the declared index names, sorted the way the configuration sorts its keys.</summary>
    IReadOnlyList<string> IndexNames { get; }

    /// <summary>Returns the effective settings for <paramref name="name"/>: the defaults with the index's own settings applied.</summary>
    /// <param name="name">A declared index name. Names are case-sensitive.</param>
    /// <returns>A new settings object; changing it affects nothing else.</returns>
    /// <exception cref="Microsoft.Extensions.Options.OptionsValidationException">
    /// The name is not declared, or a setting is not valid.
    /// </exception>
    /// <exception cref="InvalidOperationException">A value cannot be parsed or a key is not recognised.</exception>
    LeanCorpusIndexOptions Get(string name);
}
