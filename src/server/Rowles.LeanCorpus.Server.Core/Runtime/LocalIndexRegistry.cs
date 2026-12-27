using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Server.Core.Storage;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>Owns registered local indices and prevents implicit creation.</summary>
internal sealed class LocalIndexRegistry : IDisposable
{
    private readonly string _indicesPath;
    private readonly RegistryStore _store;
    private readonly LocalIndexStore _physicalStore;
    private readonly TimeSpan _commitInterval;
    private readonly TimeSpan _refreshInterval;
    private readonly Dictionary<string, IndexRuntimeEntry> _entries = new(StringComparer.Ordinal);
    private Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private LocalIndexRegistry(
        string dataRoot,
        TimeSpan commitInterval,
        TimeSpan refreshInterval,
        ILocalCommitObserver? observer,
        Func<string, LocalIndexStore>? physicalStoreFactory,
        ILeanCorpusIndexFactory? indexes,
        LeanCorpusConfigurationProfile? engineProfile,
        IMetricsCollector? metrics)
    {
        _indicesPath = Path.Combine(dataRoot, "indices");
        _store = new RegistryStore(dataRoot);
        _physicalStore = physicalStoreFactory?.Invoke(_indicesPath)
            ?? new LocalIndexStore(_indicesPath, commitInterval, refreshInterval, observer, installOperations: null, indexes: indexes, engineProfile: engineProfile, metrics: metrics);
        _commitInterval = commitInterval;
        _refreshInterval = refreshInterval;
    }

    internal static async ValueTask<LocalIndexRegistry> OpenAsync(
        string dataRoot,
        ServerCoreOptions options,
        CancellationToken cancellationToken,
        Func<string, LocalIndexStore>? physicalStoreFactory = null,
        ILeanCorpusIndexFactory? indexes = null,
        IMetricsCollector? metrics = null)
    {
        Directory.CreateDirectory(dataRoot);
        LocalIndexRegistry registry = new(dataRoot, options.CommitInterval, options.RefreshInterval, options.CommitObserver, physicalStoreFactory, indexes, options.EngineProfile, metrics);
        Directory.CreateDirectory(registry._indicesPath);

        try
        {
            ServerRegistry persisted = await registry._store.LoadAsync(cancellationToken).ConfigureAwait(false);
            ValidatePersistedRegistrations(persisted.Indices, registry._indicesPath);
            registry._aliases = ValidatePersistedAliases(persisted.Aliases, persisted.Indices);
            foreach (IndexRegistration registration in persisted.Indices)
            {
                LocalIndexDescriptor descriptor = ToDescriptor(registration);
                LocalIndexHandle handle = await registry._physicalStore.OpenAsync(descriptor, LocalIndexOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
                registry._entries.Add(registration.Name, new IndexRuntimeEntry(registration, handle));
            }
            return registry;
        }
        catch (Exception openFailure)
        {
            try { await registry._physicalStore.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupFailure) { throw new AggregateException("Server registry open and cleanup failed.", openFailure, cleanupFailure); }
            finally { registry._gate.Dispose(); }
            throw;
        }
    }

    internal RegistryStore StoreForTesting => _store;

    internal IReadOnlyList<IndexRuntimeEntry> List()
    {
        lock (_entries)
            return _entries.Values.ToArray();
    }

    /// <summary>Finds an index by its own name or by an alias that resolves to it.</summary>
    internal bool TryGet(string name, out IndexRuntimeEntry? entry)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(name, out entry))
                return true;
            return _aliases.TryGetValue(name, out string? target) && _entries.TryGetValue(target, out entry);
        }
    }

    internal bool IsAlias(string name)
    {
        lock (_entries)
            return _aliases.ContainsKey(name);
    }

    internal IReadOnlyList<(string Alias, string IndexName)> ListAliases()
    {
        lock (_entries)
            return _aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    /// <summary>
    /// Applies alias actions to a copy, validates the result and publishes it only after it is persisted, so readers see
    /// either every action or none.
    /// </summary>
    /// <returns>A failure code and message, or <see langword="null"/> when the aliases changed.</returns>
    internal async ValueTask<(string Code, string Message)?> UpdateAliasesAsync(IReadOnlyList<(bool Add, string Alias, string IndexName)> actions, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Dictionary<string, string> next;
            lock (_entries)
            {
                next = new Dictionary<string, string>(_aliases, StringComparer.Ordinal);
                foreach ((bool add, string alias, string indexName) in actions)
                {
                    if (!IndexName.IsValid(alias))
                        return ("invalid_alias", $"Alias '{alias}' may contain only ASCII letters, digits, underscores, and hyphens.");
                    if (add)
                    {
                        if (_entries.ContainsKey(alias) || _reserved.Contains(alias))
                            return ("alias_conflict", $"'{alias}' is the name of an index.");
                        if (!_entries.ContainsKey(indexName))
                            return ("index_not_found", $"Index '{indexName}' does not exist. Aliases point at index names, not at other aliases.");
                        if (next.TryGetValue(alias, out string? current) && current != indexName)
                            return ("alias_conflict", $"Alias '{alias}' points at '{current}'. Remove it from '{current}' earlier in the same request to swap it.");
                        next[alias] = indexName;
                    }
                    else
                    {
                        if (!next.TryGetValue(alias, out string? current) || current != indexName)
                            return ("alias_not_found", $"Alias '{alias}' does not point at '{indexName}'.");
                        next.Remove(alias);
                    }
                }
            }
            // Readers keep resolving through the current map until the candidate is durable. Mutations are serialised
            // by the gate, so nothing else can change the map between the snapshot and publication.
            await PersistAsync(cancellationToken, aliasesOverride: next).ConfigureAwait(false);
            lock (_entries)
                _aliases = next;
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async ValueTask<IndexRuntimeEntry?> CreateAsync(IndexRegistration registration, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_entries)
            {
                if (IsTaken(registration.Name))
                    return null;
            }

            LocalIndexHandle handle = await _physicalStore.CreateAsync(ToDescriptor(registration), LocalIndexOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
            IndexRuntimeEntry entry = new(registration, handle);
            IndexRegistration[] registrations;
            lock (_entries)
                registrations = [.. _entries.Values.Select(existing => existing.Registration), registration];

            // Persist first and publish after, so no request can write into an index a failed save then removes. The
            // gate keeps the name free in between.
            try
            {
                await PersistAsync(cancellationToken, registrationsOverride: registrations).ConfigureAwait(false);
                lock (_entries)
                    _entries.Add(registration.Name, entry);
                return entry;
            }
            catch (Exception persistenceFailure)
            {
                try
                {
                    await _physicalStore.DeleteAsync(new PhysicalIndexId(registration.Id), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackFailure)
                {
                    throw new AggregateException("Server registry persistence and physical rollback failed; the index directory was retained for recovery.",
                        persistenceFailure, rollbackFailure);
                }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reserves <paramref name="registration"/>'s name and creates its storage without publishing it: requests cannot
    /// resolve the name, and the registry file does not record it, until <see cref="PublishReservedAsync"/>.
    /// </summary>
    /// <returns>The unpublished handle, or <see langword="null"/> when the name is already an index, an alias or reserved.</returns>
    internal async ValueTask<LocalIndexHandle?> CreateReservedAsync(IndexRegistration registration, CancellationToken cancellationToken)
    {
        LocalIndexHandle? handle = await ReserveAndCreateAsync(registration, cancellationToken).ConfigureAwait(false);
        if (handle is not null && _observer.Callback is { } observer)
        {
            try
            {
                await observer(new ServerSyncContext(this, ServerSyncPoint.Reserved, Name: registration.Name)).ConfigureAwait(false);
            }
            catch
            {
                await DiscardReservedAsync(registration, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        return handle;
    }

    private readonly ServerSyncSlot<Func<ServerSyncContext, ValueTask>> _observer = new();

    internal IDisposable RegisterSyncSink(Func<ServerSyncContext, ValueTask> callback) => _observer.Register(callback);

    private async ValueTask<LocalIndexHandle?> ReserveAndCreateAsync(IndexRegistration registration, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_entries)
            {
                if (IsTaken(registration.Name))
                    return null;
                _reserved.Add(registration.Name);
            }
            try
            {
                return await _physicalStore.CreateAsync(ToDescriptor(registration), LocalIndexOpenMode.ReadWrite, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_entries)
                    _reserved.Remove(registration.Name);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Publishes a reserved index once its storage is ready: it is persisted first, then becomes visible.</summary>
    internal async ValueTask<IndexRuntimeEntry> PublishReservedAsync(IndexRegistration registration, LocalIndexHandle handle, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IndexRuntimeEntry entry = new(registration, handle);
            IndexRegistration[] registrations;
            lock (_entries)
                registrations = [.. _entries.Values.Select(existing => existing.Registration), registration];
            await PersistAsync(cancellationToken, registrationsOverride: registrations).ConfigureAwait(false);
            lock (_entries)
            {
                _entries.Add(registration.Name, entry);
                _reserved.Remove(registration.Name);
            }
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes a reserved index's unpublished storage and releases its name.</summary>
    internal async ValueTask DiscardReservedAsync(IndexRegistration registration, CancellationToken cancellationToken)
    {
        try
        {
            await _physicalStore.DeleteAsync(new PhysicalIndexId(registration.Id), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_entries)
                _reserved.Remove(registration.Name);
        }
    }

    internal async ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IndexRuntimeEntry? entry;
            Dictionary<string, string> previousAliases;
            lock (_entries)
            {
                if (!_entries.TryGetValue(name, out entry))
                    return false;

                _entries.Remove(name);
                // Aliases never dangle: those that resolved to the deleted index go with it.
                previousAliases = _aliases;
                _aliases = _aliases.Where(pair => pair.Value != name).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }

            // Publish the registry change before disposing the runtime. If persistence
            // fails, the live entry and its resources remain available to the caller.
            bool registryPersisted = false;
            try
            {
                await PersistAsync(cancellationToken).ConfigureAwait(false);
                registryPersisted = true;
                await _physicalStore.DeleteAsync(new PhysicalIndexId(entry.Registration.Id), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // A persistence failure happens before runtime disposal and can be
                // rolled back. A physical deletion failure leaves an unadvertised,
                // recoverable directory and is reported to the caller.
                if (!registryPersisted)
                {
                    lock (_entries)
                    {
                        _entries[name] = entry;
                        _aliases = previousAliases;
                    }
                    try { await PersistAsync(cancellationToken).ConfigureAwait(false); }
                    catch { /* retain the original failure */ }
                }
                throw;
            }
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async ValueTask<IndexRuntimeEntry?> UpdateSettingsAsync(string name, MutableIndexSettings settings, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IndexRuntimeEntry? entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(name, out entry))
                    return null;
            }

            IndexRegistration previous = entry.Registration;
            lock (_entries)
                entry.Registration = previous with { Settings = settings };
            try
            {
                await PersistAsync(cancellationToken).ConfigureAwait(false);
                return entry;
            }
            catch
            {
                lock (_entries)
                    entry.Registration = previous;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies a schema that is compatible with the one <paramref name="expectedSchemaHash"/> names, and refuses if another
    /// change came first. The runtime reopens with it first, then the registry records it.
    /// </summary>
    internal async ValueTask<IndexRuntimeEntry?> UpdateSchemaAsync(string name, string expectedSchemaHash, IndexSchema schema, string schemaHash, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IndexRuntimeEntry? entry;
            lock (_entries)
            {
                if (!_entries.TryGetValue(name, out entry))
                    return null;
            }

            IndexRegistration previous = entry.Registration;
            if (!string.Equals(previous.SchemaHash, expectedSchemaHash, StringComparison.Ordinal))
                throw new LocalExecutionException(new ApiFailure("schema_incompatible", "The schema changed while this change was checked. Read the current schema and send the change again."));
            await entry.Handle.ReplaceSchemaAsync(schema, schemaHash, cancellationToken).ConfigureAwait(false);
            lock (_entries)
                entry.Registration = previous with { Schema = schema, SchemaHash = schemaHash };
            try
            {
                await PersistAsync(cancellationToken).ConfigureAwait(false);
                return entry;
            }
            catch
            {
                lock (_entries)
                    entry.Registration = previous;
                await entry.Handle.ReplaceSchemaAsync(previous.Schema, previous.SchemaHash, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        // The physical store owns all handles and continues cleanup after an
        // individual failure. Registry entries retain their logical identity.
        _physicalStore.DisposeAsync().AsTask().GetAwaiter().GetResult();

        _gate.Dispose();
    }

    /// <summary>Is the name an index, an alias or reserved? Callers hold the entries lock.</summary>
    private bool IsTaken(string name) => _entries.ContainsKey(name) || _aliases.ContainsKey(name) || _reserved.Contains(name);

    /// <summary>Saves the registry; an override saves a candidate state before it is published to readers.</summary>
    private ValueTask PersistAsync(
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? aliasesOverride = null,
        IndexRegistration[]? registrationsOverride = null)
    {
        IndexRegistration[] registrations;
        Dictionary<string, string> aliases;
        lock (_entries)
        {
            registrations = registrationsOverride ?? _entries.Values.Select(entry => entry.Registration).ToArray();
            aliases = new Dictionary<string, string>(aliasesOverride ?? _aliases, StringComparer.Ordinal);
        }
        return _store.SaveAsync(new ServerRegistry(registrations, RegistryStore.CurrentFormatVersion, aliases.Count == 0 ? null : aliases), cancellationToken);
    }

    private static void ValidatePersistedRegistrations(IReadOnlyList<IndexRegistration> registrations, string indicesPath)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (IndexRegistration registration in registrations)
        {
            if (!IndexName.IsValid(registration.Name))
                throw new InvalidDataException($"The persisted index name '{registration.Name}' is invalid.");
            if (!names.Add(registration.Name))
                throw new InvalidDataException($"The server registry contains duplicate index name '{registration.Name}'.");
            if (string.IsNullOrWhiteSpace(registration.Id)
                || !Guid.TryParseExact(registration.Id, "N", out _)
                || registration.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || !ids.Add(registration.Id))
                throw new InvalidDataException($"The server registry contains an invalid or duplicate physical index ID for '{registration.Name}'.");
            try
            {
                IndexSchemaValidator.Validate(registration.Schema, registration.Topology, registration.Settings);
                CommunityTopologyValidator.Validate(registration.Topology);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                throw new InvalidDataException($"The persisted schema for index '{registration.Name}' is invalid: {exception.Message}", exception);
            }
            if (!string.Equals(registration.SchemaHash, SchemaHash.Compute(registration.Schema, registration.Topology), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The persisted schema hash for index '{registration.Name}' does not match its schema.");
            string path = Path.Combine(indicesPath, registration.Id);
            if (!Directory.Exists(path))
                throw new InvalidDataException($"The registered index '{registration.Name}' is missing its storage directory.");
        }
    }

    private static Dictionary<string, string> ValidatePersistedAliases(IReadOnlyDictionary<string, string>? aliases, IReadOnlyList<IndexRegistration> registrations)
    {
        Dictionary<string, string> validated = new(StringComparer.Ordinal);
        if (aliases is null)
            return validated;
        HashSet<string> names = registrations.Select(registration => registration.Name).ToHashSet(StringComparer.Ordinal);
        foreach ((string alias, string target) in aliases)
        {
            if (!IndexName.IsValid(alias) || names.Contains(alias))
                throw new InvalidDataException($"The persisted alias '{alias}' is invalid or collides with an index name.");
            if (!names.Contains(target))
                throw new InvalidDataException($"The persisted alias '{alias}' points at missing index '{target}'.");
            validated[alias] = target;
        }
        return validated;
    }

    private static LocalIndexDescriptor ToDescriptor(IndexRegistration registration) =>
        new(new PhysicalIndexId(registration.Id), registration.Schema, registration.SchemaHash, registration.Settings, registration.Topology);
}
