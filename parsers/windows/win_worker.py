"""Cinder Windows-artifact sidecar.

One process, many methods. Each method routes to a focused parser (regipy, python-evtx,
parsing of .pf/.lnk/.automaticDestinations/.customDestinations). When a library isn't
installed, the method raises a RuntimeError describing what to install. The sidecar protocol
turns that into a JSON-RPC error that the C# layer can surface as user-friendly UI.

Required Python deps (install in the bundled venv):
    pip install regipy python-evtx pylnk3

Methods (all return JSON-serializable dicts):
    registry_userassist(ntuser_path)            -> {entries:[{user, program, run_count, focus_ms, last_executed}]}
    registry_shimcache(system_hive)             -> {entries:[{path, modified, executed}]}
    registry_amcache(amcache_hive)              -> {entries:[{path, sha1, first_seen, publisher}]}
    registry_usb(system_hive)                   -> {entries:[{device_id, friendly_name, first_connected, last_connected, serial, control_set}], skipped}
    registry_wifi(software_hive)                -> {entries:[{ssid, first_seen, last_seen, auth}], skipped}   (local time, no offset)
    prefetch(prefetch_dir)                      -> {entries:[{executable, hash, run_count, last_run, all_run_times[], loaded_files[], version, source_file}],
                                                    skipped:[{file, reason}], compressed_not_decoded}
    shellbags(ntuser_path, user)                -> {entries:[{user, path, decoded, last_accessed, ...}], skipped}
    jumplists(jumplist_dir, user)               -> {entries:[{user, app_id, source_file, decoded, ...}]}
    lnk(path)                                   -> {target_path, arguments, icon, working_dir, target_created, target_modified, target_accessed, volume_serial, machine_id}
    evtx_page(path, cursor, limit)              -> {entries:[{record_id, event_id, provider, channel, computer, user, timestamp, level, summary}], unreadable_records}
    browser_history(profile_path, browser, user)-> {entries:[{user, browser, url, title, visit_count, timestamp, visit_type}],
                                                    row_errors, timestamp_errors, read_error?}
    srum_applications(srudb_path)               -> error: not supported yet
"""

from __future__ import annotations

import asyncio
import datetime as _dt
import re
import sqlite3
import struct
import sys
from pathlib import Path
from typing import Any

from shared.protocol import Sidecar, report_progress

sidecar = Sidecar()


def _utc_iso(ts) -> str | None:
    if ts is None:
        return None
    if isinstance(ts, (int, float)):
        try:
            return (_dt.datetime(1970, 1, 1, tzinfo=_dt.timezone.utc) + _dt.timedelta(seconds=ts)).isoformat()
        except (OverflowError, ValueError):
            return None  # not a representable time: unknown, never a made-up value
    if isinstance(ts, _dt.datetime):
        if ts.tzinfo is None:
            ts = ts.replace(tzinfo=_dt.timezone.utc)
        return ts.astimezone(_dt.timezone.utc).isoformat()
    return str(ts)


# -------------------- Registry (regipy) --------------------

def _int_or_none(value: Any) -> int | None:
    """A whole number, or None when there is none. Never 0: zero is a finding of its own."""
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _open_hive(path: str) -> Any:
    try:
        from regipy.registry import RegistryHive  # type: ignore[import-not-found]
    except Exception as ex:
        raise RuntimeError("regipy is not installed (pip install regipy)") from ex
    try:
        return RegistryHive(path)
    except OSError:
        raise
    except Exception as ex:
        # regipy lets the failure of its binary parser through, often with an empty message.
        raise ValueError(f"not a readable registry hive: {path} ({type(ex).__name__})") from ex


def _rows(plugin: Any) -> list[dict[str, Any]]:
    """What a regipy plugin found. Some also put a bare key object in the list: not a row."""
    return [r for r in plugin.entries or [] if isinstance(r, dict)]


@sidecar.method("registry_userassist")
def registry_userassist(params: Any) -> dict[str, Any]:
    from regipy.plugins.ntuser.user_assist import UserAssistPlugin  # type: ignore[import-not-found]
    hive = _open_hive(params["ntuser_path"])
    plugin = UserAssistPlugin(hive)
    plugin.run()
    out = []
    for r in _rows(plugin):
        # regipy's own field names. A field it does not give is null, never 0. An entry that
        # was never run has a zero FILETIME, which regipy turns into the year 1601.
        last = r.get("timestamp")
        out.append({
            "user": params.get("user", ""),
            "program": r.get("name", ""),
            "run_count": r.get("run_counter"),
            "focus_ms": r.get("total_focus_time_ms"),
            "last_executed": None if last is None or last == _FILETIME_EPOCH else _utc_iso(last),
        })
    return {"entries": out}


@sidecar.method("registry_shimcache")
def registry_shimcache(params: Any) -> dict[str, Any]:
    from regipy.plugins.system.shimcache import ShimCachePlugin  # type: ignore[import-not-found]
    hive = _open_hive(params["system_hive"])
    plugin = ShimCachePlugin(hive)
    plugin.run()
    out = []
    for r in _rows(plugin):
        out.append({
            "path": r.get("path", ""),
            "modified": _utc_iso(r.get("last_mod_date") or r.get("last_mod_time")),
            # The words "True" / "False", a real boolean, or absent (Windows 8 and later do not
            # record it). bool("False") is True, which marked every program as executed.
            "executed": {"true": True, "false": False}.get(str(r.get("exec_flag")).lower()),
        })
    return {"entries": out}


@sidecar.method("registry_amcache")
def registry_amcache(params: Any) -> dict[str, Any]:
    from regipy.plugins.amcache.amcache import AmCachePlugin  # type: ignore[import-not-found]
    hive = _open_hive(params["amcache_hive"])
    plugin = AmCachePlugin(hive)
    plugin.run()
    out = []
    for r in _rows(plugin):
        out.append({
            "path": r.get("full_path") or r.get("lower_case_long_path") or "",
            "sha1": r.get("sha1"),
            # When the key was written: the first time Windows recorded the file.
            "first_seen": _utc_iso(r.get("timestamp")),
            "publisher": r.get("publisher") or r.get("company_name"),
        })
    return {"entries": out}


def _key(hive: Any, path: str) -> Any:
    """The key at ``path``, or None when the hive does not have it. A hive that cannot be
    read at that point raises: "could not look" is not the same answer as "not there"."""
    from regipy.exceptions import RegistryKeyNotFoundException  # type: ignore[import-not-found]
    try:
        return hive.get_key(path)
    except RegistryKeyNotFoundException:
        return None


def _written(key: Any) -> str | None:
    """When a key was last written, in UTC."""
    return _utc_iso(_filetime_to_dt(key.header.last_modified))


def _values(key: Any) -> dict[str, Any]:
    """Value name -> value, with binary data as bytes."""
    return {v.name: v.value for v in key.iter_values(trim_values=False)}


def _control_sets(hive: Any) -> list[str]:
    """Every ControlSetNNN in a SYSTEM hive, the one Windows was using first."""
    names = [k.name for k in hive.root.iter_subkeys() if re.fullmatch(r"ControlSet\d{3}", k.name, re.IGNORECASE)]
    select = _key(hive, r"\Select")
    current = _values(select).get("Current") if select is not None else None
    in_use = f"ControlSet{current:03d}" if isinstance(current, int) else None
    return sorted(names, key=lambda n: (n != in_use, n))


@sidecar.method("registry_usb")
def registry_usb(params: Any) -> dict[str, Any]:
    hive = _open_hive(params["system_hive"])
    out: list[dict[str, Any]] = []
    skipped: list[dict[str, str]] = []
    seen: set[str] = set()
    for control_set in _control_sets(hive):
        usbstor = _key(hive, rf"\{control_set}\Enum\USBSTOR")
        for model in usbstor.iter_subkeys() if usbstor is not None else []:
            try:
                for device in model.iter_subkeys():
                    device_id = f"{model.name}\\{device.name}"
                    if device_id in seen:
                        continue  # already listed from the control set that was in use
                    seen.add(device_id)
                    out.append({
                        "device_id": device_id,
                        "friendly_name": _values(device).get("FriendlyName") or model.name,
                        "first_connected": None,  # only setupapi.dev.log records it
                        "last_connected": _written(device),
                        "serial": device.name,
                        "control_set": control_set,
                    })
            except Exception as ex:
                skipped.append({"key": f"{control_set}\\Enum\\USBSTOR\\{model.name}", "reason": str(ex)})
    return {"entries": out, "skipped": skipped}


_WIRELESS = 0x47  # NameType of a Wi-Fi network


def _systemtime(value: Any) -> str | None:
    """A 16-byte SYSTEMTIME. NetworkList writes local time and no zone, so no offset is added."""
    if not isinstance(value, (bytes, bytearray)) or len(value) != 16:
        return None
    year, month, _weekday, day, hour, minute, second, ms = struct.unpack("<8H", value)
    try:
        return _dt.datetime(year, month, day, hour, minute, second, min(ms, 999) * 1000).isoformat()
    except ValueError:
        return None


@sidecar.method("registry_wifi")
def registry_wifi(params: Any) -> dict[str, Any]:
    """Wi-Fi networks from NetworkList. (WlanSvc, read before, names its keys by GUID: the
    network's name is not in them, and the GUID was reported as if it were.)"""
    hive = _open_hive(params["software_hive"])
    out: list[dict[str, Any]] = []
    skipped: list[dict[str, str]] = []
    profiles = _key(hive, r"\Microsoft\Windows NT\CurrentVersion\NetworkList\Profiles")
    for profile in profiles.iter_subkeys() if profiles is not None else []:
        try:
            values = _values(profile)
            if values.get("NameType") != _WIRELESS:
                continue
            out.append({
                "ssid": values.get("ProfileName") or "",
                "first_seen": _systemtime(values.get("DateCreated")),
                "last_seen": _systemtime(values.get("DateLastConnected")),
                "auth": None,
            })
        except Exception as ex:
            skipped.append({"key": profile.name, "reason": str(ex)})
    return {"entries": out, "skipped": skipped}


# -------------------- Prefetch --------------------

_FILETIME_EPOCH = _dt.datetime(1601, 1, 1, tzinfo=_dt.timezone.utc)

# Only the header and the file-information block are parsed, so only that much is read.
_PF_READ_BYTES = 0x200
_PF_NAME_OFFSET = 0x10
_PF_NAME_BYTES = 60        # UTF-16LE, 29 characters + terminator
_PF_HASH_OFFSET = 0x4C
_PF_METRICS_OFFSET_FIELD = 0x54

# Format version -> (offset of the last-run FILETIME array, slots in it, offset of the run count).
# The file-information block differs per version; these offsets are from the start of the file.
#   17 = Windows XP / 2003, 23 = Vista / 7, 26 = 8 / 8.1, 30 = 10 / 11, 31 = 11 (same layout as 30)
_PF_LAYOUT: dict[int, tuple[int, int, int]] = {
    17: (0x78, 1, 0x90),
    23: (0x80, 1, 0x98),
    26: (0x80, 8, 0xD0),
    30: (0x80, 8, 0xD0),
    31: (0x80, 8, 0xD0),
}
# Version 30/31 has a second, 8-byte-shorter file-information variant (later Windows 10
# builds). It is recognised by where the metrics array starts; its run count sits at 0xC8.
_PF_V30_VARIANT2_METRICS_OFFSET = 0x128
_PF_V30_VARIANT2_RUN_COUNT = 0xC8


def _filetime_to_dt(filetime: int) -> _dt.datetime | None:
    """FILETIME (100 ns ticks since 1601) -> datetime, or None if unset or out of range."""
    if not filetime:
        return None
    try:
        return _FILETIME_EPOCH + _dt.timedelta(microseconds=filetime // 10)
    except (OverflowError, ValueError):
        return None


class PrefetchSkipped(Exception):
    """This file is not something the parser can turn into a row; str(ex) says why."""


def parse_prefetch(data: bytes) -> dict[str, Any]:
    """Parse the header of one uncompressed Prefetch file.

    Layout: bytes 0-3 format version, bytes 4-7 the signature ``SCCA``, 8-11 unknown,
    12-15 file size, 16-75 executable name, 76-79 path hash. Raises PrefetchSkipped for
    anything else, including MAM-compressed files (Windows 10+), which are identified but
    not decoded here.
    """
    if data[:3] == b"MAM":
        raise PrefetchSkipped("compressed (MAM), not decoded")
    if len(data) < 8 or data[4:8] != b"SCCA":
        raise PrefetchSkipped("not a Prefetch file (no SCCA signature at offset 4)")
    version = struct.unpack_from("<I", data, 0)[0]
    layout = _PF_LAYOUT.get(version)
    if layout is None:
        raise PrefetchSkipped(f"unsupported Prefetch format version {version}")
    last_run_offset, last_run_slots, run_count_offset = layout
    if version >= 30 and len(data) >= _PF_METRICS_OFFSET_FIELD + 4:
        metrics_offset = struct.unpack_from("<I", data, _PF_METRICS_OFFSET_FIELD)[0]
        if metrics_offset == _PF_V30_VARIANT2_METRICS_OFFSET:
            run_count_offset = _PF_V30_VARIANT2_RUN_COUNT
    needed = max(last_run_offset + 8 * last_run_slots, run_count_offset + 4)
    if len(data) < needed:
        raise PrefetchSkipped(f"truncated: {len(data)} bytes, version {version} header needs {needed}")

    raw_name = data[_PF_NAME_OFFSET:_PF_NAME_OFFSET + _PF_NAME_BYTES]
    name = raw_name.decode("utf-16-le", errors="replace").split("\x00", 1)[0]
    file_hash = struct.unpack_from("<I", data, _PF_HASH_OFFSET)[0]
    run_count = struct.unpack_from("<I", data, run_count_offset)[0]
    run_times = [
        _filetime_to_dt(struct.unpack_from("<Q", data, last_run_offset + 8 * i)[0])
        for i in range(last_run_slots)
    ]
    run_times = [t for t in run_times if t is not None]  # slot 0 is the most recent run
    return {
        "executable": name,
        "hash": f"{file_hash:08X}",
        "run_count": int(run_count),
        "last_run": _utc_iso(run_times[0]) if run_times else None,
        "all_run_times": [_utc_iso(t) for t in run_times],
        "loaded_files": [],
        "version": version,
    }


@sidecar.method("prefetch")
def prefetch(params: Any) -> dict[str, Any]:
    """Minimal Prefetch parser: executable name, path hash, run count and last-run times for
    format versions 17, 23, 26 and 30/31. MAM-compressed files (the norm on Windows 10+)
    are not decoded: each one is listed in ``skipped`` with the reason, never dropped
    silently. (TODO 4.1: decode MAM / shell out to PECmd when available.)"""
    pf_dir = Path(params["prefetch_dir"])
    out: list[dict[str, Any]] = []
    skipped: list[dict[str, str]] = []
    for f in sorted(pf_dir.iterdir(), key=lambda p: p.name.lower()):
        if f.suffix.lower() != ".pf":
            continue
        try:
            if not f.is_file():
                raise PrefetchSkipped("not a regular file")
            with f.open("rb") as fh:
                data = fh.read(_PF_READ_BYTES)
            entry = parse_prefetch(data)
            entry["source_file"] = f.name
            out.append(entry)
        except PrefetchSkipped as ex:
            skipped.append({"file": f.name, "reason": str(ex)})
        except Exception as ex:
            skipped.append({"file": f.name, "reason": f"unreadable: {ex}"})
            sys.stderr.write(f"[prefetch] {f.name}: {ex}\n")
    return {
        "entries": out,
        "skipped": skipped,
        "compressed_not_decoded": sum(1 for s in skipped if s["reason"].startswith("compressed")),
    }


# -------------------- Shellbags / Jumplists --------------------

@sidecar.method("shellbags")
def shellbags(params: Any) -> dict[str, Any]:
    """The BagMRU keys and when each was written. The folder names inside them are not decoded
    yet (TODO 4.1), so ``path`` is the registry path, not a folder, and ``decoded`` says so."""
    hive = _open_hive(params["ntuser_path"])
    user = params.get("user", "?")
    out: list[dict[str, Any]] = []
    skipped: list[dict[str, str]] = []

    def walk(key: Any, path: str, depth: int) -> None:
        report_progress(keys=len(out))
        if depth > 64:
            skipped.append({"key": path, "reason": "nested too deeply"})
            return
        try:
            for child in key.iter_subkeys():
                child_path = f"{path}\\{child.name}"
                out.append({
                    "user": user, "path": child_path, "decoded": False,
                    "first_accessed": None, "last_accessed": _written(child),
                    "access_count": None,  # the registry does not record one
                })
                walk(child, child_path, depth + 1)
        except Exception as ex:
            skipped.append({"key": path, "reason": str(ex)})

    for place in (r"\Software\Microsoft\Windows\Shell\BagMRU",
                  r"\Local Settings\Software\Microsoft\Windows\Shell\BagMRU"):
        bags = _key(hive, place)
        if bags is not None:
            walk(bags, "BagMRU", 0)
    return {"entries": out, "skipped": skipped}


@sidecar.method("jumplists")
def jumplists(params: Any) -> dict[str, Any]:
    """One row per jump list file. What is inside is not decoded yet (TODO 4.1: read the OLE
    DestList stream), so the target and its access time are null rather than the jump list
    file's own path and date."""
    jl_dir = Path(params["jumplist_dir"])
    user = params.get("user", "?")
    out = []
    for f in sorted(jl_dir.glob("*.automaticDestinations-ms")):
        out.append({
            "user": user, "app_id": f.name.split(".")[0],
            "target_path": None, "access_time": None,
            "source_file": f.name, "decoded": False,
        })
    return {"entries": out}


# -------------------- LNK --------------------

@sidecar.method("lnk")
def lnk(params: Any) -> dict[str, Any]:
    try:
        import pylnk3  # type: ignore[import-not-found]
    except Exception as ex:
        raise RuntimeError("pylnk3 is not installed (pip install pylnk3)") from ex
    parsed = pylnk3.parse(params["path"])
    return {
        "target_path": str(getattr(parsed, "path", "") or ""),
        "arguments": getattr(parsed, "arguments", None),
        "icon": getattr(parsed, "icon", None),
        "working_dir": getattr(parsed, "working_dir", None),
        "target_created": _utc_iso(getattr(parsed, "creation_time", None)),
        "target_modified": _utc_iso(getattr(parsed, "modification_time", None)),
        "target_accessed": _utc_iso(getattr(parsed, "access_time", None)),
        "volume_serial": getattr(parsed, "volume_serial_number", None),
        "machine_id": getattr(parsed, "machine_identifier", None),
    }


# -------------------- EVTX --------------------

# The one log being paged through: (path, rows, records that could not be read). Only the last
# one is kept; a folder of logs would otherwise all stay in memory until the sidecar ends.
_evtx_cache: tuple[str, list[dict[str, Any]], int] | None = None


def _attribute(parent: Any, tag: str, name: str) -> str:
    """An attribute of a child element, or "" when either is missing: a record without a
    provider is still a record."""
    child = parent.find(tag) if parent is not None else None
    return child.get(name, "") if child is not None else ""


def _load_evtx(path: str) -> tuple[list[dict[str, Any]], int]:
    global _evtx_cache
    if _evtx_cache is not None and _evtx_cache[0] == path:
        return _evtx_cache[1], _evtx_cache[2]
    _evtx_cache = None
    try:
        from Evtx.Evtx import Evtx  # type: ignore[import-not-found]
        from Evtx.Views import evtx_record_xml_view  # type: ignore[import-not-found]
        import xml.etree.ElementTree as ET
    except Exception as ex:
        raise RuntimeError("python-evtx is not installed (pip install python-evtx)") from ex

    rows: list[dict[str, Any]] = []
    unreadable = 0
    ns = "{http://schemas.microsoft.com/win/2004/08/events/event}"
    with Evtx(path) as evtx:
        for r in evtx.records():
            report_progress(records=len(rows))
            try:
                xml = evtx_record_xml_view(r)
                root = ET.fromstring(xml)
                sys_el = root.find(f"{ns}System")
                event_id = _int_or_none(sys_el.findtext(f"{ns}EventID")) if sys_el is not None else None
                provider = _attribute(sys_el, f"{ns}Provider", "Name")
                channel = sys_el.findtext(f"{ns}Channel", "") if sys_el is not None else ""
                computer = sys_el.findtext(f"{ns}Computer", "") if sys_el is not None else ""
                ts_str = _attribute(sys_el, f"{ns}TimeCreated", "SystemTime")
                level = sys_el.findtext(f"{ns}Level", "") if sys_el is not None else ""
                summary_parts = []
                edata = root.find(f"{ns}EventData")
                if edata is not None:
                    for d in edata.findall(f"{ns}Data"):
                        if d.text:
                            summary_parts.append(f"{d.get('Name', '?')}={d.text}")
                rows.append({
                    "record_id": _int_or_none(sys_el.findtext(f"{ns}EventRecordID")) if sys_el is not None else None,
                    "event_id": event_id, "provider": provider, "channel": channel,
                    "computer": computer, "user": None, "timestamp": ts_str,
                    "level": level,
                    "summary": " | ".join(summary_parts[:6]) or f"EventID {'not recorded' if event_id is None else event_id}",
                })
            except Exception as ex:
                unreadable += 1
                if unreadable <= 20:
                    sys.stderr.write(f"[evtx] record skipped: {ex}\n")
    _evtx_cache = (path, rows, unreadable)
    return rows, unreadable


@sidecar.method("evtx_page")
def evtx_page(params: Any) -> dict[str, Any]:
    rows, unreadable = _load_evtx(params["path"])
    cursor = int(params.get("cursor", 0))
    limit = int(params.get("limit", 1000))
    return {"entries": rows[cursor:cursor + limit], "unreadable_records": unreadable}


# -------------------- Browser history (Chromium / Firefox) --------------------

_CHROME_EPOCH = _dt.datetime(1601, 1, 1, tzinfo=_dt.timezone.utc)
_UNIX_EPOCH = _dt.datetime(1970, 1, 1, tzinfo=_dt.timezone.utc)

# A live SQLite database is more than one file: recent writes sit in <db>-wal (indexed by
# <db>-shm) until a checkpoint, and an interrupted transaction leaves <db>-journal. Firefox
# runs places.sqlite in WAL mode, so without the -wal file the newest visits are missing.
_SQLITE_COMPANION_SUFFIXES = ("-wal", "-shm", "-journal")


def _micros_to_dt(epoch: _dt.datetime, micros: Any) -> _dt.datetime | None:
    """Microseconds since ``epoch`` -> datetime. None when unset; raises ValueError when the
    stored value is not a representable time (hostile or corrupt row)."""
    if micros is None or micros == 0:
        return None
    if isinstance(micros, bool) or not isinstance(micros, (int, float)):
        raise ValueError(f"timestamp is not a number: {type(micros).__name__}")
    try:
        return epoch + _dt.timedelta(microseconds=micros)
    except (OverflowError, ValueError) as ex:
        raise ValueError(f"timestamp out of range: {micros}") from ex


def _chrome_to_dt(micros: Any) -> _dt.datetime | None:
    return _micros_to_dt(_CHROME_EPOCH, micros)


def _lossy_text(value: bytes) -> str:
    return value.decode("utf-8", errors="replace")


def _as_text(value: Any) -> str | None:
    if value is None:
        return None
    if isinstance(value, (bytes, bytearray)):
        return _lossy_text(bytes(value))
    return str(value)


def _read_history_db(db_path: Path, query: str) -> tuple[list[tuple[Any, ...]], str | None]:
    """Run ``query`` against a private copy of ``db_path`` and return (rows, read_error).

    The evidence directory is never written to: the database and its -wal / -shm /
    -journal companions are copied into a fresh temporary directory (which is removed
    afterwards) and SQLite only ever opens the copy. Text is decoded leniently so one
    title with invalid UTF-8 cannot fail the query. If the database is damaged part-way
    through, the rows read up to that point are returned together with the error text.
    """
    import shutil
    import tempfile

    tmp_dir = Path(tempfile.mkdtemp(prefix="cinder-history-"))
    rows: list[tuple[Any, ...]] = []
    read_error: str | None = None
    try:
        copy = tmp_dir / db_path.name
        shutil.copyfile(db_path, copy)  # contents only: a read-only source must not make a read-only copy
        for suffix in _SQLITE_COMPANION_SUFFIXES:
            companion = db_path.with_name(db_path.name + suffix)
            if companion.is_file():
                shutil.copyfile(companion, tmp_dir / companion.name)
        con = sqlite3.connect(str(copy))
        try:
            con.text_factory = _lossy_text
            try:
                for row in con.execute(query):
                    rows.append(tuple(row))
            except sqlite3.Error as ex:
                read_error = str(ex)
        finally:
            con.close()
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)
    return rows, read_error


def _history_rows(raw_rows: list[tuple[Any, ...]], user: str, browser: str,
                  epoch: _dt.datetime) -> tuple[list[dict[str, Any]], int, int]:
    """Convert raw (url, title, visit_count, last_visit) rows one at a time. A row that
    cannot be converted is counted and skipped; a row whose only problem is its timestamp
    is kept with ``timestamp: null`` and counted separately. Nothing is made up: a NULL
    visit count stays null."""
    out: list[dict[str, Any]] = []
    row_errors = 0
    timestamp_errors = 0
    for raw in raw_rows:
        try:
            url, title, visit_count, last_visit = raw
            try:
                timestamp = _utc_iso(_micros_to_dt(epoch, last_visit))
            except ValueError:
                timestamp = None
                timestamp_errors += 1
            out.append({
                "user": user, "browser": browser,
                "url": _as_text(url) or "", "title": _as_text(title) or "",
                "visit_count": int(visit_count) if isinstance(visit_count, (int, float)) else None,
                "timestamp": timestamp,
                "visit_type": None,
            })
        except Exception:
            row_errors += 1
    return out, row_errors, timestamp_errors


@sidecar.method("browser_history")
def browser_history(params: Any) -> dict[str, Any]:
    profile = Path(params["profile_path"])
    browser = params["browser"].lower()
    user = params.get("user", "?")
    if browser in ("chrome", "chromium", "edge", "brave", "opera"):
        db_path = profile / "History"
        query = "SELECT url, title, visit_count, last_visit_time FROM urls ORDER BY last_visit_time DESC"
        epoch = _CHROME_EPOCH   # microseconds since 1601
    elif browser == "firefox":
        db_path = profile / "places.sqlite"
        query = "SELECT url, title, visit_count, last_visit_date FROM moz_places ORDER BY last_visit_date DESC"
        epoch = _UNIX_EPOCH     # microseconds since 1970
    elif browser == "safari":
        # TODO 4.1: parse plist + History.db
        raise RuntimeError("Safari history is not supported yet; nothing was read")
    else:
        raise ValueError(f"unknown browser: {browser}")
    if not db_path.is_file():
        return {"entries": [], "read_error": f"there is no {db_path.name} file in this profile"}

    raw_rows, read_error = _read_history_db(db_path, query)
    entries, row_errors, timestamp_errors = _history_rows(raw_rows, user, browser, epoch)
    result: dict[str, Any] = {
        "entries": entries,
        "row_errors": row_errors,
        "timestamp_errors": timestamp_errors,
    }
    if read_error is not None:
        result["read_error"] = read_error
    return result


# -------------------- SRUM (libesedb) --------------------

@sidecar.method("srum_applications")
def srum_applications(params: Any) -> dict[str, Any]:
    """Not decoded yet (TODO 4.1: map the ESE columns by name). It says so with an error: it
    used to answer with one row per record saying user "?", application "?" and zero bytes."""
    raise RuntimeError("Reading SRUM (SRUDB.dat) is not supported yet; nothing was read from "
                       + Path(params["srudb_path"]).name)


def main() -> None:
    asyncio.run(sidecar.serve())


if __name__ == "__main__":
    main()
