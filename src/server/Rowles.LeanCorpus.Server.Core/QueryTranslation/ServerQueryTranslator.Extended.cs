using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using System.Globalization;
using System.Net;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Analysis;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.QueryTranslation;

internal static partial class ServerQueryTranslator
{
    private sealed partial class QueryCompilationContext
    {
        // Analysed terms are computed once during validation, counted against the clause budget, and reused by compilation.
        private readonly Dictionary<object, Dictionary<string, string[]>> _analysedTerms = new(ReferenceEqualityComparer.Instance);

        /// <summary>Validates the structured query types; returns <see langword="false"/> for an unrecognised type.</summary>
        private bool ValidateExtended(QueryDefinition definition, int depth)
        {
            switch (definition)
            {
                case MatchAllQueryDefinition:
                case MatchNoneQueryDefinition:
                    return true;

                case MatchQueryDefinition match:
                    ValidateMatchField(match.Field);
                    ValidateFuzziness(match.Fuzziness);
                    if (match.MinimumShouldMatch is int minimum && (minimum < 0 || match.Operator != MatchOperator.Or))
                        throw new QueryTranslationException(InvalidQuery, "MinimumShouldMatch must be non-negative and applies to the Or operator only.");
                    _budget.CountGeneratedClauses(AnalyseFor(match, match.Field, match.Text).Length);
                    return true;

                case MultiMatchQueryDefinition multiMatch:
                    ValidateMultiMatch(multiMatch);
                    return true;

                case RangeQueryDefinition range:
                    ValidateRange(range);
                    return true;

                case TermsQueryDefinition terms:
                    ValidateTerms(terms);
                    return true;

                case ExistsQueryDefinition exists:
                    ValidateExistsField(exists.Field);
                    return true;

                case FuzzyQueryDefinition fuzzy:
                    ValidateField(fuzzy.Field);
                    if (fuzzy.MaxEdits is int maxEdits)
                        ValidateFuzziness(maxEdits);
                    if (string.IsNullOrEmpty(fuzzy.Value))
                        throw new QueryTranslationException(InvalidQuery, "Fuzzy queries require a non-empty value.");
                    return true;

                case DisMaxQueryDefinition disMax:
                    if (disMax.Queries is null || disMax.Queries.Count == 0)
                        throw new QueryTranslationException(InvalidQuery, "DisMax queries require at least one query.");
                    if (disMax.Queries.Count > clauseLimit)
                        throw new QueryTranslationException(QueryTooComplex, "The query exceeds the configured Boolean clause limit.");
                    ValidateTieBreaker(disMax.TieBreaker);
                    ValidateChildren(disMax.Queries, depth);
                    return true;

                case ConstantScoreQueryDefinition constant:
                    if (!float.IsFinite(constant.Score) || constant.Score < 0f)
                        throw new QueryTranslationException(InvalidQuery, "Constant scores must be finite and non-negative.");
                    Validate(constant.Filter, depth + 1);
                    return true;

                case FunctionScoreQueryDefinition function:
                    ResolveNumericSource(function.Field);
                    Validate(function.Query, depth + 1);
                    return true;

                case MoreLikeThisQueryDefinition moreLikeThis:
                    RequireTopLevel("MoreLikeThis", depth);
                    ValidateMoreLikeThis(moreLikeThis);
                    return true;

                case HybridQueryDefinition hybrid:
                    RequireTopLevel("Hybrid", depth);
                    if (hybrid.Queries is null || hybrid.Queries.Count < 2 || hybrid.Queries.Count > options.MaximumHybridQueries)
                        throw new QueryTranslationException(InvalidQuery, $"Hybrid queries fuse between 2 and {options.MaximumHybridQueries} queries.");
                    if (hybrid.RankConstant < 1)
                        throw new QueryTranslationException(InvalidQuery, "The hybrid rank constant must be at least 1.");
                    ValidateChildren(hybrid.Queries, depth);
                    return true;

                case IntervalsQueryDefinition intervals:
                    ValidateTextField(intervals.Field);
                    ValidateRule(intervals.Field, intervals.Rule, depth + 1);
                    return true;

                default:
                    return ValidateSpatial(definition);
            }
        }

        /// <summary>Compiles the structured query types; returns <see langword="null"/> for an unrecognised type.</summary>
        private Query? CompileExtended(QueryDefinition definition) => definition switch
        {
            MatchAllQueryDefinition => new MatchAllDocsQuery(),
            MatchNoneQueryDefinition => new MatchNoDocsQuery("The query matches no documents."),
            MatchQueryDefinition match => CompileMatch(match, match.Field, match.Operator, match.MinimumShouldMatch, match.Fuzziness),
            MultiMatchQueryDefinition multiMatch => CompileMultiMatch(multiMatch),
            RangeQueryDefinition range => CompileRange(range),
            TermsQueryDefinition terms => CompileTerms(terms),
            ExistsQueryDefinition exists => new FieldExistsQuery(exists.Field),
            FuzzyQueryDefinition fuzzy => CompileFuzzy(fuzzy),
            DisMaxQueryDefinition disMax => CompileDisMax(disMax),
            ConstantScoreQueryDefinition constant => new ConstantScoreQuery(Compile(constant.Filter), constant.Score),
            FunctionScoreQueryDefinition function => new FunctionScoreQuery(Compile(function.Query), ResolveNumericSource(function.Field), ToScoreMode(function.Mode)),
            MoreLikeThisQueryDefinition moreLikeThis => CompileMoreLikeThis(moreLikeThis),
            HybridQueryDefinition hybrid => CompileHybrid(hybrid),
            IntervalsQueryDefinition intervals => new IntervalsQuery(CompileRule(intervals.Field, intervals.Rule)),
            _ => CompileSpatial(definition)
        };

        #region Match and multi-match

        private void ValidateMatchField(string field)
        {
            IndexFieldType type = ResolveIndexedType(field);
            if (type is not (IndexFieldType.Text or IndexFieldType.Keyword or IndexFieldType.Boolean))
                throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' cannot be matched; use a range or terms query for {type} fields.");
        }

        private void ValidateMultiMatch(MultiMatchQueryDefinition definition)
        {
            if (definition.Fields is null || definition.Fields.Count == 0)
                throw new QueryTranslationException(InvalidQuery, "Multi-field match queries require at least one field.");
            if (definition.Fields.Count > options.MaximumMultiMatchFields)
                throw new QueryTranslationException(QueryTooComplex, $"Multi-field match queries accept at most {options.MaximumMultiMatchFields} fields.");
            if (definition.Fields.Distinct(StringComparer.Ordinal).Count() != definition.Fields.Count)
                throw new QueryTranslationException(InvalidQuery, "Multi-field match fields must be distinct.");
            ValidateTieBreaker(definition.TieBreaker);
            foreach (string field in definition.Fields)
                ValidateTextField(field);

            if (definition.Type == MultiMatchType.CombinedFields)
            {
                string? analyser = GetField(definition.Fields[0], schema).Source.Analyser;
                if (definition.Fields.Any(field => !string.Equals(GetField(field, schema).Source.Analyser, analyser, StringComparison.Ordinal)))
                    throw new QueryTranslationException(InvalidQuery, "Combined-field matching requires fields that share one analyser.");
                _budget.CountGeneratedClauses(AnalyseFor(definition, definition.Fields[0], definition.Text).Length * definition.Fields.Count);
                return;
            }

            foreach (string field in definition.Fields)
                _budget.CountGeneratedClauses(AnalyseFor(definition, field, definition.Text).Length);
        }

        private FuzzyQuery CompileFuzzy(FuzzyQueryDefinition fuzzy)
        {
            string term = NormaliseTerm(fuzzy.Field, fuzzy.Value);
            int maxEdits = fuzzy.MaxEdits ?? Math.Min(FuzzyQuery.DefaultMaxEdits(term), options.MaximumFuzzyEdits);
            return new FuzzyQuery(fuzzy.Field, term, maxEdits, options.MaximumFuzzyExpansions);
        }

        private Query CompileMatch(object owner, string field, MatchOperator matchOperator, int? minimumShouldMatch, int fuzziness)
        {
            string text = owner switch
            {
                MatchQueryDefinition match => match.Text,
                MultiMatchQueryDefinition multiMatch => multiMatch.Text,
                _ => throw new InvalidOperationException("Unexpected match owner.")
            };
            string[] terms = AnalyseFor(owner, field, text);
            if (terms.Length == 0)
                return new MatchNoDocsQuery("The text produced no terms.");

            Query TermFor(string term) => fuzziness > 0
                ? new FuzzyQuery(field, term, fuzziness, options.MaximumFuzzyExpansions)
                : new TermQuery(field, term);

            if (terms.Length == 1)
            {
                return matchOperator == MatchOperator.Or && minimumShouldMatch > 1
                    ? new MatchNoDocsQuery("The text has fewer terms than must match.")
                    : TermFor(terms[0]);
            }
            BooleanQuery.Builder builder = new();
            Occur occur = matchOperator == MatchOperator.And ? Occur.Must : Occur.Should;
            foreach (string term in terms)
                builder.Add(TermFor(term), occur);
            if (matchOperator == MatchOperator.Or && minimumShouldMatch is int minimum)
                builder.SetMinimumNumberShouldMatch(minimum);
            return builder.Build();
        }

        private Query CompileMultiMatch(MultiMatchQueryDefinition definition)
        {
            if (definition.Type == MultiMatchType.CombinedFields)
            {
                string[] terms = AnalyseFor(definition, definition.Fields[0], definition.Text);
                if (terms.Length == 0)
                    return new MatchNoDocsQuery("The text produced no terms.");
                int minimum = definition.Operator == MatchOperator.And ? terms.Length : 1;
                return new CombinedFieldsQuery(definition.Fields, terms, minimum);
            }

            if (definition.Fields.Count == 1)
                return CompileMatch(definition, definition.Fields[0], definition.Operator, null, 0);
            DisjunctionMaxQuery.Builder builder = new DisjunctionMaxQuery.Builder().WithTieBreakerMultiplier(definition.TieBreaker);
            foreach (string field in definition.Fields)
                builder.Add(CompileMatch(definition, field, definition.Operator, null, 0));
            return builder.Build();
        }

        /// <summary>Analyses <paramref name="text"/> for <paramref name="field"/> once per query node and field.</summary>
        private string[] AnalyseFor(object owner, string field, string text)
        {
            if (!_analysedTerms.TryGetValue(owner, out Dictionary<string, string[]>? byField))
                _analysedTerms[owner] = byField = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (byField.TryGetValue(field, out string[]? cached))
                return cached;

            string[] terms = AnalyseTokens(field, text).DistinctTerms();
            byField[field] = terms;
            return terms;
        }

        private TokenCollector AnalyseTokens(string field, string text)
        {
            if (text is null)
                throw new QueryTranslationException(InvalidQuery, "Match text is required.");
            if (text.Length > options.MaximumQueryInputChars)
                throw new QueryTranslationException(QueryTooComplex, "The match text exceeds the configured input limit.");

            IAnalyser analyser;
            if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
                analyser = new KeywordAnalyser();
            else
            {
                CompiledFieldDefinition definition = GetField(field, schema);
                analyser = definition.Source.Type == IndexFieldType.Text
                    ? definition.Analyser ?? new StandardAnalyser()
                    : definition.Normaliser ?? new KeywordAnalyser();
            }

            TokenCollector tokens = TokenCollector.Analyse(analyser, text, options.MaximumQueryTokens);
            if (tokens.LimitExceeded)
                throw new QueryTranslationException(QueryTooComplex, "The match text produced more tokens than the configured limit.");
            return tokens;
        }

        #endregion

        #region Range and terms

        private void ValidateRange(RangeQueryDefinition definition)
        {
            if (definition.From is null && definition.To is null)
                throw new QueryTranslationException(InvalidQuery, "Range queries require at least one bound.");
            // Compiling parses and orders the bounds; it builds no index structure.
            _ = CompileRange(definition);
        }

        private Query CompileRange(RangeQueryDefinition definition)
        {
            IndexFieldType type = ResolveIndexedType(definition.Field);
            switch (type)
            {
                case IndexFieldType.Int64:
                case IndexFieldType.DateTime:
                {
                    long from = definition.From is null ? long.MinValue : ParseInt64Bound(definition.Field, definition.From);
                    long to = definition.To is null ? long.MaxValue : ParseInt64Bound(definition.Field, definition.To);
                    if (from > to)
                        throw new QueryTranslationException(ApiFailureCodes.InvalidRange, "The lower bound is greater than the upper bound.");
                    return new Int64RangeQuery(definition.Field, from, to, definition.IncludeFrom || definition.From is null, definition.IncludeTo || definition.To is null);
                }

                case IndexFieldType.Double:
                {
                    double from = definition.From is null ? double.MinValue : ParseDoubleBound(definition.Field, definition.From);
                    double to = definition.To is null ? double.MaxValue : ParseDoubleBound(definition.Field, definition.To);
                    if (from > to)
                        throw new QueryTranslationException(ApiFailureCodes.InvalidRange, "The lower bound is greater than the upper bound.");
                    return new RangeQuery(definition.Field, from, to, definition.IncludeFrom || definition.From is null, definition.IncludeTo || definition.To is null);
                }

                case IndexFieldType.Keyword:
                {
                    string? from = definition.From is null ? null : NormaliseTerm(definition.Field, definition.From);
                    string? to = definition.To is null ? null : NormaliseTerm(definition.Field, definition.To);
                    if (from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
                        throw new QueryTranslationException(ApiFailureCodes.InvalidRange, "The lower bound is greater than the upper bound.");
                    return new TermRangeQuery(definition.Field, from, to, definition.IncludeFrom, definition.IncludeTo);
                }

                case IndexFieldType.Ip:
                {
                    IPAddress? from = definition.From is null ? null : ParseIp(definition.Field, definition.From);
                    IPAddress? to = definition.To is null ? null : ParseIp(definition.Field, definition.To);
                    IPAddress lower = from ?? FieldValueCodec.LowestAddress(to!);
                    IPAddress upper = to ?? FieldValueCodec.HighestAddress(from!);
                    if (lower.AddressFamily != upper.AddressFamily)
                        throw new QueryTranslationException(ApiFailureCodes.InvalidRange, "Both bounds of an IP range must be IPv4 or both IPv6.");
                    if (CompareAddresses(lower, upper) > 0)
                        throw new QueryTranslationException(ApiFailureCodes.InvalidRange, "The lower bound is greater than the upper bound.");
                    return new InetAddressRangeQuery(definition.Field, lower, upper, definition.IncludeFrom || from is null, definition.IncludeTo || to is null);
                }

                default:
                    throw new QueryTranslationException(InvalidQueryField, $"Field '{definition.Field}' of type {type} does not support range queries.");
            }
        }

        private void ValidateTerms(TermsQueryDefinition definition)
        {
            if (definition.Values is null || definition.Values.Count == 0)
                throw new QueryTranslationException(InvalidQuery, "Terms queries require at least one value.");
            if (definition.Values.Count > options.MaximumTermsQueryValues)
                throw new QueryTranslationException(QueryTooComplex, $"Terms queries accept at most {options.MaximumTermsQueryValues} values.");
            if (definition.Values.Any(static value => value is null))
                throw new QueryTranslationException(InvalidQuery, "Terms query values cannot be null.");
            _ = CompileTerms(definition);
        }

        private Query CompileTerms(TermsQueryDefinition definition)
        {
            IndexFieldType type = ResolveIndexedType(definition.Field);
            return type switch
            {
                IndexFieldType.Keyword or IndexFieldType.Boolean or IndexFieldType.Text =>
                    new TermInSetQuery(definition.Field, definition.Values.Select(value => NormaliseTerm(definition.Field, value)).Distinct(StringComparer.Ordinal)),
                IndexFieldType.Int64 or IndexFieldType.DateTime =>
                    new Int64PointInSetQuery(definition.Field, definition.Values.Select(value => ParseInt64Bound(definition.Field, value)).Distinct()),
                IndexFieldType.Ip =>
                    new InetAddressPointInSetQuery(definition.Field, definition.Values.Select(value => ParseIp(definition.Field, value)).Distinct().ToArray()),
                _ => throw new QueryTranslationException(InvalidQueryField, $"Field '{definition.Field}' of type {type} does not support terms queries.")
            };
        }

        private long ParseInt64Bound(string field, string value)
        {
            if (!string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal)
                && GetField(field, schema).Source is { Type: IndexFieldType.DateTime } dateField)
            {
                if (!FieldValueCodec.TryParseDate(dateField, value, out long milliseconds, out string error))
                    throw new QueryTranslationException(ApiFailureCodes.InvalidRange, error);
                return milliseconds;
            }
            if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
                throw new QueryTranslationException(ApiFailureCodes.InvalidRange, $"'{value}' is not an integer for field '{field}'.");
            return number;
        }

        private static IPAddress ParseIp(string field, string value) =>
            FieldValueCodec.TryParseIp(value, out IPAddress address)
                ? address
                : throw new QueryTranslationException(ApiFailureCodes.InvalidRange, $"'{value}' is not an IPv4 or IPv6 address for field '{field}'.");

        private static int CompareAddresses(IPAddress left, IPAddress right) =>
            left.GetAddressBytes().AsSpan().SequenceCompareTo(right.GetAddressBytes());

        private static double ParseDoubleBound(string field, string value)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                throw new QueryTranslationException(ApiFailureCodes.InvalidRange, $"'{value}' is not a finite number for field '{field}'.");
            return number;
        }

        #endregion

        #region Scoring wrappers

        private Query CompileDisMax(DisMaxQueryDefinition definition)
        {
            DisjunctionMaxQuery.Builder builder = new DisjunctionMaxQuery.Builder().WithTieBreakerMultiplier(definition.TieBreaker);
            foreach (QueryDefinition query in definition.Queries)
                builder.Add(Compile(query));
            return builder.Build();
        }

        private DoubleValuesSource ResolveNumericSource(string field) => ResolveIndexedType(field) switch
        {
            IndexFieldType.Int64 or IndexFieldType.DateTime => DoubleValuesSource.FromInt64Field(field),
            IndexFieldType.Double => DoubleValuesSource.FromDoubleField(field),
            IndexFieldType type => throw new QueryTranslationException(InvalidQueryField, $"Function scores need a numeric field; '{field}' is {type}.")
        };

        private static ScoreMode ToScoreMode(FunctionScoreMode mode) => mode switch
        {
            FunctionScoreMode.Multiply => ScoreMode.Multiply,
            FunctionScoreMode.Replace => ScoreMode.Replace,
            FunctionScoreMode.Sum => ScoreMode.Sum,
            FunctionScoreMode.Max => ScoreMode.Max,
            _ => throw new QueryTranslationException(InvalidQuery, $"'{mode}' is not a function score mode.")
        };

        private static void ValidateTieBreaker(float tieBreaker)
        {
            if (!float.IsFinite(tieBreaker) || tieBreaker is < 0f or > 1f)
                throw new QueryTranslationException(InvalidQuery, "Tie-breakers must be between 0 and 1.");
        }

        private void ValidateFuzziness(int edits)
        {
            if (edits < 0 || edits > options.MaximumFuzzyEdits)
                throw new QueryTranslationException(QueryTooComplex, $"Fuzzy edit distance must be between 0 and the configured maximum of {options.MaximumFuzzyEdits}.");
        }

        #endregion

        #region Whole-index queries

        private static void RequireTopLevel(string name, int depth)
        {
            if (depth != 0)
                throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, $"{name} queries rank the whole index and must be the top-level query.");
        }

        private void ValidateMoreLikeThis(MoreLikeThisQueryDefinition definition)
        {
            if (string.IsNullOrWhiteSpace(definition.DocumentId))
                throw new QueryTranslationException(InvalidQuery, "More-like-this queries require a source document ID.");
            if (definition.Fields is null || definition.Fields.Count == 0 || definition.Fields.Count > options.MaximumMultiMatchFields)
                throw new QueryTranslationException(InvalidQuery, $"More-like-this queries require between 1 and {options.MaximumMultiMatchFields} fields.");
            foreach (string field in definition.Fields)
            {
                ValidateTextField(field);
                if (!schema.Fields[field].Source.TermVectors)
                    throw new QueryTranslationException(InvalidQueryField, $"More-like-this queries read term vectors; field '{field}' does not keep them.");
            }
            if (definition.MaxQueryTerms < 1 || definition.MaxQueryTerms > options.MaximumMoreLikeThisTerms)
                throw new QueryTranslationException(QueryTooComplex, $"More-like-this queries select between 1 and {options.MaximumMoreLikeThisTerms} terms.");
            if (definition.MinTermFrequency < 1 || definition.MinDocumentFrequency < 1 || definition.MinWordLength < 0)
                throw new QueryTranslationException(InvalidQuery, "More-like-this frequencies must be at least 1 and the word length non-negative.");
            if (resolveDocument is null)
                throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, "More-like-this queries are not available for this operation.");
            _budget.CountGeneratedClauses(definition.MaxQueryTerms);
        }

        private Query CompileMoreLikeThis(MoreLikeThisQueryDefinition definition)
        {
            int documentId = resolveDocument!(definition.DocumentId)
                ?? throw new QueryTranslationException(ApiFailureCodes.DocumentNotFound, $"The more-like-this source document '{definition.DocumentId}' does not exist.");
            return new MoreLikeThisQuery(documentId, definition.Fields.ToArray(), new MoreLikeThisParameters
            {
                MaxQueryTerms = definition.MaxQueryTerms,
                MinTermFreq = definition.MinTermFrequency,
                MinDocFreq = definition.MinDocumentFrequency,
                MinWordLength = definition.MinWordLength,
            });
        }

        private Query CompileHybrid(HybridQueryDefinition definition)
        {
            RrfQuery fused = new(definition.RankConstant);
            foreach (QueryDefinition query in definition.Queries)
                fused.Add(Compile(query));
            return fused;
        }

        #endregion

        #region Intervals

        private void ValidateRule(string field, IntervalsRule? rule, int depth)
        {
            if (rule is null)
                throw new QueryTranslationException(InvalidQuery, "An intervals rule is required.");
            _budget.CountClause(depth);
            switch (rule)
            {
                case IntervalsMatchRule match:
                    ValidateGaps(match.MaxGaps);
                    string[] terms = IntervalTerms(match, field);
                    if (terms.Length == 0)
                        throw new QueryTranslationException(InvalidQuery, "An intervals match rule produced no terms.");
                    _budget.CountGeneratedClauses(terms.Length);
                    break;
                case IntervalsAnyOfRule anyOf:
                    ValidateRules(field, anyOf.Rules, depth);
                    break;
                case IntervalsAllOfRule allOf:
                    ValidateGaps(allOf.MaxGaps);
                    ValidateRules(field, allOf.Rules, depth);
                    break;
                default:
                    throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, $"Intervals rule '{rule.GetType().Name}' is not supported.");
            }
        }

        private void ValidateRules(string field, IReadOnlyList<IntervalsRule>? rules, int depth)
        {
            if (rules is null || rules.Count == 0)
                throw new QueryTranslationException(InvalidQuery, "Intervals rule groups require at least one rule.");
            foreach (IntervalsRule rule in rules)
                ValidateRule(field, rule, depth + 1);
        }

        private static void ValidateGaps(int maxGaps)
        {
            if (maxGaps < -1)
                throw new QueryTranslationException(InvalidQuery, "MaxGaps must be -1 (no limit) or non-negative.");
        }

        private IntervalsSource CompileRule(string field, IntervalsRule rule)
        {
            switch (rule)
            {
                case IntervalsMatchRule match:
                {
                    IntervalsSource[] sources = IntervalTerms(match, field).Select(term => (IntervalsSource)new IntervalsTermSource(field, term)).ToArray();
                    return sources.Length == 1 ? sources[0] : Group(match.Ordered, match.MaxGaps, sources);
                }
                case IntervalsAnyOfRule anyOf:
                    return new IntervalsOrSource(anyOf.Rules.Select(child => CompileRule(field, child)).ToArray());
                case IntervalsAllOfRule allOf:
                {
                    IntervalsSource[] sources = allOf.Rules.Select(child => CompileRule(field, child)).ToArray();
                    return sources.Length == 1 ? sources[0] : Group(allOf.Ordered, allOf.MaxGaps, sources);
                }
                default:
                    throw new InvalidOperationException($"Unsupported intervals rule '{rule.GetType().Name}'.");
            }

            static IntervalsSource Group(bool ordered, int maxGaps, IntervalsSource[] sources)
            {
                int gaps = maxGaps < 0 ? int.MaxValue : maxGaps;
                return ordered ? new IntervalsOrderedSource(gaps, sources) : new IntervalsUnorderedSource(gaps, sources);
            }
        }

        // Positional rules keep every token, including repeats, in stream order.
        private string[] IntervalTerms(IntervalsMatchRule rule, string field)
        {
            if (!_analysedTerms.TryGetValue(rule, out Dictionary<string, string[]>? byField))
                _analysedTerms[rule] = byField = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (!byField.TryGetValue(field, out string[]? terms))
                byField[field] = terms = AnalyseTokens(field, rule.Text).Tokens.Select(static token => token.Term).ToArray();
            return terms;
        }

        #endregion

        #region Fields

        private string NormaliseTerm(string field, string value) => NormaliseTermFor(field, value, schema);

        private void ValidateChildren(IReadOnlyList<QueryDefinition> children, int depth)
        {
            foreach (QueryDefinition child in children)
                Validate(child, depth + 1);
        }

        private IndexFieldType ResolveIndexedType(string field)
        {
            if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
                return IndexFieldType.Keyword;
            CompiledFieldDefinition definition = GetField(field, schema);
            if (!definition.Source.Indexed)
                throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' is not indexed and cannot be queried.");
            return definition.Source.Type;
        }

        #endregion
    }
}
