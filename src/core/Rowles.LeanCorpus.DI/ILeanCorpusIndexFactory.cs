namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>
/// Opens and closes indexes that are defined while the application runs, such as indexes a server creates on request.
/// It shares one open index per directory with <see cref="ILeanCorpusIndexProvider"/>.
/// </summary>
public interface ILeanCorpusIndexFactory
{
    /// <summary>
    /// Opens the index described by <paramref name="definition"/>, or returns the index already open in that directory.
    /// While an index is open, the settings of the definition that opened it apply.
    /// </summary>
    /// <param name="definition">Describes the index. Do not change it afterwards.</param>
    /// <param name="cancellationToken">Stops waiting for the index. An open already started still completes.</param>
    /// <returns>A reference to the shared index.</returns>
    /// <exception cref="ArgumentException">The definition is not valid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The directory is already open under another name or mode, or belongs to a registered index with another name.
    /// </exception>
    ValueTask<LeanCorpusIndexReference> OpenAsync(LeanCorpusIndexDefinition definition, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes the index open in <paramref name="path"/>, if any. New work is refused at once; the returned task completes
    /// when admitted operations and searcher leases have been released and the index files are no longer held, so the
    /// directory can be deleted or replaced. Opening the directory again waits for the close.
    /// </summary>
    /// <param name="path">The index directory.</param>
    /// <param name="cancellationToken">Stops waiting. The close itself continues.</param>
    /// <exception cref="Exception">Closing the index failed; the failure is reported to every caller waiting for it.</exception>
    ValueTask CloseAsync(string path, CancellationToken cancellationToken = default);
}
