"""Uses the engine through the C API on this repository's documentation and compares every answer with a direct calculation.

Usage: engine.py <library> <header> <docs folder> <empty work folder>
Leaves the index and results.tsv in the work folder, so that the managed engine can be asked the same questions.
"""

import collections
import ctypes as c
import json
import math
import os
import re
import signal
import sys
import threading

from binding import Hit, LeanCorpusError, Library, Limits

lc = Library(*sys.argv[1:3])
source, work = sys.argv[3:5]
path = os.path.join(work, "index")
READ_WRITE, READ_ONLY = lc.INDEX_OPEN_MODE_READ_WRITE, lc.INDEX_OPEN_MODE_READ_ONLY


def letters(text):
    counts = collections.Counter(text.lower())
    return [float(counts[letter] + 1) for letter in "abcdefghijklmnopqrstuvwxyz"]


def read_documents():
    for folder, folders, files in os.walk(source):
        folders.sort()
        for name in sorted(files):
            if name.endswith(".md"):
                file = os.path.relpath(os.path.join(folder, name), source).replace(os.sep, "/")
                with open(os.path.join(folder, name), encoding="utf-8-sig") as text:
                    for number, body in enumerate(re.split(r"\n\s*\n", text.read())):
                        if body.strip():
                            yield {"id": f"{file}#{number}", "section": file.split("/")[0], "body": body, "length": len(body)}


def add(index, document):
    made = lc.document_new()
    for field in (lc.string_field_new("id", document["id"]), lc.string_field_new("section", document["section"]),
                  lc.text_field_new("body", document["body"]), lc.numeric_field_new("length", document["length"]),
                  lc.vector_field_new("letters", letters(document["body"]), 1.0)):
        lc.document_add(made, field)
        lc.free(field)
    lc.index_add(index, made)
    lc.free(made)


def search(searcher, query, size=10, limits=None, cancel=None, sorts=None):
    hits = (Hit * size)()
    if sorts is None:
        result = lc.searcher_search(searcher, query, limits, hits, cancel)
    else:
        result = lc.searcher_search_sorted(searcher, query, sorts, limits, hits, cancel)
    return result.total_hits, [(hit.doc_id, hit.score) for hit in hits[:result.hit_count]]


def ids(searcher, hits):
    return [lc.searcher_stored_value(searcher, document, "id") for document, _ in hits]


def test_open():
    """Opening reports what is wrong, and an index has one writer."""
    for missing in (path, os.path.join(work, "no such folder")):
        lc.fails("NOT_FOUND", "index_open", missing, lc.INDEX_CREATION_OPEN_EXISTING, READ_WRITE, None)
    lc.fails("NOT_FOUND", "index_open", path, lc.INDEX_CREATION_OPEN_OR_CREATE, READ_ONLY, None)
    lc.fails("INVALID_ARGUMENT", "index_open", "", lc.INDEX_CREATION_OPEN_OR_CREATE, READ_WRITE, None)
    lc.fails("INVALID_ARGUMENT", "index_open", b"\xff\xfe", lc.INDEX_CREATION_OPEN_OR_CREATE, READ_WRITE, None)
    lc.fails("INVALID_ARGUMENT", "index_open", path, 99, READ_WRITE, None)
    config = lc.writer_config_new()
    lc.writer_config_set_max_buffered_docs(config, 1000)
    assert lc.writer_config_get_max_buffered_docs(config) == 1000
    schema = lc.index_schema_new()
    lc.index_schema_add_field(schema, "section", lc.FIELD_TYPE_STRING, True, True, lc.FIELD_USAGE_SORT | lc.FIELD_USAGE_FACET)
    lc.index_schema_add_field(schema, "length", lc.FIELD_TYPE_NUMERIC, True, True, lc.FIELD_USAGE_SORT)
    lc.writer_config_set_schema(config, schema)
    index = lc.index_open(path, lc.INDEX_CREATION_CREATE_NEW, READ_WRITE, config)
    lc.fails("LOCKED", "index_open", path, lc.INDEX_CREATION_OPEN_OR_CREATE, READ_WRITE, None)
    assert lc.index_get_path(index) == path and lc.index_exists(path)
    assert any(lc.index_get_runtime_id(index))
    return index


def test_queries(searcher, documents):
    """Counts, limits, cancellation and the callback agree with the documents."""
    everything = lc.range_query_new("length", 0, 1e9, True, True)
    assert search(searcher, everything)[0] == lc.searcher_count(searcher, everything) == len(documents)
    for low, high in ((0, 50), (51, 400), (401, 10**6)):
        query = lc.range_query_new("length", low, high, True, True)
        assert lc.searcher_count(searcher, query) == sum(low <= d["length"] <= high for d in documents)
    for section, count in collections.Counter(d["section"] for d in documents).items():
        assert lc.searcher_count(searcher, lc.term_query_new("section", section)) == count

    articles, short = lc.term_query_new("section", "articles"), lc.range_query_new("length", 0, 50, True, True)
    builder = lc.boolean_query_builder_new()
    lc.boolean_query_builder_add(builder, articles, lc.OCCUR_MUST)
    lc.boolean_query_builder_add(builder, short, lc.OCCUR_MUST_NOT)
    both = lc.boolean_query_builder_build(builder)
    assert lc.searcher_count(searcher, both) == sum(d["section"] == "articles" and d["length"] > 50 for d in documents)

    for pattern, flags in (("art.*", lc.REGEX_FLAGS_NONE), ("ART.*", lc.REGEX_FLAGS_IGNORE_CASE | lc.REGEX_FLAGS_CULTURE_INVARIANT)):
        found = lc.searcher_count(searcher, lc.regexp_query_new("section", pattern, flags, None))
        assert found == sum(d["section"].startswith("art") for d in documents) > 0, found
    assert lc.searcher_count(searcher, lc.regexp_query_new("section", "ART.*", lc.REGEX_FLAGS_NONE, None)) == 0
    lc.fails("INVALID_ARGUMENT", "regexp_query_new", "section", "art.*", 1 << 20, None)
    lc.fails("INVALID_ARGUMENT", "regexp_query_new", "section", "(", lc.REGEX_FLAGS_NONE, None)

    # A caller built against an older struct, one built against a newer struct, and one that asks for the unknown.
    assert search(searcher, both, limits=Limits(8, 60_000)) == search(searcher, both)
    newer = (c.c_int64 * 3)(24, 0, 0)
    hits = (Hit * 10)()
    assert lc.searcher_search(searcher, both, c.addressof(newer), hits, None).hit_count == 10
    newer[2] = 1
    lc.fails("UNSUPPORTED", "searcher_search", searcher, both, c.addressof(newer), hits, None)
    lc.fails("INVALID_ARGUMENT", "searcher_search", searcher, both, Limits(7), hits, None)
    cancel = lc.cancel_new()
    lc.cancel_trigger(cancel)
    lc.fails("CANCELLED", "searcher_search", searcher, both, None, hits, cancel)

    seen = []

    def accept(context, document, score):
        seen.append((document, score))
        return len(seen) < 5

    callback = lc.functions["searcher_visit"][3].ctype(accept)
    assert lc.searcher_visit(searcher, both, 10, callback, None) == 5
    assert seen == search(searcher, both)[1][:5]


def test_calling_rules(index):
    """Results grow without breaking old callers, durations are exact, and a searcher outlives a call that frees it."""
    searcher, everything = lc.index_acquire_searcher(index), lc.range_query_new("length", 0, 1e9, True, True)
    hits = (Hit * 1)()
    for size, kept in ((8, 0), (32, 16)):
        result = (c.c_uint32 * 8)(size, *[0xEEEEEEEE] * 7)
        assert lc.native.lc_searcher_search(searcher, everything, None, hits, 1, None, result, None) == 0
        assert result[0] == min(size, 16) and result[1] > 0 and all(value == 0xEEEEEEEE for value in result[min(size, 16) // 4:])

    options = lc.searcher_manager_config_new()
    lc.searcher_manager_config_set_refresh_interval(options, 1_500_001)
    assert lc.searcher_manager_config_get_refresh_interval(options) == 1_500_001
    lc.fails("INVALID_ARGUMENT", "searcher_manager_config_set_refresh_interval", options, 2**63 - 1)

    statuses = []

    def free_searcher(context, document, score):
        statuses.append(lc.native.lc_free(searcher, None))
        return len(statuses) < 3

    callback = lc.functions["searcher_visit"][3].ctype(free_searcher)
    assert lc.searcher_visit(searcher, everything, 10, callback, None) == 3
    assert statuses == [0, lc.STATUS_INVALID_HANDLE, lc.STATUS_INVALID_HANDLE]
    lc.fails("INVALID_HANDLE", "searcher_count", searcher, everything)
    lc.opened.remove(searcher)


def test_fork():
    """.NET does not survive a fork, so the child is refused instead of hanging. The parent carries on."""
    if not sys.platform.startswith("linux"):
        return
    count = c.c_int32()
    child = os.fork()
    if child == 0:
        signal.alarm(5)
        os._exit(0 if lc.native.lc_live_handles(c.byref(count), None) == lc.STATUS_FORKED else 1)
    assert os.waitstatus_to_exitcode(os.waitpid(child, 0)[1]) == 0
    assert lc.live_handles() >= 0


def test_order(searcher, documents):
    everything = lc.range_query_new("length", 0, 1e9, True, True)
    for descending in (False, True):
        found = search(searcher, everything, 200, sorts=[lc.sort_field_numeric("length", descending)])[1]
        lengths = [lc.searcher_stored_value(searcher, document, "length") for document, _ in found]
        assert [float(v) for v in lengths] == sorted((d["length"] for d in documents), reverse=descending)[:200]
    sorts = [lc.sort_field_string("section", False), lc.sort_field_numeric("length", True)]
    found = [lc.searcher_stored_value(searcher, document, "id") for document, _ in search(searcher, everything, 200, sorts=sorts)[1]]
    known = {d["id"]: (d["section"], -d["length"]) for d in documents}
    assert [known[item] for item in found] == sorted(known.values())[:200]


def test_facets_and_aggregations(searcher, documents):
    everything, engine = lc.range_query_new("length", 0, 1e9, True, True), lc.searcher_get_index_searcher(searcher)
    _, facets = lc.index_searcher_search_with_facets(engine, everything, 1, ["section"])
    buckets = lc.items(lc.facet_result_get_buckets(lc.items(facets)[0]))
    counted = {lc.facet_bucket_get_value(bucket): lc.facet_bucket_get_count(bucket) for bucket in buckets}
    expected = collections.Counter(d["section"] for d in documents)
    assert counted and all(expected[section] == count for section, count in counted.items()), (counted, expected)

    request = lc.aggregation_request_new("size", "length", lc.AGGREGATION_TYPE_STATS)
    _, aggregations = lc.index_searcher_search_with_aggregations(engine, everything, 1, [request])
    result = lc.items(aggregations)[0]
    lengths = [d["length"] for d in documents]
    assert (lc.aggregation_result_get_count(result), lc.aggregation_result_get_min(result), lc.aggregation_result_get_max(result),
            lc.aggregation_result_get_sum(result)) == (len(lengths), min(lengths), max(lengths), sum(lengths))


def test_vectors(searcher, documents):
    def cosine(a, b):
        return sum(x * y for x, y in zip(a, b)) / math.sqrt(sum(x * x for x in a) * sum(y * y for y in b))

    vectors = {d["id"]: letters(d["body"]) for d in documents}
    target = letters("segment merge policy")
    best = sorted((cosine(target, vector) for vector in vectors.values()), reverse=True)[:10]
    found = ids(searcher, search(searcher, lc.vector_query_new("letters", target, 10, 0, -1, None))[1])
    assert len(set(found)) == 10
    assert all(abs(cosine(target, vectors[item]) - score) < 1e-5 for item, score in zip(found, best))
    only = lc.vector_query_new("letters", target, 5, 0, -1, lc.term_query_new("section", "articles"))
    assert all(item.startswith("articles/") for item in ids(searcher, search(searcher, only)[1]))


def test_changes(index, documents):
    """An open searcher keeps its view through deletes and commits. A new one sees the change."""
    before = lc.index_acquire_searcher(index)
    everything, removed = lc.range_query_new("length", 0, 1e9, True, True), lc.term_query_new("section", "articles")
    lc.index_delete(index, removed)
    lc.index_commit(index, True)
    after = lc.index_acquire_searcher(index)
    remaining = [d for d in documents if d["section"] != "articles"]
    assert lc.searcher_generation(after) > lc.searcher_generation(before)
    assert lc.searcher_count(before, everything) == len(documents)
    assert lc.searcher_count(after, everything) == len(remaining) and lc.searcher_count(after, removed) == 0
    lc.free(before)
    lc.free(after)
    for document in documents:
        if document["section"] == "articles":
            add(index, document)
    lc.index_commit(index, True)
    again = lc.index_acquire_searcher(index)
    assert lc.searcher_count(again, everything) == len(documents)
    lc.free(again)


def test_json_and_imports(work):
    """A failed bulk add reports its progress. A background import finishes, fails and stops as asked."""
    index = lc.index_open(os.path.join(work, "json"), lc.INDEX_CREATION_CREATE_NEW, READ_WRITE, None)
    bad_lines = (b'{broken', b'{"body":"first"}{"body":"second"}', b'{"body":"first"} rest',
                 b'[{"body":"apple"},{"body":"orange"}]', b'"text"', b'{"body":"ab\xffcd"}')
    for bad in bad_lines:
        rows = b'{"body":"one"}\n\n{"body":"two"}\n' + bad + b'\n{"body":"three"}\n'
        data, added, error = c.create_string_buffer(rows, len(rows)), c.c_int64(-1), c.c_void_p()
        status = lc.native.lc_index_add_json_lines(index, c.addressof(data), len(rows), 0, c.addressof(added), c.byref(error))
        assert (status, added.value) == (lc.STATUS_INVALID_ARGUMENT, 2) and lc._message(error), bad

    def run(file, cancel=None):
        job = lc.index_import_async(index, file, cancel)
        pause = threading.Event()
        for _ in range(3000):
            done, count = lc.import_poll(job)
            if done:
                return count
            pause.wait(0.01)
        raise AssertionError("the import did not finish")

    file = os.path.join(work, "rows.jsonl")
    with open(file, "w", encoding="utf-8") as rows:
        rows.writelines(json.dumps({"body": f"imported {number}"}) + "\n" for number in range(1000))
    assert run(file) == 1000
    lc.index_commit(index, True)
    searcher = lc.index_acquire_searcher(index)
    assert lc.searcher_count(searcher, lc.term_query_new("body", "imported")) == 1000
    assert lc.searcher_count(searcher, lc.match_all_docs_query_new()) == 1000 + 2 * len(bad_lines)
    lc.free(searcher)
    for bad in bad_lines:
        with open(file + ".bad", "wb") as rows:
            rows.write(b'{"body":"four"}\n\n' + bad + b'\n')
        try:
            run(file + ".bad")
        except LeanCorpusError as error:
            assert error.status == lc.STATUS_INVALID_ARGUMENT, (bad, error)
        else:
            raise AssertionError(bad)
    cancel = lc.cancel_new()
    lc.cancel_trigger(cancel)
    for name, arguments in (("CANCELLED", (file, cancel)), ("NOT_FOUND", (file + ".missing",))):
        try:
            run(*arguments)
        except LeanCorpusError as error:
            assert error.status == lc.constants["STATUS_" + name], error
        else:
            raise AssertionError(name)
    lc.close(index)


def test_close(index):
    """Closing waits for searchers, gives up when asked, and can be repeated."""
    searcher = lc.index_acquire_searcher(index)
    lc.fails("TIMEOUT", "index_close", index, 100)
    lc.fails("INVALID_STATE", "free", index)
    assert lc.searcher_generation(searcher) >= 1
    lc.free(searcher)
    lc.close(index)
    lc.fails("INVALID_HANDLE", "index_refresh", index)


def test_failed_close(work):
    """A close that fails reports it once and frees the handle, because it cannot be repeated."""
    if os.name == "nt" or os.geteuid() == 0:
        return  # Neither can take away its own right to write by changing a mode.
    path = os.path.join(work, "failed-close")
    index = lc.index_open(path, lc.INDEX_CREATION_CREATE_NEW, READ_WRITE, None)
    before = lc.live_handles()
    os.chmod(path, 0o500)
    try:
        try:
            for _ in range(200):
                lc.index_add_json_lines(index, b'{"body":"common"}\n' * 1000, 0)
        except LeanCorpusError:
            pass  # The segment could not be written.
        else:
            raise AssertionError("no segment was written")
        try:
            lc.index_close(index, -1)
        except LeanCorpusError as error:
            assert error.status == lc.constants["STATUS_IO"], error
        else:
            raise AssertionError("the close succeeded")
    finally:
        os.chmod(path, 0o700)
    lc.opened.remove(index)
    assert lc.live_handles() == before - 1
    lc.fails("INVALID_HANDLE", "index_close", index, -1)


def test_threads(work):
    """Searchers are freed while other threads use them. Every search is right or is refused as stale."""
    index = lc.index_open(os.path.join(work, "threads"), lc.INDEX_CREATION_CREATE_NEW, READ_WRITE, None)
    rows = b'{"body":"common"}\n' * 5000
    assert lc.index_add_json_lines(index, rows, 0) == 5000
    lc.index_commit(index, True)
    query, stop = lc.term_query_new("body", "common"), threading.Event()
    shared, outcomes = [lc.index_acquire_searcher(index)], collections.Counter()

    def loop():
        seen, count = collections.Counter(), c.c_int32()
        while not stop.is_set():
            count.value = 0
            status = lc.native.lc_searcher_count(shared[0], query, c.addressof(count), None)
            seen["right" if (status, count.value) == (0, 5000) else "stale" if status == lc.STATUS_INVALID_HANDLE else "wrong"] += 1
        outcomes.update(seen)

    threads = [threading.Thread(target=loop) for _ in range(3)]
    for thread in threads:
        thread.start()
    try:
        for _ in range(50):
            assert lc.index_add_json_lines(index, b'{"other":"x"}', 0) == 1
            lc.index_commit(index, True)
            previous, shared[0] = shared[0], lc.index_acquire_searcher(index)
            lc.free(previous)
    finally:
        stop.set()
        for thread in threads:
            thread.join()
    assert outcomes["right"] > 0 and outcomes["wrong"] == 0, outcomes
    lc.free(shared[0])
    lc.close(index)


def test_backup(documents):
    """A restored backup passes the deep check and answers as the original did."""
    backup, restored = os.path.join(work, "backup"), os.path.join(work, "restored")
    lc.index_backup_backup(path, backup, None)
    lc.index_backup_restore([backup], restored, None)
    options = lc.index_check_options_new()
    lc.index_check_options_set_deep(options, True)
    result = lc.index_validator_check(lc.m_map_directory_new(restored), options)
    issues = lc.items(lc.index_check_result_get_issues(result)) if not lc.index_check_result_get_is_healthy(result) else []
    assert not issues, len(issues)
    index = lc.index_open(restored, lc.INDEX_CREATION_OPEN_EXISTING, READ_ONLY, None)
    searcher = lc.index_acquire_searcher(index)
    assert lc.searcher_count(searcher, lc.range_query_new("length", 0, 1e9, True, True)) == len(documents)
    lc.free(searcher)
    lc.close(index)


QUERIES = ("segment", "+segment +merge", "segment -merge", '"write lock"', '"index commit"~3', "comp*", "s?gment", "segmnt~1",
           "(codec OR postings) AND format", "vector^2 search", "\u00e9", "section:articles", "body:native +section:articles")


def write_results(searcher):
    lc.fails("PARSE", "query_parse", "body", "(open", None)
    with open(os.path.join(work, "results.tsv"), "w", encoding="utf-8", newline="\n") as file:
        for text in QUERIES:
            total, hits = search(searcher, lc.query_parse("body", text, None), 50)
            file.write("\t".join([text, str(total), " ".join(f"{document}:{score!r}" for document, score in hits)]) + "\n")


documents = list(read_documents())
index = test_open()
for document in documents:
    add(index, document)
lc.index_commit(index, True)
searcher = lc.index_acquire_searcher(index)
test_queries(searcher, documents)
test_order(searcher, documents)
test_facets_and_aggregations(searcher, documents)
test_vectors(searcher, documents)
lc.free(searcher)
test_calling_rules(index)
test_fork()
test_changes(index, documents)
test_close(index)
index = lc.index_open(path, lc.INDEX_CREATION_OPEN_EXISTING, READ_ONLY, None)
searcher = lc.index_acquire_searcher(index)
write_results(searcher)
lc.free(searcher)
lc.close(index)
test_backup(documents)
test_json_and_imports(work)
test_failed_close(work)
test_threads(work)
lc.free_all()
assert lc.live_handles() == 0, lc.live_handles()
print(f"{len(documents)} documents, {len(QUERIES)} shared queries, no open handles")
