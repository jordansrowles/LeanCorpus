/* End-to-end use of the generated header from plain C: index, search, fetch, errors, misuse, cancellation, close. */
#define _GNU_SOURCE
#include "leancorpus.h"
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static int failures;
#define CHECK(c) do { if (!(c)) { failures++; printf("FAILED line %d: %s\n", __LINE__, #c); } } while (0)
#define OK(call) do { lc_error *e_ = NULL; int32_t s_ = (call); if (s_) { failures++; show(__LINE__, #call, s_, e_); } } while (0)
#define E &e_
#define EXPECT(call, wanted) do { e = NULL; int32_t s_ = (call); CHECK(expect(s_, e, text, sizeof text) == (wanted)); } while (0)
static void show(int line, const char *what, int32_t status, lc_error *e) {
    lc_buffer m = {0};
    if (e) lc_error_message(e, &m, NULL);
    printf("FAILED line %d: %s -> %d %s\n", line, what, status, m.data ? m.data : "(no message)");
    lc_buffer_free(&m, NULL);
    lc_free(e, NULL);
}
static int32_t expect(int32_t status, lc_error *e, char *text, size_t n) {
    lc_buffer m = {0};
    if (e) { lc_error_message(e, &m, NULL); snprintf(text, n, "%s", m.data); lc_buffer_free(&m, NULL); lc_free(e, NULL); }
    return status;
}
static double ms(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e3 + t.tv_nsec / 1e6; }

struct shared { lc_searcher *searcher; lc_query *query; int32_t total; int bad; };
static void *search_loop(void *p) {
    struct shared *s = p;
    for (int i = 0; i < 2000; i++) {
        lc_hit hits[10]; lc_search_result r = {sizeof r, 0, 0, 0};
        if (lc_searcher_search(s->searcher, s->query, NULL, hits, 10, NULL, &r, NULL) || r.total_hits != s->total) __sync_fetch_and_add(&s->bad, 1);
    }
    return NULL;
}

int main(int argc, char **argv) {
    if (argc < 2) return 2;
    char text[512];
    const char *path = argv[1];
    uint32_t version;
    double start = ms();
    /* The very first call into the library goes through a generated wrapper that reaches stackalloc code. */
    OK(lc_abi_version(&version, E));
    printf("abi %u.%u, first call %.1f ms\n", version >> 16, version & 0xffff, ms() - start);

    /* Projected options with init-only setters. */
    lc_open_options *options; lc_writer_config *config; lc_index *index;
    OK(lc_open_options_new(&options, E));
    OK(lc_open_options_set_creation(options, LC_LEAN_CORPUS_INDEX_CREATION_OPEN_OR_CREATE, E));
    OK(lc_writer_config_new(&config, E));
    OK(lc_writer_config_set_ram_buffer_size_mb(config, 64, E));
    OK(lc_open_options_set_writer_config(options, config, E));
    OK(lc_index_open(path, LC_NTS, options, &index, E));

    /* A document built field by field, then many as JSON lines. */
    lc_document *doc; lc_text_field *title; lc_int64_field *year;
    OK(lc_document_new(&doc, E));
    OK(lc_text_field_new("title", LC_NTS, "Caf\xc3\xa9 society", LC_NTS, &title, E));
    OK(lc_int64_field_new("year", LC_NTS, 1923, &year, E));
    OK(lc_document_add(doc, (lc_field *)title, E));
    OK(lc_document_add(doc, (lc_field *)year, E));
    OK(lc_index_add(index, doc, E));
    lc_free(title, NULL); lc_free(year, NULL); lc_free(doc, NULL);

    int n = 20000; char *json = malloc((size_t)n * 96), *w = json;
    for (int i = 0; i < n; i++) w += sprintf(w, "{\"id\":\"d%d\",\"title\":\"quick brown fox number %d%s\",\"year\":%d}\n", i, i, i % 7 ? "" : " lazy", 1900 + i % 120);
    int64_t added; start = ms();
    lc_json_mapping *mapping; OK(lc_json_mapping_new(&mapping, E));
    OK(lc_json_mapping_set_string_field_max_length(mapping, 0, E)); /* index every string as text */
    OK(lc_index_add_json_lines(index, (uint8_t *)json, (size_t)(w - json), mapping, &added, E));
    lc_free(mapping, NULL);
    CHECK(added == n);
    OK(lc_index_commit(index, true, E));
    printf("indexed %lld JSON documents in %.0f ms\n", (long long)added, ms() - start);
    free(json);

    lc_searcher *searcher; lc_term_query *lazy; lc_term_query *brown; lc_boolean_query_builder *builder; lc_boolean_query *both;
    OK(lc_index_acquire_searcher(index, &searcher, E));
    OK(lc_term_query_new("title", LC_NTS, "lazy", LC_NTS, &lazy, E));
    OK(lc_term_query_new("title", LC_NTS, "brown", LC_NTS, &brown, E));
    OK(lc_boolean_query_builder_new(&builder, E));
    lc_boolean_query_builder *same; /* the fluent return value is a second handle to the same builder */
    OK(lc_boolean_query_builder_add(builder, (lc_query *)lazy, LC_OCCUR_MUST, &same, E)); lc_free(same, NULL);
    OK(lc_boolean_query_builder_add(builder, (lc_query *)brown, LC_OCCUR_MUST, &same, E)); lc_free(same, NULL);
    OK(lc_boolean_query_builder_build(builder, &both, E));
    lc_hit hits[10]; lc_search_result found = {sizeof found, 0, 0, 0};
    OK(lc_searcher_search(searcher, (lc_query *)both, NULL, hits, 10, NULL, &found, E));
    CHECK(found.hit_count == 10 && found.total_hits == (n + 6) / 7);

    int32_t ids[10]; for (int i = 0; i < 10; i++) ids[i] = hits[i].doc_id;
    lc_buffer stored; lc_str wanted[1] = {{"title", LC_NTS}};
    OK(lc_searcher_fetch_json(searcher, ids, 10, wanted, 1, &stored, E));
    CHECK(strstr(stored.data, "lazy") && !strstr(stored.data, "\"id\""));
    OK(lc_buffer_free(&stored, E));

    lc_query *parsed; int32_t count;
    OK(lc_query_parse("title", LC_NTS, "caf\xc3\xa9 AND society", LC_NTS, NULL, &parsed, E));
    OK(lc_searcher_count(searcher, parsed, &count, E));
    CHECK(count == 1);

    /* Errors carry a status and a message, and nothing escapes. */
    lc_error *e = NULL; lc_query *bad = NULL;
    EXPECT(lc_query_parse("title", LC_NTS, "(open", LC_NTS, NULL, &bad, &e), LC_STATUS_PARSE); printf("parse: %s\n", text);
    EXPECT(lc_query_parse("title", LC_NTS, "\xff\xfe", 2, NULL, &bad, &e), LC_STATUS_INVALID_ARGUMENT); printf("utf-8: %s\n", text);
    lc_index *second = NULL; EXPECT(lc_index_open(path, LC_NTS, options, &second, &e), LC_STATUS_LOCKED); printf("second open: %s\n", text);
    EXPECT(lc_index_open("/nonexistent/x", LC_NTS, NULL, &second, &e), LC_STATUS_NOT_FOUND);
    EXPECT(lc_searcher_search(searcher, (lc_query *)searcher, NULL, hits, 10, NULL, &found, &e), LC_STATUS_INVALID_HANDLE); printf("wrong type: %s\n", text);
    EXPECT(lc_searcher_count(searcher, NULL, &count, &e), LC_STATUS_INVALID_ARGUMENT);
    EXPECT(lc_searcher_count(searcher, (lc_query *)0x7f1234567890, &count, &e), LC_STATUS_INVALID_HANDLE); printf("wild pointer: %s\n", text);
    lc_query *stale = parsed; OK(lc_free(parsed, E));
    lc_term_query *reuse; OK(lc_term_query_new("title", LC_NTS, "x", LC_NTS, &reuse, E));
    EXPECT(lc_searcher_count(searcher, stale, &count, &e), LC_STATUS_INVALID_HANDLE); printf("use after free: %s\n", text);
    CHECK(lc_free(stale, NULL) == LC_STATUS_INVALID_HANDLE);
    lc_free(reuse, NULL);

    /* An old caller with a shorter struct, and a newer one with a field this version lacks. */
    struct { lc_search_options base; int64_t future; } newer = {{sizeof newer, 0, 0}, 0};
    lc_search_options older = {8, 5000, 0};
    OK(lc_searcher_search(searcher, (lc_query *)both, &older, hits, 10, NULL, &found, E));
    OK(lc_searcher_search(searcher, (lc_query *)both, &newer.base, hits, 10, NULL, &found, E));
    newer.future = 1; CHECK(lc_searcher_search(searcher, (lc_query *)both, &newer.base, hits, 10, NULL, &found, NULL) == LC_STATUS_UNSUPPORTED);

    lc_cancel *cancel; OK(lc_cancel_new(&cancel, E)); OK(lc_cancel_trigger(cancel, E));
    CHECK(lc_searcher_search(searcher, (lc_query *)both, NULL, hits, 10, cancel, &found, NULL) == LC_STATUS_CANCELLED);
    lc_free(cancel, NULL);

    /* One searcher and one query shared by eight C threads. */
    struct shared s = {searcher, (lc_query *)both, found.total_hits, 0}; OK(lc_searcher_count(searcher, (lc_query *)both, &s.total, E));
    pthread_t t[8]; start = ms();
    for (int i = 0; i < 8; i++) pthread_create(&t[i], NULL, search_loop, &s);
    for (int i = 0; i < 8; i++) pthread_join(t[i], NULL);
    printf("16000 searches on 8 threads in %.0f ms, wrong %d\n", ms() - start, s.bad); CHECK(s.bad == 0);

    /* Close while a searcher is open: times out, stays usable, then succeeds. */
    start = ms(); CHECK(lc_index_close(index, 200, NULL) == LC_STATUS_TIMEOUT); printf("close with an open searcher gave up after %.0f ms\n", ms() - start);
    CHECK(lc_free(index, NULL) == LC_STATUS_INVALID_STATE);
    OK(lc_searcher_count(searcher, (lc_query *)both, &count, E));
    OK(lc_free(searcher, E));
    OK(lc_index_close(index, -1, E));
    lc_free(lazy, NULL); lc_free(brown, NULL); lc_free(builder, NULL); lc_free(both, NULL); lc_free(options, NULL); lc_free(config, NULL);
    int32_t live; OK(lc_live_handles(&live, E)); CHECK(live == 0);
    printf("%s, live handles %d\n", failures ? "FAILED" : "all checks passed", live);
    return failures != 0;
}
