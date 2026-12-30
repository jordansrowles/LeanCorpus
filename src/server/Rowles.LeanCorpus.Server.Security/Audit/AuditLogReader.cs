namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Reads recent audit records, newest first.</summary>
public sealed class AuditLogReader(LeanCorpusSecurityOptions options)
{
    /// <summary>
    /// Returns up to <paramref name="limit"/> records matching <paramref name="query"/>, newest first. Files are read
    /// from their end in small pieces, so only the returned records are held in memory.
    /// </summary>
    public IReadOnlyList<AuditRecord> ReadRecent(int limit, AuditQuery? query = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        string directory = JsonlAuditPublisher.AuditDirectory(options);
        if (!Directory.Exists(directory))
            return [];
        List<AuditRecord> results = new(Math.Min(limit, 1024));
        using IEnumerator<AuditRecord> signedIn = Read(AuditFileSet.SignedIn, directory, query, cancellationToken).GetEnumerator();
        using IEnumerator<AuditRecord> unauthenticated = Read(AuditFileSet.Unauthenticated, directory, query, cancellationToken).GetEnumerator();
        bool hasSignedIn = signedIn.MoveNext(), hasUnauthenticated = unauthenticated.MoveNext();
        while (results.Count < limit && (hasSignedIn || hasUnauthenticated))
        {
            if (hasSignedIn && (!hasUnauthenticated || signedIn.Current.TimeUtc >= unauthenticated.Current.TimeUtc))
            {
                results.Add(signedIn.Current);
                hasSignedIn = signedIn.MoveNext();
            }
            else
            {
                results.Add(unauthenticated.Current);
                hasUnauthenticated = unauthenticated.MoveNext();
            }
        }
        return results;
    }

    private static IEnumerable<AuditRecord> Read(AuditFileSet files, string directory, AuditQuery? query, CancellationToken cancellationToken)
    {
        FileStream? active = OpenActive(files, directory, out string[] rotated);
        foreach (FileStream? file in rotated.Select(AuditLineReader.TryOpen).Prepend(active))
        {
            if (file is null)
                continue;
            using (file)
            {
                foreach (AuditRecord record in AuditLineReader.ReadBackwards(file))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Matches(record, query))
                        yield return record;
                }
            }
        }
    }

    /// <summary>
    /// Opens the active file together with the matching list of older ones. When the writer rotates in between, that
    /// file would be read twice or not at all, so the pair is taken again.
    /// </summary>
    private static FileStream? OpenActive(AuditFileSet files, string directory, out string[] rotated)
    {
        rotated = files.RotatedFiles(directory);
        for (int attempt = 0; ; attempt++)
        {
            FileStream? active = AuditLineReader.TryOpen(files.ActivePath(directory));
            string[] current = files.RotatedFiles(directory);
            if (attempt == 5 || current.SequenceEqual(rotated, StringComparer.Ordinal))
                return active;
            active?.Dispose();
            rotated = current;
        }
    }

    private static bool Matches(AuditRecord record, AuditQuery? query) =>
        query is null
        || ((query.Subject is null || string.Equals(record.Subject, query.Subject, StringComparison.OrdinalIgnoreCase))
            && (query.Operation is null || string.Equals(record.Operation, query.Operation, StringComparison.OrdinalIgnoreCase))
            && (query.IndexName is null || string.Equals(record.IndexName, query.IndexName, StringComparison.Ordinal))
            && (!query.FailuresOnly || !record.Succeeded));
}
