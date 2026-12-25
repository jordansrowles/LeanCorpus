"""Opens an index, forks, and searches in the child. Usage: fork.py <library> <existing-index-directory>"""
import ctypes as c, os, signal, sys
lib = c.CDLL(sys.argv[1])
def new(name, *args):
    handle = c.c_void_p(); status = getattr(lib, name)(*args, c.byref(handle), None); assert status == 0, (name, status); return handle
def text(value): return c.c_char_p(value.encode()), c.c_size_t(len(value.encode()))
index = new("lc_index_open", *text(sys.argv[2]), None); searcher = new("lc_index_acquire_searcher", index)
query = new("lc_query_parse", *text("body"), *text("w5"), None); count = c.c_int32()
def search(): return lib.lc_searcher_count(searcher, query, c.byref(count), None), count.value
print("parent before fork", search(), flush=True)
for what in ("search", "search 2000 times", "commit", "close"):
    child = os.fork()
    if child == 0:
        signal.alarm(10)
        if what == "search": result = search()
        elif what == "search 2000 times": result = {search() for _ in range(2000)}
        elif what == "commit": result = lib.lc_index_commit(index, c.c_bool(True), None)
        else: lib.lc_free(searcher, None); result = lib.lc_index_close(index, 5000, None)
        print("child", what, result, flush=True); os._exit(0)
    _, status = os.waitpid(child, 0)
    if status: print("child", what, "died: signal", os.WTERMSIG(status), "(14 means it hung for 10 s)", flush=True)
print("parent after forks", search(), flush=True)
lib.lc_free(searcher, None); lib.lc_free(query, None); print("parent close", lib.lc_index_close(index, 5000, None))
