namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>
/// Models completed data and namespace barriers separately for a bounded set of
/// files. Only explicitly tracked paths in this test's owned root can be reconciled.
/// </summary>
internal sealed class DurabilityOracle
{
    private readonly string _root;
    private readonly Dictionary<string, byte[]> _synced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _published = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tracked = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal DurabilityOracle(string root) => _root = Path.GetFullPath(root);

    internal void Observe(FileOperation operation, string path, string? source)
    {
        lock (_gate)
        {
            if (operation == FileOperation.SyncDirectory)
            {
                if (Path.GetFullPath(path) != _root)
                    return;
                foreach (string name in _tracked)
                {
                    if (_synced.TryGetValue(name, out byte[]? data))
                        _published[name] = data;
                    else if (!File.Exists(name))
                        _published.Remove(name);
                }
                return;
            }
            if (Path.GetDirectoryName(path) != _root)
                return;
            _tracked.Add(path);
            switch (operation)
            {
                case FileOperation.SyncFile:
                    if (new FileInfo(path).Length > 1024 * 1024)
                        throw new InvalidDataException("Oracle fixture exceeds the file budget.");
                    _synced[path] = File.ReadAllBytes(path);
                    if (_published.ContainsKey(path))
                        _published[path] = _synced[path];
                    break;
                case FileOperation.Move:
                    if (source is not null && _synced.Remove(source, out byte[]? bytes))
                        _synced[path] = bytes;
                    else
                        _synced.Remove(path);
                    break;
                case FileOperation.Delete:
                case FileOperation.Copy:
                    _synced.Remove(path);
                    break;
            }
        }
    }

    // A durable flush can occur before the file's exclusive handle closes.
    internal void RecordFlush(string path, byte[] data)
    {
        lock (_gate)
        {
            if (Path.GetDirectoryName(path) != _root)
                return;
            _tracked.Add(path);
            _synced[path] = data;
            if (_published.ContainsKey(path))
                _published[path] = data;
        }
    }

    internal void PowerLoss()
    {
        lock (_gate)
        {
            foreach (string file in _tracked)
            {
                if (new FileInfo(file).LinkTarget is not null)
                    throw new IOException("Cannot reconcile a symbolic link.");
                if (_published.TryGetValue(file, out var contents))
                    File.WriteAllBytes(file, contents);
                else
                    File.Delete(file);
            }
            _synced.Clear();
            foreach (var pair in _published)
                _synced.Add(pair.Key, pair.Value);
        }
    }
}
