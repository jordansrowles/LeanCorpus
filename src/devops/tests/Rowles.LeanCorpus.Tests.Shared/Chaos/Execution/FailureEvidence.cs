namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;

/// <summary>Captures deferred evidence only when an operation fails.</summary>
internal sealed class FailureEvidence(Action<string, string> attach)
{
    private readonly List<(string Name, Func<string?> Capture)> _sources = [];

    internal void Add(string name, Func<string?> capture) => _sources.Add((name, capture));

    internal void Run(Action body)
    {
        try { body(); }
        catch { Attach(); throw; }
    }

    private void Attach()
    {
        foreach (var (name, capture) in _sources)
        {
            string? content;
            try { content = capture(); }
            catch (Exception error) { content = $"unavailable: {error.GetType().Name}: {error.Message}"; }
            if (!string.IsNullOrEmpty(content))
                attach(name, content);
        }
    }
}
