using System.Text.Json;
using Rowles.LeanCorpus.Server.Security.Serialisation;

namespace Rowles.LeanCorpus.Server.Security.Storage;

/// <summary>Loads and atomically replaces the security document under the system root.</summary>
/// <remarks>Writes go to a temporary file in the same directory, are flushed to disk, then renamed over the
/// previous document. On Unix the directory is owner-only (0700) and the file owner read/write (0600).</remarks>
internal sealed class SecurityStore
{
    internal const string FileName = "security.json";
    private readonly string _directory;
    private readonly string _path;
    private readonly Lock _gate = new();
    private SecurityDocument _current;

    internal SecurityStore(string systemRoot)
    {
        _directory = Path.GetFullPath(systemRoot);
        _path = Path.Combine(_directory, FileName);
        EnsureDirectory(_directory);
        _current = Load(_path);
    }

    internal string FilePath => _path;

    internal SecurityDocument Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    /// <summary>Applies a change and persists it before publishing the new state.</summary>
    /// <returns>The value produced by <paramref name="change"/>.</returns>
    internal T Update<T>(Func<SecurityDocument, (SecurityDocument Next, T Result)> change)
    {
        lock (_gate)
        {
            (SecurityDocument next, T result) = change(_current);
            if (!ReferenceEquals(next, _current))
            {
                Save(next);
                _current = next;
            }
            return result;
        }
    }

    private static SecurityDocument Load(string path)
    {
        if (!File.Exists(path))
            return SecurityDocument.Empty;
        using FileStream stream = File.OpenRead(path);
        SecurityDocument? document = JsonSerializer.Deserialize(stream, SecurityJsonContext.Default.SecurityDocument);
        if (document is null || document.Version != SecurityDocument.CurrentVersion)
            throw new InvalidDataException($"The security store '{path}' is not a supported version.");
        return document;
    }

    private void Save(SecurityDocument document)
    {
        string temporary = Path.Combine(_directory, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(stream, document, SecurityJsonContext.Default.SecurityDocument);
                stream.Flush(flushToDisk: true);
            }
            Core.Storage.StateFile.Replace(temporary, _path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static void EnsureDirectory(string directory) => PrivateDirectory.Ensure(directory);
}
