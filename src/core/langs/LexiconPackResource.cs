using System.Reflection;

namespace Rowles.LeanCorpus.Languages;

/// <summary>Opens a language pack's embedded lexicon data.</summary>
internal static class LexiconPackResource
{
    /// <summary>
    /// Opens an embedded resource. The stream reads the loaded assembly image in place, so the
    /// analysis code can use the data without copying it.
    /// </summary>
    internal static Stream Open(Assembly assembly, string resource)
    {
        string name = $"{assembly.GetName().Name}.{resource}";
        return assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(
                $"This build of {assembly.GetName().Name} has no '{resource}' lexicon data. " +
                "Build the pack data with './devops lexicon build', then rebuild the pack.");
    }
}
