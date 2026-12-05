using System.Text.Json;

namespace Rowles.LeanCorpus.Server.Security.Audit;

/// <summary>Filters for reading the audit log.</summary>
/// <param name="Subject">Only records for this subject.</param>
/// <param name="Operation">Only records for this operation kind.</param>
/// <param name="IndexName">Only records for this index.</param>
/// <param name="FailuresOnly">Only failed operations.</param>
public sealed record AuditQuery(string? Subject = null, string? Operation = null, string? IndexName = null, bool FailuresOnly = false);

/// <summary>Reads recent audit records, newest first.</summary>
public sealed class AuditLogReader(LeanCorpusSecurityOptions options)
{
    /// <summary>Returns up to <paramref name="limit"/> records matching <paramref name="query"/>, newest first.</summary>
    public IReadOnlyList<AuditRecord> ReadRecent(int limit, AuditQuery? query = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        string directory = JsonlAuditPublisher.AuditDirectory(options);
        if (!Directory.Exists(directory))
            return [];
        List<AuditRecord> results = new(Math.Min(limit, 1024));
        IEnumerable<string> files = new[] { Path.Combine(directory, JsonlAuditPublisher.ActiveFileName) }
            .Concat(JsonlAuditPublisher.RotatedFiles(directory));
        foreach (string file in files)
        {
            if (!File.Exists(file))
                continue;
            string[] lines;
            using (FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new(stream))
                lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                AuditRecord? record;
                try
                {
                    record = JsonSerializer.Deserialize(lines[i], AuditJsonContext.Default.AuditRecord);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (record is null || !Matches(record, query))
                    continue;
                results.Add(record);
                if (results.Count == limit)
                    return results;
            }
        }
        return results;
    }

    private static bool Matches(AuditRecord record, AuditQuery? query) =>
        query is null
        || ((query.Subject is null || string.Equals(record.Subject, query.Subject, StringComparison.OrdinalIgnoreCase))
            && (query.Operation is null || string.Equals(record.Operation, query.Operation, StringComparison.OrdinalIgnoreCase))
            && (query.IndexName is null || string.Equals(record.IndexName, query.IndexName, StringComparison.Ordinal))
            && (!query.FailuresOnly || !record.Succeeded));
}
