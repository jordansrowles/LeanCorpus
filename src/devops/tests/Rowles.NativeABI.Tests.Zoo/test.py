"""Exercise the Zoo shared library with ctypes."""

import ctypes as c
import os
import signal
import sys

from client.buffer import Buffer
from client.point import Point
from client.stats import Stats

lib = c.CDLL(sys.argv[1])


def new(name, *arguments):
    handle = c.c_void_p()
    status = getattr(lib, name)(*arguments, c.byref(handle), None)
    assert status == 0 and handle.value, (name, status)
    return handle


both = 2
bear = new("zoo_animal_new", b"Bear", c.c_size_t(4), both)
park = new("zoo_park_new")
assert lib.zoo_park_add(park, bear, None) == 0
diet = c.c_int32()
assert lib.zoo_animal_get_diet(bear, c.byref(diet), None) == 0
assert diet.value == both

eating = new("zoo_park_eating", park, both)
count = c.c_int32()
assert lib.zoo_list_count(eating, c.byref(count), None) == 0
assert count.value == 1
first = Buffer()
assert lib.zoo_park_summary(park, c.byref(count), c.byref(first), None) == 0
assert (count.value, first.data, first.length) == (1, b"Bear", 4)
assert lib.zoo_buffer_free(c.byref(first), None) == 0

assert lib.zoo_animal_set_diet(bear, 99, None) == 1
assert lib.zoo_animal_set_traits(bear, 3, None) == 0
assert lib.zoo_animal_set_traits(bear, 64, None) == 1
assert lib.zoo_animal_release(bear, None) == 100

walk = c.c_double()
for start, end, expected in [
    (Point(0, 0), Point(3, 4), 5),
    (Point(-2147483648, 0), Point(2147483647, 0), 4294967295),
]:
    points = (Point * 2)(start, end)
    assert lib.zoo_walk(points, c.c_size_t(2), c.byref(walk), None) == 0
    assert walk.value == expected

full = Stats(c.sizeof(Stats))
assert lib.zoo_park_stats(park, c.byref(full), None) == 0
assert (full.struct_size, full.count, full.food) == (16, 1, 7_000_000_000)
old = Stats(8, 0, -1)
assert lib.zoo_park_stats(park, c.byref(old), None) == 0
assert (old.struct_size, old.count, old.food) == (8, 1, -1)
future = (c.c_uint32 * 8)(32, *[0xEEEEEEEE] * 7)
assert lib.zoo_park_stats(park, future, None) == 0
assert future[0] == 16 and future[4] == 0xEEEEEEEE

for handle in (eating, park, bear):
    assert lib.zoo_free(handle, None) == 0
assert lib.zoo_live_handles(c.byref(count), None) == 0 and count.value == 0

if sys.platform.startswith("linux"):
    # A signal, timeout or exception in the child must fail the parent.
    child = os.fork()
    if child == 0:
        signal.alarm(5)
        result = lib.zoo_live_handles(c.byref(count), None)
        os._exit(0 if result == 14 else 1)
    _, status = os.waitpid(child, 0)
    assert os.waitstatus_to_exitcode(status) == 0, status
    assert lib.zoo_live_handles(c.byref(count), None) == 0 and count.value == 0

other = c.CDLL(sys.argv[2])
ticket = new("zoo_ticket_new")
assert other.zoo_live_handles(c.byref(count), None) == 0 and count.value == 0
assert lib.zoo_live_handles(c.byref(count), None) == 0 and count.value == 1
assert lib.zoo_free(ticket, None) == 0
print("Zoo Python checks passed")
