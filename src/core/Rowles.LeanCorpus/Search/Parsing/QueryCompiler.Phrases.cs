namespace Rowles.LeanCorpus.Search.Parsing;

internal sealed partial class QueryCompiler
{
    internal Query BuildPhraseQuery(string field, string phraseText, int slop, int sourceOffset = 0) =>
        CompilePhraseExpansion(field, slop, CreatePhraseExpansion(field, phraseText, sourceOffset), sourceOffset);

    internal string AnalyseComplexPhraseTerm(string field, ReadOnlySpan<char> term, int sourceOffset)
    {
        var tokens = new QueryAnalysisTokenBuffer(this, sourceOffset);
        ResolveFieldContext(field).QueryAnalyser.Analyse(
            term, tokens);
        if (tokens.Count != 1 || tokens[0].PositionLength != 1) // NOSONAR: S2583, the analyser fills the buffer.
        {
            throw new QueryParseException(
                "Each term in a complex phrase alternative must analyse to exactly one linear token.",
                sourceOffset);
        }

        _ = CreatePhraseExpansionFromTokens(tokens, tokensAlreadyCounted: true, sourceOffset);
        return tokens[0].Text;
    }

    internal void ConsumeComplexPhraseClauses(int clauseCount, int alternativeClauseCount, int sourceOffset)
    {
        if (clauseCount < 0 || alternativeClauseCount < 0 || alternativeClauseCount > clauseCount)
            throw new ArgumentOutOfRangeException(nameof(clauseCount));

        _syntaxBudget.ConsumeQueryClauses(clauseCount, sourceOffset);
        if (alternativeClauseCount == 0)
            return;

        string? clauseLimit = GetQueryCompilationBudget().TryGenerateBooleanClauses(alternativeClauseCount);
        if (clauseLimit is not null)
            ThrowPhraseGraphLimitExceeded(clauseLimit, sourceOffset);
    }

    private PhraseQuerySyntaxExpansion CreatePhraseExpansion(string field, string phraseText, int sourceOffset)
    {
        var tokens = new QueryAnalysisTokenBuffer(this, sourceOffset);
        ResolveFieldContext(field).QueryAnalyser.Analyse(phraseText.AsSpan(), tokens);
        return CreatePhraseExpansionFromTokens(tokens, tokensAlreadyCounted: true, sourceOffset);
    }

    private PhraseQuerySyntaxExpansion CreatePhraseExpansionFromTokens(
        IReadOnlyList<Analysis.Token> tokens,
        bool tokensAlreadyCounted,
        int sourceOffset)
    {
        if (tokens.Count == 0)
            return new PhraseQuerySyntaxExpansion(null, null, 0, 0);

        if (!tokensAlreadyCounted)
        {
            foreach (var _ in tokens)
                ConsumeAnalysedPhraseToken(sourceOffset);
        }

        QueryCompilationBudget budget = GetQueryCompilationBudget();
        var graphPlan = BuildPhraseGraph(tokens, budget, sourceOffset);
        int pathCount = 0;
        int compiledTermCount = 0;
        EnumeratePhraseGraphPaths(graphPlan, path =>
        {
            string? pathLimit = budget.TryEmitPath(path.Count);
            if (pathLimit is not null)
                ThrowPhraseGraphLimitExceeded(pathLimit, sourceOffset);

            pathCount++;
            compiledTermCount += path.Count;

            int newBooleanClauses = pathCount == 2 ? 2 : pathCount > 2 ? 1 : 0;
            if (newBooleanClauses > 0)
            {
                string? clauseLimit = budget.TryGenerateBooleanClauses(newBooleanClauses);
                if (clauseLimit is not null)
                    ThrowPhraseGraphLimitExceeded(clauseLimit, sourceOffset);
            }
        }, countTraversalSteps: true, sourceOffset);

        if (pathCount == 0) // NOSONAR: S2583, the callback above counts the paths.
            throw new QueryParseException("Analysed phrase token graph has no complete path.", sourceOffset);

        return new PhraseQuerySyntaxExpansion(null, graphPlan, pathCount, compiledTermCount);
    }

    private PhraseGraphPlan BuildPhraseGraph(IReadOnlyList<Analysis.Token> tokens, QueryCompilationBudget budget, int sourceOffset)
    {
        var graph = new Analysis.TokenGraph();
        for (int index = 0; index < tokens.Count; index++)
        {
            Analysis.Token token = tokens[index];
            string? edgeLimit = budget.TryReadGraphEdge();
            if (edgeLimit is not null)
                ThrowPhraseGraphLimitExceeded(edgeLimit, sourceOffset);
            graph.Add(token);
        }
        graph.ValidateOrdered();

        int start = graph.Edges.Min(static edge => edge.StartPosition);
        int end = graph.Edges.Max(static edge => edge.EndPosition);
        var byStart = graph.Edges.GroupBy(static edge => edge.StartPosition)
            .ToDictionary(static group => group.Key, static group => group.ToArray());
        int[] startPositions = byStart.Keys.Order().ToArray();
        return new PhraseGraphPlan(start, end, startPositions, byStart);
    }

    private void EnumeratePhraseGraphPaths(
        PhraseGraphPlan graph,
        Action<IReadOnlyList<Analysis.TokenGraph.TokenEdge>> onCompletePath,
        bool countTraversalSteps,
        int sourceOffset = 0)
    {
        var path = new List<Analysis.TokenGraph.TokenEdge>();
        var traversal = new List<PhraseGraphTraversalFrame> { new(graph.StartPosition, pathLength: 0) };
        while (traversal.Count > 0)
        {
            int frameIndex = traversal.Count - 1;
            PhraseGraphTraversalFrame frame = traversal[frameIndex];
            if (path.Count > frame.PathLength)
                path.RemoveRange(frame.PathLength, path.Count - frame.PathLength);

            if (frame.Position == graph.EndPosition)
            {
                onCompletePath(path);
                traversal.RemoveAt(frameIndex);
                continue;
            }

            int nextPositionIndex = Array.BinarySearch(graph.StartPositions, frame.Position);
            if (nextPositionIndex < 0)
                nextPositionIndex = ~nextPositionIndex;
            if (nextPositionIndex == graph.StartPositions.Length)
            {
                traversal.RemoveAt(frameIndex);
                continue;
            }

            // Position increments can leave holes. Continue at the next emitted
            // coordinate, but do not skip a token position that is present.
            Analysis.TokenGraph.TokenEdge[] nextEdges = graph.EdgesByStart[graph.StartPositions[nextPositionIndex]];
            if (frame.NextEdgeIndex >= nextEdges.Length)
            {
                traversal.RemoveAt(frameIndex);
                continue;
            }

            if (countTraversalSteps)
            {
                string? traversalLimit = GetQueryCompilationBudget().TryTakeTraversalStep();
                if (traversalLimit is not null)
                    ThrowPhraseGraphLimitExceeded(traversalLimit, sourceOffset);
            }

            Analysis.TokenGraph.TokenEdge edge = nextEdges[frame.NextEdgeIndex];
            frame.NextEdgeIndex++;
            traversal[frameIndex] = frame;
            path.Add(edge);
            traversal.Add(new PhraseGraphTraversalFrame(edge.EndPosition, path.Count));
        }
    }

    internal void ConsumeAnalysedPhraseToken(int sourceOffset)
    {
        string? tokenLimit = GetQueryCompilationBudget().TryConsumePhraseTokens(1);
        if (tokenLimit is not null)
            ThrowPhraseGraphLimitExceeded(tokenLimit, sourceOffset);
    }

    private void ThrowPhraseGraphLimitExceeded(string message, int sourceOffset)
    {
        ThrowQueryParseLimitExceeded(message, sourceOffset);
    }

    private struct PhraseGraphTraversalFrame
    {
        public PhraseGraphTraversalFrame(int position, int pathLength)
        {
            Position = position;
            PathLength = pathLength;
        }

        public int Position { get; }
        public int NextEdgeIndex { get; set; }
        public int PathLength { get; }
    }
}
