"""Uses the unrelated library built by the same generator. Usage: test.py <library> [struct size the library knows]"""
import ctypes as c, sys
lib = c.CDLL(sys.argv[1]); both = 2; library_size = int(sys.argv[2]) if len(sys.argv) > 2 else 16
class Point(c.Structure): _fields_ = [("x", c.c_int32), ("y", c.c_int32)]
class Stats(c.Structure): _fields_ = [("struct_size", c.c_uint32), ("count", c.c_int32), ("food", c.c_int64)]
class Buffer(c.Structure): _fields_ = [("data", c.c_char_p), ("len", c.c_size_t)]
def new(name, *a):
    h = c.c_void_p(); s = getattr(lib, name)(*a, c.byref(h), None); assert s == 0, (name, s); return h
bear = new("zoo_animal_new", b"Bear", c.c_size_t(4), both); park = new("zoo_park_new")
assert lib.zoo_park_add(park, bear, None) == 0
diet = c.c_int32(); assert lib.zoo_animal_get_diet(bear, c.byref(diet), None) == 0 and diet.value == both, diet.value
eating, n = new("zoo_park_eating", park, both), c.c_int32(); lib.zoo_list_count(eating, c.byref(n), None); assert n.value == 1
count, first = c.c_int32(), Buffer(); assert lib.zoo_park_summary(park, c.byref(count), c.byref(first), None) == 0 and (count.value, first.data) == (1, b"Bear")
assert lib.zoo_animal_set_diet(bear, 99, None) == 1 and lib.zoo_animal_set_traits(bear, 3, None) == 0 and lib.zoo_animal_set_traits(bear, 64, None) == 1
assert lib.zoo_animal_release(bear, None) == 100
walk = c.c_double(); assert lib.zoo_walk((Point * 2)(Point(0, 0), Point(3, 4)), c.c_size_t(2), c.byref(walk), None) == 0 and walk.value == 5
full = Stats(c.sizeof(Stats)); assert lib.zoo_park_stats(park, c.byref(full), None) == 0 and (full.struct_size, full.count, full.food) == (16, 1, 7_000_000_000)
old = Stats(8, 0, -1); assert lib.zoo_park_stats(park, c.byref(old), None) == 0 and (old.struct_size, old.count, old.food) == (8, 1, -1)
future = (c.c_uint32 * 8)(32, *[0xEEEEEEEE] * 7); assert lib.zoo_park_stats(park, future, None) == 0 and future[0] == library_size and future[library_size // 4] == 0xEEEEEEEE
print("general library ok: tuple, list, enum and flag checks, own status, fixed and sized structs")
