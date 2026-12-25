#define _POSIX_C_SOURCE 200809L
#include "zoo.h"
#include <assert.h>
#include <time.h>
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
        nanosleep(&(struct timespec){0, 1000000}, NULL);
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

int main(void) {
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
