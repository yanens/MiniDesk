#!/usr/bin/env python3
"""Daily orchestrator: runs user-configured automation tools strictly one after another.

Standard library only (Python 3.12+). Each step launches an external executable that the user has
installed and configured (for example BetterGI, March7thAssistant or ZZZ-OneDragon). No code from
those projects is used or embedded; they are driven purely as external processes.

Exit codes: 0 = every executed step passed (or dry-run plan is valid), 1 = at least one step
failed or timed out, 2 = configuration / usage error, 3 = another orchestrator run holds the lock.

Process trees: on Windows every launched step is placed in its own Job Object with
JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. A step is over when no non-game process is left in its job (a launcher that
exits while the real tool still runs keeps the step going); game processes (game_process_names) never hold a step
open. On timeout / skip / stop / completion pattern the whole tree gets a graceful close, then the job is terminated.
After a normal exit the game is closed gracefully (stop_game_after_run) BEFORE the job is closed; with
stop_game_after_run=false the game is released from the job and keeps running.

Output: child stdout/stderr bytes are written to the step logs unchanged; streamed lines are decoded as UTF-8
when valid, otherwise with the Windows ANSI code page (GBK / CP936 on Chinese Windows) - see _decode_bytes().

--serve runs a loopback-only control server for MiniDesk (see README.md and serve_main()).
"""
from __future__ import annotations

import argparse
import codecs
import csv
import ctypes
import hashlib
import hmac
import json
import locale
import os
import re
import secrets
import socket
import string
import subprocess
import sys
import threading
import time
from ctypes import wintypes
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from typing import Callable, Iterable, Protocol

sys.path.insert(0, str(Path(__file__).resolve().parent))   # sibling modules when started from another folder
import game_accounts  # noqa: E402

SCHEMA_VERSION = 1
PASS, FAILED, TIMED_OUT, SKIPPED, CANCELLED = "PASS", "FAILED", "TIMED_OUT", "SKIPPED", "CANCELLED"
PROCESS_EXIT, LOG_PATTERN = "process_exit", "log_pattern"
COMPLETION_MODES = frozenset({PROCESS_EXIT, LOG_PATTERN})
TOOL_TYPES = frozenset({"", "bettergi", "march7th", "zzz_onedragon", "maapetit", "custom"})
GAME_IDS = frozenset({"", "genshin_cn", "hsr_cn", "zzz_os", "petit_cn"})
ACCOUNT_ID_PATTERN = re.compile(r"^[A-Za-z0-9_.@-]{0,64}$")
MAX_PATTERN_LENGTH = 512
MAX_PATH_LENGTH = 260
MAX_LOG_LINE = 2048
LOG_POLL_SECONDS = 0.5
ID_PATTERN = re.compile(r"^[a-z0-9][a-z0-9_-]{0,31}$")
PROCESS_NAME_PATTERN = re.compile(r"^[^\\/:*?\"<>|\s][^\\/:*?\"<>|]{0,126}\.exe$", re.IGNORECASE)
ARG_PLACEHOLDERS = frozenset({"working_dir", "date", "log_dir", "step_id"})
MAX_TIMEOUT_MINUTES = 24 * 60
STEP_KEYS = {"id", "enabled", "name", "working_dir", "executable", "args", "timeout_minutes",
             "game_process_names", "stop_game_after_run", "cooldown_seconds",
             # Optional (absent in older files): completion detection and Phase 6B metadata.
             "completion_mode", "completion_pattern", "completion_log_path",
             "tool_type", "game_id", "config_path", "game_account_id"}
ROOT_KEYS = {"schemaVersion", "log_dir", "kill_grace_seconds", "stop_on_failure", "steps", "$comment"}


class ConfigError(ValueError):
    """Raised for any invalid configuration; the message names the offending field."""


@dataclass(frozen=True)
class Step:
    id: str
    name: str
    enabled: bool
    working_dir: Path
    executable: Path
    args: tuple[str, ...]
    timeout_minutes: float
    game_process_names: tuple[str, ...]
    stop_game_after_run: bool
    cooldown_seconds: float
    completion_mode: str = PROCESS_EXIT
    completion_pattern: str | None = None
    completion_log_path: Path | None = None
    tool_type: str = ""
    game_id: str = ""
    config_path: str = ""
    game_account_id: str = ""

    @property
    def timeout_seconds(self) -> float:
        return self.timeout_minutes * 60.0

    def render_args(self, *, date: str, log_dir: Path) -> list[str]:
        values = {"working_dir": str(self.working_dir), "date": date, "log_dir": str(log_dir), "step_id": self.id}
        return [arg.format_map(values) for arg in self.args]


@dataclass(frozen=True)
class Config:
    path: Path
    log_dir: Path
    kill_grace_seconds: float
    stop_on_failure: bool
    steps: tuple[Step, ...]


@dataclass
class StepResult:
    id: str
    name: str
    status: str
    duration_seconds: float = 0.0
    exit_code: int | None = None
    detail: str = ""
    command: list[str] = field(default_factory=list)
    stdout_log: str | None = None
    stderr_log: str | None = None
    game_stop: str | None = None

    def to_json(self) -> dict:
        return {k: v for k, v in self.__dict__.items()}


# ----------------------------------------------------------------------------- configuration

def _require(condition: bool, message: str) -> None:
    if not condition:
        raise ConfigError(message)


def _number(raw: dict, key: str, where: str, default: float | None, low: float, high: float, *, exclusive_low=False) -> float:
    value = raw.get(key, default)
    _require(isinstance(value, (int, float)) and not isinstance(value, bool), f"{where}.{key} must be a number")
    ok_low = value > low if exclusive_low else value >= low
    _require(ok_low and value <= high and value == value, f"{where}.{key} must be in {'(' if exclusive_low else '['}{low}, {high}]")
    return float(value)


def _bool(raw: dict, key: str, where: str, default: bool) -> bool:
    value = raw.get(key, default)
    _require(isinstance(value, bool), f"{where}.{key} must be true or false")
    return value


def _resolve(base: Path, value: str) -> Path:
    path = Path(os.path.expandvars(value))
    return path if path.is_absolute() else (base / path)


def parse_config(data: object, path: Path) -> Config:
    """Validates a decoded JSON document. Never touches the file system except for path arithmetic."""
    _require(isinstance(data, dict), "config root must be a JSON object")
    assert isinstance(data, dict)
    unknown = set(data) - ROOT_KEYS
    _require(not unknown, f"unknown root keys: {sorted(unknown)}")
    _require(data.get("schemaVersion") == SCHEMA_VERSION, f"schemaVersion must be {SCHEMA_VERSION}")
    base = path.parent
    log_dir_raw = data.get("log_dir", "logs")
    _require(isinstance(log_dir_raw, str) and log_dir_raw.strip() != "", "log_dir must be a non-empty string")
    grace = _number(data, "kill_grace_seconds", "root", 15, 0, 300)
    stop_on_failure = _bool(data, "stop_on_failure", "root", False)
    raw_steps = data.get("steps")
    _require(isinstance(raw_steps, list) and 1 <= len(raw_steps) <= 20, "steps must be a list of 1..20 entries")
    steps: list[Step] = []
    seen: set[str] = set()
    for index, raw in enumerate(raw_steps):
        where = f"steps[{index}]"
        _require(isinstance(raw, dict), f"{where} must be an object")
        unknown = set(raw) - STEP_KEYS - {"$comment"}
        _require(not unknown, f"{where} has unknown keys: {sorted(unknown)}")
        step_id = raw.get("id")
        _require(isinstance(step_id, str) and ID_PATTERN.fullmatch(step_id) is not None, f"{where}.id must match {ID_PATTERN.pattern}")
        _require(step_id not in seen, f"{where}.id '{step_id}' is duplicated")
        seen.add(step_id)
        where = f"steps[{step_id}]"
        name = raw.get("name", step_id)
        _require(isinstance(name, str) and 0 < len(name) <= 80, f"{where}.name must be 1..80 characters")
        for key in ("working_dir", "executable"):
            value = raw.get(key)
            _require(isinstance(value, str) and value.strip() != "", f"{where}.{key} must be a non-empty string")
        working_dir = _resolve(base, raw["working_dir"])
        executable = _resolve(working_dir, raw["executable"])
        args = raw.get("args", [])
        _require(isinstance(args, list) and all(isinstance(a, str) for a in args), f"{where}.args must be a list of strings")
        for arg in args:
            try:
                fields = [f for _, f, _, _ in string.Formatter().parse(arg) if f is not None]
            except ValueError as error:
                raise ConfigError(f"{where}.args has an invalid template {arg!r}: {error}") from None
            bad = [f for f in fields if f not in ARG_PLACEHOLDERS]
            _require(not bad, f"{where}.args uses unknown placeholder(s) {bad}; allowed: {sorted(ARG_PLACEHOLDERS)}")
        timeout = _number(raw, "timeout_minutes", where, None, 0, MAX_TIMEOUT_MINUTES, exclusive_low=True)
        names = raw.get("game_process_names", [])
        _require(isinstance(names, list) and all(isinstance(n, str) and PROCESS_NAME_PATTERN.fullmatch(n) for n in names),
                 f"{where}.game_process_names must be a list of image names such as 'StarRail.exe'")
        stop_game = _bool(raw, "stop_game_after_run", where, False)
        _require(not stop_game or names, f"{where}.stop_game_after_run requires game_process_names")
        mode = raw.get("completion_mode", PROCESS_EXIT)
        _require(mode in COMPLETION_MODES, f"{where}.completion_mode must be one of {sorted(COMPLETION_MODES)}")
        pattern = raw.get("completion_pattern")
        log_path_raw = raw.get("completion_log_path")
        _require(pattern is None or isinstance(pattern, str), f"{where}.completion_pattern must be a string")
        _require(log_path_raw is None or isinstance(log_path_raw, str), f"{where}.completion_log_path must be a string")
        if mode == LOG_PATTERN:
            _require(isinstance(pattern, str) and pattern.strip() != "" and len(pattern) <= MAX_PATTERN_LENGTH,
                     f"{where}.completion_pattern must be a non-empty regex of at most {MAX_PATTERN_LENGTH} characters for log_pattern")
            try:
                re.compile(pattern)
            except re.error as error:
                raise ConfigError(f"{where}.completion_pattern is not a valid regex: {error}") from None
        else:
            pattern = None
        log_path = None
        if mode == LOG_PATTERN and log_path_raw:
            _require(len(log_path_raw) <= MAX_PATH_LENGTH, f"{where}.completion_log_path is too long")
            log_path = _resolve(working_dir, log_path_raw)
        meta = {}
        for key, allowed in (("tool_type", TOOL_TYPES), ("game_id", GAME_IDS)):
            value = raw.get(key, "")
            _require(value in allowed, f"{where}.{key} must be one of {sorted(allowed)}")
            meta[key] = value
        config_path = raw.get("config_path", "")
        _require(isinstance(config_path, str) and len(config_path) <= MAX_PATH_LENGTH, f"{where}.config_path must be a path string")
        account = raw.get("game_account_id", "")
        _require(isinstance(account, str) and ACCOUNT_ID_PATTERN.fullmatch(account) is not None,
                 f"{where}.game_account_id must match {ACCOUNT_ID_PATTERN.pattern}")
        steps.append(Step(
            id=step_id, name=name, enabled=_bool(raw, "enabled", where, True),
            working_dir=working_dir, executable=executable, args=tuple(args), timeout_minutes=timeout,
            game_process_names=tuple(names), stop_game_after_run=stop_game,
            cooldown_seconds=_number(raw, "cooldown_seconds", where, 0, 0, 3600),
            completion_mode=mode, completion_pattern=pattern, completion_log_path=log_path,
            tool_type=meta["tool_type"], game_id=meta["game_id"], config_path=config_path, game_account_id=account))
        if account:
            _require(meta["game_id"] in game_accounts.GAMES, f"{where}.game_account_id needs a supported game_id")
    return Config(path=path, log_dir=_resolve(base, log_dir_raw), kill_grace_seconds=grace,
                  stop_on_failure=stop_on_failure, steps=tuple(steps))


def load_config(path: Path) -> Config:
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as error:
        raise ConfigError(f"cannot read config {path}: {error.strerror or error}") from None
    try:
        data = json.loads(text)
    except json.JSONDecodeError as error:
        raise ConfigError(f"config is not valid JSON (line {error.lineno}, column {error.colno}): {error.msg}") from None
    return parse_config(data, path.resolve())


def select_steps(config: Config, only: str | None) -> list[tuple[Step, str | None]]:
    """Returns every step in configured order with a skip reason (None = will run)."""
    if only is not None and only not in {s.id for s in config.steps}:
        raise ConfigError(f"--only '{only}' does not match any step id: {[s.id for s in config.steps]}")
    plan: list[tuple[Step, str | None]] = []
    for step in config.steps:
        if only is not None and step.id != only:
            plan.append((step, f"not selected (--only {only})"))
        elif not step.enabled:
            plan.append((step, "disabled in config"))
        else:
            plan.append((step, None))
    return plan


# ----------------------------------------------------------------------------- process control

SCRIPT_SUFFIXES = (".exe", ".bat", ".cmd", ".ps1", ".py")


def build_command(executable: Path, args: Iterable[str]) -> list[str]:
    """Launcher for each supported file type; never uses shell=True. Raises ValueError for anything else."""
    text = str(executable)
    suffix = executable.suffix.lower()
    if not text.strip() or suffix not in SCRIPT_SUFFIXES:
        raise ValueError(f"unsupported executable type {executable.suffix or '(none)'!r}; use one of {list(SCRIPT_SUFFIXES)}")
    args = list(args)
    if suffix == ".exe":
        return [text, *args]
    if suffix in (".bat", ".cmd"):
        return ["cmd.exe", "/c", text, *args]
    if suffix == ".ps1":
        return ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", text, *args]
    return [sys.executable, text, *args]


def display_command(executable: Path, args: list[str]) -> list[str]:
    try:
        return build_command(executable, args)
    except ValueError:
        return [str(executable), *args]


@dataclass
class LaunchOutcome:
    exit_code: int | None
    timed_out: bool
    error: str | None = None
    matched: bool = False
    cancelled: str | None = None   # "skip" or "stop" when the user ended the step
    game_stop: str | None = None   # set when run() already closed the games (before closing the Job Object)


@dataclass(frozen=True)
class CompletionWatch:
    """log_pattern completion: first regex match on stdout/stderr or on lines appended to log_path after start."""
    pattern: re.Pattern
    log_path: Path | None = None


class ProcessControl(Protocol):
    def run(self, command: list[str], cwd: Path, stdout_path: Path, stderr_path: Path, timeout: float, grace: float) -> LaunchOutcome: ...
    def stop_games(self, names: Iterable[str], grace: float) -> str: ...


def current_session_id() -> int | None:
    """Windows session of this process, used to restrict process control to this logon session only."""
    if os.name != "nt":
        return None
    session = ctypes.c_uint32()
    ok = ctypes.windll.kernel32.ProcessIdToSessionId(ctypes.windll.kernel32.GetCurrentProcessId(), ctypes.byref(session))
    return session.value if ok else None


class JobObject:
    """Anonymous Windows Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: closing it ends every member process."""
    KILL_ON_JOB_CLOSE = 0x2000
    EXTENDED_LIMIT_INFORMATION = 9
    BASIC_PROCESS_ID_LIST = 3

    class _Basic(ctypes.Structure):
        _fields_ = [("PerProcessUserTimeLimit", ctypes.c_int64), ("PerJobUserTimeLimit", ctypes.c_int64),
                    ("LimitFlags", wintypes.DWORD), ("MinimumWorkingSetSize", ctypes.c_size_t),
                    ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", wintypes.DWORD),
                    ("Affinity", ctypes.c_size_t), ("PriorityClass", wintypes.DWORD), ("SchedulingClass", wintypes.DWORD)]

    class _Io(ctypes.Structure):
        _fields_ = [(name, ctypes.c_uint64) for name in ("ReadOperationCount", "WriteOperationCount", "OtherOperationCount",
                                                          "ReadTransferCount", "WriteTransferCount", "OtherTransferCount")]

    class _Extended(ctypes.Structure):
        pass

    _Extended._fields_ = [("BasicLimitInformation", _Basic), ("IoInfo", _Io), ("ProcessMemoryLimit", ctypes.c_size_t),
                          ("JobMemoryLimit", ctypes.c_size_t), ("PeakProcessMemoryUsed", ctypes.c_size_t),
                          ("PeakJobMemoryUsed", ctypes.c_size_t)]

    def __init__(self) -> None:
        self.handle = None
        if os.name != "nt":
            return
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateJobObjectW.restype = wintypes.HANDLE
        k32.CreateJobObjectW.argtypes = [ctypes.c_void_p, wintypes.LPCWSTR]
        k32.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
        k32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
        k32.TerminateJobObject.argtypes = [wintypes.HANDLE, wintypes.UINT]
        k32.CloseHandle.argtypes = [wintypes.HANDLE]
        k32.QueryInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p]
        self.k32 = k32
        handle = k32.CreateJobObjectW(None, None)
        if not handle:
            return
        info = self._Extended()
        info.BasicLimitInformation.LimitFlags = self.KILL_ON_JOB_CLOSE
        if not k32.SetInformationJobObject(handle, self.EXTENDED_LIMIT_INFORMATION, ctypes.byref(info), ctypes.sizeof(info)):
            k32.CloseHandle(handle)
            return
        self.handle = handle

    def assign(self, process: subprocess.Popen) -> bool:
        if self.handle is None:
            return False
        process_handle = getattr(process, "_handle", None)
        return bool(process_handle) and bool(self.k32.AssignProcessToJobObject(self.handle, int(process_handle)))

    def pids(self) -> list[int]:
        """Member process ids (JobObjectBasicProcessIdList)."""
        if self.handle is None:
            return []
        capacity = 256
        class _List(ctypes.Structure):
            _fields_ = [("Assigned", wintypes.DWORD), ("InList", wintypes.DWORD), ("Ids", ctypes.c_size_t * capacity)]
        data = _List()
        if not self.k32.QueryInformationJobObject(self.handle, self.BASIC_PROCESS_ID_LIST, ctypes.byref(data), ctypes.sizeof(data), None):
            return []
        return [int(data.Ids[i]) for i in range(min(data.InList, capacity))]

    def terminate(self) -> None:
        if self.handle is not None:
            self.k32.TerminateJobObject(self.handle, 1)

    def close(self) -> None:
        if self.handle is not None:
            self.k32.CloseHandle(self.handle)   # KILL_ON_JOB_CLOSE: nothing in the job survives
            self.handle = None

    def release(self) -> bool:
        """Clears KILL_ON_JOB_CLOSE, then closes the handle: current members keep running. False if the flag could not be cleared."""
        if self.handle is None:
            return True
        info = self._Extended()   # LimitFlags = 0
        cleared = bool(self.k32.SetInformationJobObject(self.handle, self.EXTENDED_LIMIT_INFORMATION, ctypes.byref(info), ctypes.sizeof(info)))
        self.close()
        return cleared


def _fallback_encoding() -> str:
    """Windows ANSI code page (cp936 on Chinese Windows); gb18030 when Python reports UTF-8 / ASCII (UTF-8 mode)."""
    try:
        preferred = locale.getpreferredencoding(False) or ""
        name = codecs.lookup(preferred).name if preferred else ""
    except LookupError:
        name = ""
    if not name or name in ("utf-8", "ascii"):
        return "gb18030" if os.name == "nt" else "utf-8"
    return name


FALLBACK_ENCODING = _fallback_encoding()


def _decode_bytes(raw: bytes) -> str:
    """Strict UTF-8 first (valid UTF-8 is never misread); otherwise the ANSI code page / GB18030, never raising."""
    try:
        return raw.decode("utf-8")
    except UnicodeDecodeError:
        pass
    try:
        return raw.decode(FALLBACK_ENCODING, errors="replace")
    except LookupError:
        return raw.decode("utf-8", errors="replace")


def child_environment(overrides: dict[str, str] | None = None) -> dict[str, str]:
    """Environment for a step: inherited, plus overrides, plus UTF-8 output for Python-based tools unless already set."""
    env = dict(os.environ)
    if overrides:
        env.update(overrides)
    env.setdefault("PYTHONIOENCODING", "utf-8")
    env.setdefault("PYTHONUTF8", "1")
    return env


class _OutputPump(threading.Thread):
    """Copies one pipe to its log file (raw bytes, unchanged), decodes lines (_decode_bytes) and feeds the line callback."""

    def __init__(self, source, target, stream: str, on_line: Callable[[str, str], None]) -> None:
        super().__init__(daemon=True, name=f"pump-{stream}")
        self.source, self.target, self.stream, self.on_line = source, target, stream, on_line

    def run(self) -> None:
        try:
            for raw in iter(self.source.readline, b""):
                self.target.write(raw)
                self.target.flush()
                self.on_line(self.stream, _decode_bytes(raw).rstrip("\r\n")[:MAX_LOG_LINE])
        except (OSError, ValueError):
            pass
        finally:
            try:
                self.source.close()
            except OSError:
                pass


class _LogTail:
    """Reads lines appended to a log file after the step started; restarts at 0 if the file shrinks (rotation)."""

    def __init__(self, path: Path) -> None:
        self.path = path
        try:
            self.offset = path.stat().st_size
        except OSError:
            self.offset = 0
        self.partial = b""

    def poll(self) -> list[str]:
        try:
            size = self.path.stat().st_size
        except OSError:
            return []
        if size < self.offset:
            self.offset, self.partial = 0, b""
        if size == self.offset:
            return []
        try:
            with open(self.path, "rb") as handle:
                handle.seek(self.offset)
                chunk = handle.read(min(size - self.offset, 4 * 1024 * 1024))
        except OSError:
            return []
        self.offset += len(chunk)
        data = self.partial + chunk
        lines = data.split(b"\n")
        self.partial = lines.pop()[-65536:]
        return [_decode_bytes(line).rstrip("\r")[:MAX_LOG_LINE] for line in lines]


class WindowsProcessControl:
    """Uses only documented, unprivileged OS facilities (Job Objects, taskkill / tasklist) scoped to the current session."""

    def __init__(self, sleep: Callable[[float], None] = time.sleep) -> None:
        self.sleep = sleep
        self.session = current_session_id()

    def _filters(self) -> list[str]:
        return ["/FI", f"SESSION eq {self.session}"] if self.session is not None else []

    def _terminate_tree(self, process: subprocess.Popen, grace: float, job: JobObject | None = None) -> None:
        """Graceful close of the whole tree first (WM_CLOSE via taskkill /T), then the Job Object (or taskkill /F)."""
        if os.name == "nt":
            targets = {process.pid} | set(job.pids() if job else [])
            for pid in targets:
                subprocess.run(["taskkill", "/PID", str(pid), "/T"], capture_output=True, check=False)
            deadline = time.monotonic() + grace
            while time.monotonic() < deadline:
                alive = process.poll() is None or (job is not None and job.pids())
                if not alive:
                    break
                time.sleep(0.2)
            if job is not None and job.handle is not None:
                job.terminate()
            elif process.poll() is None:
                subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], capture_output=True, check=False)
        else:
            process.terminate()
            try:
                process.wait(timeout=grace)
            except subprocess.TimeoutExpired:
                process.kill()
        try:
            process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            pass

    # Orchestrator passes game_names / stop_games_after only to controls that declare this (test fakes keep the old signature).
    supports_game_aware_exit = True

    def _image_names(self, pids: Iterable[int]) -> dict[int, str]:
        """pid -> lowercase image name for this session's processes (tasklist; only called when the job has unseen members)."""
        wanted = set(pids)
        if os.name != "nt" or not wanted:
            return {}
        result = subprocess.run(["tasklist", "/FO", "CSV", "/NH", *self._filters()], capture_output=True, check=False)
        names: dict[int, str] = {}
        for row in csv.reader(_decode_bytes(result.stdout or b"").splitlines()):
            if len(row) >= 2 and row[1].strip().isdigit() and int(row[1]) in wanted:
                names[int(row[1])] = row[0].strip().lower()
        return names

    def _non_game_job_pids(self, job: JobObject, game_names: frozenset[str], cache: dict[int, str]) -> list[int]:
        """Job members that are not games. Image names are looked up once per new pid, never while nothing is left."""
        pids = job.pids()
        if not pids or not game_names:
            return pids
        unseen = [pid for pid in pids if pid not in cache]
        if unseen:
            found = self._image_names(unseen)
            for pid in unseen:
                cache[pid] = found.get(pid, "")   # "" (not found / lookup failed): treated as a tool process, conservative
        return [pid for pid in pids if cache.get(pid, "") not in game_names]

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace, *, watch: CompletionWatch | None = None,
            cancel: Callable[[], str | None] | None = None, on_line: Callable[[str, str], None] | None = None,
            game_names: Iterable[str] = (), stop_games_after: bool = False, env: dict[str, str] | None = None) -> LaunchOutcome:
        """Runs one step. The step is over when the root process has exited AND no non-game process is left in its
        job (launchers that hand over to the real tool keep the step running). On that normal end: with
        stop_games_after the games are closed gracefully (stop_games) before the job is closed; without it the
        remaining game processes are released from the job and keep running."""
        flags = subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0
        matched = threading.Event()
        game_names = tuple(game_names)
        games = frozenset(name.lower() for name in game_names)
        names_cache: dict[int, str] = {}

        def line(stream: str, text: str) -> None:
            if on_line is not None:
                on_line(stream, text)
            if watch is not None and not matched.is_set() and watch.pattern.search(text):
                matched.set()

        with open(stdout_path, "ab") as out, open(stderr_path, "ab") as err:
            tail = _LogTail(watch.log_path) if watch is not None and watch.log_path is not None else None
            try:
                process = subprocess.Popen(command, cwd=cwd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                           stderr=subprocess.PIPE, creationflags=flags, env=child_environment(env))
            except OSError as error:
                return LaunchOutcome(None, False, f"launch failed: {error.strerror or error}")
            job = JobObject()
            if not job.assign(process):
                job.close()
                job = None   # fallback: taskkill /T [/F] by pid
            pumps = [_OutputPump(process.stdout, out, "stdout", line), _OutputPump(process.stderr, err, "stderr", line)]
            for pump in pumps:
                pump.start()
            outcome: LaunchOutcome | None = None
            deadline = time.monotonic() + timeout
            next_tail = 0.0
            try:
                while outcome is None:
                    code = process.poll()
                    reason = cancel() if cancel is not None else None
                    if tail is not None and time.monotonic() >= next_tail:
                        next_tail = time.monotonic() + LOG_POLL_SECONDS
                        for text in tail.poll():
                            line("file", text)
                    if matched.is_set():
                        self._terminate_tree(process, grace, job)
                        outcome = LaunchOutcome(process.returncode, False, matched=True)
                    elif reason:
                        self._terminate_tree(process, grace, job)
                        outcome = LaunchOutcome(process.returncode, False, cancelled=reason)
                    elif code is not None:
                        # The root exited. A launcher may have handed over to the real tool: keep going while any
                        # non-game process is still in the job. Games alone never hold the step open.
                        busy = job is not None and bool(self._non_game_job_pids(job, games, names_cache))
                        if not busy:
                            outcome = LaunchOutcome(code, False)
                            if stop_games_after:
                                try:   # graceful (WM_CLOSE, then /F after grace) before KILL_ON_JOB_CLOSE ends them hard
                                    outcome.game_stop = self.stop_games(game_names, grace)
                                except OSError as error:
                                    outcome.game_stop = f"stop failed: {error}"
                            elif job is not None and job.pids():
                                job.release()   # only games remain and the user keeps them open
                                job = None
                        elif time.monotonic() >= deadline:
                            self._terminate_tree(process, grace, job)
                            outcome = LaunchOutcome(code, True)
                        else:
                            time.sleep(0.2)
                    elif time.monotonic() >= deadline:
                        self._terminate_tree(process, grace, job)
                        outcome = LaunchOutcome(process.returncode, True)
                    else:
                        time.sleep(0.1)
            finally:
                for pump in pumps:
                    pump.join(timeout=5)
                if job is not None:
                    job.close()
            if watch is not None and not outcome.matched and outcome.cancelled is None and not outcome.timed_out and matched.is_set():
                outcome.matched = True   # matched on the final lines flushed at exit
            return outcome

    def is_running(self, name: str) -> bool:
        """Is a process with this image name running in this logon session (tasklist)?"""
        return self._running(name)

    def _running(self, name: str) -> bool:
        if os.name != "nt":
            return False
        result = subprocess.run(["tasklist", "/NH", "/FO", "CSV", "/FI", f"IMAGENAME eq {name}", *self._filters()],
                                capture_output=True, text=True, check=False)
        return f'"{name.lower()}"' in result.stdout.lower()

    def stop_games(self, names, grace) -> str:
        names = [n for n in names if self._running(n)]
        if not names:
            return "no game process running"
        for name in names:  # WM_CLOSE first: lets the game save and exit normally.
            subprocess.run(["taskkill", "/IM", name, *self._filters()], capture_output=True, check=False)
        deadline = time.monotonic() + grace
        while time.monotonic() < deadline and any(self._running(n) for n in names):
            self.sleep(1)
        forced = [n for n in names if self._running(n)]
        for name in forced:
            subprocess.run(["taskkill", "/IM", name, "/F", *self._filters()], capture_output=True, check=False)
        return f"closed {names}" + (f"; force-terminated {forced}" if forced else "")


# ----------------------------------------------------------------------------- orchestration

class RunLock:
    """Single-instance guard so two schedulers can never run games concurrently."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self.handle = None

    def __enter__(self) -> "RunLock":
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.handle = open(self.path, "a+b")
        try:
            if os.name == "nt":
                import msvcrt
                self.handle.seek(0)
                msvcrt.locking(self.handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(self.handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            self.handle.close()
            self.handle = None
            raise
        return self

    def __exit__(self, *_exc) -> None:
        if self.handle is not None:
            try:
                if os.name == "nt":
                    import msvcrt
                    self.handle.seek(0)
                    msvcrt.locking(self.handle.fileno(), msvcrt.LK_UNLCK, 1)
            finally:
                self.handle.close()


class QueueControl:
    """User intervention for a running queue (--serve): skip the current step, or stop the whole queue."""

    def __init__(self) -> None:
        self.skip = threading.Event()
        self.stop = threading.Event()

    def reason(self) -> str | None:
        return "stop" if self.stop.is_set() else "skip" if self.skip.is_set() else None


class Orchestrator:
    def __init__(self, config: Config, control: ProcessControl | None = None, *,
                 sleep: Callable[[float], None] = time.sleep, clock: Callable[[], float] = time.monotonic,
                 now: Callable[[], datetime] = datetime.now, out: Callable[[str], None] = print,
                 queue: QueueControl | None = None, on_event: Callable[[dict], None] | None = None,
                 accounts: "game_accounts.AccountStore | None" = None) -> None:
        self.config = config
        self._accounts = accounts
        self.control = control or WindowsProcessControl()
        self.sleep, self.clock, self.now, self.out = sleep, clock, now, out
        self.queue, self.on_event = queue, on_event

    def _emit(self, event: dict) -> None:
        if self.on_event is not None:
            self.on_event(event)

    @property
    def accounts(self) -> "game_accounts.AccountStore":
        if self._accounts is None:
            running = getattr(self.control, "is_running", None)
            self._accounts = game_accounts.AccountStore(is_running=running)
        return self._accounts

    def _switch_account(self, step: Step) -> str | None:
        """Pre-step account switch. Returns a failure detail, or None when the step may launch."""
        try:
            spec = game_accounts.AccountStore.spec(step.game_id)
            label = self.accounts.label(step.game_account_id)
            running = getattr(self.control, "is_running", None)
            if running is not None and running(spec.process):
                if not step.stop_game_after_run:
                    return f"{spec.process} is running and stop_game_after_run=false: close the game before switching accounts"
                stopped = self.control.stop_games([spec.process], self.config.kill_grace_seconds)
                self._emit({"type": "step_log", "stepId": step.id, "stream": "runner", "line": f"game stop before account switch: {stopped}"})
                if running(spec.process):
                    return f"{spec.process} is still running: account not switched"
            self.accounts.switch(step.game_account_id, game_id=step.game_id)
        except game_accounts.AccountError as error:
            return f"account switch failed: {error}"
        message = f"Switched {step.game_id} account to '{label}'"
        self.out(f"      {message}")
        self._emit({"type": "step_log", "stepId": step.id, "stream": "runner", "line": message})
        return None

    def _refresh_account_after_pass(self, step: Step) -> None:
        """Rolling write-back after a PASS (game already closed): the game may have rotated its login token, so the
        saved snapshot is replaced in place. Only the label is logged; a failure here never fails the step."""
        try:
            updated, label = self.accounts.refresh_if_changed(step.game_account_id, game_id=step.game_id)
        except (game_accounts.AccountError, OSError) as error:
            message = f"saved account snapshot not refreshed ({getattr(error, 'code', type(error).__name__)})"
        else:
            if not updated:
                return
            message = f"Refreshed saved account snapshot '{label}'"
        self.out(f"      {message}")
        self._emit({"type": "step_log", "stepId": step.id, "stream": "runner", "line": message})

    def run(self, *, only: str | None = None, dry_run: bool = False) -> tuple[list[StepResult], Path | None]:
        plan = select_steps(self.config, only)
        started = self.now()
        date = started.strftime("%Y-%m-%d")
        day_dir = self.config.log_dir / date
        results: list[StepResult] = []
        if dry_run:
            self.out(f"[dry-run] config: {self.config.path}")
            self.out(f"[dry-run] logs would be written to: {day_dir}")
        else:
            day_dir.mkdir(parents=True, exist_ok=True)
        runnable = [s for s, reason in plan if reason is None]
        stop_remaining: str | None = None
        for order, (step, reason) in enumerate(plan, 1):
            if reason is None and stop_remaining:
                reason = stop_remaining
            if reason is None and self.queue is not None and self.queue.stop.is_set():
                reason = "queue stopped by user"
            command = display_command(step.executable, step.render_args(date=date, log_dir=day_dir))
            if reason is not None:
                results.append(StepResult(step.id, step.name, SKIPPED, detail=reason, command=command))
                self.out(f"[{order}] {step.id}: SKIPPED ({reason})")
                self._emit({"type": "step_finished", "stepId": step.id, "status": SKIPPED, "detail": reason,
                            "exitCode": None, "durationSeconds": 0.0, "gameStop": None})
                continue
            if dry_run:
                issues = self._dry_run_issues(step)
                detail = "dry-run: would run" + (f"; WARNING {'; '.join(issues)}" if issues else "")
                results.append(StepResult(step.id, step.name, SKIPPED, detail=detail, command=command))
                self.out(f"[{order}] {step.id}: would run {subprocess.list2cmdline(command)}")
                self.out(f"      cwd={step.working_dir} timeout={step.timeout_minutes:g} min "
                         f"stop_game_after_run={step.stop_game_after_run} {list(step.game_process_names)} cooldown={step.cooldown_seconds:g}s")
                for issue in issues:
                    self.out(f"      WARNING: {issue}")
                continue
            if self.queue is not None:
                self.queue.skip.clear()   # before step_started: a skip sent right after it must apply to this step
            self._emit({"type": "step_started", "stepId": step.id, "name": step.name, "index": order, "total": len(plan)})
            result = self._execute(step, command, day_dir, order)
            results.append(result)
            self._emit({"type": "step_finished", "stepId": result.id, "status": result.status, "detail": result.detail,
                        "exitCode": result.exit_code, "durationSeconds": result.duration_seconds, "gameStop": result.game_stop})
            if result.status not in (PASS, SKIPPED) and self.config.stop_on_failure and result.status != CANCELLED:
                stop_remaining = f"previous step '{step.id}' {result.status} and stop_on_failure=true"
            stopped = self.queue is not None and self.queue.stop.is_set()
            if step.cooldown_seconds > 0 and step is not runnable[-1] and not stop_remaining and not stopped:
                self.out(f"      cooldown {step.cooldown_seconds:g}s")
                if self.queue is not None:
                    self.queue.stop.wait(step.cooldown_seconds)   # Stop interrupts the cooldown
                else:
                    self.sleep(step.cooldown_seconds)
        summary_path = None if dry_run else self._write_summary(results, started, day_dir, only)
        self.out(format_summary(results, dry_run=dry_run))
        if summary_path is not None:
            self.out(f"summary: {summary_path}")
        return results, summary_path

    @staticmethod
    def _dry_run_issues(step: Step) -> list[str]:
        issues = []
        if not step.working_dir.is_dir():
            issues.append(f"working_dir not found: {step.working_dir}")
        if not step.executable.is_file():
            issues.append(f"executable not found: {step.executable}")
        return issues

    def _execute(self, step: Step, command: list[str], day_dir: Path, order: int) -> StepResult:
        stamp = self.now().strftime("%H%M%S")
        stdout_path = day_dir / f"{stamp}-{step.id}.stdout.log"
        stderr_path = day_dir / f"{stamp}-{step.id}.stderr.log"
        result = StepResult(step.id, step.name, FAILED, command=command, stdout_log=str(stdout_path), stderr_log=str(stderr_path))
        self.out(f"[{order}] {step.id}: starting {step.name} (timeout {step.timeout_minutes:g} min)")
        begin = self.clock()
        outcome_game_stop: str | None = None
        try:
            command = build_command(step.executable, step.render_args(date=self.now().strftime("%Y-%m-%d"), log_dir=day_dir))
            unsupported = None
        except ValueError as error:
            unsupported = str(error)
        if unsupported is not None:
            result.detail = unsupported
            stdout_path.touch()
            stderr_path.write_text(result.detail + "\n", encoding="utf-8")
        elif not step.executable.is_file():
            result.detail = f"executable not found: {step.executable}"
            stdout_path.touch()
            stderr_path.write_text(result.detail + "\n", encoding="utf-8")
        elif not step.working_dir.is_dir():
            result.detail = f"working_dir not found: {step.working_dir}"
            stdout_path.touch()
            stderr_path.write_text(result.detail + "\n", encoding="utf-8")
        elif step.game_account_id and (problem := self._switch_account(step)) is not None:
            result.detail = problem
            stdout_path.touch()
            stderr_path.write_text(result.detail + "\n", encoding="utf-8")
        else:
            extra: dict = {}
            if step.completion_mode == LOG_PATTERN and step.completion_pattern:
                extra["watch"] = CompletionWatch(re.compile(step.completion_pattern), step.completion_log_path)
            if self.queue is not None:
                extra["cancel"] = self.queue.reason
            if self.on_event is not None:
                extra["on_line"] = lambda stream, text: self._emit({"type": "step_log", "stepId": step.id, "stream": stream, "line": text})
            if getattr(self.control, "supports_game_aware_exit", False):
                extra["game_names"] = step.game_process_names
                extra["stop_games_after"] = step.stop_game_after_run
            result.command = command
            outcome = self.control.run(command, step.working_dir, stdout_path, stderr_path, step.timeout_seconds,
                                       self.config.kill_grace_seconds, **extra)
            result.exit_code = outcome.exit_code
            outcome_game_stop = getattr(outcome, "game_stop", None)
            if outcome.error:
                result.detail = outcome.error
            elif outcome.cancelled == "stop":
                result.status = CANCELLED
                result.detail = "stopped by user; process tree terminated"
            elif outcome.cancelled == "skip":
                result.status = SKIPPED
                result.detail = "skipped by user; process tree terminated"
            elif outcome.matched:
                result.status = PASS
                result.detail = "matched completion pattern"
            elif step.completion_mode == LOG_PATTERN and not outcome.timed_out:
                result.detail = f"exited without matching completion pattern (exit code {outcome.exit_code})"
            elif outcome.timed_out:
                result.status = TIMED_OUT
                result.detail = f"exceeded {step.timeout_minutes:g} min; process tree terminated"
            elif outcome.exit_code == 0:
                result.status = PASS
            else:
                result.detail = f"exit code {outcome.exit_code}"
        if outcome_game_stop is not None:
            result.game_stop = outcome_game_stop   # already closed by run(), before its Job Object was closed
        elif step.stop_game_after_run:
            try:
                result.game_stop = self.control.stop_games(step.game_process_names, self.config.kill_grace_seconds)
            except OSError as error:
                result.game_stop = f"stop failed: {error}"
        if step.game_account_id and result.status == PASS:
            self._refresh_account_after_pass(step)   # after the game stop; refresh_if_changed skips while the game still runs
        result.duration_seconds = round(self.clock() - begin, 3)
        self.out(f"[{order}] {step.id}: {result.status} in {format_duration(result.duration_seconds)}"
                 + (f" - {result.detail}" if result.detail else "") + (f" [{result.game_stop}]" if result.game_stop else ""))
        return result

    def _write_summary(self, results: list[StepResult], started: datetime, day_dir: Path, only: str | None) -> Path:
        path = day_dir / f"summary-{started.strftime('%H%M%S')}.json"
        document = {
            "schemaVersion": SCHEMA_VERSION,
            "started": started.isoformat(timespec="seconds"),
            "finished": self.now().isoformat(timespec="seconds"),
            "config": str(self.config.path),
            "only": only,
            "overall": overall_status(results),
            "counts": status_counts(results),
            "steps": [r.to_json() for r in results],
        }
        temp = path.with_suffix(".json.tmp")
        temp.write_text(json.dumps(document, indent=2, ensure_ascii=False), encoding="utf-8")
        os.replace(temp, path)
        return path


def overall_status(results: list[StepResult]) -> str:
    if any(r.status == CANCELLED for r in results):
        return CANCELLED
    executed = [r for r in results if r.status != SKIPPED]
    if not executed:
        return SKIPPED
    return PASS if all(r.status == PASS for r in executed) else FAILED


def status_counts(results: list[StepResult]) -> dict[str, int]:
    counts = {s: sum(r.status == s for r in results) for s in (PASS, FAILED, TIMED_OUT, SKIPPED)}
    if any(r.status == CANCELLED for r in results):
        counts[CANCELLED] = sum(r.status == CANCELLED for r in results)
    return counts


def format_duration(seconds: float) -> str:
    seconds = int(round(seconds))
    hours, rest = divmod(seconds, 3600)
    minutes, secs = divmod(rest, 60)
    return f"{hours:d}:{minutes:02d}:{secs:02d}"


def format_summary(results: list[StepResult], *, dry_run: bool = False) -> str:
    title = "Daily orchestrator plan (dry-run, nothing executed)" if dry_run else "Daily orchestrator summary"
    lines = [title, f"{'#':>2}  {'step':<10} {'status':<10} {'duration':>9}  detail"]
    for index, r in enumerate(results, 1):
        lines.append(f"{index:>2}  {r.id:<10} {r.status:<10} {format_duration(r.duration_seconds):>9}  {r.detail}")
    if not dry_run:
        lines.append(f"overall: {overall_status(results)}")
    return "\n".join(lines)


# ----------------------------------------------------------------------------- --serve (MiniDesk companion runner)

PROTOCOL_VERSION = 1
DEFAULT_SERVE_PORT = 28766
AUTH_TIMEOUT = 5.0
MAX_MESSAGE_BYTES = 1024 * 1024   # one JSON line (start_queue carries the whole task list)
CAPABILITIES = ("queue", "job_object", "log_pattern", "accounts", "accounts_refresh")
ACCOUNT_COMMANDS = frozenset({"accounts_list", "accounts_capture", "accounts_switch", "accounts_refresh", "accounts_rename", "accounts_delete"})
MUTATING_COMMANDS = frozenset({"accounts_capture", "accounts_switch", "accounts_refresh", "accounts_rename", "accounts_delete"})
MIN_TOKEN, MAX_TOKEN = 16, 256
RUN_ID_PATTERN = re.compile(r"^[A-Za-z0-9_-]{1,64}$")
TOKEN_HASH_PATTERN = re.compile(r"^[0-9a-f]{64}$")
LOOPBACK_HOSTS = {"127.0.0.1": "127.0.0.1", "localhost": "127.0.0.1", "::1": "::1"}
MAX_LOG_LINES_PER_SECOND = 200


def valid_token(token: str) -> bool:
    return MIN_TOKEN <= len(token) <= MAX_TOKEN and all(32 <= ord(c) <= 126 for c in token)


def token_hash(token: str) -> str:
    """Lowercase hex SHA-256 of the UTF-8 token; identical to MiniDesk.Core TaskRunnerProtocol.TokenHash."""
    return hashlib.sha256(token.encode("utf-8")).hexdigest()


def is_admin() -> bool:
    if os.name != "nt":
        return False
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except (AttributeError, OSError):
        return False


def loopback_host(host: str) -> str:
    """The runner is loopback-only: anything but 127.0.0.1 / ::1 / localhost is refused."""
    resolved = LOOPBACK_HOSTS.get(host.strip().lower())
    if resolved is None:
        raise ConfigError(f"--host must be a loopback address (127.0.0.1, ::1 or localhost), not {host!r}")
    return resolved


def parse_queue(document: object, log_dir: Path) -> Config:
    """Validates a start_queue config exactly like parse_config. log_dir always comes from the server, and
    working directories must be absolute (relative ones would silently resolve next to this script)."""
    _require(isinstance(document, dict), "config must be a JSON object")
    assert isinstance(document, dict)
    _require("log_dir" not in document, "config.log_dir is decided by the runner")
    steps = document.get("steps")
    if isinstance(steps, list):
        for index, raw in enumerate(steps):
            if isinstance(raw, dict) and isinstance(raw.get("working_dir"), str) and raw["working_dir"].strip():
                _require(Path(os.path.expandvars(raw["working_dir"])).is_absolute(), f"steps[{index}].working_dir must be an absolute path")
    data = dict(document)
    data["log_dir"] = str(log_dir)
    return parse_config(data, log_dir / "queue.json")


class _LineReader:
    def __init__(self, conn: socket.socket) -> None:
        self.conn, self.buffer = conn, b""

    def read(self) -> dict | None:
        """Next JSON object, or None on EOF. Raises ValueError for oversize or malformed lines."""
        while b"\n" not in self.buffer:
            chunk = self.conn.recv(65536)
            if not chunk:
                return None
            self.buffer += chunk
            if len(self.buffer) > MAX_MESSAGE_BYTES and b"\n" not in self.buffer:
                raise ValueError("message too large")
        line, self.buffer = self.buffer.split(b"\n", 1)
        if len(line) > MAX_MESSAGE_BYTES:
            raise ValueError("message too large")
        message = json.loads(line.decode("utf-8"))
        if not isinstance(message, dict) or not isinstance(message.get("type"), str):
            raise ValueError("message must be an object with a type")
        return message


class RunnerServer:
    """Loopback JSON-Lines (v1) control server. One authenticated controller at a time: a newer authenticated
    client replaces the previous one. A run keeps going if the controller disconnects; ping reports it, and any
    authenticated client may skip or stop it. Only one queue runs at a time."""

    def __init__(self, host: str, port: int, digest_hex: str, log_dir: Path, *,
                 control_factory: Callable[[], ProcessControl] = WindowsProcessControl, out: Callable[[str], None] = print,
                 accounts: "game_accounts.AccountStore | None" = None, is_running: Callable[[str], bool] | None = None) -> None:
        self.host, self.port, self.digest, self.log_dir = loopback_host(host), port, digest_hex, log_dir
        self.control_factory, self.out = control_factory, out
        if is_running is None:
            control = control_factory()
            is_running = getattr(control, "is_running", None) or (lambda _name: False)
        self.is_running = is_running
        self.accounts = accounts or game_accounts.AccountStore(is_running=is_running)
        self.listener: socket.socket | None = None
        self.client: socket.socket | None = None
        self.send_lock = threading.Lock()
        self.state_lock = threading.Lock()
        self.queue: QueueControl | None = None
        self.run_id: str | None = None
        self.worker: threading.Thread | None = None
        self.closed = threading.Event()
        self.log_window, self.log_count, self.log_suppressed = 0.0, 0, 0
        self.emit_lock = threading.Lock()   # stdout/stderr pumps and the queue worker emit concurrently

    @property
    def running(self) -> bool:
        return self.worker is not None and self.worker.is_alive()

    def start(self) -> int:
        family = socket.AF_INET6 if ":" in self.host else socket.AF_INET
        listener = socket.socket(family, socket.SOCK_STREAM)
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        listener.bind((self.host, self.port))
        listener.listen(4)
        self.listener = listener
        self.port = listener.getsockname()[1]
        threading.Thread(target=self._accept, daemon=True, name="runner-accept").start()
        return self.port

    def close(self, wait: float = 0.0) -> None:
        self.closed.set()
        if self.queue is not None:
            self.queue.stop.set()
        for sock in (self.listener, self.client):
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
        if wait and self.worker is not None:
            self.worker.join(timeout=wait)

    def _accept(self) -> None:
        while not self.closed.is_set():
            try:
                conn, _ = self.listener.accept()
            except OSError:
                return
            threading.Thread(target=self._serve, args=(conn,), daemon=True, name="runner-client").start()

    def _send(self, conn: socket.socket, message: dict) -> bool:
        data = (json.dumps(message, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
        with self.send_lock:
            try:
                conn.sendall(data)
                return True
            except OSError:
                return False

    def emit(self, event: dict) -> None:
        """Run events to the current controller; dropped (never queued) when nobody is connected."""
        event = {**event, "runId": self.run_id}
        with self.emit_lock:
            if event["type"] == "step_log":
                now = time.monotonic()
                if now - self.log_window >= 1.0:
                    if self.log_suppressed:
                        self._deliver({"type": "step_log", "runId": self.run_id, "stepId": event["stepId"], "stream": "runner",
                                       "line": f"[{self.log_suppressed} log lines suppressed]"})
                    self.log_window, self.log_count, self.log_suppressed = now, 0, 0
                self.log_count += 1
                if self.log_count > MAX_LOG_LINES_PER_SECOND:
                    self.log_suppressed += 1
                    return
            elif event["type"] in ("step_finished", "run_finished") and self.log_suppressed:
                self._deliver({"type": "step_log", "runId": self.run_id, "stepId": event.get("stepId"), "stream": "runner",
                               "line": f"[{self.log_suppressed} log lines suppressed]"})
                self.log_suppressed = 0
            self._deliver(event)

    def _deliver(self, event: dict) -> None:
        client = self.client
        if client is not None and not self._send(client, event):
            self._drop(client)

    def _drop(self, conn: socket.socket) -> None:
        with self.state_lock:
            if self.client is conn:
                self.client = None
        try:
            conn.shutdown(socket.SHUT_WR)   # graceful FIN so already-sent replies are not lost to a reset
        except OSError:
            pass
        try:
            conn.close()
        except OSError:
            pass

    def _serve(self, conn: socket.socket) -> None:
        reader = _LineReader(conn)
        try:
            conn.settimeout(AUTH_TIMEOUT)
            try:
                hello = reader.read()
            except (socket.timeout, ValueError, UnicodeDecodeError, json.JSONDecodeError):
                hello = None
            supplied = hello.get("tokenHash") if isinstance(hello, dict) else None
            if (not isinstance(hello, dict) or hello.get("type") != "auth" or hello.get("version") != PROTOCOL_VERSION
                    or not isinstance(supplied, str) or TOKEN_HASH_PATTERN.fullmatch(supplied) is None
                    or not hmac.compare_digest(supplied.encode("ascii"), self.digest.encode("ascii"))):
                self._send(conn, {"type": "auth_error", "message": "authentication failed"})
                self.out("runner: rejected a client (authentication failed)")
                conn.close()
                return
            conn.settimeout(None)
            controller = hello.get("role") != "rpc"   # short request/reply clients never take over the run's event stream
            if controller:
                with self.state_lock:
                    previous, self.client = self.client, conn
                if previous is not None:
                    self._send(previous, {"type": "error", "message": "replaced by a newer client"})
                    self._drop(previous)
            self._send(conn, {"type": "auth_ok", "version": PROTOCOL_VERSION, **self._status()})
            if controller:
                self.out("runner: MiniDesk connected")
            while not self.closed.is_set():
                message = reader.read()
                if message is None:
                    break
                self._send(conn, self._handle(message))
        except (OSError, ValueError, UnicodeDecodeError, json.JSONDecodeError) as error:
            self._send(conn, {"type": "error", "message": f"protocol error: {error}"})
        finally:
            self._drop(conn)

    def _status(self) -> dict:
        return {"running": self.running, "activeRunId": self.run_id if self.running else None,
                "sessionId": current_session_id(), "admin": is_admin(), "capabilities": list(CAPABILITIES)}

    def _handle(self, message: dict) -> dict:
        kind = message["type"]
        if kind == "ping":
            return {"type": "pong", "version": PROTOCOL_VERSION, **self._status()}
        if kind == "skip_current" or kind == "stop_queue":
            if not self.running or self.queue is None:
                return {"type": "error", "command": kind, "message": "no queue running"}
            (self.queue.skip if kind == "skip_current" else self.queue.stop).set()
            return {"type": "ack", "command": kind, "runId": self.run_id}
        if kind == "start_queue":
            return self._start(message)
        if kind in ACCOUNT_COMMANDS:
            if kind in MUTATING_COMMANDS and self.running:
                return {"type": "error", "command": kind, "code": "queue_running", "message": "a queue is running: try again when it has finished"}
            try:
                return self._accounts(kind, message)
            except game_accounts.AccountError as error:
                return {"type": "error", "command": kind, "code": error.code, "message": str(error)}
            except OSError as error:
                return {"type": "error", "command": kind, "code": "io_error", "message": error.strerror or str(error)}
        return {"type": "error", "message": f"unknown message type {kind!r}"}

    def _accounts(self, kind: str, message: dict) -> dict:
        """Metadata only: registry values, ciphertext and fingerprints never leave the runner."""
        store = self.accounts
        if kind == "accounts_list":
            game = message.get("gameId") or None
            return {"type": "accounts", **store.list(game)}
        if kind == "accounts_capture":
            account = store.capture(message.get("gameId"), message.get("label"))
            self.out(f"runner: captured a {account['gameId']} account ('{account['label']}')")
            return {"type": "account_saved", "command": kind, "account": account}
        if kind == "accounts_switch":
            account = store.switch(message.get("accountId"))
            self.out(f"runner: switched {account['gameId']} account to '{account['label']}'")
            return {"type": "account_switched", "command": kind, "account": account}
        if kind == "accounts_refresh":
            account = store.refresh(message.get("accountId"))
            self.out(f"runner: refreshed {account['gameId']} account ('{account['label']}')")
            return {"type": "account_saved", "command": kind, "account": account}
        if kind == "accounts_rename":
            return {"type": "account_saved", "command": kind, "account": store.rename(message.get("accountId"), message.get("label"))}
        store.delete(message.get("accountId"))
        return {"type": "ack", "command": kind}

    def _start(self, message: dict) -> dict:
        run_id = message.get("runId")
        if not isinstance(run_id, str) or RUN_ID_PATTERN.fullmatch(run_id) is None:
            return {"type": "error", "command": "start_queue", "message": f"runId must match {RUN_ID_PATTERN.pattern}"}
        with self.state_lock:
            if self.running:
                return {"type": "error", "command": "start_queue", "message": "queue already running", "activeRunId": self.run_id}
            try:
                config = parse_queue(message.get("config"), self.log_dir)
            except ConfigError as error:
                return {"type": "error", "command": "start_queue", "message": f"config error: {error}"}
            lock = RunLock(self.log_dir / ".orchestrator.lock")
            try:
                lock.__enter__()
            except OSError:
                return {"type": "error", "command": "start_queue", "message": "another orchestrator run is active"}
            self.queue, self.run_id = QueueControl(), run_id
            self.worker = threading.Thread(target=self._run, args=(config, self.queue, lock), daemon=True, name="runner-queue")
            self.worker.start()
        return {"type": "queue_started", "runId": run_id, "steps": len(config.steps)}

    def _run(self, config: Config, queue: QueueControl, lock: RunLock) -> None:
        try:
            orchestrator = Orchestrator(config, self.control_factory(), out=self.out, queue=queue, on_event=self.emit, accounts=self.accounts)
            results, summary = orchestrator.run()
            self.emit({"type": "run_finished", "overall": overall_status(results), "counts": status_counts(results),
                       "summary": str(summary) if summary else None})
        except Exception as error:  # noqa: BLE001 - must always report the end of a run
            self.emit({"type": "run_finished", "overall": FAILED, "counts": {}, "summary": None, "detail": f"runner error: {error}"})
        finally:
            lock.__exit__(None, None, None)


def resolve_token(args) -> str:
    if args.token is not None:
        token = args.token
    elif args.token_file is not None:
        try:
            token = Path(args.token_file).read_text(encoding="utf-8-sig").strip()
        except OSError as error:
            raise ConfigError(f"cannot read --token-file: {error.strerror or error}") from None
    elif os.environ.get("MINIDESK_RUNNER_TOKEN"):
        token = os.environ["MINIDESK_RUNNER_TOKEN"].strip()
    else:
        token = secrets.token_urlsafe(24)   # 32 characters
        print("One-time token (paste it into MiniDesk > Tasks > Set token; it is not written to any log):")
        print(f"  {token}")
    if not valid_token(token):
        raise ConfigError(f"token must be {MIN_TOKEN}..{MAX_TOKEN} printable ASCII characters")
    return token


def serve_main(args) -> int:
    try:
        host = loopback_host(args.host)
        if not 1 <= args.port <= 65535:
            raise ConfigError("--port must be 1..65535")
        digest = token_hash(resolve_token(args))
        log_dir = (args.log_dir or Path(__file__).with_name("logs")).resolve()
        log_dir.mkdir(parents=True, exist_ok=True)
        server = RunnerServer(host, args.port, digest, log_dir)
        port = server.start()
    except ConfigError as error:
        print(f"config error: {error}", file=sys.stderr)
        return 2
    except OSError as error:
        print(f"cannot listen on {args.host}:{args.port}: {error.strerror or error}", file=sys.stderr)
        return 2
    session = current_session_id()
    print(f"MiniDesk task runner listening on {host}:{port} (session {session}, Administrator: {'yes' if is_admin() else 'no'})")
    print(f"logs: {log_dir}")
    print("Run this inside the account session that should run the tools. Elevated tools need an elevated runner (UIPI). Ctrl+C stops.")
    try:
        while not server.closed.wait(1.0):
            pass
    except KeyboardInterrupt:
        print("stopping: the current step's process tree is closed")
    finally:
        server.close(wait=60.0)   # the worker gives the current tool its graceful-close window
    return 0


def main(argv: list[str] | None = None) -> int:
    if sys.version_info < (3, 12):
        print("Python 3.12 or newer is required.", file=sys.stderr)
        return 2
    parser = argparse.ArgumentParser(description="Run daily automation tools one at a time.")
    parser.add_argument("--config", type=Path, default=Path(__file__).with_name("daily-schedule.json"),
                        help="config JSON (default: daily-schedule.json next to this script)")
    parser.add_argument("--only", metavar="ID", help="run only the step with this id (e.g. genshin, hsr, zzz)")
    parser.add_argument("--dry-run", action="store_true", help="validate and print the plan without launching anything")
    serve = parser.add_argument_group("companion runner (MiniDesk Tasks page)")
    serve.add_argument("--serve", action="store_true", help="run the loopback control server for MiniDesk instead of a config")
    serve.add_argument("--host", default="127.0.0.1", help="loopback address only: 127.0.0.1 (default), ::1 or localhost")
    serve.add_argument("--port", type=int, default=DEFAULT_SERVE_PORT, help=f"TCP port (default {DEFAULT_SERVE_PORT})")
    serve.add_argument("--token", help="shared secret (16..256 printable ASCII); visible in the process list, prefer --token-file")
    serve.add_argument("--token-file", type=Path, help="file whose first line is the shared secret")
    serve.add_argument("--log-dir", type=Path, help="step logs for served runs (default: logs next to this script)")
    args = parser.parse_args(argv)
    if args.serve:
        return serve_main(args)
    try:
        config = load_config(args.config)
        orchestrator = Orchestrator(config)
        if args.dry_run:
            results, _ = orchestrator.run(only=args.only, dry_run=True)
            return 0
        try:
            with RunLock(config.log_dir / ".orchestrator.lock"):
                results, _ = orchestrator.run(only=args.only)
        except OSError:
            print(f"another orchestrator run is active (lock: {config.log_dir / '.orchestrator.lock'})", file=sys.stderr)
            return 3
    except ConfigError as error:
        print(f"config error: {error}", file=sys.stderr)
        return 2
    return 0 if overall_status(results) in (PASS, SKIPPED) else 1


if __name__ == "__main__":
    sys.exit(main())
