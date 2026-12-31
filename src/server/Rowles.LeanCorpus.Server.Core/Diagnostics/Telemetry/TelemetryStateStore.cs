using System.Text.Json;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>The persisted telemetry switch, kept apart from the index registry so the registry format does not change.</summary>
/// <param name="FormatVersion">The file format version.</param>
/// <param name="Enabled">Whether collection was on.</param>
internal sealed record TelemetryStateFile(int FormatVersion, bool Enabled);

/// <summary>Reads and atomically writes <c>telemetry.json</c> in the data root.</summary>
internal sealed class TelemetryStateStore
{
    internal const int CurrentFormatVersion = 1;
    internal const string FileName = "telemetry.json";
    private readonly string _path;

    internal TelemetryStateStore(string dataRoot) => _path = System.IO.Path.Combine(dataRoot, FileName);

    internal string Path => _path;

    /// <summary>
    /// Whether collection was on when the server last recorded it; off when never recorded. The file is a preference,
    /// so one that cannot be read or understood leaves collection off and returns a warning instead of stopping the
    /// server; the next switch rewrites it.
    /// </summary>
    internal async ValueTask<(bool Enabled, string? Warning)> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return (false, null);
        TelemetryStateFile? state;
        try
        {
            await using FileStream stream = File.OpenRead(_path);
            state = await JsonSerializer.DeserializeAsync(stream, RegistryJsonSerialiserContext.Default.TelemetryStateFile, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (false, $"The telemetry state file '{FileName}' contains invalid JSON, so telemetry started off. Switching telemetry on or off rewrites it.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (false, $"The telemetry state file '{FileName}' could not be read ({exception.GetType().Name}), so telemetry started off. Switching telemetry on or off rewrites it.");
        }
        if (state is null || state.FormatVersion != CurrentFormatVersion)
            return (false, $"The telemetry state file '{FileName}' has an unsupported format version, so telemetry started off. Switching telemetry on or off rewrites it.");
        return (state.Enabled, null);
    }

    /// <summary>Records whether collection is on, replacing the file atomically.</summary>
    internal async ValueTask SaveAsync(bool enabled, CancellationToken cancellationToken)
    {
        string temporaryPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_path)!, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, new TelemetryStateFile(CurrentFormatVersion, enabled), RegistryJsonSerialiserContext.Default.TelemetryStateFile, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            Storage.StateFile.Replace(temporaryPath, _path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }
}
