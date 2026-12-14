"""Phase 6B: game account snapshots and tool config editing. Everything runs against fakes and temp folders:
the real HKCU, real game processes and D:\\Application\\Game are never touched (one test round-trips bytes through
DPAPI in memory only)."""
from __future__ import annotations

import base64
import json
import os
import socket
import sys
import tempfile
import threading
import time
import unittest
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import game_accounts as ga  # noqa: E402
import orchestrator as orch  # noqa: E402

WINDOWS = os.name == "nt"
CN = "MIHOYOSDK_ADL_PROD_CN_h3123967166"
SECRET_A = b"\x01SECRET-TOKEN-ACCOUNT-A\x00" * 4
SECRET_B = b"\x02SECRET-TOKEN-ACCOUNT-B\x00" * 4


class FakeRegistry:
    def __init__(self):
        self.keys: dict[str, dict[str, tuple[int, bytes]]] = {}
        self.writes = 0

    def set(self, subkey, name, kind, data):
        self.keys.setdefault(subkey, {})[name] = (kind, data)

    def read(self, subkey):
        if subkey not in self.keys:
            return None
        return [(n, k, d) for n, (k, d) in self.keys[subkey].items()]

    def write(self, subkey, values, remove):
        self.writes += 1
        key = self.keys.setdefault(subkey, {})
        for name, kind, data in values:
            key[name] = (kind, data)
        for name in remove:
            key.pop(name, None)


class FakeDpapi:
    """Reversible stand-in that still hides the plaintext from the store file."""

    def protect(self, data):
        return b"DPAPI" + bytes(b ^ 0x5A for b in data)

    def unprotect(self, data):
        assert data.startswith(b"DPAPI")
        return bytes(b ^ 0x5A for b in data[5:])


GENSHIN = "Software\\miHoYo\\原神"


class AccountStoreTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / "MiniDesk" / "game-accounts.json"
        self.registry = FakeRegistry()
        self.running: set[str] = set()
        self.store = ga.AccountStore(self.path, registry=self.registry, dpapi=FakeDpapi(),
                                     is_running=lambda name: name in self.running, clock=lambda: "2026-12-13T08:00:00Z")

    def tearDown(self):
        self.temp.cleanup()

    def sign_in(self, secret, extra=None):
        self.registry.keys[GENSHIN] = {"MIHOYOSDK_ADL_0": (3, b"unrelated"), CN: (3, secret)}
        if extra:
            self.registry.set(GENSHIN, *extra)

    def test_capture_requires_a_known_game_and_an_existing_sign_in(self):
        with self.assertRaises(ga.AccountError) as error:
            self.store.capture("genshin_os", "x")
        self.assertEqual("unknown_game", error.exception.code)
        with self.assertRaises(ga.AccountError) as error:
            self.store.capture("genshin_cn", "Main")
        self.assertEqual("no_login", error.exception.code)
        self.registry.keys[GENSHIN] = {"MIHOYOSDK_ADL_0": (3, b"x")}   # key exists, no prefixed value yet
        with self.assertRaises(ga.AccountError):
            self.store.capture("genshin_cn", "Main")

    def test_capture_list_switch_rename_delete(self):
        self.sign_in(SECRET_A)
        a = self.store.capture("genshin_cn", "  主号  ")
        self.assertEqual(("genshin_cn", "主号", True), (a["gameId"], a["label"], a["isActive"]))
        self.sign_in(SECRET_B, ("MIHOYOSDK_ADL_PROD_CN_hEXTRA", 1, "张三".encode("utf-8")))
        b = self.store.capture("genshin_cn", "小号")
        listing = self.store.list("genshin_cn")
        self.assertEqual(b["id"], listing["active"]["genshin_cn"])
        self.assertEqual({a["id"]: False, b["id"]: True}, {x["id"]: x["isActive"] for x in listing["accounts"]})

        switched = self.store.switch(a["id"])
        self.assertEqual("主号", switched["label"])
        self.assertEqual((3, SECRET_A), self.registry.keys[GENSHIN][CN])
        self.assertNotIn("MIHOYOSDK_ADL_PROD_CN_hEXTRA", self.registry.keys[GENSHIN], "stale login value left behind")
        self.assertEqual((3, b"unrelated"), self.registry.keys[GENSHIN]["MIHOYOSDK_ADL_0"], "non-prefixed values are untouched")
        self.assertEqual(a["id"], self.store.list()["active"]["genshin_cn"])

        self.assertEqual("Main", self.store.rename(a["id"], "Main")["label"])
        self.store.delete(b["id"])
        self.assertEqual(["Main"], [x["label"] for x in self.store.list("genshin_cn")["accounts"]])
        with self.assertRaises(ga.AccountError) as error:
            self.store.switch(b["id"])
        self.assertEqual("not_found", error.exception.code)

    def test_capturing_the_same_sign_in_twice_refreshes_it(self):
        self.sign_in(SECRET_A)
        first = self.store.capture("genshin_cn", "A")
        second = self.store.capture("genshin_cn", "A renamed")
        self.assertEqual(first["id"], second["id"])
        self.assertEqual(["A renamed"], [x["label"] for x in self.store.list("genshin_cn")["accounts"]])

    def test_switch_is_refused_while_the_game_runs(self):
        self.sign_in(SECRET_A)
        a = self.store.capture("genshin_cn", "A")
        self.sign_in(SECRET_B)
        self.running.add("YuanShen.exe")
        writes = self.registry.writes
        with self.assertRaises(ga.AccountError) as error:
            self.store.switch(a["id"])
        self.assertEqual("game_running", error.exception.code)
        self.assertIn("Close the game before switching accounts", str(error.exception))
        self.assertEqual(writes, self.registry.writes, "registry written while the game was running")

    def test_labels_are_validated(self):
        self.sign_in(SECRET_A)
        for label in ("", "   ", "x" * 41, "bad\nlabel", 7):
            with self.assertRaises(ga.AccountError) as error:
                self.store.capture("genshin_cn", label)
            self.assertEqual("invalid_label", error.exception.code)

    def test_secrets_never_reach_the_file_or_the_metadata(self):
        self.sign_in(SECRET_A)
        account = self.store.capture("genshin_cn", "A")
        raw = self.path.read_bytes()
        for leak in (SECRET_A, base64.b64encode(SECRET_A), b"SECRET-TOKEN"):
            self.assertNotIn(leak, raw)
        self.assertEqual({"id", "gameId", "label", "createdAt", "updatedAt", "isActive"}, set(account))
        listing = json.dumps(self.store.list())
        self.assertNotIn("payload", listing)
        self.assertNotIn("fingerprint", listing)
        record = json.loads(raw)["accounts"][0]
        self.assertEqual(ga.fingerprint([(CN, 3, SECRET_A)]), record["fingerprint"])
        self.assertEqual(GENSHIN, record["subkey"])

    def test_corrupt_store_is_set_aside(self):
        self.path.parent.mkdir(parents=True)
        self.path.write_text("{not json", encoding="utf-8")
        self.assertEqual([], self.store.list("genshin_cn")["accounts"])
        self.assertFalse(self.path.exists())
        self.assertEqual(1, len(list(self.path.parent.glob("game-accounts.json.corrupt-*.bak"))))

    def test_zzz_falls_back_to_the_cognosphere_key_and_switches_back_there(self):
        oversea = "MIHOYOSDK_ADL_PROD_OVERSEA_h1158948810"
        self.registry.set("Software\\Cognosphere\\ZenlessZoneZero", oversea, 3, SECRET_A)
        account = self.store.capture("zzz_os", "Global")
        self.registry.set("Software\\Cognosphere\\ZenlessZoneZero", oversea, 3, SECRET_B)
        self.store.switch(account["id"])
        self.assertEqual((3, SECRET_A), self.registry.keys["Software\\Cognosphere\\ZenlessZoneZero"][oversea])
        self.assertNotIn("Software\\miHoYo\\ZenlessZoneZero", self.registry.keys)

    def test_game_specs_match_the_verified_registry(self):
        self.assertEqual(("Software\\miHoYo\\星布谷地",), ga.GAMES["petit_cn"].subkeys)
        self.assertEqual("Software\\miHoYo\\ZenlessZoneZero", ga.GAMES["zzz_os"].subkeys[0])
        self.assertEqual({"genshin_cn": "YuanShen.exe", "hsr_cn": "StarRail.exe", "zzz_os": "ZenlessZoneZero.exe", "petit_cn": "PetitPlanet.exe"},
                         {g: s.process for g, s in ga.GAMES.items()})

    def test_fingerprint_and_entropy_vectors_shared_with_minidesk_core(self):
        values = [("MIHOYOSDK_ADL_PROD_CN_h3123967166", 3, bytes(range(16))), ("MIHOYOSDK_ADL_PROD_CN_hX", 1, "张三".encode("utf-8"))]
        self.assertEqual("3ddb33c27163512f022ee859dfce277c6e53af3a6735c544b50b2090e5ec5ef2", ga.fingerprint(values))
        self.assertEqual(ga.fingerprint(values), ga.fingerprint(list(reversed(values))), "order independent")
        self.assertEqual("ffe9c1c7c53ded903c4ac2f61daf7c82f6ac82d41155000e06fc45f44d871ad7", ga.entropy().hex())

    @unittest.skipUnless(WINDOWS, "DPAPI is Windows-only")
    def test_real_dpapi_round_trip_in_memory(self):
        dpapi = ga.WindowsDpapi()
        cipher = dpapi.protect(SECRET_A)
        self.assertNotIn(b"SECRET-TOKEN", cipher)
        self.assertEqual(SECRET_A, dpapi.unprotect(cipher))
        with self.assertRaises(ga.AccountError):
            ga.WindowsDpapi("MiniDesk/Other/v1").unprotect(cipher)   # purpose-bound entropy


class PreStepControl:
    """Fake process control: records runs, a game that may be running, and stop_games."""

    def __init__(self, registry, game_running=False, stop_works=True):
        self.registry, self.game_running, self.stop_works = registry, game_running, stop_works
        self.events = []

    def is_running(self, name):
        return self.game_running and name == "YuanShen.exe"

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace, **_kwargs):
        self.events.append(("run", self.registry.keys[GENSHIN][CN][1]))
        Path(stdout_path).write_text("", encoding="utf-8")
        Path(stderr_path).write_text("", encoding="utf-8")
        return orch.LaunchOutcome(0, False)

    def stop_games(self, names, grace):
        self.events.append(("stop", tuple(names)))
        if self.stop_works:
            self.game_running = False
        return "closed"


class PreStepSwitchTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        (self.root / "tool.exe").write_bytes(b"placeholder")
        self.registry = FakeRegistry()
        self.registry.keys[GENSHIN] = {CN: (3, SECRET_A)}
        self.control = PreStepControl(self.registry)
        self.store = ga.AccountStore(self.root / "accounts.json", registry=self.registry, dpapi=FakeDpapi(),
                                     is_running=self.control.is_running)
        self.account = self.store.capture("genshin_cn", "Main")
        self.registry.keys[GENSHIN] = {CN: (3, SECRET_B)}   # someone else is signed in now

    def tearDown(self):
        self.temp.cleanup()

    def run_step(self, **step):
        document = {"schemaVersion": 1, "log_dir": "logs", "kill_grace_seconds": 1,
                    "steps": [{"id": "genshin", "name": "Genshin", "working_dir": str(self.root), "executable": "tool.exe",
                               "timeout_minutes": 1, "game_process_names": ["YuanShen.exe"], "stop_game_after_run": True,
                               "cooldown_seconds": 0, "game_id": "genshin_cn", "game_account_id": self.account["id"], **step}]}
        config = orch.parse_config(document, self.root / "daily.json")
        events, output = [], []
        orchestrator = orch.Orchestrator(config, self.control, out=output.append, on_event=events.append, accounts=self.store,
                                         sleep=lambda s: None, now=lambda: datetime(2026, 12, 13, 9, 0, 0))
        results, _ = orchestrator.run()
        return results[0], events, output

    def test_account_is_switched_before_the_tool_starts(self):
        result, events, output = self.run_step()
        self.assertEqual(orch.PASS, result.status)
        self.assertEqual(("run", SECRET_A), self.control.events[0], "tool started before the account was switched")
        logs = [e["line"] for e in events if e["type"] == "step_log"]
        self.assertIn("Switched genshin_cn account to 'Main'", logs)
        self.assertFalse(any("SECRET" in line for line in logs + output))

    def test_running_game_is_stopped_first_when_allowed(self):
        self.control.game_running = True
        result, _, _ = self.run_step()
        self.assertEqual(orch.PASS, result.status)
        self.assertEqual(("stop", ("YuanShen.exe",)), self.control.events[0])
        self.assertEqual(("run", SECRET_A), self.control.events[1])

    def test_running_game_fails_the_step_when_it_may_not_be_closed(self):
        self.control.game_running = True
        result, _, _ = self.run_step(stop_game_after_run=False)
        self.assertEqual(orch.FAILED, result.status)
        self.assertIn("close the game before switching accounts", result.detail)
        self.assertEqual([], [e for e in self.control.events if e[0] == "run"])
        self.assertEqual((3, SECRET_B), self.registry.keys[GENSHIN][CN], "registry changed although the step failed")

    def test_game_that_will_not_close_fails_the_step(self):
        self.control.game_running, self.control.stop_works = True, False
        result, _, _ = self.run_step()
        self.assertEqual(orch.FAILED, result.status)
        self.assertIn("still running", result.detail)

    def test_unknown_account_fails_cleanly(self):
        result, _, _ = self.run_step(game_account_id="deadbeef")
        self.assertEqual(orch.FAILED, result.status)
        self.assertIn("account switch failed", result.detail)

    def test_account_needs_a_supported_game(self):
        with self.assertRaises(orch.ConfigError):
            self.run_step(game_id="")


class RpcTests(unittest.TestCase):
    """--serve: accounts_* over authenticated loopback TCP with fakes behind the server."""
    TOKEN = "minidesk-test-token-0001"

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.registry = FakeRegistry()
        self.registry.keys[GENSHIN] = {CN: (3, SECRET_A)}
        self.running: set[str] = set()
        store = ga.AccountStore(self.root / "accounts.json", registry=self.registry, dpapi=FakeDpapi(), is_running=lambda n: n in self.running)
        (self.root / "logs").mkdir()
        self.server = orch.RunnerServer("127.0.0.1", 0, orch.token_hash(self.TOKEN), self.root / "logs", out=lambda m: None,
                                        control_factory=lambda: None, accounts=store, is_running=lambda n: n in self.running)
        self.port = self.server.start()
        self.sockets = []

    def tearDown(self):
        for sock in self.sockets:
            sock.close()
        self.server.close(wait=5)
        self.temp.cleanup()

    def call(self, message, role="rpc"):
        sock = socket.create_connection(("127.0.0.1", self.port), timeout=10)
        self.sockets.append(sock)
        reader = sock.makefile("rb")
        sock.sendall((json.dumps({"type": "auth", "version": 1, "tokenHash": orch.token_hash(self.TOKEN), "role": role}) + "\n").encode())
        hello = json.loads(reader.readline())
        self.assertEqual("auth_ok", hello["type"])
        sock.sendall((json.dumps(message, ensure_ascii=False) + "\n").encode("utf-8"))
        return hello, json.loads(reader.readline())

    def test_capabilities_are_advertised(self):
        hello, pong = self.call({"type": "ping"})
        for message in (hello, pong):
            self.assertEqual(["queue", "job_object", "log_pattern", "accounts"], message["capabilities"])

    def test_account_commands_return_metadata_only(self):
        _, saved = self.call({"type": "accounts_capture", "gameId": "genshin_cn", "label": "主号"})
        self.assertEqual("account_saved", saved["type"])
        account = saved["account"]["id"]
        self.registry.keys[GENSHIN] = {CN: (3, SECRET_B)}
        _, listing = self.call({"type": "accounts_list"})
        self.assertEqual(("accounts", None, True), (listing["type"], listing["active"]["genshin_cn"], listing["present"]["genshin_cn"]))
        self.assertFalse(listing["present"]["petit_cn"])
        _, switched = self.call({"type": "accounts_switch", "accountId": account})
        self.assertEqual("account_switched", switched["type"])
        self.assertEqual((3, SECRET_A), self.registry.keys[GENSHIN][CN])
        _, renamed = self.call({"type": "accounts_rename", "accountId": account, "label": "Main"})
        self.assertEqual("Main", renamed["account"]["label"])
        self.running.add("YuanShen.exe")
        _, refused = self.call({"type": "accounts_switch", "accountId": account})
        self.assertEqual(("error", "game_running"), (refused["type"], refused["code"]))
        _, deleted = self.call({"type": "accounts_delete", "accountId": account})
        self.assertEqual("ack", deleted["type"])
        _, missing = self.call({"type": "accounts_delete", "accountId": account})
        self.assertEqual("not_found", missing["code"])
        for reply in (saved, listing, switched, renamed):
            text = json.dumps(reply)
            self.assertNotIn("payload", text)
            self.assertNotIn("fingerprint", text)
            self.assertNotIn("SECRET", text)

    def test_mutations_are_refused_while_a_queue_runs(self):
        release = threading.Event()
        self.server.worker = threading.Thread(target=release.wait, daemon=True)
        self.server.worker.start()
        try:
            for message in ({"type": "accounts_capture", "gameId": "genshin_cn", "label": "x"}, {"type": "accounts_switch", "accountId": "abcdef01"},
                            {"type": "accounts_rename", "accountId": "abcdef01", "label": "x"}, {"type": "accounts_delete", "accountId": "abcdef01"}):
                _, reply = self.call(message)
                self.assertEqual(("error", "queue_running"), (reply["type"], reply["code"]), message["type"])
            self.assertEqual("accounts", self.call({"type": "accounts_list"})[1]["type"])
        finally:
            release.set()

    def test_rpc_clients_do_not_replace_the_controller(self):
        controller = socket.create_connection(("127.0.0.1", self.port), timeout=10)
        self.sockets.append(controller)
        reader = controller.makefile("rb")
        controller.sendall((json.dumps({"type": "auth", "version": 1, "tokenHash": orch.token_hash(self.TOKEN)}) + "\n").encode())
        self.assertEqual("auth_ok", json.loads(reader.readline())["type"])
        self.call({"type": "accounts_list"})
        deadline = time.monotonic() + 2
        while time.monotonic() < deadline and self.server.client is not None and self.server.client.fileno() == -1:
            time.sleep(0.05)
        self.assertIsNotNone(self.server.client)
        controller.sendall(b'{"type":"ping"}\n')
        self.assertEqual("pong", json.loads(reader.readline())["type"], "controller was replaced by an rpc client")


if __name__ == "__main__":
    unittest.main()
