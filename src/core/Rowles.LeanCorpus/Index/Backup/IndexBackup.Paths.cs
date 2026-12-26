using System.Buffers;
using System.Text.Json;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Backup;

public static partial class IndexBackup
{
    /// <summary>
    /// Makes a backup directory ready to write to. An existing backup stays as it is until the new one is complete,
    /// so for that the result is a new directory inside it to write to instead.
    /// </summary>
    private static string? PrepareBackupDirectory(string directoryPath, bool overwrite)
    {
        FileOpenRetry.CreateDirectory(directoryPath);
        if (!FileOpenRetry.EnumerateFileSystemEntries(directoryPath).Any())
            return null;
        if (!overwrite)
            throw new InvalidOperationException($"Backup directory '{directoryPath}' is not empty.");

        string staging = Path.Combine(directoryPath, $".new.{Guid.NewGuid():N}.tmp");
        FileOpenRetry.CreateDirectory(staging);
        return staging;
    }

    /// <summary>
    /// Swaps a finished backup, held in a directory inside the old one, for the old one. The files are moved one by one,
    /// as the directory itself may be a mounted volume that cannot be renamed. The old manifest leaves first and the new one
    /// arrives last, so a directory left part way through is never read as a backup.
    /// </summary>
    private static void ReplaceBackup(string backupDirectory, string finished)
    {
        string retired = Path.Combine(backupDirectory, $".retired.{Guid.NewGuid():N}.tmp");
        var moved = new Stack<(string From, string To)>();
        try
        {
            var previous = FileOpenRetry.EnumerateFileSystemEntries(backupDirectory).Where(path => path != finished).ToList();
            FileOpenRetry.CreateDirectory(retired);
            foreach (string path in previous.OrderBy(static path => Path.GetFileName(path) == ManifestFileName ? 0 : 1))
                MoveEntry(path, retired, moved);
            foreach (string path in FileOpenRetry.EnumerateFiles(finished).ToList().OrderBy(static path => Path.GetFileName(path) == ManifestFileName ? 1 : 0))
                MoveEntry(path, backupDirectory, moved);
            DirectoryFsync.Sync(backupDirectory, strict: true);
        }
        catch (Exception failure)
        {
            try
            {
                while (moved.TryPeek(out var move))
                {
                    MoveEntry(move.To, move.From);
                    moved.Pop();
                }
                DirectoryFsync.Sync(backupDirectory, strict: true);
            }
            catch (Exception rollbackFailure)
            {
                throw new IOException(
                    $"The new backup could not be moved into '{backupDirectory}', and the previous one could not be put back. " +
                    $"The previous files are in '{retired}' and the new ones in '{finished}'.",
                    new AggregateException(failure, rollbackFailure));
            }

            DeleteLeftoverDirectory(finished, "unpublished backup cleanup");
            DeleteLeftoverDirectory(retired, "retired backup cleanup");
            throw;
        }

        DeleteLeftoverDirectory(finished, "backup staging directory cleanup");
        DeleteLeftoverDirectory(retired, "retired backup cleanup");
    }

    private static void MoveEntry(string path, string directory, Stack<(string From, string To)> moved)
    {
        string target = Path.Combine(directory, Path.GetFileName(path));
        MoveEntry(path, target);
        moved.Push((path, target));
    }

    private static void MoveEntry(string source, string target)
    {
        if (FileOpenRetry.DirectoryExists(source))
            FileOpenRetry.MoveDirectory(source, target);
        else
            FileOpenRetry.Move(source, target);
    }

    /// <summary>
    /// Refuses to overwrite a backup that the new incremental one needs. Only the parent's own parent is known by checksum,
    /// so any other backup that is early enough in a chain to be one of its ancestors is refused as well. Overwriting
    /// removes everything in the directory, so this includes backups in the directories inside it.
    /// </summary>
    private static void EnsureNoEarlierLinkInside(string backupDirectory, string previousDirectory)
    {
        IndexBackupManifest? parent = null;
        var remaining = new Stack<string>([backupDirectory]);
        while (remaining.TryPop(out string? directory))
        {
            if (!FileOpenRetry.DirectoryExists(directory))
                continue;
            if (FileOpenRetry.FileExists(Path.Combine(directory, ManifestFileName)))
                EnsureNotAnEarlierLink(directory, parent ??= ReadManifestWithSha256(previousDirectory).Manifest);
            foreach (string inner in FileOpenRetry.EnumerateDirectories(directory))
            {
                // Removing a link to a directory leaves the directory alone.
                if (!FileOpenRetry.GetFileAttributes(inner).HasFlag(FileAttributes.ReparsePoint))
                    remaining.Push(inner);
            }
        }
    }

    private static void EnsureNotAnEarlierLink(string backupDirectory, IndexBackupManifest parent)
    {
        IndexBackupManifest existing;
        string fingerprint;
        try
        {
            (existing, fingerprint) = ReadManifestWithSha256(backupDirectory);
        }
        catch (Exception unreadable) when (unreadable is InvalidDataException or JsonException)
        {
            LeanCorpusActivitySource.TraceSwallowed(unreadable, "existing backup manifest read");
            return;
        }

        if (existing.ChainDepth >= parent.ChainDepth
            || existing.ChainDepth == parent.ChainDepth - 1 && !string.Equals(fingerprint, parent.ParentManifestSha256, StringComparison.OrdinalIgnoreCase))
            return;
        throw new InvalidOperationException(
            $"Backup directory '{backupDirectory}' holds a backup that the new incremental backup may depend on. Use another directory, or delete that backup first if it is not needed.");
    }

    private static void ClearDirectory(string directoryPath)
    {
        foreach (var file in FileOpenRetry.EnumerateFiles(directoryPath))
            FileOpenRetry.Delete(file);
        foreach (var directory in FileOpenRetry.EnumerateDirectories(directoryPath))
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
    }

    private static void CopyFileAtomically(
        string sourcePath,
        string targetPath,
        long expectedLength,
        uint expectedCrc32,
        string validationError,
        bool syncDirectory,
        CancellationToken cancellationToken = default)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.BackupFileCopy);
        cancellationToken.ThrowIfCancellationRequested();
        FileOpenRetry.CreateDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);
        long length = 0;
        uint crc = Crc32.Begin();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            IndexAtomicFileWriter.Write(targetPath, durable: true, syncDirectory: syncDirectory, write: stream =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var source = FileOpenRetry.OpenReadDelete(sourcePath);
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Write(buffer, 0, read);
                    length += read;
                    crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                }

                cancellationToken.ThrowIfCancellationRequested();
                uint actualCrc32 = Crc32.Finish(crc);
                if (length != expectedLength || actualCrc32 != expectedCrc32)
                {
                    throw new InvalidDataException(
                        $"{validationError} Length {length}, expected {expectedLength}; " +
                        $"CRC-32 {actualCrc32:x8}, expected {expectedCrc32:x8}.");
                }
            });
        }
        finally
        {
            measurement?.SetTag(Diagnostics.FileSystemMeasurement.BytesTag, length);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WaitForRetry(CancellationToken cancellationToken, int milliseconds)
    {
        using var retry = FileSystemMeasurement.Start(FileSystemMeasurement.Retry);
        retry?.SetTag(FileSystemMeasurement.RetryDelayTag, milliseconds);
        cancellationToken.ThrowIfCancellationRequested();
        if (cancellationToken.WaitHandle.WaitOne(milliseconds))
            throw new OperationCanceledException(cancellationToken);
    }

    private static void DeleteLeftoverDirectory(string? directory, string purpose)
    {
        if (directory is null || !FileOpenRetry.DirectoryExists(directory))
            return;

        try
        {
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
        }
        catch (Exception ex)
        {
            LeanCorpusActivitySource.TraceSwallowed(ex, purpose);
        }
    }

    private static void ValidateManifestFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidDataException("Backup manifest contains an empty file name.");
        if (Path.IsPathRooted(fileName))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is rooted.");
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is not a simple file name.");
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(Path.DirectorySeparatorChar) ||
            fileName.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is unsafe.");
    }

    private static string[] CanonicaliseDirectoryPaths(
        IReadOnlyList<string> paths,
        string parameterName)
    {
        var canonicalPaths = new string[paths.Count];
        for (int i = 0; i < paths.Count; i++)
            canonicalPaths[i] = CanonicaliseDirectoryPath(paths[i], parameterName);

        return canonicalPaths;
    }

    private static string CanonicaliseDirectoryPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var canonicalPath = NormaliseDirectory(path);
        for (int attempt = 0; attempt < MaxCanonicalPathResolutionDepth; attempt++)
        {
            var reparsePointPath = FindReparsePoint(canonicalPath);
            if (reparsePointPath is null)
                return canonicalPath;

            string? targetPath;
            try
            {
                targetPath = FileOpenRetry.ResolveDirectoryLinkTarget(reparsePointPath);
            }
            catch (Exception ex) when (ex is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that cannot be resolved safely.",
                    parameterName,
                    ex);
            }

            if (targetPath is null)
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that does not resolve to a directory.",
                    parameterName);
            }

            var resolvedTargetPath = NormaliseDirectory(targetPath);
            var remainingPath = Path.GetRelativePath(reparsePointPath, canonicalPath);
            var nextPath = remainingPath == "."
                ? resolvedTargetPath
                : NormaliseDirectory(Path.Combine(resolvedTargetPath, remainingPath));
            if (SameDirectory(nextPath, canonicalPath))
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that cannot be resolved safely.",
                    parameterName);
            }

            canonicalPath = nextPath;
        }

        throw new ArgumentException(
            $"Directory path '{path}' contains too many nested reparse points to resolve safely.",
            parameterName);
    }

    private static string? FindReparsePoint(string path)
    {
        var current = path;
        while (true)
        {
            try
            {
                if ((FileOpenRetry.GetFileAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return current;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
                return null;

            parent = NormaliseDirectory(parent);
            if (SameDirectory(parent, current))
                return null;

            current = parent;
        }
    }

    private static void EnsureDirectoriesDoNotOverlap(
        string left,
        string right,
        string message,
        string parameterName)
    {
        if (DirectoriesOverlap(left, right))
            throw new ArgumentException(message, parameterName);
    }

    private static void EnsureDirectoriesDoNotOverlap(
        string directory,
        IReadOnlyList<string> otherDirectories,
        string message,
        string parameterName)
    {
        for (int i = 0; i < otherDirectories.Count; i++)
            EnsureDirectoriesDoNotOverlap(directory, otherDirectories[i], message, parameterName);
    }

    private static void EnsureDirectoriesDoNotOverlap(
        IReadOnlyList<string> directories,
        string parameterName)
    {
        for (int i = 0; i < directories.Count; i++)
        {
            for (int j = i + 1; j < directories.Count; j++)
            {
                if (DirectoriesOverlap(directories[i], directories[j]))
                {
                    throw new ArgumentException(
                        "Backup chain directories must not be the same as, inside, or contain one another.",
                        parameterName);
                }
            }
        }
    }

    private static bool DirectoriesOverlap(string left, string right)
        => IsSameOrDescendant(left, right) || IsSameOrDescendant(right, left);

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        if (SameDirectory(candidate, ancestor))
            return true;

        if (!candidate.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase))
            return false;

        return ancestor.Length > 0
            && (IsDirectorySeparator(ancestor[^1])
                || (candidate.Length > ancestor.Length && IsDirectorySeparator(candidate[ancestor.Length])));
    }

    private static bool IsDirectorySeparator(char value)
        => value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;

    private static bool SameDirectory(string left, string right)
        => string.Equals(NormaliseDirectory(left), NormaliseDirectory(right), StringComparison.OrdinalIgnoreCase);

    private static string NormaliseDirectory(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
