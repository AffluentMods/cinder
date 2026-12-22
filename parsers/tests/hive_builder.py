"""Writes small registry hives for the tests, so the parsers run against the real file format
without shipping anyone's registry.

``build({"ControlSet001": Key(values={...}, subkeys={...})})`` returns the bytes of a hive with
one bin holding every key, value and data cell.
"""

from __future__ import annotations

import datetime as _dt
import struct
from dataclasses import dataclass, field

REG_SZ, REG_BINARY, REG_DWORD = 1, 3, 4
NO_OFFSET = 0xFFFFFFFF
DEFAULT_TIME = _dt.datetime(2021, 3, 4, 5, 6, 7, tzinfo=_dt.timezone.utc)


@dataclass
class Key:
    subkeys: dict[str, "Key"] = field(default_factory=dict)
    values: dict[str, str | int | bytes] = field(default_factory=dict)
    written: _dt.datetime = DEFAULT_TIME


def filetime(moment: _dt.datetime) -> int:
    delta = moment - _dt.datetime(1601, 1, 1, tzinfo=_dt.timezone.utc)
    return (delta.days * 86_400 + delta.seconds) * 10_000_000 + delta.microseconds * 10


class _Writer:
    def __init__(self) -> None:
        self.data = bytearray(32)  # the bin header is filled in last

    def cell(self, payload: bytes) -> int:
        offset = len(self.data)
        size = (len(payload) + 4 + 7) // 8 * 8
        self.data += struct.pack("<i", -size) + payload.ljust(size - 4, b"\x00")
        return offset

    def value(self, name: str, value: str | int | bytes) -> int:
        if isinstance(value, int):
            kind, size, at = REG_DWORD, 4 | 0x80000000, value
        else:
            kind = REG_SZ if isinstance(value, str) else REG_BINARY
            raw = (value + "\x00").encode("utf-16-le") if isinstance(value, str) else value
            size, at = len(raw), self.cell(raw)
        raw_name = name.encode("ascii")
        return self.cell(struct.pack("<2sHIIIHH", b"vk", len(raw_name), size, at, kind, 1, 0) + raw_name)

    def key(self, name: str, key: Key, *, root: bool = False) -> int:
        raw_name = name.encode("ascii")
        # The root has to be the first cell, so the key is written first and patched afterwards.
        at = self.cell(b"nk" + bytes(74) + raw_name)
        children = [self.key(n, k) for n, k in key.subkeys.items()]
        values = [self.value(n, v) for n, v in key.values.items()]
        child_list = self.cell(
            struct.pack("<2sH", b"li", len(children)) + b"".join(struct.pack("<I", c) for c in children)
        ) if children else NO_OFFSET
        value_list = self.cell(b"".join(struct.pack("<I", v) for v in values)) if values else NO_OFFSET
        header = struct.pack(
            "<2sHQ4sIIIIIIIIIIIII4sHH", b"nk", 0x2C if root else 0x20, filetime(key.written), bytes(4),
            NO_OFFSET, len(children), 0, child_list, NO_OFFSET, len(values), value_list,
            NO_OFFSET, NO_OFFSET, 0, 0, 0, 0, bytes(4), len(raw_name), 0,
        )
        assert len(header) == 76
        self.data[at + 4:at + 4 + 76] = header
        return at


def build(root: Key, name: str = "SYSTEM") -> bytes:
    writer = _Writer()
    writer.key("ROOT", root, root=True)
    size = (len(writer.data) + 4095) // 4096 * 4096
    if spare := size - len(writer.data):
        writer.data += struct.pack("<i", spare).ljust(spare, b"\x00")
    writer.data[0:32] = struct.pack("<4sII8xQI", b"hbin", 0, size, filetime(root.written), 0)
    header = struct.pack("<4sIIQIIIIIII", b"regf", 1, 1, filetime(root.written), 1, 5, 0, 1, 32, size, 1)
    header += name.encode("utf-16-le").ljust(64, b"\x00")
    header = header.ljust(508, b"\x00")
    checksum = 0
    for (word,) in struct.iter_unpack("<I", header):
        checksum ^= word
    return (header + struct.pack("<I", checksum)).ljust(4096, b"\x00") + bytes(writer.data)
