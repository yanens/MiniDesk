"""Game login snapshots for the MiniDesk companion runner (standard library only, Python 3.12+).

HoYoverse PC clients keep the signed-in account in HKCU values named MIHOYOSDK_ADL_PROD_* under the game's
registry key. A snapshot is a copy of those values; switching writes a saved snapshot back while the game is
closed. Everything happens inside the Windows account that runs this process:

- snapshots live in %LOCALAPPDATA%\\MiniDesk\\game-accounts.json (atomic replace);
- the value payload is DPAPI CurrentUser ciphertext (CRYPTPROTECT_UI_FORBIDDEN) with the same entropy as
  MiniDesk's CredentialVault (SHA-256 of "MiniDesk.CredentialVault|MiniDesk/GameAccount/v1"), so MiniDesk's local
  mode reads and writes the same file format;
- a SHA-256 fingerprint of the values tells which saved account is signed in now without decrypting anything.

Only metadata (id, gameId, label, timestamps, isActive) ever leaves this module. Registry values, ciphertext and
fingerprints are never logged or sent over the network.
"""
from __future__ import annotations

import base64
import ctypes
import hashlib
import json
import os
import re
import secrets
import struct
import threading
from ctypes import wintypes
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable, Iterable, Protocol

GAME_ACCOUNT_PURPOSE = "MiniDesk/GameAccount/v1"
STORE_SCHEMA = 1
MAX_ACCOUNTS = 64
MAX_LABEL = 40
ACCOUNT_ID = re.compile(r"^[a-f0-9]{8,32}$")

REG_NONE, REG_SZ, REG_EXPAND_SZ, REG_BINARY, REG_DWORD, REG_MULTI_SZ, REG_QWORD = 0, 1, 2, 3, 4, 7, 11
SUPPORTED_TYPES = frozenset({REG_NONE, REG_SZ, REG_EXPAND_SZ, REG_BINARY, REG_DWORD, REG_MULTI_SZ, REG_QWORD})


@dataclass(frozen=True)
class GameSpec:
    game_id: str
    subkeys: tuple[str, ...]   # HKCU-relative; the first one holding login values is used
    prefix: str
    process: str


# Verified on the target machine (HKCU, read-only): ZZZ global keeps its login under miHoYo\ZenlessZoneZero; the
# Cognosphere path is kept as a fallback for other installs.
GAMES: dict[str, GameSpec] = {
    "genshin_cn": GameSpec("genshin_cn", ("Software\\miHoYo\\原神",), "MIHOYOSDK_ADL_PROD_CN_h", "YuanShen.exe"),
    "hsr_cn": GameSpec("hsr_cn", ("Software\\miHoYo\\崩坏：星穹铁道",), "MIHOYOSDK_ADL_PROD_CN_h", "StarRail.exe"),
    "zzz_os": GameSpec("zzz_os", ("Software\\miHoYo\\ZenlessZoneZero", "Software\\Cognosphere\\ZenlessZoneZero"),
                       "MIHOYOSDK_ADL_PROD_OVERSEA_h", "ZenlessZoneZero.exe"),
    "petit_cn": GameSpec("petit_cn", ("Software\\miHoYo\\星布谷地",), "MIHOYOSDK_ADL_PROD_CN_h", "PetitPlanet.exe"),
}


class AccountError(Exception):
    """code: unknown_game | no_login | game_running | not_found | duplicate_login | invalid_label | too_many | store_error | unavailable."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(message)
        self.code = code


RegValue = tuple[str, int, bytes]   # (name, registry type, canonical bytes)


class Registry(Protocol):
    def read(self, subkey: str) -> list[RegValue] | None: ...
    def write(self, subkey: str, values: list[RegValue], remove: Iterable[str]) -> None: ...


class Dpapi(Protocol):
    def protect(self, data: bytes) -> bytes: ...
    def unprotect(self, data: bytes) -> bytes: ...


def fingerprint(values: Iterable[RegValue]) -> str:
    """SHA-256 over the values sorted by name: name, type and data, each length-delimited (same as MiniDesk.Core)."""
    digest = hashlib.sha256()
    for name, kind, data in sorted(values, key=lambda v: v[0]):
        encoded = name.encode("utf-8")
        digest.update(struct.pack("<I", len(encoded)) + encoded + struct.pack("<II", kind, len(data)) + data)
    return digest.hexdigest()


def entropy(purpose: str = GAME_ACCOUNT_PURPOSE) -> bytes:
    """Identical to MiniDesk.Windows.Security.CredentialVault.Entropy(purpose)."""
    return hashlib.sha256(("MiniDesk.CredentialVault|" + purpose).encode("utf-8")).digest()


class WindowsDpapi:
    """CryptProtectData / CryptUnprotectData (CurrentUser scope, no UI) through ctypes."""
    UI_FORBIDDEN = 0x1

    class _Blob(ctypes.Structure):
        _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_ubyte))]

    def __init__(self, purpose: str = GAME_ACCOUNT_PURPOSE) -> None:
        if os.name != "nt":
            raise AccountError("unavailable", "DPAPI is Windows-only")
        self.crypt32 = ctypes.WinDLL("crypt32", use_last_error=True)
        self.kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        for fn in (self.crypt32.CryptProtectData, self.crypt32.CryptUnprotectData):
            fn.argtypes = [ctypes.POINTER(self._Blob), ctypes.c_void_p, ctypes.POINTER(self._Blob), ctypes.c_void_p,
                           ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(self._Blob)]
            fn.restype = wintypes.BOOL
        self.kernel32.LocalFree.argtypes = [ctypes.c_void_p]
        self.entropy = entropy(purpose)

    def _blob(self, data: bytes) -> tuple["WindowsDpapi._Blob", object]:
        buffer = (ctypes.c_ubyte * max(len(data), 1)).from_buffer_copy(data or b"\0")
        return self._Blob(len(data), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_ubyte))), buffer

    def _call(self, fn, data: bytes) -> bytes:
        source, keep1 = self._blob(data)
        extra, keep2 = self._blob(self.entropy)
        out = self._Blob()
        if not fn(ctypes.byref(source), None, ctypes.byref(extra), None, None, self.UI_FORBIDDEN, ctypes.byref(out)):
            raise AccountError("store_error", f"DPAPI failed (error {ctypes.get_last_error()})")
        try:
            return ctypes.string_at(out.pbData, out.cbData)
        finally:
            self.kernel32.LocalFree(out.pbData)
            del keep1, keep2

    def protect(self, data: bytes) -> bytes:
        return self._call(self.crypt32.CryptProtectData, data)

    def unprotect(self, data: bytes) -> bytes:
        return self._call(self.crypt32.CryptUnprotectData, data)


class WinRegistry:
    """HKEY_CURRENT_USER of the account running this process (winreg)."""

    def __init__(self) -> None:
        import winreg   # Windows-only module
        self.winreg = winreg

    @staticmethod
    def _to_bytes(kind: int, data) -> bytes:
        if kind in (REG_SZ, REG_EXPAND_SZ):
            return str(data).encode("utf-8")
        if kind == REG_MULTI_SZ:
            return "\0".join(data or []).encode("utf-8")
        if kind == REG_DWORD:
            return struct.pack("<I", int(data) & 0xFFFFFFFF)
        if kind == REG_QWORD:
            return struct.pack("<Q", int(data) & 0xFFFFFFFFFFFFFFFF)
        return bytes(data or b"")

    @staticmethod
    def _from_bytes(kind: int, data: bytes):
        if kind in (REG_SZ, REG_EXPAND_SZ):
            return data.decode("utf-8")
        if kind == REG_MULTI_SZ:
            return data.decode("utf-8").split("\0") if data else []
        if kind == REG_DWORD:
            return struct.unpack("<I", data)[0]
        if kind == REG_QWORD:
            return struct.unpack("<Q", data)[0]
        return data

    def read(self, subkey: str) -> list[RegValue] | None:
        wr = self.winreg
        try:
            key = wr.OpenKey(wr.HKEY_CURRENT_USER, subkey, 0, wr.KEY_READ)
        except FileNotFoundError:
            return None
        values: list[RegValue] = []
        with key:
            index = 0
            while True:
                try:
                    name, data, kind = wr.EnumValue(key, index)
                except OSError:
                    break
                index += 1
                if kind in SUPPORTED_TYPES:
                    values.append((name, kind, self._to_bytes(kind, data)))
        return values

    def write(self, subkey: str, values: list[RegValue], remove: Iterable[str]) -> None:
        wr = self.winreg
        with wr.CreateKeyEx(wr.HKEY_CURRENT_USER, subkey, 0, wr.KEY_READ | wr.KEY_SET_VALUE) as key:
            for name, kind, data in values:
                wr.SetValueEx(key, name, 0, kind, self._from_bytes(kind, data))
            for name in remove:
                try:
                    wr.DeleteValue(key, name)
                except FileNotFoundError:
                    pass


def default_store_path() -> Path:
    base = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    return Path(base) / "MiniDesk" / "game-accounts.json"


def clean_label(label: object) -> str:
    if not isinstance(label, str):
        raise AccountError("invalid_label", "label must be text")
    text = label.strip()
    if not 1 <= len(text) <= MAX_LABEL or any(ord(c) < 32 or ord(c) == 127 for c in text):
        raise AccountError("invalid_label", f"label must be 1..{MAX_LABEL} characters without control characters")
    return text


def _now() -> str:
    return datetime.now(timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z")


class AccountStore:
    """game-accounts.json plus the live registry. Thread-safe; every public method returns metadata only."""

    def __init__(self, path: Path | None = None, *, registry: Registry | None = None, dpapi: Dpapi | None = None,
                 is_running: Callable[[str], bool] | None = None, clock: Callable[[], str] = _now) -> None:
        self.path = path or default_store_path()
        self._registry, self._dpapi = registry, dpapi
        self.is_running = is_running or (lambda _name: False)
        self.clock = clock
        self.lock = threading.RLock()

    @property
    def registry(self) -> Registry:
        if self._registry is None:
            self._registry = WinRegistry()
        return self._registry

    @property
    def dpapi(self) -> Dpapi:
        if self._dpapi is None:
            self._dpapi = WindowsDpapi()
        return self._dpapi

    # ---------------------------------------------------------------- storage
    def _load(self) -> list[dict]:
        try:
            raw = self.path.read_text(encoding="utf-8-sig")
        except FileNotFoundError:
            return []
        except OSError as error:
            raise AccountError("store_error", f"cannot read the account store: {error.strerror or error}") from None
        try:
            document = json.loads(raw)
            accounts = document["accounts"]
            if not isinstance(accounts, list) or document.get("schemaVersion") != STORE_SCHEMA:
                raise ValueError("unsupported store")
            return [a for a in accounts if self._valid_record(a)]
        except (ValueError, KeyError, TypeError):
            backup = self.path.with_name(f"{self.path.name}.corrupt-{datetime.now():%Y%m%d%H%M%S}.bak")
            try:
                os.replace(self.path, backup)
            except OSError:
                pass
            return []

    @staticmethod
    def _valid_record(a: object) -> bool:
        return (isinstance(a, dict) and isinstance(a.get("id"), str) and ACCOUNT_ID.fullmatch(a["id"]) is not None
                and a.get("gameId") in GAMES and isinstance(a.get("label"), str) and isinstance(a.get("payload"), str)
                and isinstance(a.get("fingerprint"), str) and a.get("subkey") in GAMES[a["gameId"]].subkeys)

    def _save(self, accounts: list[dict]) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temp = self.path.with_name(f"{self.path.name}.{secrets.token_hex(4)}.tmp")
        data = json.dumps({"schemaVersion": STORE_SCHEMA, "accounts": accounts}, ensure_ascii=False, indent=2)
        try:
            with open(temp, "w", encoding="utf-8", newline="\n") as handle:
                handle.write(data)
                handle.flush()
                os.fsync(handle.fileno())
            os.replace(temp, self.path)
        except OSError as error:
            try:
                temp.unlink()
            except OSError:
                pass
            raise AccountError("store_error", f"cannot save the account store: {error.strerror or error}") from None

    @staticmethod
    def _meta(a: dict, active: bool = False) -> dict:
        return {"id": a["id"], "gameId": a["gameId"], "label": a["label"], "createdAt": a.get("createdAt"),
                "updatedAt": a.get("updatedAt"), "isActive": active}

    # ---------------------------------------------------------------- registry
    @staticmethod
    def spec(game_id: object) -> GameSpec:
        spec = GAMES.get(game_id) if isinstance(game_id, str) else None
        if spec is None:
            raise AccountError("unknown_game", f"unsupported game {game_id!r}; supported: {sorted(GAMES)}")
        return spec

    def _live(self, spec: GameSpec) -> tuple[str | None, list[RegValue]]:
        """(subkey, login values) of the first candidate key that has any; (None, []) if not signed in yet."""
        for subkey in spec.subkeys:
            values = self.registry.read(subkey)
            if values:
                matching = [v for v in values if v[0].startswith(spec.prefix)]
                if matching:
                    return subkey, matching
        return None, []

    def _require_closed(self, spec: GameSpec) -> None:
        if self.is_running(spec.process):
            raise AccountError("game_running", f"Close the game before switching accounts ({spec.process} is running)")

    # ---------------------------------------------------------------- public API (metadata only)
    def list(self, game_id: str | None = None) -> dict:
        with self.lock:
            accounts = self._load()
            games = [self.spec(game_id).game_id] if game_id else list(GAMES)
            active: dict[str, str | None] = {}
            present: dict[str, bool] = {}
            for gid in games:
                _, live = self._live(GAMES[gid])
                present[gid] = bool(live)
                current = fingerprint(live) if live else None
                active[gid] = next((a["id"] for a in accounts if a["gameId"] == gid and a["fingerprint"] == current), None)
            items = [self._meta(a, active.get(a["gameId"]) == a["id"]) for a in accounts if a["gameId"] in games]
            return {"accounts": items, "active": active, "present": present}

    def capture(self, game_id: str, label: object) -> dict:
        spec = self.spec(game_id)
        text = clean_label(label)
        with self.lock:
            subkey, live = self._live(spec)
            if not live:
                raise AccountError("no_login", f"No saved sign-in found for {game_id}: start the game and sign in once, then capture")
            accounts = self._load()
            print_ = fingerprint(live)
            existing = next((a for a in accounts if a["gameId"] == game_id and a["fingerprint"] == print_), None)
            cipher = self._encrypt(live)
            now = self.clock()
            if existing is not None:   # same sign-in captured again: refresh it under the new label
                existing.update(label=text, payload=cipher, subkey=subkey, updatedAt=now)
                record = existing
            else:
                if len(accounts) >= MAX_ACCOUNTS:
                    raise AccountError("too_many", f"at most {MAX_ACCOUNTS} saved accounts")
                used = {a["id"] for a in accounts}
                new_id = secrets.token_hex(4)
                while new_id in used:
                    new_id = secrets.token_hex(4)
                record = {"id": new_id, "gameId": game_id, "label": text, "subkey": subkey, "fingerprint": print_,
                          "payload": cipher, "createdAt": now, "updatedAt": now}
                accounts.append(record)
            self._save(accounts)
            return self._meta(record, True)

    def _encrypt(self, live: list[RegValue]) -> str:
        payload = json.dumps({"values": [{"name": n, "type": t, "data": base64.b64encode(d).decode("ascii")} for n, t, d in live]})
        return base64.b64encode(self.dpapi.protect(payload.encode("utf-8"))).decode("ascii")

    def _find_for(self, accounts: list[dict], account_id: object, game_id: str | None) -> dict:
        record = self._find(accounts, account_id)
        if game_id is not None and record["gameId"] != game_id:
            raise AccountError("not_found", f"account {account_id!r} belongs to {record['gameId']}, not {game_id}")
        return record

    @staticmethod
    def _owner(accounts: list[dict], record: dict, print_: str) -> dict | None:
        """Another saved account of the same game whose snapshot is exactly this sign-in."""
        return next((a for a in accounts if a["id"] != record["id"] and a["gameId"] == record["gameId"] and a["fingerprint"] == print_), None)

    @staticmethod
    def _overwrite(record: dict, subkey: str, print_: str, cipher: str, now: str) -> None:
        """In place: id, gameId, label and createdAt stay; only the snapshot and updatedAt change."""
        record.update(subkey=subkey, fingerprint=print_, payload=cipher, updatedAt=now)

    def refresh(self, account_id: str, *, game_id: str | None = None) -> dict:
        """Explicit "Update snapshot": overwrite the saved account with the game's current sign-in, keeping id and label.
        Refuses when the current sign-in already belongs to a different saved account (duplicate_login)."""
        with self.lock:
            accounts = self._load()
            record = self._find_for(accounts, account_id, game_id)
            spec = GAMES[record["gameId"]]
            subkey, live = self._live(spec)
            if not live or subkey is None:
                raise AccountError("no_login", f"No sign-in found for {record['gameId']}: start the game and sign in to this account, then update")
            print_ = fingerprint(live)
            if (other := self._owner(accounts, record, print_)) is not None:
                raise AccountError("duplicate_login", f"Current sign-in already belongs to another saved account '{other['label']}'")
            self._overwrite(record, subkey, print_, self._encrypt(live), self.clock())
            self._save(accounts)
            return self._meta(record, True)

    def refresh_if_changed(self, account_id: str, *, game_id: str | None = None) -> tuple[bool, str]:
        """Post-step rolling write-back: (updated, label). Only when the game is closed, signed in, the login values
        changed (token rotated) and they do not belong to another saved account; otherwise nothing is written."""
        with self.lock:
            accounts = self._load()
            record = self._find_for(accounts, account_id, game_id)
            spec = GAMES[record["gameId"]]
            if self.is_running(spec.process):
                return False, record["label"]
            subkey, live = self._live(spec)
            if not live or subkey is None:
                return False, record["label"]
            print_ = fingerprint(live)
            if print_ == record["fingerprint"] or self._owner(accounts, record, print_) is not None:
                return False, record["label"]
            self._overwrite(record, subkey, print_, self._encrypt(live), self.clock())
            self._save(accounts)
            return True, record["label"]

    def _find(self, accounts: list[dict], account_id: object) -> dict:
        record = next((a for a in accounts if a["id"] == account_id), None) if isinstance(account_id, str) else None
        if record is None:
            raise AccountError("not_found", f"no saved account {account_id!r}")
        return record

    def switch(self, account_id: str, *, game_id: str | None = None) -> dict:
        with self.lock:
            accounts = self._load()
            record = self._find_for(accounts, account_id, game_id)
            spec = GAMES[record["gameId"]]
            self._require_closed(spec)
            try:
                plain = self.dpapi.unprotect(base64.b64decode(record["payload"]))
                values = [(v["name"], int(v["type"]), base64.b64decode(v["data"])) for v in json.loads(plain.decode("utf-8"))["values"]]
            except (ValueError, KeyError, TypeError) as error:
                raise AccountError("store_error", f"saved account cannot be read ({type(error).__name__})") from None
            if not values or any(not n.startswith(spec.prefix) or t not in SUPPORTED_TYPES for n, t, _ in values):
                raise AccountError("store_error", "saved account has unexpected values")
            current = self.registry.read(record["subkey"]) or []
            stale = [n for n, _, _ in current if n.startswith(spec.prefix) and n not in {v[0] for v in values}]
            self.registry.write(record["subkey"], values, stale)
            return self._meta(record, True)

    def rename(self, account_id: str, label: object) -> dict:
        text = clean_label(label)
        with self.lock:
            accounts = self._load()
            record = self._find(accounts, account_id)
            record["label"], record["updatedAt"] = text, self.clock()
            self._save(accounts)
            return self._meta(record)

    def delete(self, account_id: str) -> None:
        with self.lock:
            accounts = self._load()
            record = self._find(accounts, account_id)
            accounts.remove(record)
            self._save(accounts)

    def label(self, account_id: str) -> str:
        with self.lock:
            return self._find(self._load(), account_id)["label"]
