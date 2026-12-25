using NativeAbi;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;

[assembly: NativeLibrary("lc", Strip = "LeanCorpus")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Search.Parsing.QueryParseException), 100, "parse")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Store.WriteLockException), 101, "locked")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Codecs.CodecKit.CodecFileException), (int)NativeStatus.Corrupt)]
#if LC_WHOLE_ENGINE
[assembly: NativeProjectAssembly(typeof(LeanCorpusIndexHandle), SkipUndecided = true)]
#elif LC_PUBLIC_ENGINE
[assembly: NativeProjectAssembly(typeof(LeanCorpusIndexHandle), Except = ["Rowles.LeanCorpus.Codecs", "Rowles.LeanCorpus.Store", "Rowles.LeanCorpus.Util", "Rowles.LeanCorpus.Linq"])]
#endif

// The engine knows nothing about this file. Each line below turns one engine type into C functions.
[assembly: NativeProject(typeof(LeanCorpusIndexHandle), "lc_index", Only = ["Exists", "Commit", "Refresh", "Path", "Mode"], ClosedBy = "lc_index_close")]
[assembly: NativeProject(typeof(LeanCorpusIndexOpenOptions), "lc_open_options")]
[assembly: NativeProject(typeof(IndexWriterConfig), "lc_writer_config")]
[assembly: NativeProject(typeof(IAnalyser), "lc_analyser", Only = [])]
[assembly: NativeProject(typeof(StandardAnalyser), "lc_standard_analyser", Only = ["new"])]
[assembly: NativeProject(typeof(AnalyserFactory), "lc_analyser_factory", Only = ["Create"])]

[assembly: NativeProject(typeof(JsonMappingOptions), "lc_json_mapping")]
[assembly: NativeProject(typeof(LeanDocument), "lc_document")]
[assembly: NativeProject(typeof(IField), "lc_field")]
[assembly: NativeProject(typeof(TextField), "lc_text_field", Only = ["new"])]
[assembly: NativeProject(typeof(StringField), "lc_string_field", Only = ["new"])]
[assembly: NativeProject(typeof(NumericField), "lc_numeric_field", Only = ["new"])]
[assembly: NativeProject(typeof(Int64Field), "lc_int64_field", Only = ["new"])]
[assembly: NativeProject(typeof(StoredField), "lc_stored_field", Only = ["new"])]
[assembly: NativeProject(typeof(BinaryField), "lc_binary_field", Only = ["new"])]
[assembly: NativeProject(typeof(VectorField), "lc_vector_field", Only = ["new"])]
[assembly: NativeProject(typeof(GeoPointField), "lc_geo_point_field", Only = ["new"])]

[assembly: NativeProject(typeof(Query), "lc_query")]
[assembly: NativeProject(typeof(TermQuery), "lc_term_query")]
[assembly: NativeProject(typeof(BooleanQuery), "lc_boolean_query")]
[assembly: NativeProject(typeof(BooleanQuery.Builder), "lc_boolean_query_builder")]
[assembly: NativeProject(typeof(BooleanClause), "lc_boolean_clause")]
[assembly: NativeProject(typeof(PhraseQuery), "lc_phrase_query")]
[assembly: NativeProject(typeof(PrefixQuery), "lc_prefix_query")]
[assembly: NativeProject(typeof(WildcardQuery), "lc_wildcard_query")]
[assembly: NativeProject(typeof(FuzzyQuery), "lc_fuzzy_query")]
[assembly: NativeProject(typeof(RangeQuery), "lc_range_query")]
[assembly: NativeProject(typeof(Int64RangeQuery), "lc_int64_range_query")]
[assembly: NativeProject(typeof(TermRangeQuery), "lc_term_range_query")]
[assembly: NativeProject(typeof(VectorQuery), "lc_vector_query")]
[assembly: NativeProject(typeof(ConstantScoreQuery), "lc_constant_score_query")]

// These decisions apply to the chosen surface. Alias handles must never dispose their targets.
[assembly: NativeContract("lc_analyser_factory_create", Owns = true)]
[assembly: NativeContract("lc_boolean_clause_get_query", Owns = false)]
[assembly: NativeContract("lc_boolean_query_builder_add", Owns = false)]
[assembly: NativeContract("lc_boolean_query_builder_set_minimum_number_should_match", Owns = false)]
[assembly: NativeContract("lc_boolean_query_builder_with_boost", Owns = false)]
[assembly: NativeContract("lc_boolean_query_builder_build", Owns = true)]
[assembly: NativeContract("lc_constant_score_query_get_inner", Owns = false)]
[assembly: NativeContract("lc_document_get_field", Owns = false)]
[assembly: NativeContract("lc_index_acquire_searcher", Owns = true)]
[assembly: NativeContract("lc_index_open", Owns = true, Meaning = "release with lc_index_close")]
[assembly: NativeContract("lc_open_options_get_writer_config", Owns = false)]
[assembly: NativeContract("lc_query_parse", Owns = true)]
[assembly: NativeContract("lc_query_rewrite", Owns = false, Meaning = "may return self")]
[assembly: NativeContract("lc_vector_query_get_filter", Owns = false)]
[assembly: NativeContract("lc_writer_config_get_default_analyser", Owns = false)]
[assembly: NativeContract("lc_index_close", Meaning = "timeout_ms in milliseconds, -1 waits indefinitely")]

[assembly: NativeProject(typeof(Dictionary<string, IAnalyser>), "lc_field_analysers", Only = [])]
[assembly: NativeContract("lc_writer_config_get_field_analysers", Owns = false)]
[assembly: NativeContract("lc_field_analysers_new", Owns = true)]
[assembly: NativeContract("lc_field_analysers_get", Owns = false)]
[assembly: NativeProject(typeof(IReadOnlyList<(string, int)>), "lc_suggestions", Only = [])]
[assembly: NativeContract("lc_searcher_suggest", Owns = true)]

#if LC_PUBLIC_ENGINE
// The rest of the public API. The generator only asks about results that could be disposed; it copies or lends the others safely.
// New objects and leases belong to the caller.
[assembly: NativeContract("lc_index_acquire_searcher_default", Owns = true)]
[assembly: NativeContract("lc_index_enter_operation", Owns = true)]
[assembly: NativeContract("lc_index_enter_operation_with_allow_faulted_writer", Owns = true)]
[assembly: NativeContract("lc_index_open_inspector", Owns = true)]
[assembly: NativeContract("lc_index_operation_acquire_searcher", Owns = true)]
[assembly: NativeContract("lc_searcher_manager_acquire_lease", Owns = true)]
[assembly: NativeContract("lc_search_session_manager_open_session", Owns = true)]
[assembly: NativeContract("lc_slow_query_log_to_file", Owns = true)]
[assembly: NativeContract("lc_analyser_factory_create_with_lexicon", Owns = true)]
[assembly: NativeContract("lc_analyser_factory_create_owned_japanese_analyser", Owns = true)]
[assembly: NativeContract("lc_analysis_identity_assign", Owns = true, Meaning = "wraps the analyser; keep the original alive")]
[assembly: NativeContract("lc_i_thread_local_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_analysers_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_analyser_factory_create_with_language_code_stemmer", Owns = true)]
[assembly: NativeContract("lc_icu_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_keyword_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_language_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_owned_japanese_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_simple_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_standard_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_stemmed_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_stemmer_analyser_create_thread_local_analyser", Owns = true)]
[assembly: NativeContract("lc_whitespace_analyser_create_thread_local_analyser", Owns = true)]
// Parts of another object, which still owns them.
[assembly: NativeContract("lc_index_operation_get_writer", Owns = false, Meaning = "valid until the operation is freed")]
[assembly: NativeContract("lc_searcher_lease_get_searcher", Owns = false, Meaning = "valid until the lease is freed")]
[assembly: NativeContract("lc_searcher_manager_acquire", Owns = false, Meaning = "return with lc_searcher_manager_release")]
[assembly: NativeContract("lc_field_mapping_get_analyser", Owns = false)]
[assembly: NativeContract("lc_writer_config_get_metrics", Owns = false)]
[assembly: NativeContract("lc_index_searcher_get_metrics", Owns = false)]
[assembly: NativeContract("lc_index_searcher_config_get_metrics", Owns = false)]
[assembly: NativeContract("lc_index_searcher_config_get_slow_query_log", Owns = false)]
#endif
