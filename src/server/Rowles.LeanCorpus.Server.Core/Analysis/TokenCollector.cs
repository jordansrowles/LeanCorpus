using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Server.Core.Analysis;

/// <summary>Collects an analyser's tokens, stopping with a typed failure once a token limit is passed.</summary>
internal sealed class TokenCollector : ISpanTokenSink
{
    private readonly List<AnalysedToken> _tokens = [];
    private readonly int _maximumTokens;
    private int _position = -1;

    private TokenCollector(int maximumTokens) => _maximumTokens = maximumTokens;

    /// <summary>Gets the tokens collected so far, in stream order.</summary>
    internal IReadOnlyList<AnalysedToken> Tokens => _tokens;

    /// <summary>Gets whether the analyser produced more tokens than the limit.</summary>
    internal bool LimitExceeded { get; private set; }

    /// <summary>Analyses <paramref name="text"/> and returns at most <paramref name="maximumTokens"/> tokens.</summary>
    internal static TokenCollector Analyse(IAnalyser analyser, string text, int maximumTokens)
    {
        ArgumentNullException.ThrowIfNull(analyser);
        TokenCollector collector = new(maximumTokens);
        analyser.Analyse((text ?? string.Empty).AsSpan(), collector);
        return collector;
    }

    /// <summary>Returns the distinct terms in stream order.</summary>
    internal string[] DistinctTerms()
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> terms = new(_tokens.Count);
        foreach (AnalysedToken token in _tokens)
        {
            if (seen.Add(token.Term))
                terms.Add(token.Term);
        }
        return terms.ToArray();
    }

    /// <inheritdoc />
    public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type = Token.DefaultType, int positionIncrement = 1, byte[]? payload = null) =>
        Add(text, startOffset, endOffset, type, positionIncrement, 1, payload);

    /// <inheritdoc />
    public void Add(ReadOnlySpan<char> text, int startOffset, int endOffset, string type, int positionIncrement, int positionLength, byte[]? payload)
    {
        _position += positionIncrement;
        if (_tokens.Count >= _maximumTokens)
        {
            LimitExceeded = true;
            return;
        }
        _tokens.Add(new AnalysedToken(text.ToString(), Math.Max(_position, 0), startOffset, endOffset, type, positionLength));
    }
}
