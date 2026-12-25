import ctypes as c


class Point(c.Structure):
    _fields_ = [("x", c.c_int32), ("y", c.c_int32)]
