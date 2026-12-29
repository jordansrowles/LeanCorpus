/* Compiles the whole header as C11 and as C++17, then indexes, searches and closes. Usage: engine <empty folder> */
#include "leancorpus_native.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* Reports a failed call with the engine's own message, then stops. */
static void check(int32_t status, int32_t expected, lc_error *error, int line) {
    lc_buffer message = {NULL, 0};
    if (status == expected) {
        if (error) lc_free(error, NULL);
        return;
    }
    if (error) lc_error_message(error, &message, NULL);
    fprintf(stderr, "line %d: status %d, expected %d: %s\n", line, status, expected, message.data ? message.data : "");
    exit(1);
}

#define FAILS(expected, call) do { lc_error *error = NULL; int32_t status_ = (call); check(status_, expected, error, __LINE__); } while (0)
#define OK(call) FAILS(LC_STATUS_OK, call)
#define TRUE_(condition) do { if (!(condition)) { fprintf(stderr, "line %d: %s\n", __LINE__, #condition); exit(1); } } while (0)

static bool first_only(void *context, int32_t document, float score) {
    *(int32_t *)context = document;
    return score < 0;
}

int main(int argc, char **argv) {
    static const char rows[] = "{\"body\":\"segment merge\"}\n{\"body\":\"segment\"}\n{\"body\":\"postings\"}\n";
    lc_index *index;
    lc_searcher *searcher, *stale;
    lc_term_query *term;
    lc_query *parsed = NULL;
    lc_hit hits[8];
    lc_search_result result = {sizeof(lc_search_result), 0, 0, 0};
    lc_buffer value;
    lc_guid id;
    int64_t added;
    int32_t count, visited, live;

    TRUE_(argc == 2);
    FAILS(LC_STATUS_NOT_FOUND, lc_index_open(argv[1], LC_NTS, LC_INDEX_CREATION_OPEN_EXISTING, LC_INDEX_OPEN_MODE_READ_WRITE, NULL, &index, &error));
    OK(lc_index_open(argv[1], LC_NTS, LC_INDEX_CREATION_OPEN_OR_CREATE, LC_INDEX_OPEN_MODE_READ_WRITE, NULL, &index, &error));
    OK(lc_index_get_runtime_id(index, &id, &error));
    OK(lc_index_add_json_lines(index, (const uint8_t *)rows, sizeof rows - 1, 0, &added, &error));
    TRUE_(added == 3);
    OK(lc_index_commit(index, true, &error));

    OK(lc_index_acquire_searcher(index, &searcher, &error));
    OK(lc_term_query_new("body", LC_NTS, "segment", LC_NTS, &term, &error));
    OK(lc_searcher_search(searcher, (lc_query *)term, NULL, hits, 8, NULL, &result, &error));
    TRUE_(result.struct_size == sizeof result && result.total_hits == 2 && result.hit_count == 2 && !result.is_partial);
    TRUE_(hits[0].score >= hits[1].score && hits[1].score > 0);
    OK(lc_searcher_visit(searcher, (lc_query *)term, 8, first_only, &visited, &count, &error));
    TRUE_(count == 1 && visited == hits[0].doc_id);
    OK(lc_searcher_stored_value(searcher, hits[0].doc_id, "body", LC_NTS, &value, &error));
    TRUE_(value.len == 7 && !memcmp(value.data, "segment", 7));
    OK(lc_buffer_free(&value, &error));
    OK(lc_searcher_stored_value(searcher, hits[0].doc_id, "missing", LC_NTS, &value, &error));
    TRUE_(value.data == NULL);

    FAILS(LC_STATUS_PARSE, lc_query_parse("body", LC_NTS, "(open", LC_NTS, NULL, &parsed, &error));
    TRUE_(parsed == NULL);
    FAILS(LC_STATUS_INVALID_HANDLE, lc_searcher_count(searcher, (lc_query *)searcher, &count, &error));
    FAILS(LC_STATUS_TIMEOUT, lc_index_close(index, 50, &error));
    FAILS(LC_STATUS_INVALID_STATE, lc_free(index, &error));
    stale = searcher;
    OK(lc_free(searcher, &error));
    FAILS(LC_STATUS_INVALID_HANDLE, lc_searcher_count(stale, (lc_query *)term, &count, &error));
    FAILS(LC_STATUS_INVALID_HANDLE, lc_free(stale, &error));
    OK(lc_index_close(index, 10000, &error));
    OK(lc_free(term, &error));
    OK(lc_live_handles(&live, &error));
    TRUE_(live == 0);
    puts("The C API works.");
    return 0;
}
