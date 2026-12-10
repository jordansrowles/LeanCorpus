using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexHandle
{
    #region Mode transitions and offline work

    /// <summary>Reopens the committed local copy with a writer.</summary>
    public ValueTask PromoteAsync(CancellationToken cancellationToken = default) => TransitionAsync(LocalIndexOpenMode.ReadWrite, cancellationToken);

    /// <summary>Commits and reopens the local copy read-only.</summary>
    public ValueTask DemoteAsync(CancellationToken cancellationToken = default) => TransitionAsync(LocalIndexOpenMode.ReadOnly, cancellationToken);

    private async ValueTask TransitionAsync(LocalIndexOpenMode mode, CancellationToken cancellationToken)
    {
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
        try
        {
            ThrowIfClosing();
            if (Mode == mode) return;
            if (Mode == LocalIndexOpenMode.ReadWrite)
                _ = await _runtime.Commits.CommitAsync(refresh: true, CancellationToken.None).ConfigureAwait(false);
            ReleaseHeldSnapshots();
            await _runtime.DisposeAsync().ConfigureAwait(false);
            _runtime = await CreateRuntimeAsync(mode, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _transition.Release();
            _operationGate.Release();
        }
    }

    /// <summary>
    /// Reopens the runtime with a compatible schema. Operations are drained first, as for a mode transition; if the new
    /// runtime cannot open, the previous schema is reopened and the failure is rethrown.
    /// </summary>
    internal async ValueTask ReplaceSchemaAsync(Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexSchema schema, string schemaHash, CancellationToken cancellationToken)
    {
        ThrowIfClosing();
        LocalIndexDescriptor previous = Descriptor;
        // Compiling first means that an unusable schema fails before the open runtime is touched.
        _ = CompiledIndexSchema.Create(schema, previous.Topology ?? new(1, 0), previous.Settings);
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
        try
        {
            ThrowIfClosing();
            LocalIndexOpenMode mode = Mode;
            if (mode == LocalIndexOpenMode.ReadWrite)
                _ = await _runtime.Commits.CommitAsync(refresh: true, CancellationToken.None).ConfigureAwait(false);
            ReleaseHeldSnapshots();
            await _runtime.DisposeAsync().ConfigureAwait(false);
            Descriptor = previous with { Schema = schema, SchemaHash = schemaHash };
            try
            {
                _runtime = await CreateRuntimeAsync(mode, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                Descriptor = previous;
                _runtime = await CreateRuntimeAsync(mode, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _transition.Release();
            _operationGate.Release();
        }
    }

    /// <summary>The directory that holds the index's files.</summary>
    internal string DirectoryPath => _path;

    /// <summary>
    /// Takes the index offline, runs <paramref name="action"/> against its closed directory and reopens it in the same
    /// mode. Pending writes are committed first and operations are drained, as for a mode transition. The runtime is
    /// reopened even when the action fails, and the action's failure is rethrown.
    /// </summary>
    internal async ValueTask<T> RunOfflineAsync<T>(Func<string, CancellationToken, T> action, CancellationToken cancellationToken)
    {
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
        try
        {
            ThrowIfClosing();
            LocalIndexOpenMode mode = Mode;
            if (mode == LocalIndexOpenMode.ReadWrite)
                _ = await _runtime.Commits.CommitAsync(refresh: true, CancellationToken.None).ConfigureAwait(false);
            ReleaseHeldSnapshots();
            await _runtime.DisposeAsync().ConfigureAwait(false);
            try
            {
                return action(_path, cancellationToken);
            }
            finally
            {
                _runtime = await CreateRuntimeAsync(mode, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            _transition.Release();
            _operationGate.Release();
        }
    }

    #endregion
}
