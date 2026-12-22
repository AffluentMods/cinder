"""Registry artifacts, read by regipy from hives written by ``hive_builder``.

These methods used to swallow every error, and two of them called functions regipy does not have:
they answered "no USB devices" and "no networks" for every hive there is.
"""

from __future__ import annotations

import codecs
import datetime as dt
import struct
from types import SimpleNamespace

import pytest
from hive_builder import DEFAULT_TIME, Key, build, filetime

from windows import win_worker as ww

WHEN = DEFAULT_TIME.isoformat()


@pytest.fixture
def hive(tmp_path):
    def _write(root: Key, name: str = "SYSTEM") -> str:
        path = tmp_path / name
        path.write_bytes(build(root, name))
        return str(path)
    return _write


def _usb(serial: str, name: str | None = None, written: dt.datetime = DEFAULT_TIME) -> Key:
    device = Key(values={"FriendlyName": name} if name else {}, written=written)
    return Key({"Enum": Key({"USBSTOR": Key({"Disk&Ven_Demo": Key({serial: device})})})})


def test_usb_devices_come_from_the_control_set_in_use_and_from_older_ones(hive) -> None:
    older = DEFAULT_TIME - dt.timedelta(days=30)
    system = Key({
        "ControlSet001": Key({"Enum": Key({"USBSTOR": Key({"Disk&Ven_Demo": Key({
            "SAME": Key(written=older), "OLD": Key(written=older)})})})}),
        "ControlSet002": _usb("SAME", "Demo Stick"),
        "Select": Key(values={"Current": 2}),
    })
    result = ww.registry_usb({"system_hive": hive(system)})
    assert result["skipped"] == []
    by_serial = {e["serial"]: e for e in result["entries"]}
    assert len(result["entries"]) == 2
    assert by_serial["SAME"]["friendly_name"] == "Demo Stick"
    assert by_serial["SAME"]["control_set"] == "ControlSet002"
    assert by_serial["SAME"]["last_connected"] == WHEN
    assert by_serial["OLD"]["control_set"] == "ControlSet001"


def test_a_hive_without_the_key_is_empty_and_a_broken_hive_is_an_error(hive, tmp_path) -> None:
    assert ww.registry_usb({"system_hive": hive(Key({"ControlSet001": Key()}))})["entries"] == []
    broken = tmp_path / "broken"
    broken.write_bytes(b"not a hive" * 1000)
    with pytest.raises(ValueError, match="not a readable registry hive"):
        ww.registry_usb({"system_hive": str(broken)})


def test_a_part_that_cannot_be_read_is_named(hive, monkeypatch) -> None:
    path = hive(Key({"ControlSet001": _usb("S1")}))
    monkeypatch.setattr(ww, "_written", lambda key: (_ for _ in ()).throw(ValueError("bad cell")))
    result = ww.registry_usb({"system_hive": path})
    assert result["entries"] == []
    assert result["skipped"] == [{"key": r"ControlSet001\Enum\USBSTOR\Disk&Ven_Demo", "reason": "bad cell"}]


def test_wifi_gives_the_network_name_and_local_times_without_an_offset(hive) -> None:
    stamp = struct.pack("<8H", 2021, 3, 4, 4, 5, 6, 7, 0)
    profiles = Key({
        "{11111111-0000-0000-0000-000000000000}": Key(values={
            "ProfileName": "Cafe Demo", "NameType": 0x47, "DateCreated": stamp, "DateLastConnected": stamp}),
        "{22222222-0000-0000-0000-000000000000}": Key(values={"ProfileName": "Wired", "NameType": 6}),
    })
    software = Key({"Microsoft": Key({"Windows NT": Key({"CurrentVersion": Key({"NetworkList": Key({"Profiles": profiles})})})})})
    result = ww.registry_wifi({"software_hive": hive(software, "SOFTWARE")})
    assert result["entries"] == [
        {"ssid": "Cafe Demo", "first_seen": "2021-03-04T05:06:07", "last_seen": "2021-03-04T05:06:07", "auth": None}]


def test_shellbags_do_not_invent_a_count_or_a_folder(hive) -> None:
    bags = Key({"0": Key({"1": Key()})})
    ntuser = Key({"Software": Key({"Microsoft": Key({"Windows": Key({"Shell": Key({"BagMRU": bags})})})})})
    entries = ww.shellbags({"ntuser_path": hive(ntuser, "NTUSER.DAT"), "user": "kim"})["entries"]
    assert [e["path"] for e in entries] == [r"BagMRU\0", r"BagMRU\0\1"]
    assert all(e["access_count"] is None and e["decoded"] is False for e in entries)
    assert entries[0]["last_accessed"] == WHEN


def test_userassist_keeps_the_real_count_and_time(hive) -> None:
    def record(runs: int, last: int) -> bytes:
        return struct.pack("<IIII", 0, runs, 3, 4500) + bytes(44) + struct.pack("<Q", last) + bytes(4)
    count = Key(values={
        codecs.encode("C:\\calc.exe", "rot-13"): record(7, filetime(DEFAULT_TIME)),
        codecs.encode("never.exe", "rot-13"): record(0, 0),
    })
    path = ["Software", "Microsoft", "Windows", "CurrentVersion", "Explorer", "UserAssist",
            "{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}"]
    root = Key({"Count": count})
    for name in reversed(path):
        root = Key({name: root})
    entries = ww.registry_userassist({"ntuser_path": hive(root, "NTUSER.DAT")})["entries"]
    assert entries[0] == {"user": "", "program": "C:\\calc.exe", "run_count": 7, "focus_ms": 4500, "last_executed": WHEN}
    assert entries[1]["last_executed"] is None, "never run is not the year 1601"


@pytest.mark.parametrize("flag, expected", [("True", True), ("False", False), (None, None), (True, True)])
def test_shimcache_does_not_call_every_program_executed(monkeypatch, flag, expected) -> None:
    import regipy.plugins.system.shimcache as shimcache

    class Fake:
        def __init__(self, _hive) -> None:
            self.entries = [{"path": "C:\\x.exe", "exec_flag": flag, "last_mod_date": DEFAULT_TIME}]

        def run(self) -> None:
            pass

    monkeypatch.setattr(shimcache, "ShimCachePlugin", Fake)
    monkeypatch.setattr(ww, "_open_hive", lambda path: SimpleNamespace())
    assert ww.registry_shimcache({"system_hive": "x"})["entries"] == [
        {"path": "C:\\x.exe", "modified": WHEN, "executed": expected}]


def test_amcache_reads_the_fields_regipy_gives(hive) -> None:
    entry = Key(values={"LowerCaseLongPath": "c:\\demo.exe", "Publisher": "demo", "FileId": "0000" + "a" * 40})
    root = Key({"Root": Key({"InventoryApplicationFile": Key({"demo.exe|1": entry})})})
    assert ww.registry_amcache({"amcache_hive": hive(root, "Amcache.hve")})["entries"] == [
        {"path": "c:\\demo.exe", "sha1": "a" * 40, "first_seen": WHEN, "publisher": "demo"}]


def test_what_is_not_supported_is_an_error_not_an_empty_or_made_up_answer(tmp_path) -> None:
    with pytest.raises(RuntimeError, match="SRUM.*not supported yet"):
        ww.srum_applications({"srudb_path": "SRUDB.dat"})
    with pytest.raises(RuntimeError, match="Safari"):
        ww.browser_history({"profile_path": str(tmp_path), "browser": "safari"})
    with pytest.raises(ValueError, match="unknown browser"):
        ww.browser_history({"profile_path": str(tmp_path), "browser": "netscape"})
    assert "no History file" in ww.browser_history({"profile_path": str(tmp_path), "browser": "chrome"})["read_error"]


def test_a_jump_list_that_is_not_decoded_has_no_target(tmp_path) -> None:
    (tmp_path / "5d696d521de238c3.automaticDestinations-ms").write_bytes(b"x")
    row = ww.jumplists({"jumplist_dir": str(tmp_path)})["entries"][0]
    assert row["app_id"] == "5d696d521de238c3" and row["target_path"] is None and row["access_time"] is None


def test_only_one_event_log_is_kept_in_memory(monkeypatch) -> None:
    loads: list[str] = []

    class FakeEvtx:
        def __init__(self, path: str) -> None:
            loads.append(path)

        def __enter__(self):
            return self

        def __exit__(self, *_):
            return False

        def records(self):
            return ["<not xml"]

    import sys
    monkeypatch.setitem(sys.modules, "Evtx", SimpleNamespace())
    monkeypatch.setitem(sys.modules, "Evtx.Evtx", SimpleNamespace(Evtx=FakeEvtx))
    monkeypatch.setitem(sys.modules, "Evtx.Views", SimpleNamespace(evtx_record_xml_view=lambda r: r))
    monkeypatch.setattr(ww, "_evtx_cache", None)
    assert ww.evtx_page({"path": "a"}) == {"entries": [], "unreadable_records": 1}
    ww.evtx_page({"path": "a"})
    ww.evtx_page({"path": "b"})
    ww.evtx_page({"path": "a"})
    assert loads == ["a", "b", "a"]
