using System.Runtime.ExceptionServices;
using Rowles.LeanCorpus.Analysis.Analysers;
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
        // Before any index opens, because opening one creates its analysers.
        foreach (LanguageLexicon lexicon in indexes.Lexicons.Values)
            AnalyserFactory.UseLexiconOnDemand(lexicon);
    }

    public IReadOnlyCollection<string> Names => _registered.Keys;

    public ValueTask<LeanCorpusIndexReference> AcquireAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!_registered.TryGetValue(name, out LeanCorpusIndexDefinition? definition))
            throw new KeyNotFoundException($"No LeanCorpus index named '{name}' is registered.");
        return OpenCoreAsync(definition, LeanCorpusIndexPaths.ResolveLinks(definition.CanonicalPath), cancellationToken);
    }

    public ValueTask<LeanCorpusIndexReference> OpenAsync(LeanCorpusIndexDefinition definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        definition.Validate();
        string path = LeanCorpusIndexPaths.ResolveLinks(definition.CanonicalPath);
        foreach (LeanCorpusIndexDefinition registered in _registered.Values)
        {
            if (LeanCorpusIndexPaths.Comparer.Equals(LeanCorpusIndexPaths.ResolveLinks(registered.CanonicalPath), path) && !string.Equals(registered.Name, definition.Name, StringComparison.Ordinal))
                throw new InvalidOperationException($"The directory '{path}' belongs to the registered LeanCorpus index '{registered.Name}'.");
        }

        return OpenCoreAsync(definition, path, cancellationToken);
    }

    public async ValueTask CloseAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string directory = LeanCorpusIndexPaths.ResolveLinks(LeanCorpusIndexPaths.Canonicalise(path));
        Task closing;
        lock (_gate)
        {
            if (!_entries.TryGetValue(directory, out Entry? entry))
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
                // An entry can leave the list as soon as its close begins.
                Entry[] open = [.. _entries.Values];
                Task[] closing = [.. open.Select(BeginClose)];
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
            LeanCorpusIndexHandle handle = LeanCorpusIndexHandle.Open(entry.Key, entry.Definition.CreateOpenOptions());
            var reference = new LeanCorpusIndexReference(entry.Definition.Name, handle);
            lock (_gate)
            {
                // Whoever waited for this open gets an index that already refuses new work.
                entry.Reference = reference;
                if (entry.Closing is not null)
                    BeginHandleClose(reference);
            }

            return reference;
        }
        catch
        {
            // A failed open leaves nothing behind, so the next open tries again.
            lock (_gate)
            {
                if (_entries.TryGetValue(entry.Key, out Entry? current) && ReferenceEquals(current, entry) && entry.Closing is null)
                    _entries.Remove(entry.Key);
            }

            throw;
        }
    }

    /// <summary>
    /// Begins to close an index, which refuses new work from here on. One that is still opening does so when it has
    /// opened. Call under the lock.
    /// </summary>
    private Task BeginClose(Entry entry)
    {
        if (entry.Closing is null)
        {
            if (entry.Reference is { } reference)
                BeginHandleClose(reference);
            entry.Closing = Task.Run(() => CloseEntryAsync(entry), CancellationToken.None);
        }

        return entry.Closing;
    }

    /// <summary>Makes an index refuse new work. A failure of the close is reported by <see cref="CloseEntryAsync"/>, which waits for it.</summary>
    private static void BeginHandleClose(LeanCorpusIndexReference reference) => _ = reference.Handle.CloseAsync(CancellationToken.None).AsTask();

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
                if (_entries.TryGetValue(entry.Key, out Entry? current) && ReferenceEquals(current, entry))
                    _entries.Remove(entry.Key);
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

    private sealed class Entry(LeanCorpusIndexDefinition definition, string key)
    {
        public LeanCorpusIndexDefinition Definition { get; } = definition;

        /// <summary>Gets the directory with its symbolic links followed.</summary>
        public string Key { get; } = key;

        public Task<LeanCorpusIndexReference>? Opening { get; set; }

        /// <summary>Gets or sets the index once it has opened.</summary>
        public LeanCorpusIndexReference? Reference { get; set; }

        public Task? Closing { get; set; }
    }
}
