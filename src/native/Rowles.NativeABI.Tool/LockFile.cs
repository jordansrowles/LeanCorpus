using Rowles.NativeABI.Contracts;

namespace Rowles.NativeABI.Tool;

public static class LockFile
{
    internal static void CheckDestination(string path)
    {
        if (File.Exists(path) && File.ReadLines(path).FirstOrDefault()?.StartsWith(Manifest.Marker, StringComparison.Ordinal) == true)
            throw new InvalidDataException("Write a new candidate instead of replacing a frozen manifest.");
    }

    public static void Accept(string path, string baseline, string candidate)
    {
        if (candidate.StartsWith(Manifest.Marker, StringComparison.Ordinal))
        {
            ManifestFile.Create(path, candidate);
            return;
        }
        if (!path.EndsWith(".lock", StringComparison.Ordinal))
            throw new ArgumentException("Expected a .lock file.", nameof(path));
        CheckDestination(path);
        var previous = File.Exists(path) ? File.ReadAllText(path) : "";
        if (previous.ReplaceLineEndings("\n") == candidate) return;
        if (previous.ReplaceLineEndings("\n") != baseline.ReplaceLineEndings("\n"))
            throw new InvalidDataException("Rebuild with the current lock before accepting changes.");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, candidate);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
