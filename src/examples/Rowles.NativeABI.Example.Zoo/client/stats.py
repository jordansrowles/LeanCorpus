import ctypes as c


class Stats(c.Structure):
    _fields_ = [
        ("struct_size", c.c_uint32),
        ("count", c.c_int32),
        ("food", c.c_int64),
    ]
