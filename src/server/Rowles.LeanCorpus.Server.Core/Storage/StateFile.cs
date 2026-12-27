using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Server.Core.Storage;

/// <summary>Puts a finished temporary file in place of a state file, so that the change also survives a power cut.</summary>
internal static class StateFile
{
    /// <summary>
    /// Renames the file, then flushes the directory. Without the flush the rename can be lost with the power, which
    /// would bring back the previous state after its replacement was reported as saved.
    /// </summary>
    /// <param name="temporary">The complete, flushed new file, in the same directory.</param>
    /// <param name="path">The file to replace.</param>
    internal static void Replace(string temporary, string path)
    {
        File.Move(temporary, path, overwrite: true);
        DirectoryFsync.Sync(Path.GetDirectoryName(path)!);
    }
}
