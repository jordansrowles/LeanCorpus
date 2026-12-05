namespace Rowles.LeanCorpus.Lab.Workload;

// Independent scalar reference: no engine scorers, vector intrinsics or graph code.
internal static class VectorOracle
{
    public const double TieTolerance = 1e-6;
    public static double Cosine(float[] left, float[] right)
    {
        if (left.Length != right.Length || left.Length == 0 || left.Any(x => !float.IsFinite(x)) || right.Any(x => !float.IsFinite(x)))
            throw new InvalidDataException("Oracle requires equally sized finite vectors.");
        double dot = 0, a = 0, b = 0;
        for (var i = 0; i < left.Length; i++) { dot += (double)left[i] * right[i]; a += (double)left[i] * left[i]; b += (double)right[i] * right[i]; }
        return a == 0 || b == 0 ? 0 : dot / Math.Sqrt(a * b);
    }

    public static OracleNeighbour[] Search(float[][] corpus, float[] query, int k) => corpus
        .Select((v, id) => new OracleNeighbour(id, Cosine(query, v))).OrderByDescending(p => p.Score).ThenBy(p => p.Id).Take(k).ToArray();

    public static double Recall(float[][] corpus, float[] query, OracleNeighbour[] truth, int[] actual)
    {
        if (actual.Distinct().Count() != actual.Length || actual.Any(id => id < 0 || id >= corpus.Length) || actual.Length > truth.Length)
            throw new InvalidDataException("Invalid vector result IDs.");
        var threshold = truth[^1].Score;
        var required = truth.Where(t => t.Score > threshold + TieTolerance).Select(t => t.Id).ToHashSet();
        var higher = actual.Count(required.Contains);
        var boundary = actual.Count(id => !required.Contains(id) && Cosine(query, corpus[id]) >= threshold - TieTolerance);
        return (higher + Math.Min(truth.Length - required.Count, boundary)) / (double)truth.Length;
    }
}
internal sealed record OracleNeighbour(int Id, double Score);
