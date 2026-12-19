namespace Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

internal static class EngineFactory
{
    public static IReleaseEngine Create(string name) => name switch
    {
        "leancorpus" => new LeanCorpusEngine(),
        "lucenenet" => new LuceneNetEngine(),
        _ => throw new InvalidDataException($"Unknown release benchmark engine '{name}'.")
    };
}
