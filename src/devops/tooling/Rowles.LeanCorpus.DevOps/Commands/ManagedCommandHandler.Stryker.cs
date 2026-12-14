using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int Stryker(StrykerCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } stale) return stale;
            var service = new StrykerService(new ProcessRunner(), output);
            var result = service.ExecuteAsync(checkout.RepositoryRoot, options, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(result, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return _renderer.Render(new(OutcomeKind.Cancelled, "Stryker cancelled."), output, error); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or InvalidDataException)
        { return _renderer.Render(new(OutcomeKind.ValidationFailure, ex.Message), output, error); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return _renderer.Render(new(OutcomeKind.InfrastructureFailure, ex.Message), output, error); }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
