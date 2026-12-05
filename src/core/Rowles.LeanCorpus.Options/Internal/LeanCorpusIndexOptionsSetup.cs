using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Rowles.LeanCorpus.Configuration.Internal;

/// <summary>Binds and validates <see cref="LeanCorpusIndexOptions"/> for any requested index name.</summary>
internal sealed class LeanCorpusIndexOptionsSetup(IConfiguration configuration)
    : IConfigureNamedOptions<LeanCorpusIndexOptions>, IValidateOptions<LeanCorpusIndexOptions>
{
    internal const string DefaultsSection = "Defaults";
    internal const string IndicesSection = "Indices";

    internal IReadOnlyList<string> IndexNames => [.. configuration.GetSection(IndicesSection).GetChildren().Select(static section => section.Key)];

    public void Configure(LeanCorpusIndexOptions options) => Configure(Options.DefaultName, options);

    public void Configure(string? name, LeanCorpusIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Bind(configuration.GetSection(DefaultsSection), options);
        if (!string.IsNullOrEmpty(name) && IsDeclared(name))
            Bind(configuration.GetSection(IndicesSection).GetSection(name), options);
    }

    public ValidateOptionsResult Validate(string? name, LeanCorpusIndexOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> failures = [];
        if (configuration.GetSection(DefaultsSection)[nameof(LeanCorpusIndexOptions.Path)] is not null)
            failures.Add($"{PathOf(DefaultsSection)}:Path is not allowed: each index needs its own directory.");

        string section = string.IsNullOrEmpty(name) ? PathOf(DefaultsSection) : PathOf($"{IndicesSection}:{name}");
        if (!string.IsNullOrEmpty(name) && !IsDeclared(name))
            failures.Add($"{section} is not declared. Index names are case-sensitive.");

        try
        {
            options.CreateProfile();
        }
        catch (ArgumentException exception)
        {
            failures.Add($"{section}: {exception.Message}");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    internal bool IsDeclared(string name)
    {
        foreach (IConfigurationSection index in configuration.GetSection(IndicesSection).GetChildren())
        {
            if (string.Equals(index.Key, name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private string PathOf(string relative)
        => configuration is IConfigurationSection { Path.Length: > 0 } section ? $"{section.Path}:{relative}" : relative;

    private static void Bind(IConfiguration section, LeanCorpusIndexOptions options)
        => section.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
}
