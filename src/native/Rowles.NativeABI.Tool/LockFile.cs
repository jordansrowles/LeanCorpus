namespace Rowles.NativeABI.Tool;

public static class LockFile
{
    public static void Accept(string path, string baseline, string candidate)
    {
        if (Path.GetFileName(path) != "native-abi.lock")
            throw new ArgumentException("Expected native-abi.lock.", nameof(path));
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
