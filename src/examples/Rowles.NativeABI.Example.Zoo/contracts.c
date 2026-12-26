#define _POSIX_C_SOURCE 200809L
#include "zoo.h"
#include <assert.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <time.h>
#endif
#include <stdio.h>

#define OK(call) assert((call) == ZOO_STATUS_OK)

static int32_t add(void *context, int32_t value) {
    return *(int32_t *)context + value;
}

static void count(int amount, int expected) {
    zoo_cancel *cancel;
    zoo_count *task;
    OK(zoo_cancel_new(&cancel, NULL));
    if (expected == ZOO_STATUS_CANCELLED) OK(zoo_cancel_trigger(cancel, NULL));
    OK(zoo_feed_count_async(amount, cancel, &task, NULL));
    bool ready = false;
    int32_t value = -1, status = 0;
    for (int i = 0; i < 5000; ++i) {
        status = zoo_count_poll(task, &ready, &value, NULL);
        if (ready || status) break;
#ifdef _WIN32
        Sleep(1);
#else
        const struct timespec delay = {0, 1000000};
        nanosleep(&delay, NULL);
#endif
    }
    assert(status == expected);
    if (!status) assert(ready && value == amount);
    OK(zoo_free(task, NULL));
    assert(zoo_count_poll(task, &ready, &value, NULL) == ZOO_STATUS_INVALID_HANDLE);
    OK(zoo_free(cancel, NULL));
}

// Frees the ticket that the running call is using, then opens another ticket.
static int32_t free_ticket(void *context, int32_t value) {
    zoo_ticket *next;
    OK(zoo_free(*(zoo_ticket **)context, NULL));
    assert(zoo_free(*(zoo_ticket **)context, NULL) == ZOO_STATUS_INVALID_HANDLE);
    OK(zoo_ticket_new(&next, NULL));
    OK(zoo_free(next, NULL));
    return value;
}

static double scale(void *context, double weight, size_t count) {
    assert(context == NULL);
    return weight * count;
}

int main(void) {
    int32_t major, minor, patch;
    OK(zoo_abi_version(&major, &minor, &patch, NULL));
    assert(major == 0 && minor == 1 && patch == 0);
    double weight;
    OK(zoo_adjust(scale, NULL, &weight, NULL));
    assert(weight == 10);
    int64_t interval;
    OK(zoo_interval(INT64_C(9007199254740993), &interval, NULL));
    assert(interval == INT64_C(9007199254740993));
    assert(zoo_interval(INT64_MAX, &interval, NULL) == ZOO_STATUS_INVALID_ARGUMENT);
    zoo_guid id, copy;
    for (size_t i = 0; i < sizeof(id); i++) ((unsigned char *)&id)[i] = (unsigned char)i;
    OK(zoo_identity(&id, &copy, NULL));
    assert(sizeof(id) == 16 && !memcmp(&id, &copy, 16));
    zoo_diet diets[] = {ZOO_DIET_BOTH, ZOO_DIET_MEAT};
    zoo_diet first = ZOO_DIET_PLANTS, last;
    zoo_list *menu;
    OK(zoo_diets(diets, 2, &first, &last, &menu, NULL));
    assert(first == diets[0] && last == diets[1]);
    size_t written = 17;
    int32_t items[2] = {-1, -1};
    assert(zoo_list_copy_int(menu, items, 1, &written, NULL) == ZOO_STATUS_INVALID_ARGUMENT);
    assert(written == 17 && items[0] == -1);
    OK(zoo_list_copy_int(menu, items, 2, &written, NULL));
    assert(written == 2 && !memcmp(items, diets, sizeof(items)));
    OK(zoo_free(menu, NULL));
    zoo_ticket *failed = NULL;
    zoo_buffer buffer;
    buffer.data = NULL;
    assert(zoo_invalid_pair(&failed, &buffer, NULL) != 0 && failed == NULL && buffer.data == NULL);
    OK(zoo_weights(&buffer, NULL));
    assert(buffer.len == 8 && ((const int32_t *)buffer.data)[1] == 24);
    OK(zoo_buffer_free(&buffer, NULL));
    OK(zoo_bytes(&buffer, NULL));
    assert(buffer.len == 4 && !memcmp(buffer.data, "bear", 4));
    OK(zoo_buffer_free(&buffer, NULL));
    int32_t food = 17, remainder = 9;
    assert(zoo_feed_divide(&food, -3, &remainder, NULL) == ZOO_STATUS_INVALID_ARGUMENT);
    assert(food == 17 && remainder == 9);
    assert(zoo_feed_divide(&food, 3, NULL, NULL) == ZOO_STATUS_INVALID_ARGUMENT);
    OK(zoo_feed_divide(&food, 3, &remainder, NULL));
    assert(food == 5 && remainder == 2);
    int32_t value;
    OK(zoo_feed_duration(3, &value, NULL));
    assert(value == 180);
    zoo_int_box *box;
    OK(zoo_int_box_new(42, &box, NULL));
    OK(zoo_int_box_get_value(box, &value, NULL));
    assert(value == 42);
    OK(zoo_free(box, NULL));
    OK(zoo_apply_int(37, add, &food, &value, NULL));
    assert(value == 42);
    assert(zoo_apply_int(37, NULL, NULL, &value, NULL) == ZOO_STATUS_INVALID_ARGUMENT);

    zoo_ticket *owner, *alias, *fresh;
    zoo_list *list;
    zoo_object *item;
    bool closed;
    OK(zoo_ticket_new(&owner, NULL));
    OK(zoo_ticket_alias(owner, &alias, NULL));
    OK(zoo_free(alias, NULL));
    OK(zoo_ticket_get_tickets(owner, &list, NULL));
    OK(zoo_list_get_object(list, 0, &item, NULL));
    OK(zoo_free(item, NULL));
    OK(zoo_free(list, NULL));
    OK(zoo_ticket_get_closed(owner, &closed, NULL));
    assert(!closed);
    OK(zoo_ticket_get_fresh(owner, &fresh, NULL));
    OK(zoo_ticket_alias(fresh, &alias, NULL));
    OK(zoo_free(fresh, NULL));
    // This test type deliberately permits reading Closed after disposal.
    OK(zoo_ticket_get_closed(alias, &closed, NULL));
    assert(closed);
    OK(zoo_free(alias, NULL));
    OK(zoo_free(owner, NULL));
    // Freed during a call: still open until that call returns, closed straight after.
    OK(zoo_ticket_new(&owner, NULL));
    OK(zoo_ticket_alias(owner, &alias, NULL));
    OK(zoo_ticket_visit(owner, 1, free_ticket, &owner, &closed, NULL));
    assert(!closed);
    OK(zoo_ticket_get_closed(alias, &closed, NULL));
    assert(closed);
    assert(zoo_ticket_get_closed(owner, &closed, NULL) == ZOO_STATUS_INVALID_HANDLE);
    OK(zoo_free(alias, NULL));
    count(42, ZOO_STATUS_OK);
    count(-1, ZOO_STATUS_INVALID_ARGUMENT);
    count(42, ZOO_STATUS_CANCELLED);
    OK(zoo_live_handles(&value, NULL));
    assert(value == 0);
    puts("Zoo contracts passed");
}
