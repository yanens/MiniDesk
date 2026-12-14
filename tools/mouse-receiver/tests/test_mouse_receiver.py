"""Tests for mouse_receiver. Real SendInput is never called: every Receiver uses a recording sink."""
from __future__ import annotations

import ctypes
import hashlib
import socket
import struct
import sys
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import mouse_receiver as mr  # noqa: E402

TOKEN = "minidesk-test-token-0001"
# Shared vectors, asserted identically in MiniDesk.Core.Tests/RelativeMouseProtocolTests.cs
VECTOR_PACKET_HEX = "314d444d05000000fdffffff0300000000000000"
VECTOR_DIGEST_HEX = hashlib.sha256(TOKEN.encode()).hexdigest()


class Recorder:
    def __init__(self):
        self.packets: list[mr.MousePacket] = []
        self.event = threading.Event()

    def __call__(self, packet):
        self.packets.append(packet)
        self.event.set()


def wait_for(condition, timeout=3.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if condition():
            return True
        time.sleep(0.01)
    return condition()


class ProtocolTests(unittest.TestCase):
    def test_packet_layout_matches_shared_vector(self):
        frame = mr.encode(mr.MousePacket(5, -3, mr.MOVE | mr.LEFT_DOWN))
        self.assertEqual(20, len(frame))
        self.assertEqual(VECTOR_PACKET_HEX, frame.hex())
        self.assertEqual(mr.MousePacket(5, -3, 3, 0), mr.decode(frame))

    def test_round_trip_for_every_event_kind(self):
        for packet in (mr.MousePacket(1, 2, mr.MOVE), mr.MousePacket(0, 0, mr.RIGHT_DOWN | mr.RIGHT_UP),
                       mr.MousePacket(0, 0, mr.X_DOWN, 2), mr.MousePacket(0, 0, mr.WHEEL, -240),
                       mr.MousePacket(0, 0, mr.HWHEEL, 120), mr.MousePacket(-32767, 32767, mr.MOVE)):
            with self.subTest(packet):
                self.assertEqual(packet, mr.decode(mr.encode(packet)))

    def test_absolute_and_unknown_bits_are_stripped(self):
        raw = struct.pack("<IiiIi", mr.PACKET_MAGIC, 100, 100, mr.MOVE | mr.ABSOLUTE | 0x4000 | 0x2000 | 0x0200 | 0x0400 | 0xFFFF0000, 0)
        packet = mr.decode(raw)
        self.assertEqual(mr.MOVE, packet.flags)
        self.assertFalse(packet.flags & mr.ABSOLUTE)
        self.assertIsNone(mr.decode(struct.pack("<IiiIi", mr.PACKET_MAGIC, 1, 1, mr.ABSOLUTE, 0)), "ABSOLUTE alone becomes empty")

    def test_invalid_frames_are_rejected(self):
        good = mr.encode(mr.MousePacket(1, 1, mr.MOVE))
        cases = {
            "short": good[:19], "long": good + b"\0", "magic": b"XXXX" + good[4:],
            "x and wheel": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.X_DOWN | mr.WHEEL, 1),
            "both wheels": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.WHEEL | mr.HWHEEL, 120),
            "x id": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.X_DOWN, 3),
            "x down+up": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.X_DOWN | mr.X_UP, 1),
            "zero wheel": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.WHEEL, 0),
            "huge wheel": struct.pack("<IiiIi", mr.PACKET_MAGIC, 0, 0, mr.WHEEL, 120 * 65),
            "huge delta": struct.pack("<IiiIi", mr.PACKET_MAGIC, 40000, 0, mr.MOVE, 0),
            "no flags": struct.pack("<IiiIi", mr.PACKET_MAGIC, 3, 3, 0, 0),
        }
        for name, frame in cases.items():
            with self.subTest(name):
                self.assertIsNone(mr.decode(frame))

    def test_deltas_without_move_and_stray_mouse_data_are_zeroed(self):
        self.assertEqual(mr.MousePacket(0, 0, mr.LEFT_DOWN, 0), mr.decode(struct.pack("<IiiIi", mr.PACKET_MAGIC, 50, 60, mr.LEFT_DOWN, 77)))

    def test_handshake_format_and_constant_time_verification(self):
        digest = mr.token_digest(TOKEN)
        self.assertEqual(VECTOR_DIGEST_HEX, digest.hex())
        frame = mr.build_handshake(digest)
        self.assertEqual(36, len(frame))
        self.assertEqual(b"MDR1", frame[:4])
        self.assertTrue(mr.verify_handshake(frame, digest))
        self.assertFalse(mr.verify_handshake(b"MDR2" + digest, digest))
        self.assertFalse(mr.verify_handshake(mr.build_handshake(mr.token_digest(TOKEN + "x")), digest))
        self.assertFalse(mr.verify_handshake(frame[:35], digest))
        with mock.patch("mouse_receiver.hmac.compare_digest", wraps=mr.hmac.compare_digest) as spy:
            mr.verify_handshake(frame, digest)
        self.assertEqual(2, spy.call_count, "magic and digest both compared with hmac.compare_digest")

    def test_token_rules(self):
        for bad in ("short", "has space in token!!", "x" * 257, "tab\tinside-token-xx", "ünicode-token-abcdef"):
            with self.subTest(bad):
                with self.assertRaises(ValueError):
                    mr.token_digest(bad)
        mr.token_digest("x" * 16)
        mr.token_digest("x" * 256)

    def test_input_struct_matches_win32_layout(self):
        expected = 40 if ctypes.sizeof(ctypes.c_void_p) == 8 else 28
        self.assertEqual(expected, ctypes.sizeof(mr._INPUT))
        item = mr.to_input(mr.MousePacket(7, -9, mr.MOVE | mr.LEFT_DOWN))
        self.assertEqual((0, 7, -9, mr.MOVE | mr.LEFT_DOWN), (item.type, item.u.mi.dx, item.u.mi.dy, item.u.mi.dwFlags))
        self.assertFalse(item.u.mi.dwFlags & mr.ABSOLUTE)
        wheel = mr.to_input(mr.MousePacket(0, 0, mr.WHEEL, -120))
        self.assertEqual(-120, wheel.u.mi.mouseData)

    def test_button_state_release_packets(self):
        state = mr.ButtonState()
        for p in (mr.MousePacket(0, 0, mr.LEFT_DOWN), mr.MousePacket(0, 0, mr.RIGHT_DOWN), mr.MousePacket(0, 0, mr.RIGHT_UP),
                  mr.MousePacket(0, 0, mr.X_DOWN, 2), mr.MousePacket(0, 0, mr.MIDDLE_DOWN)):
            state.track(p)
        releases = state.release_packets()
        self.assertEqual({mr.LEFT_UP, mr.MIDDLE_UP, mr.X_UP}, {p.flags for p in releases})
        self.assertIn(mr.MousePacket(0, 0, mr.X_UP, 2), releases)
        self.assertEqual([], state.release_packets())


class ReceiverTests(unittest.TestCase):
    def setUp(self):
        self.sink = Recorder()
        self.logs: list[str] = []
        self.receiver = mr.Receiver(mr.token_digest(TOKEN), self.sink, bind="127.0.0.1", port=0,
                                    log=self.logs.append, handshake_timeout=0.5)
        self.thread = threading.Thread(target=self.receiver.serve_forever, daemon=True)
        self.thread.start()
        self.port = self.receiver.address[1]

    def tearDown(self):
        self.receiver.close()
        self.thread.join(3)

    def connect(self, token=TOKEN) -> socket.socket:
        client = socket.create_connection(("127.0.0.1", self.port), timeout=3)
        client.sendall(mr.build_handshake(mr.token_digest(token)))
        return client

    def test_default_bind_is_loopback(self):
        self.assertEqual("127.0.0.1", self.receiver.address[0])

    def test_valid_handshake_gets_ok_and_packets_reach_sink(self):
        with self.connect() as client:
            self.assertEqual(b"MDOK", mr._recv_exact(client, 4))
            client.sendall(mr.encode(mr.MousePacket(3, 4, mr.MOVE)) + mr.encode(mr.MousePacket(0, 0, mr.WHEEL, 120)))
            self.assertTrue(wait_for(lambda: len(self.sink.packets) == 2))
        self.assertEqual([mr.MousePacket(3, 4, mr.MOVE), mr.MousePacket(0, 0, mr.WHEEL, 120)], self.sink.packets)

    def test_wrong_token_is_closed_without_reply(self):
        with self.connect("wrong-token-wrong-token") as client:
            self.assertEqual(b"", client.recv(4))
        self.assertTrue(wait_for(lambda: self.receiver.rejected == 1))
        self.assertEqual([], self.sink.packets)

    def test_silent_client_times_out_during_handshake(self):
        with socket.create_connection(("127.0.0.1", self.port), timeout=3) as client:
            begin = time.monotonic()
            self.assertEqual(b"", client.recv(4))
            self.assertLess(time.monotonic() - begin, 2.5)
        self.assertTrue(wait_for(lambda: self.receiver.rejected == 1))

    def test_buttons_are_released_when_client_disconnects(self):
        with self.connect() as client:
            mr._recv_exact(client, 4)
            client.sendall(mr.encode(mr.MousePacket(0, 0, mr.LEFT_DOWN)) + mr.encode(mr.MousePacket(0, 0, mr.X_DOWN, 1)))
            self.assertTrue(wait_for(lambda: len(self.sink.packets) == 2))
        self.assertTrue(wait_for(lambda: len(self.sink.packets) == 4))
        self.assertEqual({mr.MousePacket(0, 0, mr.LEFT_UP), mr.MousePacket(0, 0, mr.X_UP, 1)}, set(self.sink.packets[2:]))

    def test_invalid_packet_closes_client_and_releases_buttons(self):
        with self.connect() as client:
            mr._recv_exact(client, 4)
            client.sendall(mr.encode(mr.MousePacket(0, 0, mr.RIGHT_DOWN)) + b"BAD!" + bytes(16))
            self.assertTrue(wait_for(lambda: mr.MousePacket(0, 0, mr.RIGHT_UP) in self.sink.packets))
            self.assertEqual(b"", client.recv(4))

    def test_newer_authenticated_client_replaces_older(self):
        first = self.connect()
        self.assertEqual(b"MDOK", mr._recv_exact(first, 4))
        first.sendall(mr.encode(mr.MousePacket(0, 0, mr.LEFT_DOWN)))
        self.assertTrue(wait_for(lambda: len(self.sink.packets) == 1))
        second = self.connect()
        self.assertEqual(b"MDOK", mr._recv_exact(second, 4))
        self.assertEqual(b"", first.recv(4), "older client closed")
        self.assertTrue(wait_for(lambda: mr.MousePacket(0, 0, mr.LEFT_UP) in self.sink.packets), "older client's button released")
        second.sendall(mr.encode(mr.MousePacket(1, 1, mr.MOVE)))
        self.assertTrue(wait_for(lambda: self.sink.packets[-1] == mr.MousePacket(1, 1, mr.MOVE)))
        first.close()
        second.close()

    def test_unauthenticated_client_does_not_disturb_active_one(self):
        with self.connect() as client:
            mr._recv_exact(client, 4)
            with self.connect("intruder-token-xxxxxxx") as bad:
                self.assertEqual(b"", bad.recv(4))
            client.sendall(mr.encode(mr.MousePacket(2, 2, mr.MOVE)))
            self.assertTrue(wait_for(lambda: mr.MousePacket(2, 2, mr.MOVE) in self.sink.packets))


class CliTests(unittest.TestCase):
    def test_generated_token_is_valid(self):
        import argparse
        token, generated = mr.resolve_token(argparse.Namespace(token=None, token_env=None))
        self.assertTrue(generated)
        self.assertTrue(mr.valid_token(token))

    def test_token_from_environment(self):
        import argparse
        with mock.patch.dict("os.environ", {"MINIDESK_MOUSE_TOKEN": TOKEN}):
            self.assertEqual((TOKEN, False), mr.resolve_token(argparse.Namespace(token=None, token_env="MINIDESK_MOUSE_TOKEN")))


if __name__ == "__main__":
    unittest.main()
