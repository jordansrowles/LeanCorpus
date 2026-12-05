using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Labs;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int Lab(LabCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancelHandler = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } stale) return stale;
            var service = new LabCommandService(new ArtifactPaths(checkout.RepositoryRoot), new ProcessRunner(), output);
            var result = service.ExecuteAsync(checkout, options.Action, options.Playlist, options.DryRun, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(result.CommandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return _renderer.Render(new(OutcomeKind.Cancelled, "Lab cancelled."), output, error); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException)
        { return _renderer.Render(new(OutcomeKind.ValidationFailure, ex.Message), output, error); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return _renderer.Render(new(OutcomeKind.InfrastructureFailure, ex.Message), output, error); }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }
}
