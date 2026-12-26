"""Calls the LeanCorpus C API through ctypes. The generated header supplies every signature."""

import ctypes as c
import re

SCALARS = {
    "bool": c.c_bool, "size_t": c.c_size_t, "float": c.c_float, "double": c.c_double,
    "int8_t": c.c_int8, "uint8_t": c.c_uint8, "int16_t": c.c_int16, "uint16_t": c.c_uint16,
    "int32_t": c.c_int32, "uint32_t": c.c_uint32, "int64_t": c.c_int64, "uint64_t": c.c_uint64,
}


class Text(c.Structure):
    """Matches lc_str and lc_buffer."""
    _fields_ = [("data", c.c_void_p), ("len", c.c_size_t)]


class Hit(c.Structure):
    _fields_ = [("doc_id", c.c_int32), ("score", c.c_float)]


class Limits(c.Structure):
    _fields_ = [("struct_size", c.c_uint32), ("timeout_ms", c.c_int32), ("max_result_bytes", c.c_int64)]


class Result(c.Structure):
    _fields_ = [("struct_size", c.c_uint32), ("total_hits", c.c_int32), ("hit_count", c.c_int32), ("is_partial", c.c_int32)]


class LeanCorpusError(Exception):
    def __init__(self, function, status, message):
        super().__init__(f"{function} returned {status}: {message}")
        self.status = status


class Parameter:
    def __init__(self, text, enums):
        callback = re.match(r"(\w+) \(\*(\w+)\)\((.*)\)$", text)
        if callback:
            self.type, self.name = "callback", callback[2]
            kinds = [c.c_void_p if "*" in kind else enums[kind.strip()] for kind in callback[3].split(",")]
            self.ctype = c.CFUNCTYPE(enums[callback[1]] if callback[1] != "void" else None, *kinds)
        else:
            self.type, self.name = text.rsplit(" ", 1)
            self.ctype = c.c_void_p if "*" in self.type else enums[self.type]


class Library:
    def __init__(self, library, header):
        with open(header, encoding="utf-8") as file:
            text = file.read()
        self.native = c.CDLL(library)
        self.types = dict(SCALARS)
        for underlying, name in re.findall(r"^typedef (\w+) (lc_\w+);", text, re.M):
            self.types[name] = SCALARS[underlying]
        self.constants = {name: int(value) for name, value in
                          re.findall(r"^#define LC_(\w+) \(\(lc_\w+\)\((-?\d+)U?LL\)\)", text, re.M)}
        self.functions = {}
        for name, parameters in re.findall(r"^LC_API int32_t lc_(\w+)\((.*)\);$", text, re.M):
            # Commas inside a callback's own parameter list do not separate parameters.
            parts = re.split(r", (?![^()]*\)(?:,|$))", parameters)
            self.functions[name] = [Parameter(part, self.types) for part in parts]
            function = getattr(self.native, "lc_" + name)
            function.argtypes = [parameter.ctype for parameter in self.functions[name]]
            function.restype = c.c_int32
        self.opened = []

    def __getattr__(self, name):
        if name in self.constants:
            return self.constants[name]
        if name not in self.functions:
            raise AttributeError(name)
        return lambda *arguments: self.call(name, *arguments)

    def call(self, name, *arguments):
        """Lengths and counts are filled in. Parameters left over are results, which are returned."""
        parameters = self.functions[name][:-1]
        values, results, keep = [], [], []
        given, position = list(arguments), 0
        while position < len(parameters):
            parameter = parameters[position]
            following = parameters[position + 1].name if position + 1 < len(parameters) else ""
            position += 1
            if not given:
                results.append((parameter.type, self._result(parameter.type)))
                values.append(c.byref(results[-1][1]))
                continue
            value = given.pop(0)
            if following == parameter.name + "_len":
                data = value.encode() if isinstance(value, str) else value
                keep.append(data)
                values += [c.cast(data, c.c_void_p) if data is not None else None, len(data or b"")]
                position += 1
            elif following == parameter.name + "_count":
                array = value if isinstance(value, c.Array) or value is None else self._array(parameter.type, value, keep)
                keep.append(array)
                values += [c.cast(array, c.c_void_p) if array is not None else None, len(array or ())]
                position += 1
            elif isinstance(value, c.Structure):
                values.append(c.addressof(value))
            else:
                values.append(value)
        assert not given, f"{name} was given too many arguments"
        error = c.c_void_p()
        status = getattr(self.native, "lc_" + name)(*values, c.byref(error))
        if status:
            raise LeanCorpusError(name, status, self._message(error))
        converted = [self._convert(kind, value) for kind, value in results]
        return converted[0] if len(converted) == 1 else tuple(converted) or None

    def _array(self, kind, items, keep):
        if kind == "const lc_str*":
            data = [item.encode() for item in items]
            keep.append(data)
            return (Text * len(data))(*[Text(c.cast(item, c.c_void_p), len(item)) for item in data])
        if "* const*" in kind:
            return (c.c_void_p * len(items))(*items)
        element = self.types[kind.replace("const ", "").rstrip("*")]
        return (element * len(items)).from_buffer_copy(items) if isinstance(items, bytes) else (element * len(items))(*items)

    def _result(self, kind):
        if kind.endswith("**"):
            return c.c_void_p()
        if kind == "lc_buffer*":
            return Text()
        if kind == "lc_search_result*":
            return Result(c.sizeof(Result))
        if kind == "lc_guid*":
            return (c.c_ubyte * 16)()
        return self.types[kind.rstrip("*")]()

    def _convert(self, kind, value):
        if kind.endswith("**"):
            if value.value is not None:
                self.opened.append(value)
                return value
            return None
        if kind == "lc_buffer*":
            return self.take(value)
        if kind == "lc_guid*":
            return bytes(value)
        return value if isinstance(value, c.Structure) else value.value

    def take(self, buffer):
        data = c.string_at(buffer.data, buffer.len).decode() if buffer.data else None
        assert self.native.lc_buffer_free(c.addressof(buffer), None) == 0
        return data

    def _message(self, error):
        message = Text()
        assert self.native.lc_error_message(error, c.addressof(message), None) == 0
        assert self.native.lc_free(error, None) == 0
        return self.take(message)

    def items(self, handle):
        return [self.list_get_object(handle, i) for i in range(self.list_count(handle))]

    def free(self, handle):
        self.opened.remove(handle)
        self.call("free", handle)

    def close(self, index):
        self.call("index_close", index, 10_000)
        self.opened.remove(index)

    def free_all(self):
        """Frees the newest handle first, so that a borrowed handle goes before its owner."""
        while self.opened:
            self.free(self.opened[-1])

    def fails(self, status, name, *arguments):
        try:
            self.call(name, *arguments)
        except LeanCorpusError as error:
            assert error.status == self.constants["STATUS_" + status], error
            return error
        raise AssertionError(f"{name} did not fail with {status}")
