using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Inspection;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.DependencyInjection;

/// <summary>
/// A shared index owned by an <see cref="ILeanCorpusIndexProvider"/> or <see cref="ILeanCorpusIndexFactory"/>. It gives
/// access to the index but cannot close it. After the owner closes the index, every member throws
/// <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class LeanCorpusIndexReference
{
    private readonly LeanCorpusIndexHandle _handle;

    internal LeanCorpusIndexReference(string name, LeanCorpusIndexHandle handle)
    {
        Name = name;
        _handle = handle;
    }

    internal LeanCorpusIndexHandle Handle => _handle;

    /// <summary>Gets the index name.</summary>
    public string Name { get; }

    /// <summary>Gets the full index directory path.</summary>
    public string Path => _handle.Path;

    /// <summary>Gets whether the index was opened with a writer.</summary>
    public LeanCorpusIndexOpenMode Mode => _handle.Mode;

    /// <summary>Gets the identifier of this open of the index; it changes when the index is closed and opened again.</summary>
    public Guid RuntimeId => _handle.RuntimeId;

    /// <inheritdoc cref="LeanCorpusIndexHandle.EnterOperation()"/>
    public LeanCorpusIndexOperation EnterOperation() => _handle.EnterOperation();

    /// <inheritdoc cref="LeanCorpusIndexHandle.EnterOperation(bool)"/>
    public LeanCorpusIndexOperation EnterOperation(bool allowFaultedWriter) => _handle.EnterOperation(allowFaultedWriter);

    /// <inheritdoc cref="LeanCorpusIndexHandle.AcquireSearcher"/>
    public SearcherLease AcquireSearcher() => _handle.AcquireSearcher();

    /// <inheritdoc cref="LeanCorpusIndexHandle.Commit"/>
    public void Commit(bool refresh = false) => _handle.Commit(refresh);

    /// <inheritdoc cref="LeanCorpusIndexHandle.Refresh"/>
    public void Refresh() => _handle.Refresh();

    /// <inheritdoc cref="LeanCorpusIndexHandle.OpenInspector"/>
    public IndexInspector OpenInspector() => _handle.OpenInspector();

    /// <inheritdoc cref="LeanCorpusIndexHandle.GetDiagnostics"/>
    public LeanCorpusIndexDiagnostics GetDiagnostics() => _handle.GetDiagnostics();
}
