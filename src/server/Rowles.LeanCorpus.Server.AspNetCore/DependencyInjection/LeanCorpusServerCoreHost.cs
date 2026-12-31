using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;

/// <summary>
/// Opens the server core when the host starts and closes it when the host stops, so storage is opened asynchronously
/// and every index is closed before the service provider disposes the shared index factory.
/// </summary>
internal sealed class LeanCorpusServerCoreHost(
    IOptions<ServerCoreOptions> options,
    IOptions<LeanCorpusIndexOptions> engineSettings,
    ServerPortSet ports,
    ILeanCorpusIndexFactory indexes,
    ILogger<LeanCorpusServerCoreHost> logger) : IHostedService, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private LocalServerCore? _core;

    /// <summary>Gets the opened core.</summary>
    /// <exception cref="InvalidOperationException">The host has not started.</exception>
    internal LocalServerCore Core => Volatile.Read(ref _core)
        ?? throw new InvalidOperationException("The LeanCorpus server core opens when the host starts. Start the host before resolving server services.");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ServerCoreOptions configured = options.Value;
        // Engine settings come from LeanCorpus:Defaults when LeanCorpus.Options is registered; code-set profiles win.
        configured.EngineProfile ??= engineSettings.Value.CreateProfile(LeanCorpusConfigurationProfile.CaptureProcessDefaults());
        LocalServerCore core = await LocalServerCore.OpenAsync(configured, ports, indexes, cancellationToken).ConfigureAwait(false);
        core.Faulted += fault =>
        {
            if (fault.OperationId is null)
                logger.LogError(fault.Exception, "{Operation} request {RequestId} failed.", fault.Operation, fault.RequestId);
            else
                logger.LogError(fault.Exception, "Operation {OperationId}, started by request {RequestId}, failed.", fault.OperationId, fault.RequestId);
        };
        lock (_gate)
            _core = core;
        if (core.TelemetryStateWarning is { } warning)
            logger.LogWarning("{Warning}", warning);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Close();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    private void Close()
    {
        LocalServerCore? core;
        lock (_gate)
            core = _core;
        // Disposal is idempotent and drains admitted requests before closing the indexes.
        core?.Dispose();
    }
}
