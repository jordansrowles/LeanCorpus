/* Prints a line of a text file, or the lines that contain some text.
 *
 *   lines <file>                 the number of lines, the size and the longest line
 *   lines <file> <number>        that line
 *   lines <file> find <text>     the number and text of each match
 */
#include "lines.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* Every call returns a status. The error handle has the message, and the caller frees both.
 * This takes the address of the handle because C may read an argument before it makes the call in another one. */
static int failed(int32_t status, lines_error **error) {
    lines_buffer message = {NULL, 0};
    if (status == LINES_STATUS_OK) return 0;
    if (*error) lines_error_message(*error, &message, NULL);
    fprintf(stderr, "lines: %s (status %d)\n", message.data ? message.data : "unknown error", status);
    lines_buffer_free(&message, NULL);
    lines_free(*error, NULL);
    *error = NULL;
    return 1;
}

static int print_line(lines_file *file, int32_t number) {
    lines_error *error = NULL;
    lines_buffer text;
    if (failed(lines_file_get_line(file, number, &text, &error), &error)) return 1;
    /* Text is UTF-8 with a length. It can contain zero bytes, so do not print it as a C string. */
    fwrite(text.data, 1, text.len, stdout);
    putchar('\n');
    return failed(lines_buffer_free(&text, &error), &error);
}

static int print_summary(lines_file *file) {
    lines_error *error = NULL;
    lines_summary summary = {sizeof(lines_summary), 0, 0, 0, 0};
    if (failed(lines_file_summarise(file, &summary, &error), &error)) return 1;
    printf("%d lines, %lld bytes, longest is line %d with %d bytes\n",
           summary.lines, (long long)summary.bytes, summary.longest_line, summary.longest_line_bytes);
    return 0;
}

static int print_matches(lines_file *file, const char *text) {
    lines_error *error = NULL;
    lines_list *list;
    int32_t *numbers = NULL;
    int32_t count = 0;
    size_t written = 0;
    int result;
    if (failed(lines_file_find(file, text, LINES_NTS, NULL, &list, &error), &error)) return 1;
    result = failed(lines_list_count(list, &count, &error), &error);
    if (!result && count == 0) {
        fprintf(stderr, "lines: no match\n");
        result = 1;
    }
    if (!result && !(numbers = (int32_t *)malloc((size_t)count * sizeof *numbers))) {
        fprintf(stderr, "lines: out of memory\n");
        result = 1;
    }
    /* One call copies the whole list, which is much faster than a call for each number. */
    if (!result) result = failed(lines_list_copy_int(list, numbers, (size_t)count, &written, &error), &error);
    for (size_t i = 0; !result && i < written; i++) {
        printf("%d: ", numbers[i]);
        result = print_line(file, numbers[i]);
    }
    free(numbers);
    return failed(lines_free(list, &error), &error) || result;
}

int main(int argc, char **argv) {
    lines_error *error = NULL;
    lines_file *file;
    int result;
    if (argc < 2 || argc > 4 || (argc == 4 && strcmp(argv[2], "find") != 0)) {
        fprintf(stderr, "usage: lines <file> [<number> | find <text>]\n");
        return 2;
    }
    if (failed(lines_file_open(argv[1], LINES_NTS, NULL, &file, &error), &error)) return 1;
    result = argc == 2 ? print_summary(file) : argc == 3 ? print_line(file, (int32_t)strtol(argv[2], NULL, 10)) : print_matches(file, argv[3]);
    /* Freeing the handle closes the file. */
    return failed(lines_free(file, &error), &error) || result;
}
