// Usage: lifetime <empty folder> [seconds]. Frees handles that other threads are using, and checks what failures report.
#include "leancorpus.h"
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define OK(call) do { int32_t s_ = (call); if (s_) { fprintf(stderr, "line %d: status %d\n", __LINE__, s_); exit(1); } } while (0)
#define CHECK(x) do { if (!(x)) { fprintf(stderr, "line %d: %s\n", __LINE__, #x); exit(1); } } while (0)

static _Atomic(lc_searcher *) shared;
static lc_query *query;
static atomic_bool stop;
static atomic_long worked, stale, other, wrong;
static int32_t expected;

static void *search(void *unused) {
    (void)unused;
    lc_hit hits[10];
    while (!atomic_load(&stop)) {
        lc_search_result result = {.struct_size = sizeof result};
        int32_t status = lc_searcher_search(atomic_load(&shared), query, NULL, hits, 10, NULL, &result, NULL);
        if (status == LC_STATUS_OK) { atomic_fetch_add(&worked, 1); if (result.total_hits != expected) atomic_fetch_add(&wrong, 1); }
        // The searcher was freed between reading the pointer and the call. Nothing has started, so this is correct.
        else if (status == LC_STATUS_INVALID_HANDLE) atomic_fetch_add(&stale, 1);
        else atomic_fetch_add(&other, 1);
    }
    return NULL;
}

static void add(lc_index *index, const char *json, int64_t count) {
    int64_t added = -1;
    OK(lc_index_add_json_lines(index, (const uint8_t *)json, strlen(json), NULL, &added, NULL));
    CHECK(added == count);
}

int main(int argc, char **argv) {
    CHECK(argc > 1);
    lc_index *index = NULL;
    lc_open_options *options;
    OK(lc_open_options_new(&options, NULL));

    // No index to open is "not found", with or without the folder.
    CHECK(lc_index_open(argv[1], LC_NTS, NULL, &index, NULL) == LC_STATUS_NOT_FOUND);
    CHECK(lc_index_open(argv[1], LC_NTS, options, &index, NULL) == LC_STATUS_NOT_FOUND);
    CHECK(lc_index_open("/nonexistent/x", LC_NTS, NULL, &index, NULL) == LC_STATUS_NOT_FOUND);
    CHECK(lc_index_open("", LC_NTS, NULL, &index, NULL) == LC_STATUS_INVALID_ARGUMENT);
    OK(lc_open_options_set_creation(options, LC_INDEX_CREATION_OPEN_OR_CREATE, NULL));
    OK(lc_open_options_set_mode(options, LC_INDEX_OPEN_MODE_READ_ONLY, NULL));
    CHECK(lc_index_open(argv[1], LC_NTS, options, &index, NULL) == LC_STATUS_NOT_FOUND);
    OK(lc_open_options_set_mode(options, LC_INDEX_OPEN_MODE_READ_WRITE, NULL));
    OK(lc_index_open(argv[1], LC_NTS, options, &index, NULL));
    OK(lc_free(options, NULL));

    // A failed bulk add still says how many documents went in.
    const char *bad = "{\"a\":\"x\"}\n\n{\"a\":\"x\"}\n{bad\n{\"a\":\"x\"}\n";
    int64_t added = -1;
    lc_error *error = NULL;
    CHECK(lc_index_add_json_lines(index, (const uint8_t *)bad, strlen(bad), NULL, &added, &error) == LC_STATUS_INVALID_ARGUMENT);
    CHECK(added == 2 && error != NULL);
    OK(lc_free(error, NULL));
    OK(lc_index_commit(index, true, NULL));
    lc_searcher *searcher;
    lc_term_query *term;
    OK(lc_index_acquire_searcher(index, &searcher, NULL));
    OK(lc_term_query_new("a", LC_NTS, "x", LC_NTS, &term, NULL));
    OK(lc_searcher_count(searcher, (lc_query *)term, &expected, NULL));
    CHECK(expected == 2);
    OK(lc_free(term, NULL));
    OK(lc_free(searcher, NULL));

    // Free the last use of a searcher while other threads are searching with it.
    enum { DOCUMENTS = 20000 };
    char *json = malloc(DOCUMENTS * 20 + 1), *end = json;
    for (int i = 0; i < DOCUMENTS; i++) end += sprintf(end, "{\"body\":\"common\"}\n");
    add(index, json, DOCUMENTS);
    OK(lc_index_commit(index, true, NULL));
    OK(lc_term_query_new("body", LC_NTS, "common", LC_NTS, &term, NULL));
    query = (lc_query *)term;
    OK(lc_index_acquire_searcher(index, &searcher, NULL));
    OK(lc_searcher_count(searcher, query, &expected, NULL));
    CHECK(expected == DOCUMENTS);
    atomic_store(&shared, searcher);
    pthread_t threads[3];
    for (int i = 0; i < 3; i++) CHECK(pthread_create(&threads[i], NULL, search, NULL) == 0);
    time_t until = time(NULL) + (argc > 2 ? atoi(argv[2]) : 5);
    long freed = 0;
    for (; time(NULL) < until; freed++) {
        lc_searcher *next;
        add(index, "{\"other\":\"x\"}", 1);
        OK(lc_index_commit(index, true, NULL));
        OK(lc_index_acquire_searcher(index, &next, NULL));
        OK(lc_free(atomic_exchange(&shared, next), NULL));
    }
    // Closing waits for the searches that are still running, and then for this searcher.
    OK(lc_free(atomic_load(&shared), NULL));
    OK(lc_index_close(index, 10000, NULL));
    atomic_store(&stop, true);
    for (int i = 0; i < 3; i++) pthread_join(threads[i], NULL);
    printf("searchers freed %ld, searches %ld, wrong %ld, stale handle %ld, failed %ld\n", freed, worked, wrong, stale, other);
    CHECK(worked > 0 && wrong == 0 && other == 0);

    OK(lc_free(term, NULL));
    int32_t live;
    OK(lc_live_handles(&live, NULL));
    CHECK(live == 0);
    free(json);
    puts("lifetimes ok, live handles 0");
}
