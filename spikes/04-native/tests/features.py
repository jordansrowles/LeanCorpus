"""Facets, sorting and vector search through generated functions only. Usage: features.py <public-surface library> <index-directory>"""
import ctypes as c, sys

lib = c.CDLL(sys.argv[1])
class Buffer(c.Structure): _fields_ = [("data", c.c_void_p), ("len", c.c_size_t)]
def take(b): s = c.string_at(b.data, b.len).decode() if b.data else None; lib.lc_buffer_free(c.byref(b), None); return s
def call(name, *args):
    error = c.c_void_p(); status = getattr(lib, name)(*args, c.byref(error))
    if status: m = Buffer(); lib.lc_error_message(error, c.byref(m), None); lib.lc_free(error, None); raise RuntimeError(f"{name}: status {status}: {take(m)}")
def text(v): d = v.encode(); return c.c_char_p(d), c.c_size_t(len(d))
def new(name, *a): h = c.c_void_p(); call(name, *a, c.byref(h)); return h
def get(name, kind, *a): v = kind(); call(name, *a, c.byref(v)); return take(v) if kind is Buffer else v.value
def items(handle): return [new("lc_list_get_object", handle, i) for i in range(get("lc_list_count", c.c_int32, handle))]

options = new("lc_open_options_new"); call("lc_open_options_set_creation", options, 2); index = new("lc_index_open", *text(sys.argv[2]), options)
for number, (kind, price, vector) in enumerate([("tent", 30, (1, 0, 0)), ("boat", 10, (0, 1, 0)), ("tent", 20, (.9, .1, 0)), ("tent", 40, (0, 0, 1))]):
    document = new("lc_document_new")
    for f in (new("lc_string_field_new", *text("id"), *text(str(number))), new("lc_string_field_new", *text("kind"), *text(kind)), new("lc_string_field_new", *text("all"), *text("yes")),
              new("lc_numeric_field_new", *text("price"), c.c_double(price)), new("lc_vector_field_new", *text("v"), (c.c_float * 3)(*vector), c.c_size_t(3), c.c_float(1))):
        call("lc_document_add", document, f); call("lc_free", f)
    call("lc_index_add", index, document); call("lc_free", document)
call("lc_index_commit", index, c.c_bool(True))
lease = new("lc_index_acquire_searcher_default", index); searcher = new("lc_searcher_lease_get_searcher", lease); everything = new("lc_term_query_new", *text("all"), *text("yes"))
def docs(top): return [get("lc_score_doc_get_doc_id", c.c_int32, d) for d in items(new("lc_top_docs_get_score_docs", top))]

class Str(c.Structure): _fields_ = [("data", c.c_char_p), ("len", c.c_size_t)]
top, facets = c.c_void_p(), c.c_void_p(); call("lc_index_searcher_search_with_facets", searcher, everything, 10, (Str * 1)(Str(b"kind", 4)), c.c_size_t(1), c.byref(top), c.byref(facets))
counts = {get("lc_facet_bucket_get_value", Buffer, b): get("lc_facet_bucket_get_count", c.c_int32, b) for f in items(facets) for b in items(new("lc_facet_result_get_buckets", f))}
sort = new("lc_sort_field_numeric", *text("price"), c.c_bool(False)); by_price = docs(new("lc_index_searcher_search_with_query_top_n_sort", searcher, everything, 10, sort))
near = new("lc_vector_query_new", *text("v"), (c.c_float * 3)(1, 0, 0), c.c_size_t(3), 2, 50, 1, None)
nearest = docs(new("lc_index_searcher_search_with_query_top_n", searcher, near, 2))
assert counts == {"tent": 3, "boat": 1}, counts
assert by_price == [1, 2, 0, 3], by_price
assert nearest == [0, 2], nearest
print("facets", counts, "| by price", by_price, "| nearest vectors", nearest)
