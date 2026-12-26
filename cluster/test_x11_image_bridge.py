#!/usr/bin/env python3
"""Dependency-free tests for the auditable X11 image bridge endpoint."""

from __future__ import annotations

import argparse
import base64
import hashlib
import importlib.machinery
import importlib.util
import io
import json
import logging.handlers
import os
from pathlib import Path
import select
import signal
import socket as socket_module
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock
import zlib


SOURCE = Path(__file__).with_name("x11-image-bridge")
LOADER = importlib.machinery.SourceFileLoader("x11_image_bridge", str(SOURCE))
SPEC = importlib.util.spec_from_loader(LOADER.name, LOADER)
if SPEC is None:
    raise RuntimeError(f"could not load {SOURCE}")
BRIDGE = importlib.util.module_from_spec(SPEC)
LOADER.exec_module(BRIDGE)


def _missing(name: str):
    def fail(*_args, **_kwargs):
        raise AssertionError(f"required bridge function is missing: {name}")

    return fail


parse_png_dimensions = getattr(
    BRIDGE, "parse_png_dimensions", _missing("parse_png_dimensions")
)
validate_png = getattr(BRIDGE, "validate_png", _missing("validate_png"))
configure_logging = getattr(
    BRIDGE, "configure_logging", _missing("configure_logging")
)
shutdown_logging = getattr(BRIDGE, "shutdown_logging", lambda: None)
log_event = getattr(BRIDGE, "log_event", _missing("log_event"))
log_frame = getattr(BRIDGE, "log_frame", _missing("log_frame"))
is_x11_socket = getattr(
    BRIDGE, "is_x11_socket", _missing("is_x11_socket")
)
resolve_xclip = getattr(BRIDGE, "resolve_xclip", _missing("resolve_xclip"))
ProtocolError = BRIDGE.ProtocolError


def png_chunk(name: bytes, data: bytes) -> bytes:
    body = name + data
    return struct.pack("!I", len(data)) + body + struct.pack("!I", zlib.crc32(body))


def make_png(width: int, height: int) -> bytes:
    ihdr = struct.pack("!IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return BRIDGE.PNG_MAGIC + png_chunk(b"IHDR", ihdr) + png_chunk(b"IEND", b"")


def make_frame(png: bytes) -> bytes:
    return BRIDGE.HEADER.pack(
        BRIDGE.MAGIC, len(png), hashlib.sha256(png).digest()
    ) + png


def make_xauthority_record(
    display_number: bytes = b"103",
    *,
    family: int = 256,
    address: bytes = b"localhost",
    name: bytes = b"MIT-MAGIC-COOKIE-1",
    cookie: bytes = b"0123456789abcdef",
) -> bytes:
    fields = (address, display_number, name, cookie)
    return struct.pack("!H", family) + b"".join(
        struct.pack("!H", len(field)) + field for field in fields
    )


def make_fastx_authority(
    home: Path, server: str, session: str, contents: bytes, mtime: float
) -> Path:
    authority = home / ".fastx_server" / server / "sessions" / session / "authority"
    authority.parent.mkdir(parents=True)
    authority.write_bytes(contents)
    os.utime(authority, (mtime, mtime))
    return authority


class PartialReader:
    def __init__(self, data: bytes, chunk_size: int) -> None:
        self._stream = io.BytesIO(data)
        self._chunk_size = chunk_size

    def read(self, size: int = -1) -> bytes:
        if size < 0:
            size = self._chunk_size
        return self._stream.read(min(size, self._chunk_size))


class HeaderOnlyReader:
    def __init__(self, header: bytes) -> None:
        self._header = header
        self.body_reads = 0

    def read(self, _size: int = -1) -> bytes:
        if self._header:
            header, self._header = self._header, b""
            return header
        self.body_reads += 1
        return b""


class PngSafetyTests(unittest.TestCase):
    def test_parse_png_dimensions_reads_valid_ihdr(self) -> None:
        png_640x480 = make_png(640, 480)
        assert parse_png_dimensions(png_640x480) == (640, 480)

    def test_validate_png_rejects_zero_dimensions(self) -> None:
        for png in (make_png(0, 1), make_png(1, 0)):
            with self.subTest(png=png[16:24].hex()):
                with self.assertRaises(ProtocolError):
                    validate_png(png, 50 * 1024 * 1024)

    def test_validate_png_rejects_oversize_dimensions(self) -> None:
        png_with_width = lambda width: make_png(width, 1)
        try:
            validate_png(png_with_width(16385), 50 * 1024 * 1024)
            raise AssertionError("oversized width was accepted")
        except ProtocolError:
            pass
        with self.assertRaises(ProtocolError):
            validate_png(make_png(1, 16385), 50 * 1024 * 1024)

    def test_validate_png_rejects_excessive_pixel_count(self) -> None:
        with self.assertRaises(ProtocolError):
            validate_png(make_png(10_001, 10_000), 50 * 1024 * 1024)

    def test_parse_png_dimensions_rejects_truncated_ihdr(self) -> None:
        for png in (
            BRIDGE.PNG_MAGIC,
            BRIDGE.PNG_MAGIC + struct.pack("!I", 13) + b"IHDR" + b"\x00" * 7,
            BRIDGE.PNG_MAGIC + struct.pack("!I", 12) + b"IHDR" + b"\x00" * 12,
        ):
            with self.subTest(length=len(png)):
                with self.assertRaises(ProtocolError):
                    parse_png_dimensions(png)


class FrameProtocolTests(unittest.TestCase):
    def test_decode_frame_accepts_partial_reads(self) -> None:
        png = make_png(3, 2)
        decoded = BRIDGE.decode_frame(PartialReader(make_frame(png), 3), 1024 * 1024)
        self.assertIsNotNone(decoded)
        assert decoded is not None
        self.assertEqual(png, decoded[0])
        self.assertEqual(hashlib.sha256(png).digest(), decoded[1])

    def test_decode_frame_rejects_malformed_frames(self) -> None:
        png = make_png(2, 2)
        bad_magic = BRIDGE.HEADER.pack(
            b"BADMAGIC", len(png), hashlib.sha256(png).digest()
        ) + png
        bad_digest = BRIDGE.HEADER.pack(BRIDGE.MAGIC, len(png), b"\x00" * 32) + png
        truncated = make_frame(png)[:-1]
        for frame in (bad_magic, bad_digest, truncated):
            with self.subTest(prefix=frame[:12].hex(), length=len(frame)):
                with self.assertRaises(ProtocolError):
                    BRIDGE.decode_frame(io.BytesIO(frame), 1024 * 1024)

    def test_decode_frame_applies_protocol_cap_before_body_read(self) -> None:
        unsafe_length = BRIDGE.DEFAULT_MAX_BYTES + 1
        reader = HeaderOnlyReader(
            BRIDGE.HEADER.pack(BRIDGE.MAGIC, unsafe_length, b"\x00" * 32)
        )
        with self.assertRaises(ProtocolError):
            BRIDGE.decode_frame(reader, BRIDGE.DEFAULT_MAX_BYTES * 4)
        self.assertEqual(0, reader.body_reads, "unsafe frame body was read")

    def test_one_shot_suppression_allows_a_b_a(self) -> None:
        png_a = make_png(2, 1)
        png_b = make_png(3, 1)

        class SequenceBridge(BRIDGE.X11ImageBridge):
            def __init__(self) -> None:
                super().__init__(
                    xclip="unused",
                    env={},
                    poll_seconds=0.001,
                    max_bytes=1024 * 1024,
                )
                self.images = [png_b, png_a]

            def get_png(self):
                if self.images:
                    return self.images.pop(0)
                self.stop.set()
                return None

        bridge = SequenceBridge()
        bridge.suppress_next_hash = hashlib.sha256(png_a).digest()
        capture = type("Capture", (), {"buffer": io.BytesIO()})()
        original_stdout = BRIDGE.sys.stdout
        try:
            BRIDGE.sys.stdout = capture
            bridge.output_loop()
        finally:
            BRIDGE.sys.stdout = original_stdout

        capture.buffer.seek(0)
        first = BRIDGE.decode_frame(capture.buffer, 1024 * 1024)
        second = BRIDGE.decode_frame(capture.buffer, 1024 * 1024)
        self.assertIsNotNone(first)
        self.assertIsNotNone(second)
        assert first is not None and second is not None
        self.assertEqual(png_b, first[0])
        self.assertEqual(png_a, second[0])
        self.assertIsNone(BRIDGE.decode_frame(capture.buffer, 1024 * 1024))


class OutputLoopTests(unittest.TestCase):
    """Drive output_loop with scripted xclip reads and capture sent frames."""

    def setUp(self) -> None:
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.stderr = io.StringIO()
        configure_logging(
            Path(self.directory.name) / "bridge.log", stderr_stream=self.stderr
        )
        self.addCleanup(shutdown_logging)

    def run_loop(self, reads, after_read=None) -> list[bytes]:
        """Each item is a PNG, None for no image, or an exception to raise."""

        script = list(reads)

        class ScriptedBridge(BRIDGE.X11ImageBridge):
            def _xclip(self, target, *, output, data=None, max_output_bytes=None):
                if not output:
                    return b""
                item = script[0]
                if isinstance(item, Exception):
                    raise item
                if target == "TARGETS":
                    return b"UTF8_STRING\n" if item is None else b"image/png\n"
                return item

            def get_png(self):
                try:
                    return super().get_png()
                finally:
                    script.pop(0)
                    if after_read is not None:
                        after_read(self, len(reads) - len(script))
                    if not script:
                        self.stop.set()

        bridge = ScriptedBridge(
            xclip="unused", env={}, poll_seconds=0.001, max_bytes=1024 * 1024
        )
        capture = type("Capture", (), {"buffer": io.BytesIO()})()
        with mock.patch.object(BRIDGE.sys, "stdout", capture):
            bridge.output_loop()

        capture.buffer.seek(0)
        sent = []
        while (frame := BRIDGE.decode_frame(capture.buffer, 1024 * 1024)) is not None:
            sent.append(frame[0])
        return sent

    def test_transient_read_failure_does_not_resend_the_same_image(self) -> None:
        png = make_png(5, 1)
        timeout = RuntimeError("xclip timed out for target TARGETS")
        self.assertEqual([png], self.run_loop([png, timeout, png]))

    def test_image_copied_again_after_other_content_is_resent(self) -> None:
        png = make_png(5, 1)
        self.assertEqual([png, png], self.run_loop([png, None, png]))

    def test_read_overlapping_a_transport_write_keeps_suppression(self) -> None:
        local = make_png(7, 1)
        incoming = make_png(9, 1)

        def write_during_first_read(bridge, reads_done) -> None:
            if reads_done == 1:
                bridge.set_png(incoming, hashlib.sha256(incoming).digest())

        sent = self.run_loop([local, incoming, incoming], write_during_first_read)
        self.assertEqual([], sent)

    def test_repeated_read_failure_is_logged_once_until_recovery(self) -> None:
        empty = BRIDGE.XclipProcessError("read", "targets", 1)
        self.run_loop([empty] * 20)
        self.assertEqual(1, self.stderr.getvalue().count("xclip_targets_unavailable"))

        self.stderr.truncate(0)
        self.stderr.seek(0)
        self.run_loop([empty, empty, None, empty])
        self.assertEqual(2, self.stderr.getvalue().count("xclip_targets_unavailable"))


class XauthorityParsingTests(unittest.TestCase):
    def test_discovery_bounds_are_fixed_and_auditable(self) -> None:
        self.assertEqual(
            1024 * 1024, getattr(BRIDGE, "MAX_XAUTHORITY_BYTES", None)
        )
        self.assertEqual(256, getattr(BRIDGE, "MAX_XAUTHORITY_RECORDS", None))
        self.assertEqual(32, getattr(BRIDGE, "MAX_FASTX_AUTHORITIES", None))
        self.assertEqual(
            b"MIT-MAGIC-COOKIE-1", getattr(BRIDGE, "XAUTH_COOKIE_NAME", None)
        )

    def test_reads_valid_binary_mit_magic_cookie_record(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(make_xauthority_record(b"103"))

            displays = BRIDGE.read_xauthority_displays(authority)

        self.assertEqual([103], displays)

    def test_authority_read_is_capped_at_limit_plus_one(self) -> None:
        class GrowingAuthorityStream:
            def __init__(self) -> None:
                self.read_sizes = []

            def __enter__(self):
                return self

            def __exit__(self, _exc_type, _exc_value, _traceback) -> None:
                return None

            def read(self, size: int = -1) -> bytes:
                self.read_sizes.append(size)
                return b"\x00" * (BRIDGE.MAX_XAUTHORITY_BYTES + 1)

        stream = GrowingAuthorityStream()
        authority = Path("growing-authority")
        fake_stat = type("Stat", (), {"st_size": 0})()
        with (
            mock.patch.object(BRIDGE.Path, "stat", return_value=fake_stat),
            mock.patch.object(BRIDGE.Path, "open", return_value=stream),
        ):
            with self.assertRaises(RuntimeError):
                BRIDGE.read_xauthority_displays(authority)

        self.assertEqual(
            [BRIDGE.MAX_XAUTHORITY_BYTES + 1],
            stream.read_sizes,
            "authority read was not bounded to the rejection threshold",
        )

    def test_ignores_record_with_wrong_cookie_name(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(
                make_xauthority_record(b"103", name=b"XDM-AUTHORIZATION-1")
            )

            displays = BRIDGE.read_xauthority_displays(authority)

        self.assertEqual([], displays)

    def test_ignores_record_with_empty_cookie(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(make_xauthority_record(b"103", cookie=b""))

            displays = BRIDGE.read_xauthority_displays(authority)

        self.assertEqual([], displays)

    def test_rejects_truncated_binary_authority_fields(self) -> None:
        complete = make_xauthority_record(b"103")
        malformed_inputs = (
            complete[:1],
            complete[:-1],
            complete + b"\x00",
        )
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            for contents in malformed_inputs:
                with self.subTest(length=len(contents)):
                    authority.write_bytes(contents)
                    with self.assertRaises(RuntimeError):
                        BRIDGE.read_xauthority_displays(authority)

    def test_ignores_malformed_nonnumeric_display_record(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(make_xauthority_record(b"not-a-display"))

            displays = BRIDGE.read_xauthority_displays(authority)

        self.assertEqual([], displays)

    def test_rejects_authority_larger_than_one_mibibyte(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(b"\x00" * ((1024 * 1024) + 1))

            with self.assertRaises(RuntimeError):
                BRIDGE.read_xauthority_displays(authority)

    def test_stops_at_the_256_record_bound(self) -> None:
        records = b"".join(
            make_xauthority_record(str(number).encode("ascii"))
            for number in range(256)
        )
        with tempfile.TemporaryDirectory() as directory:
            authority = Path(directory) / "authority"
            authority.write_bytes(records + b"\x00")

            displays = BRIDGE.read_xauthority_displays(authority)

        self.assertEqual(256, len(displays))
        self.assertEqual(0, displays[0])
        self.assertEqual(255, displays[-1])


class X11SocketSafetyTests(unittest.TestCase):
    def test_regular_file_is_not_an_x11_unix_socket(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            marker = Path(directory) / "X103"
            marker.touch()

            self.assertFalse(is_x11_socket(marker))

    def test_unix_socket_path_is_accepted(self) -> None:
        socket_path = mock.Mock()
        socket_path.is_socket.return_value = True

        self.assertTrue(is_x11_socket(socket_path))
        socket_path.is_socket.assert_called_once_with()


class XclipResolutionTests(unittest.TestCase):
    def test_default_prefers_executable_user_local_xclip(self) -> None:
        home = Path("/home/test-user")
        user_local = home / ".local" / "bin" / "xclip"
        with (
            mock.patch.object(BRIDGE.Path, "home", return_value=home),
            mock.patch.object(
                BRIDGE.os, "access", side_effect=lambda path, _mode: Path(path) == user_local
            ),
            mock.patch.object(BRIDGE.shutil, "which") as which,
        ):
            resolved = resolve_xclip(None)

        self.assertEqual(str(user_local), resolved)
        which.assert_not_called()

    def test_default_falls_back_to_path_xclip(self) -> None:
        home = Path("/home/test-user")
        path_xclip = "/usr/bin/xclip"
        with (
            mock.patch.object(BRIDGE.Path, "home", return_value=home),
            mock.patch.object(
                BRIDGE.os,
                "access",
                side_effect=lambda path, _mode: str(path) == path_xclip,
            ),
            mock.patch.object(BRIDGE.shutil, "which", return_value=path_xclip) as which,
        ):
            resolved = resolve_xclip(None)

        self.assertEqual(path_xclip, resolved)
        which.assert_called_once_with("xclip")

    def test_missing_default_xclip_is_rejected(self) -> None:
        with (
            mock.patch.object(BRIDGE.Path, "home", return_value=Path("/home/test-user")),
            mock.patch.object(BRIDGE.os, "access", return_value=False),
            mock.patch.object(BRIDGE.shutil, "which", return_value=None),
        ):
            with self.assertRaises(RuntimeError):
                resolve_xclip(None)


class DisplaySafetyTests(unittest.TestCase):
    def test_executable_uses_portable_python_shebang(self) -> None:
        first_line = SOURCE.read_bytes().splitlines()[0]
        self.assertEqual(b"#!/usr/bin/env python3", first_line)

    def test_helper_documents_python_3_10_or_newer(self) -> None:
        source = SOURCE.read_text(encoding="utf-8")
        self.assertIn("Python 3.10+", source)

    def test_inherited_valid_display_takes_precedence_over_discovery(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            inherited_authority = root / "inherited-authority"
            inherited_authority.write_bytes(make_xauthority_record(b"7"))
            make_fastx_authority(
                home,
                "server-a",
                "session-a",
                make_xauthority_record(b"103"),
                100,
            )
            (sockets / "X103").touch()

            def command_works(_command, env) -> bool:
                probes.append((env.get("DISPLAY"), env.get("XAUTHORITY")))
                return env.get("DISPLAY") == ":7"

            with (
                mock.patch.dict(
                    BRIDGE.os.environ,
                    {"DISPLAY": ":7", "XAUTHORITY": str(inherited_authority)},
                    clear=True,
                ),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE.resolve_x11_environment(None, None)

        self.assertEqual(":7", resolved["DISPLAY"])
        self.assertEqual(str(inherited_authority), resolved["XAUTHORITY"])
        self.assertEqual([(':7', str(inherited_authority))], probes)

    def test_explicit_invalid_display_never_falls_back_to_discovery(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            make_fastx_authority(
                home,
                "server-a",
                "session-a",
                make_xauthority_record(b"103"),
                100,
            )
            (sockets / "X103").touch()
            explicit_authority = root / "explicit-authority"
            explicit_authority.write_bytes(make_xauthority_record(b"19999"))

            def command_works(_command, env) -> bool:
                probes.append(env.get("DISPLAY"))
                return env.get("DISPLAY") == ":103"

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(BRIDGE, "command_works", side_effect=command_works),
                mock.patch.object(
                    BRIDGE.subprocess,
                    "run",
                    side_effect=AssertionError("unexpected subprocess.run call"),
                ),
            ):
                with self.assertRaises(RuntimeError):
                    BRIDGE.resolve_x11_environment(
                        ":19999", str(explicit_authority)
                    )

        self.assertEqual([":19999"], probes)

    def test_explicit_authority_never_falls_back_to_discovery(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            explicit_authority = root / "explicit-authority"
            explicit_authority.write_bytes(make_xauthority_record(b"19999"))
            make_fastx_authority(
                home,
                "server-a",
                "session-a",
                make_xauthority_record(b"103"),
                100,
            )
            (sockets / "X103").touch()

            def command_works(_command, env) -> bool:
                probes.append((env.get("DISPLAY"), env.get("XAUTHORITY")))
                return env.get("DISPLAY") == ":103"

            with (
                mock.patch.dict(BRIDGE.os.environ, {"DISPLAY": ":19999"}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                with self.assertRaises(RuntimeError):
                    BRIDGE.resolve_x11_environment(None, str(explicit_authority))

        self.assertEqual([(':19999', str(explicit_authority))], probes)

    def test_explicit_empty_display_never_probes_or_discovers(self) -> None:
        probe_calls = []

        with (
            mock.patch.dict(BRIDGE.os.environ, {"DISPLAY": ":103"}, clear=False),
            mock.patch.object(
                BRIDGE,
                "command_works",
                side_effect=lambda *_args, **_kwargs: probe_calls.append(True) or True,
            ),
        ):
            with self.assertRaises(RuntimeError):
                BRIDGE.resolve_x11_environment("", None)

        self.assertEqual([], probe_calls, "empty display triggered an X11 probe")

    def test_newest_usable_fastx_authority_wins(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            newest = make_fastx_authority(
                home, "server-a", "newest", make_xauthority_record(b"201"), 300
            )
            selected = make_fastx_authority(
                home, "server-a", "selected", make_xauthority_record(b"202"), 200
            )
            make_fastx_authority(
                home, "server-b", "oldest", make_xauthority_record(b"203"), 100
            )
            for number in (201, 202, 203):
                (sockets / f"X{number}").touch()

            def command_works(_command, env) -> bool:
                probes.append((env["DISPLAY"], env["XAUTHORITY"]))
                return env["DISPLAY"] in {":202", ":203"}

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE.resolve_x11_environment(None, None)

        self.assertEqual(":202", resolved["DISPLAY"])
        self.assertEqual(str(selected.resolve()), resolved["XAUTHORITY"])
        self.assertEqual(
            [(":201", str(newest.resolve())), (":202", str(selected.resolve()))],
            probes,
        )

    def test_digit_bomb_is_ignored_and_older_session_can_win(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            make_fastx_authority(
                home,
                "server-a",
                "newest",
                make_xauthority_record(b"9" * 5000),
                200,
            )
            selected = make_fastx_authority(
                home,
                "server-b",
                "older",
                make_xauthority_record(b"206"),
                100,
            )
            (sockets / "X206").touch()

            def command_works(_command, env) -> bool:
                probes.append(env["DISPLAY"])
                return env["DISPLAY"] == ":206"

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE.resolve_x11_environment(None, None)

        self.assertEqual(":206", resolved["DISPLAY"])
        self.assertEqual(str(selected.resolve()), resolved["XAUTHORITY"])
        self.assertEqual([":206"], probes)

    def test_fastx_root_resolving_outside_home_is_ignored(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            outside_home = root / "outside"
            sockets = root / "sockets"
            home.mkdir()
            outside_home.mkdir()
            sockets.mkdir()
            outside_authority = make_fastx_authority(
                outside_home,
                "server-a",
                "session-a",
                make_xauthority_record(b"207"),
                100,
            )
            outside_fastx = outside_home / ".fastx_server"
            (sockets / "X207").touch()
            original_resolve = BRIDGE.Path.resolve

            def resolve_path(path, *args, **kwargs):
                if path == home / ".fastx_server":
                    return outside_fastx
                return original_resolve(path, *args, **kwargs)

            def command_works(_command, env) -> bool:
                probes.append(env["XAUTHORITY"])
                return True

            with (
                mock.patch.object(
                    BRIDGE.Path,
                    "resolve",
                    autospec=True,
                    side_effect=resolve_path,
                ),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE, "is_x11_socket", return_value=True, create=True
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE._discover_fastx_environment({}, home)

        self.assertIsNone(resolved)
        self.assertEqual([], probes)
        self.assertNotEqual(str(outside_authority), probes)

    def test_regular_file_socket_marker_is_ignored(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            make_fastx_authority(
                home,
                "server-a",
                "session-a",
                make_xauthority_record(b"208"),
                100,
            )
            (sockets / "X208").touch()

            def command_works(_command, env) -> bool:
                probes.append(env["DISPLAY"])
                return True

            with (
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE._discover_fastx_environment({}, home)

        self.assertIsNone(resolved)
        self.assertEqual([], probes)

    def test_discovery_never_examines_more_than_32_authorities(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            for index in range(33):
                display_number = 300 + index
                make_fastx_authority(
                    home,
                    f"server-{index}",
                    "session",
                    make_xauthority_record(str(display_number).encode("ascii")),
                    1000 - index,
                )
                (sockets / f"X{display_number}").touch()

            def command_works(_command, env) -> bool:
                probes.append(env["DISPLAY"])
                return False

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                with self.assertRaises(RuntimeError):
                    BRIDGE.resolve_x11_environment(None, None)

        self.assertEqual(32, len(probes))

    def test_discovery_only_stats_the_bounded_authority_set(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            home = Path(directory) / "home"
            fastx_root = home / ".fastx_server"
            fastx_root.mkdir(parents=True)
            candidates = [
                fastx_root / f"server-{index}" / "sessions" / "session" / "authority"
                for index in range(BRIDGE.MAX_FASTX_AUTHORITIES + 1)
            ]

            with (
                mock.patch.object(
                    BRIDGE.Path, "glob", return_value=iter(candidates)
                ),
                mock.patch.object(
                    BRIDGE, "_authority_mtime", return_value=0
                ) as authority_mtime,
            ):
                resolved = BRIDGE._discover_fastx_environment({}, home)

        self.assertIsNone(resolved)
        self.assertEqual(
            BRIDGE.MAX_FASTX_AUTHORITIES,
            authority_mtime.call_count,
            "discovery statted more authority files than its advertised bound",
        )

    def test_authority_without_matching_x11_socket_is_ignored(self) -> None:
        probes = []
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()
            make_fastx_authority(
                home, "server-a", "stale", make_xauthority_record(b"105"), 200
            )
            selected = make_fastx_authority(
                home, "server-b", "live", make_xauthority_record(b"106"), 100
            )
            (sockets / "X106").touch()

            def command_works(_command, env) -> bool:
                probes.append(env["DISPLAY"])
                return env["DISPLAY"] == ":106"

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(
                    BRIDGE, "command_works", side_effect=command_works
                ),
            ):
                resolved = BRIDGE.resolve_x11_environment(None, None)

        self.assertEqual([":106"], probes)
        self.assertEqual(":106", resolved["DISPLAY"])
        self.assertEqual(str(selected.resolve()), resolved["XAUTHORITY"])

    def test_no_usable_session_recommends_explicit_configuration(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            home = root / "home"
            sockets = root / "sockets"
            home.mkdir()
            sockets.mkdir()

            with (
                mock.patch.dict(BRIDGE.os.environ, {}, clear=True),
                mock.patch.object(BRIDGE.Path, "home", return_value=home),
                mock.patch.object(BRIDGE, "X11_SOCKET_DIR", sockets, create=True),
                mock.patch.object(
                    BRIDGE,
                    "is_x11_socket",
                    side_effect=lambda path: path.exists(),
                    create=True,
                ),
                mock.patch.object(BRIDGE, "command_works", return_value=False),
                mock.patch.object(
                    BRIDGE.subprocess,
                    "run",
                    side_effect=AssertionError("unexpected subprocess.run call"),
                ),
            ):
                with self.assertRaises(RuntimeError) as caught:
                    BRIDGE.resolve_x11_environment(None, None)

        message = str(caught.exception).lower()
        self.assertIn("explicit", message)
        self.assertIn("configuration", message)


@unittest.skipIf(os.name == "nt", "fake executable test requires POSIX execution")
class XclipSafetyTests(unittest.TestCase):
    def tearDown(self) -> None:
        shutdown_logging()

    def test_child_stderr_never_reaches_exception_or_logs(self) -> None:
        sensitive_markers = (
            b"iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB",
            b"clipboard-text=restricted-message",
            b"password=not-for-diagnostics",
            b"BEGIN-PRIVATE-KEY-MARKER",
        )
        fake_source = (
            f"#!{sys.executable}\n"
            "import sys\n"
            f"sys.stderr.buffer.write({b' '.join(sensitive_markers)!r})\n"
            "raise SystemExit(17)\n"
        )

        with tempfile.TemporaryDirectory() as directory:
            directory_path = Path(directory)
            fake_xclip = directory_path / "fake-xclip"
            fake_xclip.write_text(fake_source, encoding="utf-8")
            fake_xclip.chmod(0o700)
            log_path = directory_path / "bridge.log"
            stderr = io.StringIO()
            configure_logging(log_path, stderr_stream=stderr)
            bridge = BRIDGE.X11ImageBridge(
                xclip=str(fake_xclip),
                env=os.environ.copy(),
                poll_seconds=0.1,
                max_bytes=1024 * 1024,
            )

            exception_text = []
            for target, output, data, expected_operation, expected_category in (
                ("TARGETS", True, None, "read", "targets"),
                ("image/png", False, make_png(1, 1), "write", "image_png"),
            ):
                with self.subTest(operation=expected_operation):
                    with self.assertRaises(RuntimeError) as caught:
                        bridge._xclip(target, output=output, data=data)
                    text = str(caught.exception)
                    exception_text.append(text.encode("utf-8"))
                    self.assertIn(f"operation={expected_operation}", text)
                    self.assertIn(f"category={expected_category}", text)
                    self.assertIn("return_code=17", text)

            self.assertIsNone(bridge.get_png())
            shutdown_logging()
            combined = b"".join(exception_text)
            combined += stderr.getvalue().encode("utf-8")
            combined += b"".join(
                path.read_bytes() for path in log_path.parent.glob("bridge.log*")
            )
            for marker in sensitive_markers:
                self.assertNotIn(marker, combined)
            self.assertIn(b'"operation":"read"', combined)
            self.assertIn(b'"category":"targets"', combined)
            self.assertIn(b'"return_code":17', combined)


class LoggingTests(unittest.TestCase):
    def tearDown(self) -> None:
        shutdown_logging()

    def test_default_file_handler_has_required_rotation_policy(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            logger = configure_logging(
                Path(directory) / "bridge.log", stderr_stream=io.StringIO()
            )
            handlers = [
                handler
                for handler in logger.handlers
                if isinstance(handler, logging.handlers.RotatingFileHandler)
            ]
            self.assertEqual(1, len(handlers))
            self.assertEqual(5 * 1024 * 1024, handlers[0].maxBytes)
            self.assertEqual(5, handlers[0].backupCount)
            shutdown_logging()

    def test_logs_roll_over_and_never_contain_payload(self) -> None:
        png_640x480 = make_png(640, 480)
        encoded_payload = base64.b64encode(png_640x480)
        self.assertTrue(encoded_payload.startswith(b"iVBOR"))

        with tempfile.TemporaryDirectory() as directory:
            log_path = Path(directory) / "bridge.log"
            stderr = io.StringIO()
            configure_logging(
                log_path,
                max_bytes=320,
                backup_count=5,
                stderr_stream=stderr,
            )
            log_frame("received_png", png_640x480)
            for sequence in range(24):
                log_event("rollover_probe", sequence=sequence, padding="x" * 48)
            shutdown_logging()

            log_files = sorted(log_path.parent.glob("bridge.log*"))
            self.assertGreaterEqual(len(log_files), 2)
            combined_logs = stderr.getvalue().encode("utf-8") + b"".join(
                path.read_bytes() for path in log_files
            )
            assert b"iVBOR" not in combined_logs
            self.assertNotIn(encoded_payload, combined_logs)
            self.assertNotIn(png_640x480, combined_logs)

            for path in log_files:
                for line in path.read_text(encoding="utf-8").splitlines():
                    record = json.loads(line)
                    self.assertIn("timestamp", record)
                    self.assertIn("level", record)
                    self.assertIn("event", record)


def read_exact_with_timeout(stream, size: int, timeout: float) -> bytes:
    deadline = time.monotonic() + timeout
    data = bytearray()
    while len(data) < size:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise AssertionError(f"timed out after reading {len(data)} of {size} bytes")
        readable, _, _ = select.select([stream], [], [], remaining)
        if not readable:
            continue
        chunk = os.read(stream.fileno(), size - len(data))
        if not chunk:
            raise AssertionError(f"unexpected EOF after {len(data)} of {size} bytes")
        data.extend(chunk)
    return bytes(data)


def read_frame_with_timeout(stream, timeout: float = 8.0) -> bytes:
    raw_header = read_exact_with_timeout(stream, BRIDGE.HEADER.size, timeout)
    magic, length, digest = BRIDGE.HEADER.unpack(raw_header)
    if magic != BRIDGE.MAGIC:
        raise AssertionError(f"unexpected frame magic: {magic!r}")
    png = read_exact_with_timeout(stream, length, timeout)
    if hashlib.sha256(png).digest() != digest:
        raise AssertionError("integration frame digest mismatch")
    validate_png(png, BRIDGE.DEFAULT_MAX_BYTES)
    return png


def wait_for_owned_xvfb(
    process,
    lock_path: Path,
    socket_path: Path,
    *,
    timeout: float = 5.0,
) -> None:
    """Accept readiness only from the live Xvfb child launched by this test."""

    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        return_code = process.poll()
        if return_code is not None:
            raise AssertionError(
                f"private Xvfb child exited before readiness (code {return_code})"
            )
        if lock_path.is_file() and socket_path.is_socket():
            try:
                lock_pid = int(lock_path.read_text(encoding="ascii").strip())
            except (OSError, UnicodeError, ValueError):
                time.sleep(0.02)
                continue
            if lock_pid != process.pid:
                raise AssertionError(
                    "foreign X display readiness detected: "
                    f"lock pid {lock_pid}, child pid {process.pid}"
                )
            return_code = process.poll()
            if return_code is not None:
                raise AssertionError(
                    f"private Xvfb child exited during readiness (code {return_code})"
                )
            return
        time.sleep(0.02)
    raise AssertionError("private Xvfb did not create an owned lock and socket")


@unittest.skipIf(os.name == "nt", "Xvfb ownership test requires Unix sockets")
class XvfbOwnershipTests(unittest.TestCase):
    class FakeProcess:
        def __init__(self, pid: int, return_code=None) -> None:
            self.pid = pid
            self.return_code = return_code

        def poll(self):
            return self.return_code

    def test_foreign_lock_and_socket_are_rejected(self) -> None:
        waiter = globals().get("wait_for_owned_xvfb")
        self.assertIsNotNone(waiter, "Xvfb ownership verifier is missing")
        assert waiter is not None
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "display.lock"
            socket_path = Path(directory) / "display.socket"
            lock.write_text("22222\n", encoding="ascii")
            listener = socket_module.socket(socket_module.AF_UNIX)
            try:
                listener.bind(str(socket_path))
                with self.assertRaises(AssertionError) as caught:
                    waiter(
                        self.FakeProcess(pid=11111),
                        lock,
                        socket_path,
                        timeout=0.1,
                    )
                self.assertIn("foreign", str(caught.exception).lower())
            finally:
                listener.close()

    def test_exited_child_is_rejected_before_ready_files(self) -> None:
        waiter = globals().get("wait_for_owned_xvfb")
        self.assertIsNotNone(waiter, "Xvfb ownership verifier is missing")
        assert waiter is not None
        with tempfile.TemporaryDirectory() as directory:
            lock = Path(directory) / "display.lock"
            socket_path = Path(directory) / "display.socket"
            lock.write_text("11111\n", encoding="ascii")
            listener = socket_module.socket(socket_module.AF_UNIX)
            try:
                listener.bind(str(socket_path))
                with self.assertRaises(AssertionError) as caught:
                    waiter(
                        self.FakeProcess(pid=11111, return_code=9),
                        lock,
                        socket_path,
                        timeout=0.1,
                    )
                self.assertIn("exited", str(caught.exception).lower())
            finally:
                listener.close()


class PrivateXvfbIntegrationTests(unittest.TestCase):
    config = None

    @classmethod
    def setUpClass(cls) -> None:
        if cls.config is None:
            raise unittest.SkipTest("private Xvfb arguments were not supplied")

    def test_private_xvfb_duplex_and_a_b_a(self) -> None:
        config = self.config
        assert config is not None
        xvfb = Path(config.xvfb).expanduser().resolve()
        xclip = Path(config.xclip).expanduser().resolve()
        bridge_path = Path(config.bridge).expanduser().resolve()
        first_path = Path(config.first).expanduser().resolve()
        second_path = Path(config.second).expanduser().resolve()
        for path in (xvfb, xclip, bridge_path, first_path, second_path):
            self.assertTrue(path.is_file(), f"missing integration input: {path}")

        display_number = config.display_number
        display = f":{display_number}"
        lock = Path(f"/tmp/.X{display_number}-lock")
        socket = Path(f"/tmp/.X11-unix/X{display_number}")
        self.assertFalse(lock.exists(), f"refusing occupied/stale display {display}")
        self.assertFalse(socket.exists(), f"refusing occupied/stale display {display}")

        first_png = first_path.read_bytes()
        second_png = second_path.read_bytes()
        validate_png(first_png, BRIDGE.DEFAULT_MAX_BYTES)
        validate_png(second_png, BRIDGE.DEFAULT_MAX_BYTES)
        self.assertNotEqual(first_png, second_png)

        env = os.environ.copy()
        env["DISPLAY"] = display
        with tempfile.TemporaryDirectory(prefix="x11-image-bridge-test-") as directory:
            log_path = Path(directory) / "bridge.log"
            xvfb_process = subprocess.Popen(
                [str(xvfb), display, "-screen", "0", "640x480x24", "-nolisten", "tcp"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
            )
            bridge_process = None
            try:
                wait_for_owned_xvfb(xvfb_process, lock, socket, timeout=5.0)

                bridge_process = subprocess.Popen(
                    [
                        sys.executable,
                        str(bridge_path),
                        "--stdio",
                        "--display",
                        display,
                        "--xclip",
                        str(xclip),
                        "--poll-ms",
                        "100",
                        "--log-file",
                        str(log_path),
                    ],
                    stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    env=env,
                )
                assert bridge_process.stdin is not None
                assert bridge_process.stdout is not None

                bridge_process.stdin.write(make_frame(first_png))
                bridge_process.stdin.flush()

                for _ in range(50):
                    saved = subprocess.run(
                        [
                            str(xclip),
                            "-selection",
                            "clipboard",
                            "-target",
                            "image/png",
                            "-out",
                        ],
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.DEVNULL,
                        check=False,
                        timeout=2,
                    )
                    if saved.returncode == 0 and saved.stdout == first_png:
                        break
                    time.sleep(0.1)
                else:
                    self.fail("incoming frame was not published to private X11")

                readable, _, _ = select.select([bridge_process.stdout], [], [], 0.8)
                self.assertFalse(readable, "incoming image was echoed to transport")

                subprocess.run(
                    [
                        str(xclip),
                        "-selection",
                        "clipboard",
                        "-target",
                        "image/png",
                        "-in",
                    ],
                    env=env,
                    input=second_png,
                    stderr=subprocess.DEVNULL,
                    check=True,
                    timeout=5,
                )
                self.assertEqual(second_png, read_frame_with_timeout(bridge_process.stdout))

                subprocess.run(
                    [
                        str(xclip),
                        "-selection",
                        "clipboard",
                        "-target",
                        "image/png",
                        "-in",
                    ],
                    env=env,
                    input=first_png,
                    stderr=subprocess.DEVNULL,
                    check=True,
                    timeout=5,
                )
                self.assertEqual(first_png, read_frame_with_timeout(bridge_process.stdout))

                bridge_process.stdin.close()
                self.assertEqual(0, bridge_process.wait(timeout=5))
                assert bridge_process.stderr is not None
                stderr = bridge_process.stderr.read()
                combined_logs = stderr + b"".join(
                    path.read_bytes() for path in log_path.parent.glob("bridge.log*")
                )
                assert b"iVBOR" not in combined_logs
                self.assertNotIn(base64.b64encode(first_png), combined_logs)
                self.assertNotIn(base64.b64encode(second_png), combined_logs)

                for stop_signal in (signal.SIGTERM, signal.SIGINT):
                    signal_name = signal.Signals(stop_signal).name
                    signal_log = Path(directory) / f"bridge-{signal_name}.log"
                    signal_process = subprocess.Popen(
                        [
                            sys.executable,
                            str(bridge_path),
                            "--stdio",
                            "--display",
                            display,
                            "--xclip",
                            str(xclip),
                            "--poll-ms",
                            "100",
                            "--log-file",
                            str(signal_log),
                        ],
                        stdin=subprocess.PIPE,
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.PIPE,
                        env=env,
                    )
                    try:
                        for _ in range(50):
                            if signal_process.poll() is not None:
                                self.fail(f"bridge exited before {signal_name}")
                            if (
                                signal_log.is_file()
                                and b'"event":"bridge_ready"'
                                in signal_log.read_bytes()
                            ):
                                break
                            time.sleep(0.1)
                        else:
                            self.fail(f"bridge was not ready for {signal_name}")

                        signal_process.send_signal(stop_signal)
                        self.assertEqual(0, signal_process.wait(timeout=5))
                        if signal_process.stdin is not None:
                            signal_process.stdin.close()
                        assert signal_process.stderr is not None
                        signal_stderr = signal_process.stderr.read()
                        signal_logs = signal_stderr + b"".join(
                            path.read_bytes()
                            for path in signal_log.parent.glob(
                                f"{signal_log.name}*"
                            )
                        )
                        self.assertIn(
                            f'"reason":"signal_{signal_name}"'.encode("ascii"),
                            signal_logs,
                        )
                        self.assertNotIn(base64.b64encode(first_png), signal_logs)
                        self.assertNotIn(base64.b64encode(second_png), signal_logs)
                    finally:
                        if signal_process.poll() is None:
                            signal_process.kill()
                            signal_process.wait(timeout=3)
            finally:
                if bridge_process is not None and bridge_process.poll() is None:
                    bridge_process.terminate()
                    try:
                        bridge_process.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        bridge_process.kill()
                        bridge_process.wait(timeout=3)
                xvfb_process.terminate()
                try:
                    xvfb_process.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    xvfb_process.kill()
                    xvfb_process.wait(timeout=3)


def parse_test_arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(add_help=True)
    parser.add_argument("--xvfb")
    parser.add_argument("--xclip")
    parser.add_argument("--bridge")
    parser.add_argument("--first")
    parser.add_argument("--second")
    parser.add_argument("--display-number", type=int)
    return parser.parse_args()


def main() -> int:
    args = parse_test_arguments()
    integration_values = (
        args.xvfb,
        args.xclip,
        args.bridge,
        args.first,
        args.second,
        args.display_number,
    )
    if any(value is not None for value in integration_values):
        if not all(value is not None for value in integration_values):
            raise SystemExit("all private Xvfb integration arguments are required")
        PrivateXvfbIntegrationTests.config = args

    suite = unittest.defaultTestLoader.loadTestsFromModule(sys.modules[__name__])
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    if result.wasSuccessful() and PrivateXvfbIntegrationTests.config is not None:
        print(
            "PASS: isolated private-Xvfb duplex framing, one-shot suppression, "
            "A-B-A resend, clean EOF/SIGTERM/SIGINT, and payload-free logs"
        )
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    raise SystemExit(main())
