/* bench <index-directory> [build]: times the same queries the managed harness runs. Prints query, median and best in microseconds. */
#define _GNU_SOURCE
#include "leancorpus.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#define OK(call) do { lc_error *e_ = NULL; if (call) { lc_buffer m; lc_error_message(e_, &m, NULL); fprintf(stderr, "%d: %s\n", __LINE__, m.data); exit(1); } } while (0)
#define E &e_
static double us(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e6 + t.tv_nsec / 1e3; }
static int cmp(const void *a, const void *b) { double x = *(double *)a, y = *(double *)b; return x < y ? -1 : x > y; }
int main(int argc, char **argv) {
    lc_open_options *o; lc_index *ix; OK(lc_open_options_new(&o, E)); OK(lc_open_options_set_creation(o, LC_LEAN_CORPUS_INDEX_CREATION_OPEN_OR_CREATE, E));
    OK(lc_index_open(argv[1], LC_NTS, o, &ix, E));
    if (argc > 2) {
        enum { N = 200000 }; char *json = malloc(N * 160L), *w = json; unsigned r = 42;
        for (int i = 0; i < N; i++) { w += sprintf(w, "{\"body\":\"common"); for (int k = 0; k < 12; k++) { r = r * 1103515245 + 12345; unsigned v = (r >> 16) & 0x7fff; w += sprintf(w, " w%u", (v * v) >> 17); } w += sprintf(w, "\"}\n"); }
        lc_json_mapping *m; int64_t added; OK(lc_json_mapping_new(&m, E)); OK(lc_json_mapping_set_string_field_max_length(m, 0, E));
        double s = us(); OK(lc_index_add_json_lines(ix, (uint8_t *)json, (size_t)(w - json), m, &added, E)); OK(lc_index_commit(ix, true, E)); printf("built %lld documents in %.1f s\n", (long long)added, (us() - s) / 1e6);
        lc_free(m, NULL); OK(lc_index_close(ix, -1, E)); return 0;
    }
    lc_searcher *sr; OK(lc_index_acquire_searcher(ix, &sr, E));
    const char *q[] = {"common", "w5", "w5 AND w90", "w1 OR w2 OR w3 OR w4", "\"common w5\"", "w77*"};
    for (int i = 0; i < 6; i++) {
        lc_query *query; OK(lc_query_parse("body", LC_NTS, q[i], LC_NTS, NULL, &query, E));
        lc_hit hits[10]; lc_search_result res = {sizeof res, 0, 0, 0}; double t[1200]; int n = 0;
        for (int k = 0; k < 20; k++) OK(lc_searcher_search(sr, query, NULL, hits, 10, NULL, &res, E));
        double stop = us() + 0.5e6;
        while (n < 1200 && (n < 30 || us() < stop)) { double s = us(); lc_searcher_search(sr, query, NULL, hits, 10, NULL, &res, NULL); t[n++] = us() - s; }
        qsort(t, n, sizeof *t, cmp); printf("%-24s %8.1f %8.1f  hits %d first %d\n", q[i], t[n / 2], t[0], res.total_hits, hits[0].doc_id); lc_free(query, NULL);
    }
    int32_t v; double s = us(); for (int k = 0; k < 2000000; k++) lc_live_handles(&v, NULL); printf("%-24s %8.4f\n", "(empty call)", (us() - s) / 2e6);
    lc_term_query *tq; s = us(); for (int k = 0; k < 500000; k++) { lc_term_query_new("body", 4, "w5", 2, &tq, NULL); lc_free(tq, NULL); } printf("%-24s %8.4f\n", "(create+free a query)", (us() - s) / 5e5);
    lc_free(sr, NULL); lc_free(o, NULL); return lc_index_close(ix, -1, NULL);
}
