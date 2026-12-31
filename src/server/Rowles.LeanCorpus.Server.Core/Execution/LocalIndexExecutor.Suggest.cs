using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Suggestions;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexExecutor
{
    #region Suggest

    /// <summary>The most analysed tokens one term-mode request corrects.</summary>
    private const int MaximumSuggestTokens = 16;

    /// <summary>Suggests corrections or completions from a field's indexed terms on the current snapshot.</summary>
    /// <remarks>
    /// Spelling corrections use a trigram index built from the field's terms on first use and cached with the searcher,
    /// so the first request after a refresh pays the build cost.
    /// </remarks>
    internal async ValueTask<SuggestResponse> SuggestAsync(LocalIndexHandle index, SuggestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > _options.MaximumAnalyseTextChars)
            throw InvalidSuggest($"The text must be non-empty and at most {_options.MaximumAnalyseTextChars} characters.");
        if (request.Size < 1 || request.Size > _options.MaximumSuggestions)
            throw InvalidSuggest($"The size must be between 1 and {_options.MaximumSuggestions}.");
        if (request.MaxEdits is < 1 or > 2)
            throw InvalidSuggest("The maximum edit distance must be 1 or 2.");
        if (!Enum.IsDefined(request.Mode))
            throw InvalidSuggest("The suggest mode is not supported.");

        using IDisposable operationLease = await index.EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        IndexRuntime runtime = index.Runtime;
        if (request.Field is null || !runtime.Schema.Fields.TryGetValue(request.Field, out CompiledFieldDefinition? field)
            || !field.Source.Indexed || field.Source.Type is not (IndexFieldType.Text or IndexFieldType.Keyword))
            throw InvalidSuggest("Suggestions need an indexed text or keyword field.");
        IAnalyser analyser = field.Analyser ?? field.Normaliser ?? new KeywordAnalyser();

        using SearcherLease lease = runtime.Searchers.AcquireLease();
        if (request.Mode == SuggestMode.Completion)
        {
            IReadOnlyList<(string Term, int DocFreq)> completions = AnalysingSuggester.Suggest(lease.Searcher, request.Text, request.Field, analyser, request.Size);
            return new SuggestResponse([new SuggestEntry(request.Text, completions.Select(option => new SuggestOption(option.Term, option.DocFreq, option.DocFreq)).ToArray())]);
        }

        TokenCollector tokens = TokenCollector.Analyse(analyser, request.Text, MaximumSuggestTokens);
        if (tokens.LimitExceeded)
            throw InvalidSuggest($"Term suggestions correct at most {MaximumSuggestTokens} tokens per request.");
        List<SuggestEntry> entries = [];
        foreach (string token in tokens.DistinctTerms())
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Suggestion> corrections = DidYouMeanSuggester.Suggest(lease.Searcher, request.Field, token, request.MaxEdits, request.Size);
            entries.Add(new SuggestEntry(token, corrections
                .Where(option => option.EditDistance > 0)
                .Select(option => new SuggestOption(option.Term, option.DocFrequency, option.Score, option.EditDistance))
                .ToArray()));
        }
        return new SuggestResponse(entries);
    }

    private static LocalExecutionException InvalidSuggest(string message) => new(new ApiFailure(ApiFailureCodes.InvalidSuggestRequest, message));

    #endregion
}
