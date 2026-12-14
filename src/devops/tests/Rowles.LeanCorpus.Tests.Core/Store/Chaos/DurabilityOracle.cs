namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Reconciliation applied after the process that owned the files has stopped.</summary>
public enum PowerLossMode
{
    /// <summary>
    /// Unsynced file data is lost, so every surviving tracked file holds its last synced bytes, or
    /// none. Namespace operations are kept as they are.
    /// </summary>
    Normal,

    /// <summary>
    /// As <see cref="Normal"/>, and the namespace also reverts to the last directory barrier:
    /// unpublished names disappear and unpublished deletes and renames are undone.
    /// </summary>
    Aggressive
}

/// <summary>
/// Models completed data and namespace barriers separately for a bounded set of top-level files.
/// It never reads the writer's dirty file tracker. Only tracked files in an owned root, or in an
/// owned copy of it, are reconciled, and bytes classified durable are never changed.
/// A journal lets a parent process reconcile files after a child was terminated.
/// </summary>
internal sealed class DurabilityOracle
{
    private const int MaximumFileBytes = 1024 * 1024;
    private const int MaximumTrackedFiles = 4096;
    private readonly string _root;
    private readonly string? _journal;
    private readonly Dictionary<string, byte[]> _synced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]?> _published = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tracked = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal DurabilityOracle(string root, string? journalPath = null)
    {
        _root = Path.GetFullPath(root);
        if (journalPath is not null)
        {
            _journal = Path.GetFullPath(journalPath);
            if (Path.GetDirectoryName(_journal) == _root)
                throw new ArgumentException("The journal must live outside the observed root.", nameof(journalPath));
        }
    }

    internal IReadOnlyCollection<string> Tracked { get { lock (_gate) return _tracked.ToArray(); } }

    /// <summary>Classifies the files already present, for example after a durable commit by a parent, as durable.</summary>
    internal void CaptureBaseline()
    {
        lock (_gate)
        {
            foreach (string file in Directory.EnumerateFiles(_root).Order(StringComparer.Ordinal))
                Apply("baseline", Path.GetFileName(file), null, ReadBounded(file));
        }
    }

    internal void Observe(FileOperation operation, string path, string? source)
    {
        lock (_gate)
        {
            if (operation == FileOperation.SyncDirectory)
            {
                if (Path.GetFullPath(path) != _root)
                    return;
                var missing = _tracked.Where(name => !File.Exists(Path.Combine(_root, name))).Order(StringComparer.Ordinal);
                Apply("barrier", "", string.Join('/', missing), null);
                return;
            }
            if (Path.GetDirectoryName(Path.GetFullPath(path)) != _root)
                return;
            string name = Path.GetFileName(path);
            switch (operation)
            {
                case FileOperation.SyncFile:
                    Apply("synced", name, null, ReadBounded(path));
                    break;
                case FileOperation.Move when source is not null && Path.GetDirectoryName(Path.GetFullPath(source)) == _root:
                    Apply("moved", name, Path.GetFileName(source), null);
                    break;
                case FileOperation.Move:
                case FileOperation.Copy:
                case FileOperation.Write:
                    Apply("unsynced", name, null, null);
                    break;
                case FileOperation.Delete:
                    Apply("deleted", name, null, null);
                    break;
            }
        }
    }

    // A durable flush can occur before the file's exclusive handle closes.
    internal void RecordFlush(string path, byte[] data)
    {
        lock (_gate)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(path)) == _root)
                Apply("synced", Path.GetFileName(path), null, data);
        }
    }

    /// <summary>Reconciles the observed root, after its writer has stopped.</summary>
    internal void PowerLoss(PowerLossMode mode = PowerLossMode.Aggressive) => Reconcile(mode, _root);

    /// <summary>Reconciles an owned copy of the observed root.</summary>
    internal void Reconcile(PowerLossMode mode, string target)
    {
        target = ChaosRoots.RequireOwned(target);
        lock (_gate)
        {
            foreach (string name in _tracked.Order(StringComparer.Ordinal))
            {
                string file = Path.Combine(target, name);
                if (File.Exists(file) && new FileInfo(file).LinkTarget is not null)
                    throw new IOException("Cannot reconcile a symbolic link.");
                bool published = _published.TryGetValue(name, out byte[]? durable);
                bool keep = mode == PowerLossMode.Normal ? File.Exists(file) : published;
                if (!keep)
                {
                    File.Delete(file);
                    continue;
                }
                // Synced data follows the name; a published name never loses its durable bytes.
                byte[] contents = _synced.TryGetValue(name, out byte[]? synced) ? synced : durable ?? [];
                File.WriteAllBytes(file, contents);
            }
            if (target == _root)
            {
                // After the simulated restart, whatever survived is the durable state.
                _synced.Clear();
                _published.Clear();
                foreach (string name in _tracked.Where(name => File.Exists(Path.Combine(_root, name))))
                    _published[name] = _synced[name] = ReadBounded(Path.Combine(_root, name));
            }
        }
    }

    /// <summary>Rebuilds the oracle recorded by another process.</summary>
    internal static DurabilityOracle Load(string root, string journalPath)
    {
        var oracle = new DurabilityOracle(root);
        if (!File.Exists(journalPath))
            return oracle;
        foreach (string line in File.ReadLines(journalPath))
        {
            string[] parts = line.Split('\t');
            if (parts.Length != 4)
                throw new InvalidDataException("Invalid durability journal entry.");
            byte[]? data = parts[3] switch
            {
                "" => null,
                "-" => [],
                ['+', .. var encoded] => Convert.FromBase64String(encoded),
                _ => throw new InvalidDataException("Invalid durability journal payload.")
            };
            lock (oracle._gate)
                oracle.Apply(parts[0], parts[1], parts[2].Length == 0 ? null : parts[2], data);
        }
        return oracle;
    }

    // Called under the lock. Every state change goes through here so the journal replays exactly.
    private void Apply(string kind, string name, string? argument, byte[]? data)
    {
        if (name.Length > 0 && !_tracked.Contains(name) && _tracked.Count >= MaximumTrackedFiles)
            throw new InvalidDataException("The durability oracle exceeds its file budget.");
        if (_journal is not null)
        {
            string payload = data is null ? "" : data.Length == 0 ? "-" : "+" + Convert.ToBase64String(data);
            File.AppendAllText(_journal, $"{kind}\t{name}\t{argument}\t{payload}\n");
        }
        if (name.Length > 0)
            _tracked.Add(name);
        switch (kind)
        {
            case "baseline":
                _synced[name] = data!;
                _published[name] = data;
                break;
            case "synced":
                _synced[name] = data!;
                if (_published.ContainsKey(name))
                    _published[name] = data;
                break;
            case "moved":
                _tracked.Add(argument!);
                if (_synced.Remove(argument!, out byte[]? bytes))
                    _synced[name] = bytes;
                else
                    _synced.Remove(name);
                break;
            case "unsynced":
            case "deleted":
                _synced.Remove(name);
                break;
            case "barrier":
                var missing = new HashSet<string>(argument?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [], StringComparer.Ordinal);
                foreach (string tracked in _tracked)
                {
                    if (missing.Contains(tracked))
                        _published.Remove(tracked);
                    else
                        _published[tracked] = _synced.GetValueOrDefault(tracked) ?? _published.GetValueOrDefault(tracked);
                }
                break;
            default:
                throw new InvalidDataException($"Unknown durability journal entry '{kind}'.");
        }
    }

    private static byte[] ReadBounded(string path)
    {
        if (new FileInfo(path).Length > MaximumFileBytes)
            throw new InvalidDataException("Oracle fixture exceeds the file budget.");
        return File.ReadAllBytes(path);
    }
}
