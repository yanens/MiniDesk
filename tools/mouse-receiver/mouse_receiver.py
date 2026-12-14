#!/usr/bin/env python3
"""MiniDesk relative mouse receiver (target side).

Run this yourself INSIDE the RDP account session that hosts the 3D game (for example Account B connected through
MiniDesk to 127.0.0.2). It accepts relative mouse events from MiniDesk over TCP and replays them with
user32.SendInput in *this* session only. No other session, process or token is touched; nothing is installed.

Standard library only (Python 3.12+). Wire format (little-endian, identical to MiniDesk.Core RelativeMouseProtocol):

  handshake  client -> server, 36 bytes: b"MDR1" + SHA-256(UTF-8(token))
             server -> client,  4 bytes: b"MDOK" on success; otherwise the socket is closed
  packet     client -> server, 20 bytes: <uint32 magic 0x4D444D31><int32 dx><int32 dy><uint32 flags><int32 mouseData>

Flags are masked with ALLOWED_MASK, so MOUSEEVENTF_ABSOLUTE (0x8000) and every unknown bit can never reach SendInput.
There is no string field and no command channel.
"""
from __future__ import annotations

import argparse
import ctypes
import hashlib
import hmac
import os
import secrets
import signal
import socket
import struct
import sys
import threading
from dataclasses import dataclass, field
from typing import Callable, Protocol

HANDSHAKE_MAGIC = b"MDR1"
HANDSHAKE_OK = b"MDOK"
HANDSHAKE_SIZE = 36
PACKET_MAGIC = 0x4D444D31
PACKET = struct.Struct("<IiiIi")
PACKET_SIZE = PACKET.size  # 20
DEFAULT_PORT = 28765
HANDSHAKE_TIMEOUT = 3.0
MIN_TOKEN, MAX_TOKEN = 16, 256

MOVE, LEFT_DOWN, LEFT_UP = 0x0001, 0x0002, 0x0004
RIGHT_DOWN, RIGHT_UP = 0x0008, 0x0010
MIDDLE_DOWN, MIDDLE_UP = 0x0020, 0x0040
X_DOWN, X_UP = 0x0080, 0x0100
WHEEL, HWHEEL = 0x0800, 0x1000
ABSOLUTE = 0x8000
ALLOWED_MASK = 0x19FF
MAX_DELTA = 32767
MAX_WHEEL = 120 * 64


@dataclass(frozen=True)
class MousePacket:
    dx: int
    dy: int
    flags: int
    mouse_data: int = 0


def valid_token(token: str) -> bool:
    return MIN_TOKEN <= len(token) <= MAX_TOKEN and all("!" <= c <= "~" for c in token)


def token_digest(token: str) -> bytes:
    if not valid_token(token):
        raise ValueError(f"token must be {MIN_TOKEN}..{MAX_TOKEN} printable ASCII characters without spaces")
    return hashlib.sha256(token.encode("utf-8")).digest()


def build_handshake(digest: bytes) -> bytes:
    if len(digest) != 32:
        raise ValueError("SHA-256 digest required")
    return HANDSHAKE_MAGIC + digest


def verify_handshake(frame: bytes, expected_digest: bytes) -> bool:
    """Magic check plus constant-time digest comparison (hmac.compare_digest)."""
    if len(frame) != HANDSHAKE_SIZE or len(expected_digest) != 32:
        return False
    magic_ok = hmac.compare_digest(frame[:4], HANDSHAKE_MAGIC)
    digest_ok = hmac.compare_digest(frame[4:], expected_digest)
    return magic_ok and digest_ok


def sanitize(packet: MousePacket) -> MousePacket | None:
    """Mirror of RelativeMouseProtocol.Sanitize: strip unknown/ABSOLUTE bits, reject contradictory packets."""
    flags = packet.flags & ALLOWED_MASK
    if flags == 0:
        return None
    dx, dy, data = packet.dx, packet.dy, packet.mouse_data
    if not flags & MOVE:
        dx = dy = 0
    elif abs(dx) > MAX_DELTA or abs(dy) > MAX_DELTA:
        return None
    is_x = bool(flags & (X_DOWN | X_UP))
    is_wheel = bool(flags & (WHEEL | HWHEEL))
    if is_x and is_wheel:
        return None
    if flags & WHEEL and flags & HWHEEL:
        return None
    if flags & X_DOWN and flags & X_UP:
        return None
    if is_x and data not in (1, 2):
        return None
    if is_wheel and (data == 0 or abs(data) > MAX_WHEEL):
        return None
    if not is_x and not is_wheel:
        data = 0
    return MousePacket(dx, dy, flags, data)


def decode(frame: bytes) -> MousePacket | None:
    if len(frame) != PACKET_SIZE:
        return None
    magic, dx, dy, flags, data = PACKET.unpack(frame)
    if magic != PACKET_MAGIC:
        return None
    return sanitize(MousePacket(dx, dy, flags, data))


def encode(packet: MousePacket) -> bytes:
    clean = sanitize(packet)
    if clean is None:
        raise ValueError("packet is not valid for the bridge")
    return PACKET.pack(PACKET_MAGIC, clean.dx, clean.dy, clean.flags, clean.mouse_data)


@dataclass
class ButtonState:
    """Buttons this client has pressed and not yet released."""
    held: set[tuple[str, int]] = field(default_factory=set)

    def track(self, p: MousePacket) -> None:
        for down, up, name in ((LEFT_DOWN, LEFT_UP, "left"), (RIGHT_DOWN, RIGHT_UP, "right"), (MIDDLE_DOWN, MIDDLE_UP, "middle")):
            if p.flags & down:
                self.held.add((name, 0))
            if p.flags & up:
                self.held.discard((name, 0))
        if p.flags & X_DOWN:
            self.held.add(("x", p.mouse_data))
        if p.flags & X_UP:
            self.held.discard(("x", p.mouse_data))

    def release_packets(self) -> list[MousePacket]:
        ups = {"left": LEFT_UP, "right": RIGHT_UP, "middle": MIDDLE_UP}
        packets = [MousePacket(0, 0, ups[name]) for name, _ in sorted(self.held) if name in ups]
        packets += [MousePacket(0, 0, X_UP, data) for name, data in sorted(self.held) if name == "x"]
        self.held.clear()
        return packets


class InputSink(Protocol):
    def __call__(self, packet: MousePacket) -> None: ...


# --------------------------------------------------------------------------- SendInput (Windows only)

class _MOUSEINPUT(ctypes.Structure):
    _fields_ = [("dx", ctypes.c_long), ("dy", ctypes.c_long), ("mouseData", ctypes.c_int32),
                ("dwFlags", ctypes.c_uint32), ("time", ctypes.c_uint32), ("dwExtraInfo", ctypes.c_size_t)]


class _KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", ctypes.c_uint16), ("wScan", ctypes.c_uint16), ("dwFlags", ctypes.c_uint32),
                ("time", ctypes.c_uint32), ("dwExtraInfo", ctypes.c_size_t)]


class _HARDWAREINPUT(ctypes.Structure):
    _fields_ = [("uMsg", ctypes.c_uint32), ("wParamL", ctypes.c_uint16), ("wParamH", ctypes.c_uint16)]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("mi", _MOUSEINPUT), ("ki", _KEYBDINPUT), ("hi", _HARDWAREINPUT)]


class _INPUT(ctypes.Structure):
    _fields_ = [("type", ctypes.c_uint32), ("u", _INPUTUNION)]


INPUT_MOUSE = 0


def to_input(packet: MousePacket) -> _INPUT:
    """Builds the INPUT record. ABSOLUTE can never be set: flags were masked by sanitize()."""
    flags = packet.flags & ALLOWED_MASK
    assert not flags & ABSOLUTE
    item = _INPUT(type=INPUT_MOUSE)
    item.u.mi = _MOUSEINPUT(packet.dx if flags & MOVE else 0, packet.dy if flags & MOVE else 0,
                            packet.mouse_data, flags, 0, 0)
    return item


def windows_send_input(packet: MousePacket) -> None:
    item = to_input(packet)
    sent = ctypes.windll.user32.SendInput(1, ctypes.byref(item), ctypes.sizeof(_INPUT))
    if sent != 1:
        raise OSError(ctypes.get_last_error() or ctypes.windll.kernel32.GetLastError(), "SendInput was blocked (UIPI? run as Administrator for elevated games)")


# --------------------------------------------------------------------------- server

def _recv_exact(conn: socket.socket, size: int) -> bytes | None:
    data = bytearray()
    while len(data) < size:
        chunk = conn.recv(size - len(data))
        if not chunk:
            return None
        data += chunk
    return bytes(data)


class Receiver:
    """Accepts one authenticated client at a time; a newer authenticated client replaces the older one."""

    def __init__(self, digest: bytes, sink: InputSink, *, bind: str = "127.0.0.1", port: int = DEFAULT_PORT,
                 log: Callable[[str], None] = print, handshake_timeout: float = HANDSHAKE_TIMEOUT) -> None:
        self.digest, self.sink, self.log = digest, sink, log
        self.handshake_timeout = handshake_timeout
        self.listener = socket.create_server((bind, port), reuse_port=False)
        self.address = self.listener.getsockname()
        self._lock = threading.Lock()
        self._active: socket.socket | None = None
        self._closed = threading.Event()
        self.sent_packets = 0
        self.rejected = 0

    def serve_forever(self) -> None:
        self.listener.settimeout(0.5)
        while not self._closed.is_set():
            try:
                conn, peer = self.listener.accept()
            except TimeoutError:
                continue
            except OSError:
                break
            threading.Thread(target=self._handle, args=(conn, peer), daemon=True).start()

    def close(self) -> None:
        self._closed.set()
        try:
            self.listener.close()
        finally:
            with self._lock:
                if self._active is not None:
                    _shutdown(self._active)

    def _handle(self, conn: socket.socket, peer) -> None:
        conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        conn.settimeout(self.handshake_timeout)
        try:
            frame = _recv_exact(conn, HANDSHAKE_SIZE)
        except (TimeoutError, OSError):
            frame = None
        if frame is None or not verify_handshake(frame, self.digest):
            self.rejected += 1
            self.log(f"[MouseBridge] rejected {peer[0]}:{peer[1]} (bad or missing handshake)")
            _shutdown(conn)
            return
        with self._lock:
            previous, self._active = self._active, conn
        if previous is not None:
            self.log("[MouseBridge] newer client authenticated; closing previous client")
            _shutdown(previous)
        try:
            conn.sendall(HANDSHAKE_OK)
            conn.settimeout(None)
            self.log(f"[MouseBridge] client {peer[0]}:{peer[1]} connected")
            self._pump(conn)
        finally:
            with self._lock:
                if self._active is conn:
                    self._active = None
            _shutdown(conn)
            self.log(f"[MouseBridge] client {peer[0]}:{peer[1]} disconnected")

    def _pump(self, conn: socket.socket) -> None:
        buttons = ButtonState()
        try:
            while not self._closed.is_set():
                try:
                    frame = _recv_exact(conn, PACKET_SIZE)
                except OSError:
                    break
                if frame is None:
                    break
                packet = decode(frame)
                if packet is None:
                    self.log("[MouseBridge] invalid packet; closing client")
                    break
                with self._lock:
                    if self._active is not conn:
                        break  # replaced by a newer client
                    self._emit(packet)
                buttons.track(packet)
        finally:
            # Never leave a button stuck down in the game.
            for release in buttons.release_packets():
                with self._lock:
                    self._emit(release)

    def _emit(self, packet: MousePacket) -> None:
        try:
            self.sink(packet)
            self.sent_packets += 1
        except OSError as error:
            self.log(f"[MouseBridge] SendInput failed: {error}")


def _shutdown(conn: socket.socket) -> None:
    try:
        conn.shutdown(socket.SHUT_RDWR)
    except OSError:
        pass
    conn.close()


# --------------------------------------------------------------------------- CLI

def session_id() -> int | None:
    if os.name != "nt":
        return None
    value = ctypes.c_uint32()
    ok = ctypes.windll.kernel32.ProcessIdToSessionId(ctypes.windll.kernel32.GetCurrentProcessId(), ctypes.byref(value))
    return value.value if ok else None


def is_admin() -> bool:
    if os.name != "nt":
        return False
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except OSError:
        return False


def resolve_token(args: argparse.Namespace) -> tuple[str, bool]:
    if args.token:
        return args.token, False
    if args.token_env:
        value = os.environ.get(args.token_env, "")
        if not value:
            raise SystemExit(f"environment variable {args.token_env} is empty")
        return value, False
    return secrets.token_urlsafe(24), True


def main(argv: list[str] | None = None) -> int:
    if sys.version_info < (3, 12):
        print("Python 3.12 or newer is required.", file=sys.stderr)
        return 2
    if os.name != "nt":
        print("This receiver injects input with Windows SendInput and only runs on Windows.", file=sys.stderr)
        return 2
    parser = argparse.ArgumentParser(description="MiniDesk 3D relative mouse receiver (run inside the target RDP session).")
    parser.add_argument("--bind", default="127.0.0.1", help="listen address (default 127.0.0.1 loopback; change only deliberately)")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"TCP port (default {DEFAULT_PORT})")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--token", help="shared secret (16..256 printable ASCII); visible in the process list, prefer --token-env")
    group.add_argument("--token-env", metavar="NAME", help="read the shared secret from this environment variable, e.g. MINIDESK_MOUSE_TOKEN")
    args = parser.parse_args(argv)
    if not 1 <= args.port <= 65535:
        parser.error("--port must be 1..65535")
    token, generated = resolve_token(args)
    try:
        digest = token_digest(token)
    except ValueError as error:
        parser.error(str(error))
    receiver = Receiver(digest, windows_send_input, bind=args.bind, port=args.port)
    host, port = receiver.address[:2]
    admin = is_admin()
    print(f"MiniDesk mouse receiver listening on {host}:{port}")
    print(f"Windows session ID: {session_id()}   Administrator: {'yes' if admin else 'no'}")
    if not admin:
        print("NOTE: elevated games (e.g. Zenless Zone Zero) ignore input from non-elevated processes (UIPI).")
        print("      For those, start this receiver from an elevated terminal in this same session.")
    if args.bind not in ("127.0.0.1", "::1", "localhost"):
        print(f"WARNING: bound to {args.bind}; any host that can reach this port and knows the token can move the mouse here.")
    if generated:
        print("One-time token (paste into MiniDesk > Connections > 3D relative mouse bridge > Set token):")
        print(f"  {token}")
    print("Press Ctrl+C to stop.")
    signal.signal(signal.SIGINT, lambda *_: receiver.close())
    if hasattr(signal, "SIGBREAK"):
        signal.signal(signal.SIGBREAK, lambda *_: receiver.close())
    try:
        receiver.serve_forever()
    finally:
        receiver.close()
    print(f"stopped; events sent={receiver.sent_packets} rejected handshakes={receiver.rejected}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
