"""Imager: alignment under read errors, retry cap, format honesty, verification."""

from __future__ import annotations

import hashlib
import os
import sys
import types

import pytest

from imager import imager_worker as iw

MIB = 1 << 20


class FlakySource:
    """Patches os.read so that chosen offsets of one fd fail, the way a bad sector does.

    A failed read does not move the file position (it is undefined after an error on a
    real device; "did not move" is the case that duplicates data if the caller carries
    on reading blindly).
    """

    def __init__(self, monkeypatch, fd: int, bad: dict[int, int]) -> None:
        # bad: sector-aligned offset -> number of times a read touching it fails
        # (-1 = always).
        self.fd = fd
        self.bad = dict(bad)
        self.failures = 0
        self._real_read = os.read
        monkeypatch.setattr(os, "read", self._read)

    def _read(self, fd: int, n: int) -> bytes:
        if fd != self.fd:
            return self._real_read(fd, n)
        pos = os.lseek(fd, 0, os.SEEK_CUR)
        for offset, remaining in self.bad.items():
            if remaining != 0 and pos <= offset < pos + n:
                if remaining > 0:
                    self.bad[offset] = remaining - 1
                self.failures += 1
                if self.failures > 10_000:
                    raise AssertionError("reader is retrying without bound")
                raise OSError(5, "Input/output error")
        return self._real_read(fd, n)


@pytest.fixture
def source(tmp_path):
    data = os.urandom(3 * MIB + 1536)
    path = tmp_path / "source.bin"
    path.write_bytes(data)
    return path, data


def _image_with_faults(monkeypatch, tmp_path, source, bad, **job):
    path, data = source
    out = tmp_path / "out.dd"
    real_open = iw._open_source
    flaky: list[FlakySource] = []

    def open_and_break(p):
        fd, size = real_open(p)
        flaky.append(FlakySource(monkeypatch, fd, bad))
        return fd, size

    monkeypatch.setattr(iw, "_open_source", open_and_break)
    result = iw.image({"sourceDevice": str(path), "outputPath": str(out), "format": 0, **job})
    return result, out.read_bytes(), data


def test_job_keys_are_accepted_in_camel_pascal_and_snake_case(tmp_path, source) -> None:
    path, data = source
    digest = hashlib.sha256(data).hexdigest()
    jobs = [
        # What the C# caller sends: JsonSerializerDefaults.Web => camelCase, enum as number.
        {"sourceDevice": str(path), "outputPath": str(tmp_path / "a.dd"), "format": 0,
         "readErrorRetry": True, "readErrorRetries": 2, "caseNumber": None},
        {"SourceDevice": str(path), "OutputPath": str(tmp_path / "b.dd"), "Format": "Raw"},
        {"source_device": str(path), "output_path": str(tmp_path / "c.dd")},
    ]
    for job in jobs:
        result = iw.image(job)
        assert result["sha256"] == digest
        assert result["bytes_written"] == len(data)


def test_missing_required_field_is_a_clear_error_not_a_keyerror(tmp_path) -> None:
    with pytest.raises(ValueError, match="SourceDevice"):
        iw.image({"outputPath": str(tmp_path / "x.dd")})


def test_transient_read_error_does_not_lengthen_or_shift_the_image(monkeypatch, tmp_path, source) -> None:
    # The sector at 1 MiB + 4096 fails once and then reads fine.
    result, image, data = _image_with_faults(monkeypatch, tmp_path, source, {MIB + 4096: 1})
    assert len(image) == len(data)
    assert image == data
    assert result["bad_sectors"] == 0
    assert result["bytes_written"] == len(data)
    assert result["sha256"] == hashlib.sha256(data).hexdigest()


def test_persistent_bad_sector_is_zero_filled_in_place_and_counted(monkeypatch, tmp_path, source) -> None:
    bad_offset = 2 * MIB + 512 * 7
    result, image, data = _image_with_faults(monkeypatch, tmp_path, source, {bad_offset: -1})
    assert len(image) == len(data)
    expected = bytearray(data)
    expected[bad_offset:bad_offset + 512] = b"\x00" * 512
    assert image == bytes(expected), "only the unreadable sector may differ from the source"
    assert result["bad_sectors"] == 1
    assert result["bad_ranges"] == [[bad_offset, 512]]
    # The reported hash is the hash of the image as written, and the result says it is
    # not a clean acquisition.
    assert result["sha256"] == hashlib.sha256(bytes(expected)).hexdigest()
    assert result["sha256"] != hashlib.sha256(data).hexdigest()


def test_retries_per_sector_are_capped(monkeypatch, tmp_path, source) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    real_open = iw._open_source
    holder: list[FlakySource] = []

    def open_and_break(p):
        fd, size = real_open(p)
        holder.append(FlakySource(monkeypatch, fd, {0: -1}))
        return fd, size

    monkeypatch.setattr(iw, "_open_source", open_and_break)
    iw.image({"sourceDevice": str(path), "outputPath": str(out), "readErrorRetries": 3})
    # One failed chunk read, 1 + 3 attempts at the 4 KiB around the bad sector, then 1 + 3
    # at the sector itself.
    assert holder[0].failures == 1 + 4 + 4


def test_read_error_with_retry_disabled_fails_the_job(monkeypatch, tmp_path, source) -> None:
    with pytest.raises(OSError):
        _image_with_faults(monkeypatch, tmp_path, source, {4096: -1}, readErrorRetry=False)


def test_unsized_source_that_never_reads_again_stops_instead_of_zero_filling_forever(monkeypatch, tmp_path) -> None:
    # A device whose size cannot be determined and which fails from 1 MiB onwards: the
    # old EWF loop wrote zeros until the disk filled.
    path = tmp_path / "device.bin"
    path.write_bytes(os.urandom(MIB))
    fd = os.open(path, os.O_RDONLY | getattr(os, "O_BINARY", 0))
    real_read = os.read
    calls = {"n": 0}

    def read(f, n):
        if f == fd and os.lseek(f, 0, os.SEEK_CUR) >= MIB:
            calls["n"] += 1
            if calls["n"] > 1_000_000:
                raise AssertionError("unbounded retry loop")
            raise OSError(5, "Input/output error")
        return real_read(f, n)

    monkeypatch.setattr(os, "read", read)
    monkeypatch.setattr(iw, "MAX_UNSIZED_BAD_RUN", 64 * 1024)
    reader = iw._SourceReader(fd, None, retry=True, retries=1)
    try:
        produced = 0
        with pytest.raises(OSError, match="size is unknown"):
            for chunk in reader:
                produced += len(chunk)
        assert produced == MIB
    finally:
        os.close(fd)


@pytest.mark.parametrize("fmt", [1, "Ewf", "E01"])
def test_writing_an_e01_is_refused_whether_or_not_the_library_is_there(monkeypatch, tmp_path, source, fmt) -> None:
    # libewf-python has no write support at all. The tests that were here ran against a stand-in
    # that had it, and so passed for code that could never have worked.
    path, _ = source
    out = tmp_path / "evidence.E01"
    for module in (None, types.SimpleNamespace(handle=object)):
        monkeypatch.setitem(sys.modules, "pyewf", module)
        with pytest.raises(NotImplementedError, match="built-in imager"):
            iw.image({"sourceDevice": str(path), "outputPath": str(out), "format": fmt})
    assert list(tmp_path.glob("evidence.E01*")) == [], "raw data must never be written under an .E01 name"


@pytest.mark.parametrize("fmt", [2, 3, 4, "Aff4", "Vhd", "Vhdx"])
def test_formats_without_a_writer_are_refused(tmp_path, source, fmt) -> None:
    path, _ = source
    out = tmp_path / "evidence.img"
    with pytest.raises(NotImplementedError):
        iw.image({"sourceDevice": str(path), "outputPath": str(out), "format": fmt})
    assert not out.exists()


def _fake_pyewf(monkeypatch, media: bytes, segments: list[str]) -> bytearray:
    """A stand-in for reading: the media stream is not the bytes of the container file."""
    store = bytearray(media)

    class Handle:
        def open(self, names):
            assert names == segments
            self.pos = 0

        def read(self, n):
            chunk = bytes(store[self.pos:self.pos + n])
            self.pos += len(chunk)
            return chunk

        def close(self):
            pass

    monkeypatch.setitem(sys.modules, "pyewf", types.SimpleNamespace(handle=Handle, glob=lambda p: segments))
    return store


def test_verifying_an_e01_compares_the_media_stream(monkeypatch, tmp_path) -> None:
    data = os.urandom(MIB + 5)
    e01 = tmp_path / "evidence.E01"
    e01.write_bytes(b"EVF\x09\x0d\x0a\xff\x00 container bytes, not media")
    (tmp_path / "evidence.E01.sha256").write_text(hashlib.sha256(data).hexdigest(), encoding="utf-8")
    store = _fake_pyewf(monkeypatch, data, [str(e01)])
    verified = iw.verify({"image_path": str(e01)})
    assert verified["match"] is True and verified["bytes_verified"] == len(data)

    store[100] ^= 0xFF
    assert iw.verify({"image_path": str(e01)})["match"] is False

    # Without pyewf an E01 cannot be verified; hashing the container file instead would
    # compare the wrong bytes.
    monkeypatch.setitem(sys.modules, "pyewf", None)
    with pytest.raises(RuntimeError, match="libewf-python"):
        iw.verify({"image_path": str(e01)})


# -------------------- what the output may not be --------------------

def _links_to(path, tmp_path):
    yield path
    hard = tmp_path / "hard.dd"
    os.link(path, hard)
    yield hard
    if sys.platform != "win32":  # needs a privilege on Windows
        soft = tmp_path / "soft.dd"
        soft.symlink_to(path)
        yield soft


def test_the_source_is_never_the_output(tmp_path, source) -> None:
    path, data = source
    for target in _links_to(path, tmp_path):
        with pytest.raises(ValueError, match="is the source"):
            iw.image({"sourceDevice": str(path), "outputPath": str(target), "overwrite": True})
        with pytest.raises(ValueError, match="is the source"):
            iw.convert({"source": str(path), "destination": str(target), "overwrite": True})
        assert path.read_bytes() == data


def test_a_conversion_never_replaces_a_segment_of_its_source(monkeypatch, tmp_path) -> None:
    segments = [tmp_path / "e.E01", tmp_path / "e.E02"]
    for seg in segments:
        seg.write_bytes(b"segment")
    _fake_pyewf(monkeypatch, b"media", [str(x) for x in segments])
    with pytest.raises(ValueError, match="is the source"):
        iw.convert({"source": str(segments[0]), "destination": str(segments[1]), "overwrite": True})
    assert segments[1].read_bytes() == b"segment"


@pytest.mark.parametrize("device", ["\\\\.\\PhysicalDrive9", "/dev/null"])
def test_a_device_is_never_the_output(tmp_path, source, device) -> None:
    if device == "/dev/null" and sys.platform == "win32":
        pytest.skip("no such device on Windows")
    with pytest.raises(ValueError, match="is a device"):
        iw.image({"sourceDevice": str(source[0]), "outputPath": device, "overwrite": True})


@pytest.mark.parametrize("suffix", ["", ".partial", ".sha256"])
def test_an_existing_file_is_replaced_only_when_asked(tmp_path, source, suffix) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    old = tmp_path / f"out.dd{suffix}"
    old.write_bytes(b"an earlier image")
    with pytest.raises(FileExistsError):
        iw.image({"sourceDevice": str(path), "outputPath": str(out)})
    with pytest.raises(FileExistsError):
        iw.convert({"source": str(path), "destination": str(out)})
    assert old.read_bytes() == b"an earlier image"

    iw.image({"sourceDevice": str(path), "outputPath": str(out), "overwrite": True})
    assert out.read_bytes() == data
    assert iw.verify({"image_path": str(out)})["match"] is True


# -------------------- sources that fail --------------------

def _break(monkeypatch, fails, size=None):
    """Make reads of the source fail where ``fails(position, length)`` says so."""
    real_open, real_read = iw._open_source, os.read
    fds: list[int] = []

    def opener(p):
        fd, real_size = real_open(p)
        fds.append(fd)
        return fd, size or real_size

    def read(fd, n):
        if fd in fds and fails(os.lseek(fd, 0, os.SEEK_CUR), n):
            raise OSError(5, "Input/output error")
        return real_read(fd, n)

    monkeypatch.setattr(iw, "_open_source", opener)
    monkeypatch.setattr(os, "read", read)


def test_a_drive_that_drops_off_is_not_an_image_of_zeros(monkeypatch, tmp_path, source) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    _break(monkeypatch, lambda pos, n: pos + n > MIB)
    with pytest.raises(OSError, match=f"unreadable at offset {MIB}"):
        iw.image({"sourceDevice": str(path), "outputPath": str(out), "readErrorRetries": 0,
                  "abortAfterUnreadableMiB": 1})
    assert not out.exists()
    assert (tmp_path / "out.dd.partial").read_bytes()[:MIB] == data[:MIB], "what was read is kept"


def test_the_limit_can_be_lifted(monkeypatch, tmp_path, source) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    monkeypatch.setattr(iw, "MAX_BAD_RUN", 4096)
    _break(monkeypatch, lambda pos, n: pos + n > MIB)
    result = iw.image({"sourceDevice": str(path), "outputPath": str(out), "readErrorRetries": 0,
                       "abortAfterUnreadableMiB": 0})
    assert result["bytes_written"] == len(data)
    assert result["bad_ranges"] == [[MIB, len(data) - MIB]]


def test_a_source_that_ends_early_is_an_error(monkeypatch, tmp_path, source) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    _break(monkeypatch, lambda pos, n: False, size=len(data) + 4096)
    with pytest.raises(OSError, match=f"ended at {len(data)} of"):
        iw.image({"sourceDevice": str(path), "outputPath": str(out)})
    assert not out.exists()


def test_a_drive_with_4k_sectors_loses_only_the_bad_one(monkeypatch, tmp_path) -> None:
    # Such a drive refuses any read that is not whole sectors. Falling back to 512 bytes
    # turned one bad sector into a whole megabyte of zeros.
    data = os.urandom(2 * MIB)
    path = tmp_path / "source.bin"
    path.write_bytes(data)
    bad = MIB + 4096 * 5
    _break(monkeypatch, lambda pos, n: n % 4096 != 0 or pos <= bad < pos + n)
    out = tmp_path / "out.dd"
    result = iw.image({"sourceDevice": str(path), "outputPath": str(out)})
    expected = bytearray(data)
    expected[bad:bad + 4096] = bytes(4096)
    assert out.read_bytes() == bytes(expected)
    assert result["bad_ranges"] == [[bad, 4096]]


def test_convert_refuses_a_target_format_it_cannot_write(tmp_path, source) -> None:
    path, data = source
    dst = tmp_path / "copy.dd"
    result = iw.convert({"source": str(path), "destination": str(dst), "format": "raw"})
    assert dst.read_bytes() == data and result["sha256"] == hashlib.sha256(data).hexdigest()
    with pytest.raises(NotImplementedError):
        iw.convert({"source": str(path), "destination": str(tmp_path / "copy.E01"), "format": "e01"})
    assert not (tmp_path / "copy.E01").exists()


def test_image_writes_companion_digests_and_verify_uses_them(tmp_path, source) -> None:
    path, data = source
    out = tmp_path / "out.dd"
    result = iw.image({"sourceDevice": str(path), "outputPath": str(out)})
    sha_file = tmp_path / "out.dd.sha256"
    md5_file = tmp_path / "out.dd.md5"
    assert result["digest_files"] == [str(sha_file), str(md5_file)]
    assert sha_file.read_text(encoding="utf-8") == f"{hashlib.sha256(data).hexdigest()}  out.dd\n"
    assert md5_file.read_text(encoding="utf-8").split()[0] == hashlib.md5(data).hexdigest()

    verified = iw.verify({"image_path": str(out)})
    assert verified["match"] is True
    assert verified["bytes_verified"] == len(data)

    # Flip one byte of the image: verification must now fail.
    corrupted = bytearray(out.read_bytes())
    corrupted[12345] ^= 0xFF
    out.write_bytes(bytes(corrupted))
    tampered = iw.verify({"image_path": str(out)})
    assert tampered["match"] is False
    assert tampered["reason"]


def test_imaging_reports_progress_the_client_can_show(spawn, tmp_path, source) -> None:
    # The worker is serial: a `progress` request sent during `image` is answered only after
    # the image is done. What the C# SidecarDiskImager shows comes from these notifications,
    # so they have to carry every field of its progress record.
    path, data = source
    sc = spawn("-m", "imager.imager_worker")
    result = sc.call("image", {"sourceDevice": str(path), "outputPath": str(tmp_path / "p.dd"), "format": 0})
    assert result["bytes_written"] == len(data)
    assert sc.notifications, "no progress notification during imaging"
    note = sc.notifications[0]["params"]
    assert note["id"] == 1
    assert 0 < note["bytes_read"] <= len(data)
    assert note["total_bytes"] == len(data)
    assert note["bad_sectors"] == 0
    assert note["phase"] == "imaging"
    assert isinstance(note["throughput"], (int, float)) and note["throughput"] >= 0


def test_verify_without_any_reference_hash_does_not_claim_a_match(tmp_path, source) -> None:
    path, data = source
    result = iw.verify({"image_path": str(path)})
    assert result["match"] is None
    assert "no reference hash" in result["reason"]
    assert result["expected_sha256"] is None and result["expected_md5"] is None
    assert result["actual_sha256"] == hashlib.sha256(data).hexdigest()


def test_verify_with_a_malformed_companion_is_an_error(tmp_path, source) -> None:
    path, _ = source
    (tmp_path / "source.bin.sha256").write_text("not a digest\n", encoding="utf-8")
    with pytest.raises(ValueError, match="valid sha256"):
        iw.verify({"image_path": str(path)})


def test_verify_through_the_protocol_reports_null_match(spawn, tmp_path, source) -> None:
    # End to end, as ImageVerifier would see it: "match" must be JSON null, which the C#
    # side reads as "not verified" (false), never true.
    path, _ = source
    sc = spawn("-m", "imager.imager_worker")
    result = sc.call("verify", {"image_path": str(path)})
    assert "match" in result and result["match"] is None
