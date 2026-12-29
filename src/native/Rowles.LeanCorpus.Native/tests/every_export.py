"""Calls every exported function with arguments it must refuse. Usage: every_export.py <library> <header> <log>"""

import ctypes as c
import sys

from binding import Library

OK, INVALID_ARGUMENT, INVALID_HANDLE, INTERNAL = 0, 1, 2, 99
lc = Library(*sys.argv[1:3])
problems, calls = [], 0
stale = lc.cancel_new()
lc.free(stale)
other = lc.cancel_new()


def is_handle(parameter):
    return parameter.type.endswith("*") and "const" not in parameter.type and parameter.type.startswith("lc_") and not parameter.type.endswith("**") \
        and parameter.type not in RESULTS


RESULTS = {"lc_buffer*", "lc_guid*", "lc_search_result*"} | {kind + "*" for kind in lc.types}


def is_result(parameters, position):
    kind = parameters[position].type
    counted = position + 1 < len(parameters) and parameters[position + 1].name == parameters[position].name + "_count"
    return not kind.startswith("const") and not counted and (kind.endswith("**") or kind in RESULTS)


def attempt(name, handle, with_results, expected):
    """Every other input is zero or null. Checks the status, the error object and that a failure stores nothing."""
    global calls
    parameters = lc.functions[name][:-1]
    values, results = [], []
    array = (c.c_void_p * 1)(handle)
    for position, parameter in enumerate(parameters):
        if is_result(parameters, position):
            storage = (c.c_ubyte * 64)(*[0xEE] * 64)
            if parameter.type == "lc_search_result*":
                c.cast(storage, c.POINTER(c.c_uint32))[0] = 16
            results.append((parameter, storage, bytes(storage)))
            values.append(c.addressof(storage) if with_results else None)
        elif is_handle(parameter) or name in ("free", "index_close") and parameter.type == "void*":
            values.append(handle)
        elif "* const*" in parameter.type and handle is not None:
            values.append(c.addressof(array))
        elif position and "* const*" in parameters[position - 1].type and handle is not None:
            values.append(1)
        else:
            values.append(parameter.ctype() if parameter.type == "callback" else None if parameter.ctype is c.c_void_p else 0)
    error = c.c_void_p()
    status = getattr(lc.native, "lc_" + name)(*values, c.byref(error))
    calls += 1
    if status not in expected:
        detail = lc.error_detail(error).splitlines()[0] if error.value else ""
        problems.append(f"{name} returned {status}, expected {sorted(expected)}. {detail}")
    if (status != OK) != bool(error.value):
        problems.append(f"{name} returned {status} with error object {error.value}")
    if error.value:
        if not lc._message(error):
            problems.append(f"{name} has an empty message")
        progress = {"added", "line"}
        problems.extend(f"{name} failed but stored {parameter.name}" for parameter, storage, before in results
                        if with_results and bytes(storage) != before and parameter.name not in progress)
    elif with_results:
        for parameter, storage, _ in results:
            if parameter.type.endswith("**"):
                made = c.cast(storage, c.POINTER(c.c_void_p))[0]
                if made and lc.native.lc_free(made, None) != OK:
                    problems.append(f"{name} returned a handle that cannot be freed")
            elif parameter.type == "lc_buffer*":
                lc.native.lc_buffer_free(c.addressof(storage), None)


anything = set(lc.types) and set(range(100)) - {INTERNAL}
with open(sys.argv[3], "w", encoding="utf-8", buffering=1) as log:
    for name, parameters in lc.functions.items():
        # If a call ends the process, the last line names it.
        log.write(name + "\n")
        inputs = parameters[:-1]
        method = bool(inputs) and inputs[0].name == "self"
        has_result = any(is_result(inputs, position) for position in range(len(inputs)))
        attempt(name, None, False, {INVALID_ARGUMENT} if method or has_result else anything)
        attempt(name, None, True, {INVALID_ARGUMENT} if method else anything)
        if any(is_handle(parameter) or "* const*" in parameter.type for parameter in inputs):
            attempt(name, stale, True, {INVALID_HANDLE} if method else {INVALID_ARGUMENT, INVALID_HANDLE})
            if not name.startswith("cancel_"):
                accepts_any = any(p.type in ("lc_object*", "lc_cancel*") for p in inputs)
                attempt(name, other, True, {INVALID_HANDLE} if method else anything if accepts_any else {INVALID_ARGUMENT, INVALID_HANDLE})
lc.free(other)
if lc.live_handles():
    problems.append(f"{lc.live_handles()} handles leaked")
print(f"{len(lc.functions)} functions, {calls} calls, {len(problems)} problems")
print("\n".join(problems))
sys.exit(bool(problems))
