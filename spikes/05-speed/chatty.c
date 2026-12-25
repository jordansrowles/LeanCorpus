/* The same top-10 search through the whole-engine library, one object at a time, as automatic projection exposes it. */
#define _GNU_SOURCE
#include "leancorpus.h"
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#define OK(call) do { if (call) { printf("failed line %d\n", __LINE__); exit(1); } } while (0)
static double us(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e6 + t.tv_nsec / 1e3; }
static int cmp(const void *a, const void *b) { double x = *(double *)a, y = *(double *)b; return x < y ? -1 : x > y; }
int main(int argc, char **argv) {
    lc_index *ix; lc_searcher *own; lc_query *q; OK(lc_index_open(argv[1], LC_NTS, NULL, &ix, NULL));
    lc_searcher_lease *lease; OK(lc_index_acquire_searcher_with_(ix, &lease, NULL)); lc_index_searcher *s; OK(lc_searcher_lease_get_searcher(lease, &s, NULL));
    OK(lc_index_acquire_searcher(ix, &own, NULL));
    OK(lc_query_parse("body", LC_NTS, "w5 AND w90", LC_NTS, NULL, &q, NULL));
    static double a[1000], b[1000]; long sum = 0; int calls = 0;
    for (int k = 0; k < 1000; k++) {
        double t = us(); lc_hit hits[10]; lc_search_result r = {sizeof r, 0, 0, 0}; OK(lc_searcher_search(own, q, NULL, hits, 10, NULL, &r, NULL)); for (int i = 0; i < r.hit_count; i++) sum += hits[i].doc_id; a[k] = us() - t;
        t = us(); calls = 0; lc_top_docs *top; lc_list *docs; int32_t n, id; float score;
        OK(lc_index_searcher_search_with_query_top_n(s, q, 10, &top, NULL)); OK(lc_top_docs_get_score_docs(top, &docs, NULL)); OK(lc_list_count(docs, &n, NULL)); calls += 3;
        for (int i = 0; i < n; i++) { lc_object *d; OK(lc_list_get_object(docs, i, &d, NULL)); OK(lc_score_doc_get_doc_id((lc_score_doc *)d, &id, NULL)); OK(lc_score_doc_get_score((lc_score_doc *)d, &score, NULL)); sum -= id; lc_free(d, NULL); calls += 4; }
        lc_free(docs, NULL); lc_free(top, NULL); calls += 2; b[k] = us() - t;
    }
    qsort(a, 1000, sizeof *a, cmp); qsort(b, 1000, sizeof *b, cmp);
    printf("bulk: 1 call, median %.1f us, best %.1f us\nobject by object: %d calls, median %.1f us, best %.1f us (same documents: %s)\n", a[500], a[0], calls, b[500], b[0], sum == 0 ? "yes" : "no");
    return 0;
}
