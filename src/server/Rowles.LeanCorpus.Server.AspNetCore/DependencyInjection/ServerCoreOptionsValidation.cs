using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Server.Core.Configuration;

namespace Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;

/// <summary>Applies <see cref="ServerCoreOptions.Validate"/> to the configured options.</summary>
internal sealed class ServerCoreOptionsValidation : IValidateOptions<ServerCoreOptions>
{
    public ValidateOptionsResult Validate(string? name, ServerCoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            options.Validate();
            return ValidateOptionsResult.Success;
        }
        catch (ArgumentException exception)
        {
            return ValidateOptionsResult.Fail($"LeanCorpus server options are not valid: {exception.Message}");
        }
    }
}
