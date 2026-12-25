"""Uses the library from Python with ctypes only. Usage: smoke.py <library> <index-directory>"""
import ctypes as c, json, sys, time

lib = c.CDLL(sys.argv[1])

class Buffer(c.Structure): _fields_ = [("data", c.c_void_p), ("len", c.c_size_t)]
class Hit(c.Structure): _fields_ = [("doc_id", c.c_int32), ("score", c.c_float)]
class Result(c.Structure): _fields_ = [("struct_size", c.c_uint32), ("total_hits", c.c_int32), ("hit_count", c.c_int32), ("is_partial", c.c_int32)]

def take(buffer):
    data = c.string_at(buffer.data, buffer.len) if buffer.data else None
    lib.lc_buffer_free(c.byref(buffer), None)
    return data

def call(name, *args):
    error = c.c_void_p()
    status = getattr(lib, name)(*args, c.byref(error))
    if status:
        message = Buffer(); lib.lc_error_message(error, c.byref(message), None); lib.lc_free(error, None)
        raise RuntimeError(f"{name}: status {status}: {take(message).decode()}")

def text(value): data = value.encode(); return c.c_char_p(data), c.c_size_t(len(data))
def new(name, *args): handle = c.c_void_p(); call(name, *args, c.byref(handle)); return handle

options = new("lc_open_options_new"); call("lc_open_options_set_creation", options, 2)
index = new("lc_index_open", *text(sys.argv[2]), options)
rows = "\n".join(json.dumps({"id": f"p{i}", "body": f"python document {i} naïve"}, ensure_ascii=False) for i in range(5000)).encode()
mapping = new("lc_json_mapping_new"); call("lc_json_mapping_set_string_field_max_length", mapping, 0)
added = c.c_int64(); call("lc_index_add_json_lines", index, rows, c.c_size_t(len(rows)), mapping, c.byref(added)); call("lc_index_commit", index, c.c_bool(True))
searcher = new("lc_index_acquire_searcher", index)
query = new("lc_query_parse", *text("body"), *text("naïve AND document"), None)
hits, result = (Hit * 5)(), Result(c.sizeof(Result))
call("lc_searcher_search", searcher, query, None, hits, c.c_size_t(5), None, c.byref(result))
ids = (c.c_int32 * result.hit_count)(*[h.doc_id for h in hits[:result.hit_count]])
stored = Buffer(); call("lc_searcher_fetch_json", searcher, ids, c.c_size_t(len(ids)), None, c.c_size_t(0), c.byref(stored))
documents = [json.loads(line) for line in take(stored).splitlines()]
assert added.value == 5000 and result.total_hits == 5000 and "naïve" in documents[0]["body"][0], (result.total_hits, documents[:1])
try: new("lc_query_parse", *text("body"), *text("(open"), None); raise AssertionError("no error")
except RuntimeError as error: print("python error:", error)
suggestions = new("lc_searcher_suggest", searcher, *text("docu"), *text("body"), 5)
size, freq, term = c.c_int32(), c.c_int32(), Buffer()
call("lc_suggestions_count", suggestions, c.byref(size))
assert size.value == 1
call("lc_suggestions_get", suggestions, 0, c.byref(term), c.byref(freq))
assert (take(term), freq.value) == (b"document", 5000)
assert lib.lc_suggestions_get(suggestions, 1, c.byref(term), c.byref(freq), None) != 0
for handle in (suggestions, query, searcher, options, mapping): call("lc_free", handle)
call("lc_index_close", index, -1)
live = c.c_int32(); call("lc_live_handles", c.byref(live)); assert live.value == 0
print("python ok,", result.total_hits, "hits,", documents[0])

# A configuration exposes the same dictionary, with borrowed analyser handles.
config = new("lc_writer_config_new")
analysers = new("lc_field_analysers_new")
analyser = new("lc_standard_analyser_new", 256, None, c.c_size_t(0))
call("lc_field_analysers_add", analysers, *text("body"), analyser)
assert lib.lc_field_analysers_add(analysers, *text("body"), analyser, None) == 1
call("lc_writer_config_set_field_analysers", config, analysers)
view = new("lc_writer_config_get_field_analysers", config)
borrowed = new("lc_field_analysers_get", view, *text("body"))
for handle in (borrowed, view, config, analysers, analyser):
    call("lc_free", handle)
call("lc_live_handles", c.byref(live))
assert live.value == 0
print("field analysers ok")
