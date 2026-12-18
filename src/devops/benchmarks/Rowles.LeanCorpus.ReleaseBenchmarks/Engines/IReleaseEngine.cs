using Rowles.LeanCorpus.ReleaseBenchmarks.Corpus;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Engines;

/// <summary>
/// The operations every release must express through its public API with default settings. Scenarios are
/// written once against this interface, so versions cannot drift into measuring different work.
/// </summary>
public interface IReleaseEngine
{
    string InformationalVersion { get; }

    bool SupportsForceMerge { get; }

    IReleaseWriter OpenWriter(string path);

    IReleaseReader OpenReader(string path);

    int CountSegments(string path);

    /// <summary>Runs the engine's default analyser and returns the token count.</summary>
    long Analyse(string text);

    /// <summary>Returns the default analyser's token text, for output identity only.</summary>
    IReadOnlyList<string> Tokens(string text);
}

public interface IReleaseWriter : IDisposable
{
    void Add(ReleaseRecord record);

    void Update(ReleaseRecord record);

    void Delete(string id);

    void ForceMerge();

    void Commit();
}

/// <summary>Each search builds its query, collects the top 10 and returns the number of hits collected.</summary>
public interface IReleaseReader : IDisposable
{
    int Term(string term);
    int And(TermPair pair);
    int Or(TermPair pair);
    int Phrase(IReadOnlyList<string> words);
    int Prefix(string prefix);
    int Wildcard(string pattern);
    int Fuzzy(string term);
    int Range(TimestampWindow window);
    int TermInRange(string term, TimestampWindow window);
    int TermSortedByTimestamp(string term);

    /// <summary>Searches, loads the stored body of each hit and builds its best fragment.</summary>
    int Highlight(TermPair pair);

    /// <summary>Finds one document by ID and returns its stored title.</summary>
    string? Lookup(string id);

    /// <summary>Finds one document by ID and checks every stored field. Used for verification only.</summary>
    bool HasStoredFields(ReleaseRecord record);

    /// <summary>Stored IDs of the hits collected by the last search on this reader.</summary>
    IReadOnlyList<string> LastHitIds();
}
