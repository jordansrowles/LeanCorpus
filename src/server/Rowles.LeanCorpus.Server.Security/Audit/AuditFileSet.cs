using System.Globalization;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>
/// One set of audit files: the file being written, and the older ones that were rotated out. Callers who are not
/// signed in have a set of their own, so that they cannot push the records of signed-in users out of the log.
/// </summary>
/// <param name="Name">Start of every file name in the set.</param>
internal sealed record AuditFileSet(string Name)
{
    private const string StampFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    /// <summary>Records of signed-in users, API keys and the server itself.</summary>
    internal static readonly AuditFileSet SignedIn = new("audit");

    /// <summary>Records of callers who are not signed in, such as failed sign-ins and refused keys.</summary>
    internal static readonly AuditFileSet Unauthenticated = new("unauthenticated");

    internal static readonly AuditFileSet[] All = [SignedIn, Unauthenticated];

    internal string ActivePath(string directory) => Path.Combine(directory, Name + ".jsonl");

    internal string RotatedPath(string directory, DateTimeOffset time) =>
        Path.Combine(directory, $"{Name}-{time.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture)}.jsonl");

    /// <summary>The rotated files, newest first.</summary>
    internal string[] RotatedFiles(string directory) =>
        [.. Directory.EnumerateFiles(directory, Name + "-*.jsonl").OrderByDescending(static path => path, StringComparer.Ordinal)];

    /// <summary>When a rotated file was closed. Every record in it is at least that old.</summary>
    internal DateTimeOffset? RotatedAt(string path) =>
        DateTimeOffset.TryParseExact(Path.GetFileNameWithoutExtension(path).AsSpan(Name.Length + 1), StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out DateTimeOffset time) ? time : null;
}
