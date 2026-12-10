using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.Index;

namespace Rowles.LeanCorpus.DependencyInjection.Internal;

/// <summary>
/// Owns every index opened through one service provider: one open index per directory, concurrent opens of one
/// directory coalesced, and an open that waits for an earlier close of the same directory.
/// </summary>
internal sealed class LeanCorpusIndexRegistry : ILeanCorpusIndexProvider, ILeanCorpusIndexFactory, IAsyncDisposable, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LeanCorpusIndexDefinition> _registered;
    private readonly Dictionary<string, Entry> _entries = new(LeanCorpusIndexPaths.Comparer);
    private Task? _disposal;

    internal LeanCorpusIndexRegistry(LeanCorpusIndexCollection indexes)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        _registered = indexes.Snapshot();
    }

    public IReadOnlyCollection<string> Names => _registered.Keys;

    public ValueTask<LeanCorpusIndexReference> AcquireAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!_registered.TryGetValue(name, out LeanCorpusIndexDefinition? definition))
            throw new KeyNotFoundException($"No LeanCorpus index named '{name}' is registered.");
        return OpenCoreAsync(definition, definition.CanonicalPath, cancellationToken);
    }

    public ValueTask<LeanCorpusIndexReference> OpenAsync(LeanCorpusIndexDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        string path = definition.CanonicalPath;
        foreach (LeanCorpusIndexDefinition registered in _registered.Values)
        {
            if (LeanCorpusIndexPaths.Comparer.Equals(registered.CanonicalPath, path) && !string.Equals(registered.Name, definition.Name, StringComparison.Ordinal))
                throw new InvalidOperationException($"The directory '{path}' belongs to the registered LeanCorpus index '{registered.Name}'.");
        }

        return OpenCoreAsync(definition, path, cancellationToken);
    }

    public async ValueTask CloseAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Task closing;
        lock (_gate)
        {
            if (!_entries.TryGetValue(LeanCorpusIndexPaths.Canonicalise(path), out Entry? entry))
                return;
            closing = BeginClose(entry);
        }

        await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposal is null)
            {
                Task[] closing = [.. _entries.Values.Select(BeginClose)];
                _disposal = AwaitAllAsync(closing);
            }

            return new ValueTask(_disposal);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async ValueTask<LeanCorpusIndexReference> OpenCoreAsync(LeanCorpusIndexDefinition definition, string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? closing;
            Task<LeanCorpusIndexReference> opening;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposal is not null, this);
                if (!_entries.TryGetValue(path, out Entry? entry))
                {
                    entry = new Entry(definition, path);
                    _entries.Add(path, entry);
                    entry.Opening = Task.Run(() => Open(entry), CancellationToken.None);
                }
                else if (entry.Closing is null)
                {
                    EnsureCompatible(entry.Definition, definition, path);
                }

                closing = entry.Closing;
                opening = entry.Opening!;
            }

            if (closing is null)
                return await opening.WaitAsync(cancellationToken).ConfigureAwait(false);

            // A close of this directory is in progress: a new open must not race it for the writer lock. A close
            // failure belongs to whoever asked for the close, so this open only waits for it to finish.
            try
            {
                await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Reported to the closer.
            }
        }
    }

    private LeanCorpusIndexReference Open(Entry entry)
    {
        try
        {
            LeanCorpusIndexHandle handle = LeanCorpusIndexHandle.Open(entry.Path, entry.Definition.CreateOpenOptions());
            return new LeanCorpusIndexReference(entry.Definition.Name, handle);
        }
        catch
        {
            // A failed open leaves nothing behind, so the next open tries again.
            lock (_gate)
            {
                if (_entries.TryGetValue(entry.Path, out Entry? current) && ReferenceEquals(current, entry) && entry.Closing is null)
                    _entries.Remove(entry.Path);
            }

            throw;
        }
    }

    private Task BeginClose(Entry entry)
    {
        entry.Closing ??= Task.Run(() => CloseEntryAsync(entry), CancellationToken.None);
        return entry.Closing;
    }

    private async Task CloseEntryAsync(Entry entry)
    {
        try
        {
            LeanCorpusIndexReference reference;
            try
            {
                reference = await entry.Opening!.ConfigureAwait(false);
            }
            catch
            {
                // The open failed, so nothing was left open.
                return;
            }

            await reference.Handle.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(entry.Path, out Entry? current) && ReferenceEquals(current, entry))
                    _entries.Remove(entry.Path);
            }
        }
    }

    private static void EnsureCompatible(LeanCorpusIndexDefinition open, LeanCorpusIndexDefinition requested, string path)
    {
        if (!string.Equals(open.Name, requested.Name, StringComparison.Ordinal))
            throw new InvalidOperationException($"The directory '{path}' is already open as the LeanCorpus index '{open.Name}'.");
        if (open.Mode != requested.Mode)
            throw new InvalidOperationException($"The LeanCorpus index '{open.Name}' is already open as {open.Mode}.");
    }

    private static async Task AwaitAllAsync(Task[] closing)
    {
        List<Exception>? failures = null;
        foreach (Task task in closing)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException("Closing LeanCorpus indexes failed.", failures);
    }

    private sealed class Entry(LeanCorpusIndexDefinition definition, string path)
    {
        public LeanCorpusIndexDefinition Definition { get; } = definition;

        public string Path { get; } = path;

        public Task<LeanCorpusIndexReference>? Opening { get; set; }

        public Task? Closing { get; set; }
    }
}
