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

[assembly: NativeLibrary("lc")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Search.Parsing.QueryParseException), 100, "parse")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Store.WriteLockException), 101, "locked")]
[assembly: NativeStatusMap(typeof(Rowles.LeanCorpus.Codecs.CodecKit.CodecFileException), (int)NativeStatus.Corrupt)]
#if LC_WHOLE_ENGINE
[assembly: NativeProjectAssembly(typeof(LeanCorpusIndexHandle))]
#elif LC_PUBLIC_ENGINE
[assembly: NativeProjectAssembly(typeof(LeanCorpusIndexHandle), Except = ["Rowles.LeanCorpus.Codecs", "Rowles.LeanCorpus.Store", "Rowles.LeanCorpus.Util", "Rowles.LeanCorpus.Linq"])]
#endif

// The engine knows nothing about this file. Each line below turns one engine type into C functions.
[assembly: NativeProject(typeof(LeanCorpusIndexHandle), "lc_index", Only = ["Open", "Exists", "Commit", "Refresh", "Path", "Mode"], ClosedBy = "lc_index_close")]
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
