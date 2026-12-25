"""Indexes multilingual text and prints every query count. Run with and without invariant globalisation and compare."""
import ctypes as c, json, sys
lib = c.CDLL(sys.argv[1])
def new(name, *a):
    h = c.c_void_p(); s = getattr(lib, name)(*a, c.byref(h), None); assert s == 0, (name, s); return h
def text(v): return c.c_char_p(v.encode()), c.c_size_t(len(v.encode()))
words = "Straße STRASSE İstanbul istanbul ıssız ΣΊΣΥΦΟΣ σίσυφος Café café CAFE\u0301 naïve Ångström ångström ЁЖИК ёжик ﬁsh fish 東京都 ภาษาไทย עברית العربية Ǆ ǆ ẞ".split()
o = new("lc_open_options_new"); lib.lc_open_options_set_creation(o, 2, None); m = new("lc_json_mapping_new"); lib.lc_json_mapping_set_string_field_max_length(m, 0, None)
ix = new("lc_index_open", *text(sys.argv[2]), o); rows = "\n".join(json.dumps({"t": w}) for w in words).encode(); n = c.c_int64()
assert lib.lc_index_add_json_lines(ix, rows, c.c_size_t(len(rows)), m, c.byref(n), None) == 0 and lib.lc_index_commit(ix, c.c_bool(True), None) == 0
s = new("lc_index_acquire_searcher", ix)
for w in words:
    for q in (w, w[:2] + "*", w + "~1", f"[{w} TO zz]"):
        h = c.c_void_p(); st = lib.lc_query_parse(*text("t"), *text(q), None, c.byref(h), None); k = c.c_int32(-1)
        if st == 0: lib.lc_searcher_count(s, h, c.byref(k), None)
        print(q, st, k.value)
