import ctypes as c


class Buffer(c.Structure):
    _fields_ = [("data", c.c_char_p), ("length", c.c_size_t)]
