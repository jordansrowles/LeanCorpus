namespace Rowles.LeanCorpus.Server.Security.Hosting;

/// <summary>Where the host serves the first-run setup page.</summary>
/// <param name="SetupPath">Absolute path of the setup page, for example <c>/studio/setup</c>.</param>
public sealed record SecurityBootstrapOptions(string SetupPath);
