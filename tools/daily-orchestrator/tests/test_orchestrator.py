"""Unit tests for the daily orchestrator. No real game or automation tool is ever launched:
process control is faked, except for the timeout test, which runs a short-lived Python child."""
from __future__ import annotations

import copy
import io
import json
import sys
import tempfile
import time
import unittest
from unittest import mock
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime, timedelta
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
import orchestrator as orch  # noqa: E402


def base_document(exe_dir: Path) -> dict:
    return {
        "schemaVersion": 1,
        "log_dir": "logs",
        "kill_grace_seconds": 1,
        "steps": [
            {"id": sid, "name": f"Step {sid}", "working_dir": str(exe_dir), "executable": "tool.exe",
             "args": ["--profile", "{step_id}-{date}"], "timeout_minutes": 1,
             "game_process_names": [f"{sid}.exe"], "stop_game_after_run": True, "cooldown_seconds": 5}
            for sid in ("genshin", "hsr", "zzz")
        ],
    }


class FakeControl:
    def __init__(self, outcomes: dict[str, orch.LaunchOutcome] | None = None, clock=None):
        self.outcomes = outcomes or {}
        self.events: list[tuple] = []
        self.clock = clock
        self.active = 0

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace):
        self.active += 1
        assert self.active == 1, "two steps ran concurrently"
        step_id = Path(stdout_path).name.split("-", 1)[1].split(".")[0]
        self.events.append(("run", step_id, list(command), timeout))
        Path(stdout_path).write_text(f"out {step_id}\n", encoding="utf-8")
        Path(stderr_path).write_text("", encoding="utf-8")
        if self.clock is not None:
            self.clock.advance(42)
        self.active -= 1
        return self.outcomes.get(step_id, orch.LaunchOutcome(0, False))

    def stop_games(self, names, grace):
        self.events.append(("stop", tuple(names)))
        return "closed"


class FakeClock:
    def __init__(self):
        self.t = 1000.0
        self.wall = datetime(2026, 12, 9, 4, 0, 0)

    def __call__(self):
        return self.t

    def advance(self, seconds):
        self.t += seconds
        self.wall += timedelta(seconds=seconds)

    def now(self):
        return self.wall


class OrchestratorTestCase(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.tools = self.root / "tools"
        self.tools.mkdir()
        (self.tools / "tool.exe").write_bytes(b"placeholder")
        self.config_path = self.root / "daily-schedule.json"
        self.output: list[str] = []
        self.sleeps: list[float] = []
        self.clock = FakeClock()

    def tearDown(self):
        self.temp.cleanup()

    def config(self, mutate=None) -> orch.Config:
        document = base_document(self.tools)
        if mutate:
            mutate(document)
        return orch.parse_config(document, self.config_path)

    def make(self, config, control):
        return orch.Orchestrator(config, control, sleep=self.sleeps.append, clock=self.clock,
                                 now=self.clock.now, out=self.output.append)


class ConfigValidationTests(OrchestratorTestCase):
    def test_example_config_is_valid_with_the_four_verified_tools(self):
        # Phase 6A hotfix: the example carries the launch settings verified against the installed tools.
        config = orch.load_config(ROOT / "daily-schedule.example.json")
        self.assertEqual(["genshin", "hsr", "zzz", "petit"], [s.id for s in config.steps])
        self.assertEqual({"genshin": ("BetterGI.exe", ("startOneDragon",), ("YuanShen.exe",)),
                          "hsr": ("March7th Assistant.exe", ("main", "--non-interactive", "--after-finish", "Exit"), ("StarRail.exe",)),
                          "zzz": ("OneDragon-RuntimeLauncher.exe", ("--onedragon", "--close-game"), ("ZenlessZoneZero.exe",)),
                          "petit": ("MaaPetit.exe", ("--autostart", "--quit-after-run"), ("PetitPlanet.exe",))},
                         {s.id: (s.executable.name, s.args, s.game_process_names) for s in config.steps})
        self.assertTrue(all(s.stop_game_after_run and s.completion_mode == orch.PROCESS_EXIT for s in config.steps))
        self.assertEqual(["bettergi", "march7th", "zzz_onedragon", "maapetit"], [s.tool_type for s in config.steps])

    def test_relative_paths_resolve_against_config_and_working_dir(self):
        config = self.config(lambda d: d["steps"][0].update(working_dir="tools"))
        self.assertEqual(self.root / "tools", config.steps[0].working_dir)
        self.assertEqual(self.root / "tools" / "tool.exe", config.steps[0].executable)
        self.assertEqual(self.root / "logs", config.log_dir)
        self.assertEqual(60.0, config.steps[0].timeout_seconds)

    def test_invalid_documents_are_rejected_with_field_names(self):
        cases = {
            "schemaVersion": lambda d: d.update(schemaVersion=2),
            "unknown root": lambda d: d.update(extra=1),
            "steps": lambda d: d.update(steps=[]),
            "id must match": lambda d: d["steps"][0].update(id="Bad Id"),
            "duplicated": lambda d: d["steps"][1].update(id="genshin"),
            "unknown keys": lambda d: d["steps"][0].update(password="x"),
            "executable": lambda d: d["steps"][0].update(executable=""),
            "working_dir": lambda d: d["steps"][0].pop("working_dir"),
            "args must be": lambda d: d["steps"][0].update(args="--daily"),
            "unknown placeholder": lambda d: d["steps"][0].update(args=["{username}"]),
            "invalid template": lambda d: d["steps"][0].update(args=["{unclosed"]),
            "timeout_minutes": lambda d: d["steps"][0].update(timeout_minutes=0),
            "timeout_minutes must be a number": lambda d: d["steps"][0].update(timeout_minutes="10"),
            "too long": lambda d: d["steps"][0].update(timeout_minutes=24 * 60 + 1),
            "game_process_names": lambda d: d["steps"][0].update(game_process_names=["C:/x/StarRail.exe"]),
            "requires game_process_names": lambda d: d["steps"][0].update(game_process_names=[]),
            "cooldown_seconds": lambda d: d["steps"][0].update(cooldown_seconds=-1),
            "enabled": lambda d: d["steps"][0].update(enabled="yes"),
            "kill_grace_seconds": lambda d: d.update(kill_grace_seconds=1000),
        }
        for expected, mutate in cases.items():
            with self.subTest(expected):
                document = base_document(self.tools)
                mutate(document)
                with self.assertRaises(orch.ConfigError) as caught:
                    orch.parse_config(document, self.config_path)
                key = expected.split(" ")[0] if expected not in ("unknown root", "too long", "invalid template") else ""
                self.assertIn(key, str(caught.exception))

    def test_load_config_reports_bad_json_and_missing_file(self):
        self.config_path.write_text("{ not json", encoding="utf-8")
        with self.assertRaisesRegex(orch.ConfigError, "not valid JSON"):
            orch.load_config(self.config_path)
        with self.assertRaisesRegex(orch.ConfigError, "cannot read"):
            orch.load_config(self.root / "missing.json")

    def test_cli_returns_2_for_config_errors(self):
        self.config_path.write_text(json.dumps({"schemaVersion": 1, "steps": []}), encoding="utf-8")
        with redirect_stderr(io.StringIO()) as err:
            self.assertEqual(2, orch.main(["--config", str(self.config_path), "--dry-run"]))
        self.assertIn("config error", err.getvalue())


class PlanningTests(OrchestratorTestCase):
    def test_dry_run_plans_every_step_and_launches_nothing(self):
        control = FakeControl()
        config = self.config(lambda d: d["steps"][2].update(enabled=False, executable="missing.exe"))
        results, summary = self.make(config, control).run(dry_run=True)
        self.assertEqual([], control.events)
        self.assertEqual([], self.sleeps)
        self.assertIsNone(summary)
        self.assertFalse((self.root / "logs").exists(), "dry-run must not create log folders")
        self.assertEqual([orch.SKIPPED] * 3, [r.status for r in results])
        self.assertEqual("dry-run: would run", results[0].detail)
        self.assertEqual("disabled in config", results[2].detail)
        self.assertEqual([str(self.tools / "tool.exe"), "--profile", "genshin-2026-12-09"], results[0].command)
        text = "\n".join(self.output)
        self.assertIn("dry-run, nothing executed", text)
        self.assertIn("would run", text)

    def test_dry_run_warns_about_missing_executable(self):
        config = self.config(lambda d: d["steps"][1].update(executable="nope.exe"))
        results, _ = self.make(config, FakeControl()).run(dry_run=True)
        self.assertIn("executable not found", results[1].detail)
        self.assertIn("WARNING", "\n".join(self.output))

    def test_only_selects_one_step_and_rejects_unknown_ids(self):
        config = self.config()
        plan = orch.select_steps(config, "hsr")
        self.assertEqual([("genshin", False), ("hsr", True), ("zzz", False)], [(s.id, r is None) for s, r in plan])
        with self.assertRaisesRegex(orch.ConfigError, "--only 'wuwa'"):
            orch.select_steps(config, "wuwa")
        control = FakeControl()
        results, _ = self.make(config, control).run(only="hsr")
        self.assertEqual([("run", "hsr")], [e[:2] for e in control.events if e[0] == "run"])
        self.assertEqual([orch.SKIPPED, orch.PASS, orch.SKIPPED], [r.status for r in results])

    def test_cli_dry_run_with_only(self):
        document = base_document(self.tools)
        self.config_path.write_text(json.dumps(document), encoding="utf-8")
        with redirect_stdout(io.StringIO()) as out:
            self.assertEqual(0, orch.main(["--config", str(self.config_path), "--dry-run", "--only", "zzz"]))
        self.assertIn("not selected (--only zzz)", out.getvalue())


class ExecutionTests(OrchestratorTestCase):
    def test_steps_run_serially_in_configured_order_with_game_stop_and_cooldown(self):
        control = FakeControl(clock=self.clock)
        results, summary = self.make(self.config(), control).run()
        self.assertEqual([
            ("run", "genshin"), ("stop", ("genshin.exe",)),
            ("run", "hsr"), ("stop", ("hsr.exe",)),
            ("run", "zzz"), ("stop", ("zzz.exe",)),
        ], [e[:2] if e[0] == "run" else e for e in control.events])
        self.assertEqual([5.0, 5.0], self.sleeps, "cooldown between steps, not after the last one")
        self.assertEqual([orch.PASS] * 3, [r.status for r in results])
        self.assertEqual([42.0] * 3, [r.duration_seconds for r in results])
        self.assertTrue(all(Path(r.stdout_log).read_text(encoding="utf-8").startswith("out ") for r in results))
        self.assertTrue(summary.name.startswith("summary-") and summary.parent.name == "2026-12-09")

    def test_failure_and_timeout_do_not_stop_later_steps_by_default(self):
        control = FakeControl({"genshin": orch.LaunchOutcome(3, False), "hsr": orch.LaunchOutcome(None, True)})
        results, _ = self.make(self.config(), control).run()
        self.assertEqual([orch.FAILED, orch.TIMED_OUT, orch.PASS], [r.status for r in results])
        self.assertEqual("exit code 3", results[0].detail)
        self.assertIn("exceeded 1 min", results[1].detail)
        self.assertEqual(60.0, control.events[2][3], "per-step timeout passed in seconds")

    def test_stop_on_failure_skips_remaining_steps(self):
        control = FakeControl({"genshin": orch.LaunchOutcome(1, False)})
        config = self.config(lambda d: d.update(stop_on_failure=True))
        results, _ = self.make(config, control).run()
        self.assertEqual([orch.FAILED, orch.SKIPPED, orch.SKIPPED], [r.status for r in results])
        self.assertIn("stop_on_failure", results[1].detail)
        self.assertEqual([], self.sleeps)

    def test_missing_executable_fails_without_launch(self):
        control = FakeControl()
        config = self.config(lambda d: d["steps"][0].update(executable="missing.exe"))
        results, _ = self.make(config, control).run(only="genshin")
        self.assertEqual(orch.FAILED, results[0].status)
        self.assertIn("executable not found", results[0].detail)
        self.assertNotIn("run", [e[0] for e in control.events])
        self.assertIn(("stop", ("genshin.exe",)), control.events, "game still closed after a failed step")

    def test_launch_error_is_reported_as_failed(self):
        control = FakeControl({"genshin": orch.LaunchOutcome(None, False, "launch failed: access denied")})
        results, _ = self.make(self.config(), control).run(only="genshin")
        self.assertEqual((orch.FAILED, "launch failed: access denied"), (results[0].status, results[0].detail))


class TimeoutTests(OrchestratorTestCase):
    def test_real_child_process_is_terminated_at_timeout(self):
        control = orch.WindowsProcessControl()
        out = self.root / "child.out.log"
        err = self.root / "child.err.log"
        begin = time.monotonic()
        outcome = control.run([sys.executable, "-c", "import time; print('started', flush=True); time.sleep(60)"],
                              self.root, out, err, timeout=1.5, grace=1)
        elapsed = time.monotonic() - begin
        self.assertTrue(outcome.timed_out)
        self.assertLess(elapsed, 30)
        self.assertIn("started", out.read_text(encoding="utf-8"))

    def test_real_child_exit_code_and_stderr_are_captured(self):
        control = orch.WindowsProcessControl()
        out = self.root / "c.out.log"
        err = self.root / "c.err.log"
        outcome = control.run([sys.executable, "-c", "import sys; print('hello'); print('oops', file=sys.stderr); sys.exit(4)"],
                              self.root, out, err, timeout=30, grace=1)
        self.assertEqual((4, False, None), (outcome.exit_code, outcome.timed_out, outcome.error))
        self.assertIn("hello", out.read_text(encoding="utf-8"))
        self.assertIn("oops", err.read_text(encoding="utf-8"))

    def test_launch_failure_is_returned_not_raised(self):
        outcome = orch.WindowsProcessControl().run([str(self.root / "does-not-exist.exe")], self.root,
                                                   self.root / "o.log", self.root / "e.log", timeout=5, grace=1)
        self.assertIsNotNone(outcome.error)


class SummaryTests(OrchestratorTestCase):
    def test_summary_json_and_console_table(self):
        control = FakeControl({"hsr": orch.LaunchOutcome(None, True)}, clock=self.clock)
        config = self.config(lambda d: d["steps"][2].update(enabled=False))
        results, summary = self.make(config, control).run()
        document = json.loads(summary.read_text(encoding="utf-8"))
        self.assertEqual(orch.FAILED, document["overall"])
        self.assertEqual({"PASS": 1, "FAILED": 0, "TIMED_OUT": 1, "SKIPPED": 1}, document["counts"])
        self.assertEqual(["genshin", "hsr", "zzz"], [s["id"] for s in document["steps"]])
        self.assertEqual(42.0, document["steps"][0]["duration_seconds"])
        self.assertFalse(list(summary.parent.glob("*.tmp")))
        table = orch.format_summary(results)
        for token in ("genshin", "PASS", "TIMED_OUT", "SKIPPED", "0:00:42", "overall: FAILED"):
            self.assertIn(token, table)

    def test_overall_status_rules(self):
        r = lambda s: orch.StepResult("x", "x", s)
        self.assertEqual(orch.PASS, orch.overall_status([r(orch.PASS), r(orch.SKIPPED)]))
        self.assertEqual(orch.FAILED, orch.overall_status([r(orch.PASS), r(orch.TIMED_OUT)]))
        self.assertEqual(orch.SKIPPED, orch.overall_status([r(orch.SKIPPED)]))
        self.assertEqual("1:01:05", orch.format_duration(3665))

    def test_run_lock_prevents_a_second_concurrent_run(self):
        lock_path = self.root / "logs" / ".orchestrator.lock"
        with orch.RunLock(lock_path):
            with self.assertRaises(OSError):
                with orch.RunLock(lock_path):
                    pass
        with orch.RunLock(lock_path):
            pass



# ============================================================================= Phase 6A additions

import os  # noqa: E402
import socket  # noqa: E402
import subprocess  # noqa: E402
import threading  # noqa: E402

WINDOWS = os.name == "nt"


def pid_alive(pid: int) -> bool:
    """Read-only check via tasklist (never os.kill, which terminates on Windows)."""
    result = subprocess.run(["tasklist", "/NH", "/FO", "CSV", "/FI", f"PID eq {pid}"], capture_output=True, text=True, check=False)
    return f'"{pid}"' in result.stdout


def wait_until(condition, timeout=10.0, interval=0.05):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if condition():
            return True
        time.sleep(interval)
    return condition()


class NewConfigFieldTests(OrchestratorTestCase):
    def test_new_fields_default_cleanly_when_omitted(self):
        step = self.config().steps[0]
        self.assertEqual((orch.PROCESS_EXIT, None, None, "", "", "", ""),
                         (step.completion_mode, step.completion_pattern, step.completion_log_path,
                          step.tool_type, step.game_id, step.config_path, step.game_account_id))

    def test_log_pattern_fields_are_validated(self):
        cases = {
            "completion_mode": lambda d: d["steps"][0].update(completion_mode="fast"),
            "non-empty regex": lambda d: d["steps"][0].update(completion_mode="log_pattern"),
            "not a valid regex": lambda d: d["steps"][0].update(completion_mode="log_pattern", completion_pattern="(unclosed"),
            "tool_type": lambda d: d["steps"][0].update(tool_type="cheatengine"),
            "game_id": lambda d: d["steps"][0].update(game_id="wuwa"),
            "game_account_id": lambda d: d["steps"][0].update(game_account_id="bad id!"),
        }
        for expected, mutate in cases.items():
            with self.subTest(expected):
                document = base_document(self.tools)
                mutate(document)
                with self.assertRaises(orch.ConfigError) as caught:
                    orch.parse_config(document, self.config_path)
                self.assertIn(expected, str(caught.exception))

    def test_log_pattern_resolves_log_path_against_working_dir(self):
        config = self.config(lambda d: d["steps"][0].update(completion_mode="log_pattern", completion_pattern=r"done\s+\d+",
                                                          completion_log_path="logs/tool.log", tool_type="bettergi",
                                                          game_id="genshin_cn", config_path="User/config.json", game_account_id="main"))
        step = config.steps[0]
        self.assertEqual(self.tools / "logs" / "tool.log", step.completion_log_path)
        self.assertEqual(("bettergi", "genshin_cn", "User/config.json", "main"), (step.tool_type, step.game_id, step.config_path, step.game_account_id))


class CommandResolutionTests(unittest.TestCase):
    def test_launchers_never_use_a_shell_string(self):
        self.assertEqual([str(Path("C:/t/a.exe")), "-x"], orch.build_command(Path("C:/t/a.exe"), ["-x"]))
        self.assertEqual(["cmd.exe", "/c", str(Path("C:/t/a.bat")), "-x"], orch.build_command(Path("C:/t/a.bat"), ["-x"]))
        self.assertEqual(["cmd.exe", "/c", str(Path("C:/t/a.CMD"))], orch.build_command(Path("C:/t/a.CMD"), []))
        self.assertEqual(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(Path("C:/t/a.ps1")), "1"],
                         orch.build_command(Path("C:/t/a.ps1"), ["1"]))
        self.assertEqual([sys.executable, str(Path("C:/t/a.py"))], orch.build_command(Path("C:/t/a.py"), []))
        for bad in ("C:/t/a.txt", "C:/t/noext", "C:/t/a.lnk"):
            with self.subTest(bad), self.assertRaisesRegex(ValueError, "unsupported executable type"):
                orch.build_command(Path(bad), [])

    def test_unsupported_executable_fails_the_step_without_launch(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root / "tool.txt").write_text("x", encoding="utf-8")
            document = base_document(root)
            document["steps"] = [dict(document["steps"][0], executable="tool.txt", stop_game_after_run=False, game_process_names=[])]
            control = FakeControl()
            results, _ = orch.Orchestrator(orch.parse_config(document, root / "c.json"), control, sleep=lambda s: None, out=lambda m: None).run()
            self.assertEqual(orch.FAILED, results[0].status)
            self.assertIn("unsupported executable type", results[0].detail)
            self.assertEqual([], control.events)


class RealProcessTests(unittest.TestCase):
    """Short-lived harmless Python children only."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.control = orch.WindowsProcessControl()

    def tearDown(self):
        self.temp.cleanup()

    def run_child(self, code, **kwargs):
        timeout = kwargs.pop("timeout", 30)
        return self.control.run([sys.executable, "-c", code], self.root, self.root / "o.log", self.root / "e.log",
                                timeout=timeout, grace=kwargs.pop("grace", 1), **kwargs)

    def spawn_grandchild_code(self, then):
        pid_file = (self.root / "grandchild.pid").as_posix()
        return ("import subprocess,sys,time\n"
                f"p=subprocess.Popen([sys.executable,'-c','import time; time.sleep(120)'])\n"
                f"open('{pid_file}','w').write(str(p.pid))\n"
                "print('spawned', flush=True)\n" + then)

    @unittest.skipUnless(WINDOWS, "Job Objects are Windows-only")
    def test_job_object_has_kill_on_close_and_tracks_members(self):
        job = orch.JobObject()
        self.assertIsNotNone(job.handle)
        child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(60)"])
        try:
            self.assertTrue(job.assign(child))
            self.assertIn(child.pid, job.pids())
        finally:
            job.close()   # KILL_ON_JOB_CLOSE
        self.assertIsNotNone(child.wait(timeout=10))

    @unittest.skipUnless(WINDOWS, "Job Objects are Windows-only")
    def test_skip_terminates_the_whole_process_tree(self):
        started = time.monotonic()
        outcome = self.run_child(self.spawn_grandchild_code("time.sleep(120)"),
                                 cancel=lambda: "skip" if (self.root / "grandchild.pid").exists() and time.monotonic() - started > 0.5 else None)
        self.assertEqual("skip", outcome.cancelled)
        grandchild = int((self.root / "grandchild.pid").read_text())
        self.assertTrue(wait_until(lambda: not pid_alive(grandchild)), "grandchild survived the job")

    @unittest.skipUnless(WINDOWS, "Job Objects are Windows-only")
    def test_process_exit_waits_for_a_left_behind_tool_then_times_out_and_closes_it(self):
        # Hotfix contract: a non-game process left in the job is the real tool (launcher hand-over), so the step keeps
        # running; at the timeout the whole tree is still terminated, so nothing survives the step.
        outcome = self.run_child(self.spawn_grandchild_code("sys.exit(0)"), timeout=2)
        self.assertEqual((0, True, None), (outcome.exit_code, outcome.timed_out, outcome.cancelled))
        grandchild = int((self.root / "grandchild.pid").read_text())
        self.assertTrue(wait_until(lambda: not pid_alive(grandchild)), "helper left behind after the step ended")

    def test_log_pattern_matches_stdout_and_ends_the_step(self):
        lines = []
        begin = time.monotonic()
        outcome = self.run_child("import time\nprint('working', flush=True)\nprint('All tasks DONE code=7', flush=True)\ntime.sleep(120)",
                                 watch=orch.CompletionWatch(orch.re.compile(r"DONE code=\d")),
                                 on_line=lambda stream, text: lines.append((stream, text)))
        self.assertTrue(outcome.matched)
        self.assertFalse(outcome.timed_out)
        self.assertLess(time.monotonic() - begin, 25)
        self.assertIn(("stdout", "working"), lines)
        self.assertIn("All tasks DONE", (self.root / "o.log").read_text(encoding="utf-8"))

    def test_log_pattern_matches_stderr(self):
        outcome = self.run_child("import sys,time\nprint('finished!', file=sys.stderr, flush=True)\ntime.sleep(120)",
                                 watch=orch.CompletionWatch(orch.re.compile("finished!")))
        self.assertTrue(outcome.matched)

    def test_log_pattern_tails_only_lines_appended_after_start(self):
        log = self.root / "tool.log"
        log.write_text("old run: COMPLETE\n" * 3, encoding="utf-8")   # stale lines must never complete the step
        code = (f"import time\ntime.sleep(1.2)\nf=open(r'{log}','a',encoding='utf-8')\nf.write('step 1\\nnew run: COMPLETE\\n')\nf.flush()\n"
                "time.sleep(120)")
        begin = time.monotonic()
        lines = []
        outcome = self.run_child(code, watch=orch.CompletionWatch(orch.re.compile("COMPLETE"), log),
                                 on_line=lambda stream, text: lines.append((stream, text)))
        self.assertTrue(outcome.matched)
        self.assertGreaterEqual(time.monotonic() - begin, 1.0, "matched a stale line")
        self.assertIn(("file", "new run: COMPLETE"), lines)
        self.assertNotIn(("file", "old run: COMPLETE"), lines)

    def test_log_pattern_with_stale_file_only_times_out(self):
        log = self.root / "tool.log"
        log.write_text("COMPLETE\n", encoding="utf-8")
        outcome = self.run_child("import time; time.sleep(120)", watch=orch.CompletionWatch(orch.re.compile("COMPLETE"), log), timeout=1.5)
        self.assertTrue(outcome.timed_out)
        self.assertFalse(outcome.matched)

    def test_log_tail_restarts_after_rotation(self):
        log = self.root / "r.log"
        log.write_text("a long previous line\n", encoding="utf-8")
        tail = orch._LogTail(log)
        log.write_text("new\n", encoding="utf-8")   # shrank: rotated
        self.assertEqual(["new"], tail.poll())
        self.assertEqual([], tail.poll())


class FakeQueueControl(FakeControl):
    """FakeControl that honours the optional queue keywords like the real control."""

    def __init__(self, behaviour):
        super().__init__()
        self.behaviour = behaviour

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace, *, watch=None, cancel=None, on_line=None):
        step_id = Path(stdout_path).name.split("-", 1)[1].split(".")[0]
        self.events.append(("run", step_id))
        Path(stdout_path).write_text("", encoding="utf-8")
        Path(stderr_path).write_text("", encoding="utf-8")
        if on_line:
            on_line("stdout", f"hello from {step_id}")
        return self.behaviour(step_id, cancel, watch)


class QueueControlTests(OrchestratorTestCase):
    def run_queue(self, behaviour, queue, mutate=None):
        events = []
        control = FakeQueueControl(behaviour)
        orchestrator = orch.Orchestrator(self.config(mutate), control, sleep=self.sleeps.append, clock=self.clock,
                                         now=self.clock.now, out=self.output.append, queue=queue, on_event=events.append)
        results, _ = orchestrator.run()
        return results, events, control

    def test_skip_marks_only_the_current_step_skipped(self):
        queue = orch.QueueControl()
        def behaviour(step_id, cancel, watch):
            if step_id == "hsr":
                queue.skip.set()
                return orch.LaunchOutcome(None, False, cancelled=cancel())
            return orch.LaunchOutcome(0, False)
        results, events, _ = self.run_queue(behaviour, queue)
        self.assertEqual([orch.PASS, orch.SKIPPED, orch.PASS], [r.status for r in results])
        self.assertIn("skipped by user", results[1].detail)
        self.assertEqual(["step_started", "step_log", "step_finished"] * 3, [e["type"] for e in events])

    def test_stop_cancels_current_and_skips_the_rest_without_cooldown(self):
        queue = orch.QueueControl()
        def behaviour(step_id, cancel, watch):
            queue.stop.set()
            return orch.LaunchOutcome(None, False, cancelled=cancel())
        results, events, control = self.run_queue(behaviour, queue)
        self.assertEqual([orch.CANCELLED, orch.SKIPPED, orch.SKIPPED], [r.status for r in results])
        self.assertEqual("queue stopped by user", results[1].detail)
        self.assertEqual([("run", "genshin")], [e for e in control.events if e[0] == "run"])
        self.assertEqual(orch.CANCELLED, orch.overall_status(results))
        self.assertEqual({"PASS": 0, "FAILED": 0, "TIMED_OUT": 0, "SKIPPED": 2, "CANCELLED": 1}, orch.status_counts(results))
        self.assertEqual([], self.sleeps)

    def test_matched_pattern_passes_and_exit_without_match_fails(self):
        queue = orch.QueueControl()
        def behaviour(step_id, cancel, watch):
            self.assertIsNotNone(watch)
            return orch.LaunchOutcome(None, False, matched=True) if step_id == "genshin" else orch.LaunchOutcome(0, False)
        mutate = lambda d: [s.update(completion_mode="log_pattern", completion_pattern="DONE") for s in d["steps"]]
        results, _, _ = self.run_queue(behaviour, queue, mutate)
        self.assertEqual((orch.PASS, "matched completion pattern"), (results[0].status, results[0].detail))
        self.assertEqual(orch.FAILED, results[1].status)
        self.assertIn("without matching completion pattern", results[1].detail)


class RunnerProtocolTests(unittest.TestCase):
    def test_token_hash_matches_the_shared_csharp_vector(self):
        self.assertEqual("4f223cfa5407b13f8614f35468403f2d6497d3cef2c9945087358edea9bdaea2", orch.token_hash("minidesk-test-token-0001"))

    def test_only_loopback_hosts_are_accepted(self):
        self.assertEqual("127.0.0.1", orch.loopback_host("localhost"))
        self.assertEqual("::1", orch.loopback_host("::1"))
        for bad in ("0.0.0.0", "192.168.1.5", "", "example.com", "::"):
            with self.subTest(bad), self.assertRaises(orch.ConfigError):
                orch.loopback_host(bad)

    def test_token_rules(self):
        self.assertTrue(orch.valid_token("x" * 16))
        for bad in ("short", "x" * 257, "tab\there-token-xx", "ünïcode-token-xxxx"):
            self.assertFalse(orch.valid_token(bad))

    def test_cli_serve_refuses_non_loopback_and_bad_tokens(self):
        with redirect_stderr(io.StringIO()) as err:
            self.assertEqual(2, orch.main(["--serve", "--host", "0.0.0.0", "--token", "x" * 20]))
            self.assertEqual(2, orch.main(["--serve", "--token", "short"]))
        self.assertIn("loopback", err.getvalue())


class BlockingControl:
    """Fake tool: logs a line, then waits for skip/stop or for the test to release it."""

    def __init__(self):
        self.release = threading.Event()
        self.started = threading.Event()

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace, *, watch=None, cancel=None, on_line=None):
        Path(stdout_path).write_text("", encoding="utf-8")
        Path(stderr_path).write_text("", encoding="utf-8")
        if on_line:
            on_line("stdout", "tool says hi")
        self.started.set()
        while not self.release.is_set():
            reason = cancel() if cancel else None
            if reason:
                return orch.LaunchOutcome(None, False, cancelled=reason)
            time.sleep(0.02)
        return orch.LaunchOutcome(0, False)

    def stop_games(self, names, grace):
        return "no game process running"


class ServeTests(unittest.TestCase):
    TOKEN = "minidesk-test-token-0001"

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        (self.root / "tool.exe").write_bytes(b"placeholder")
        self.control = BlockingControl()
        self.server = orch.RunnerServer("127.0.0.1", 0, orch.token_hash(self.TOKEN), self.root / "logs",
                                        control_factory=lambda: self.control, out=lambda m: None)
        (self.root / "logs").mkdir()
        self.port = self.server.start()
        self.sockets = []

    def tearDown(self):
        self.control.release.set()
        for sock in self.sockets:
            sock.close()
        self.server.close(wait=10)
        self.temp.cleanup()

    def connect(self, token=TOKEN, hello=None):
        sock = socket.create_connection(("127.0.0.1", self.port), timeout=10)
        self.sockets.append(sock)
        reader = sock.makefile("rb")
        if hello is None:
            hello = {"type": "auth", "version": 1, "tokenHash": orch.token_hash(token)}
        if hello is not False:
            self.send(sock, hello)
        return sock, reader

    @staticmethod
    def send(sock, message):
        sock.sendall((json.dumps(message) + "\n").encode("utf-8"))

    @staticmethod
    def next_of(reader, *types, timeout=10):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            line = reader.readline()
            if not line:
                return None
            message = json.loads(line)
            if not types or message["type"] in types:
                return message
        raise AssertionError(f"no {types} within {timeout}s")

    def queue(self, *ids, working_dir=None):
        return {"schemaVersion": 1, "kill_grace_seconds": 1,
                "steps": [{"id": i, "name": i, "working_dir": str(working_dir or self.root), "executable": "tool.exe",
                           "timeout_minutes": 1, "cooldown_seconds": 0} for i in ids]}

    def test_bad_token_and_wrong_first_message_are_rejected(self):
        for hello in ({"type": "auth", "version": 1, "tokenHash": orch.token_hash("wrong-token-000000")},
                      {"type": "auth", "version": 2, "tokenHash": orch.token_hash(self.TOKEN)},
                      {"type": "ping"},
                      {"type": "auth", "version": 1, "tokenHash": "ZZ"}):
            with self.subTest(hello):
                sock, reader = self.connect(hello=hello)
                self.assertEqual("auth_error", self.next_of(reader)["type"])
                self.assertEqual(b"", reader.readline(), "socket must be closed after a failed auth")

    def test_silent_client_times_out(self):
        original = orch.AUTH_TIMEOUT
        orch.AUTH_TIMEOUT = 0.3
        try:
            sock, reader = self.connect(hello=False)
            self.assertEqual("auth_error", self.next_of(reader)["type"])
        finally:
            orch.AUTH_TIMEOUT = original

    def test_auth_ping_start_stream_finish_and_concurrent_start_rejected(self):
        sock, reader = self.connect()
        ok = self.next_of(reader, "auth_ok")
        self.assertEqual((1, False, None), (ok["version"], ok["running"], ok["activeRunId"]))
        self.send(sock, {"type": "ping"})
        self.assertFalse(self.next_of(reader, "pong")["running"])
        self.send(sock, {"type": "start_queue", "runId": "run-1", "config": self.queue("genshin", "hsr")})
        self.assertEqual({"type": "queue_started", "runId": "run-1", "steps": 2}, self.next_of(reader, "queue_started"))
        started = self.next_of(reader, "step_started")
        self.assertEqual(("run-1", "genshin", 1, 2), (started["runId"], started["stepId"], started["index"], started["total"]))
        log = self.next_of(reader, "step_log")
        self.assertEqual(("genshin", "stdout", "tool says hi"), (log["stepId"], log["stream"], log["line"]))
        self.send(sock, {"type": "start_queue", "runId": "run-2", "config": self.queue("zzz")})
        busy = self.next_of(reader, "error")
        self.assertEqual(("queue already running", "run-1"), (busy["message"], busy["activeRunId"]))
        self.send(sock, {"type": "ping"})
        pong = self.next_of(reader, "pong")
        self.assertEqual((True, "run-1"), (pong["running"], pong["activeRunId"]))
        self.control.release.set()
        finished = self.next_of(reader, "run_finished")
        self.assertEqual("PASS", finished["overall"])
        self.assertEqual(2, finished["counts"]["PASS"])

    def test_skip_and_stop_over_the_wire(self):
        sock, reader = self.connect()
        self.next_of(reader, "auth_ok")
        self.send(sock, {"type": "skip_current"})
        self.assertEqual("no queue running", self.next_of(reader, "error")["message"])
        self.send(sock, {"type": "start_queue", "runId": "r", "config": self.queue("a", "b", "c")})
        self.next_of(reader, "queue_started")
        self.next_of(reader, "step_started")
        self.send(sock, {"type": "skip_current"})
        self.assertEqual("skip_current", self.next_of(reader, "ack")["command"])
        first = self.next_of(reader, "step_finished")
        self.assertEqual(("a", "SKIPPED"), (first["stepId"], first["status"]))
        self.next_of(reader, "step_started")
        self.send(sock, {"type": "stop_queue"})
        self.next_of(reader, "ack")
        second = self.next_of(reader, "step_finished")
        self.assertEqual(("b", "CANCELLED"), (second["stepId"], second["status"]))
        third = self.next_of(reader, "step_finished")
        self.assertEqual(("c", "SKIPPED"), (third["stepId"], third["status"]))
        self.assertEqual("CANCELLED", self.next_of(reader, "run_finished")["overall"])

    def test_invalid_queues_are_rejected_with_reasons(self):
        sock, reader = self.connect()
        self.next_of(reader, "auth_ok")
        cases = {
            "runId": {"type": "start_queue", "runId": "bad id", "config": self.queue("a")},
            "absolute": {"type": "start_queue", "runId": "r", "config": self.queue("a", working_dir="relative/dir")},
            "log_dir": {"type": "start_queue", "runId": "r", "config": dict(self.queue("a"), log_dir="C:/elsewhere")},
            "steps": {"type": "start_queue", "runId": "r", "config": dict(self.queue("a"), steps=[])},
            "unknown message": {"type": "format_disk"},
        }
        for expected, message in cases.items():
            with self.subTest(expected):
                self.send(sock, message)
                self.assertIn(expected, self.next_of(reader, "error")["message"])
        self.assertFalse(self.server.running)

    def test_client_disconnect_keeps_the_run_and_a_new_client_can_stop_it(self):
        sock, reader = self.connect()
        self.next_of(reader, "auth_ok")
        self.send(sock, {"type": "start_queue", "runId": "keep", "config": self.queue("a")})
        self.next_of(reader, "queue_started")
        self.assertTrue(self.control.started.wait(10))
        sock.close()
        time.sleep(0.2)
        self.assertTrue(self.server.running)
        sock2, reader2 = self.connect()
        ok = self.next_of(reader2, "auth_ok")
        self.assertEqual((True, "keep"), (ok["running"], ok["activeRunId"]))
        self.send(sock2, {"type": "stop_queue"})
        self.next_of(reader2, "ack")
        self.assertEqual("CANCELLED", self.next_of(reader2, "run_finished")["overall"])

    def test_newer_client_replaces_the_previous_controller(self):
        sock1, reader1 = self.connect()
        self.next_of(reader1, "auth_ok")
        sock2, reader2 = self.connect()
        self.next_of(reader2, "auth_ok")
        self.assertIn("replaced", self.next_of(reader1, "error")["message"])
        self.send(sock2, {"type": "ping"})
        self.assertEqual("pong", self.next_of(reader2, "pong")["type"])

    def test_oversized_message_closes_the_connection(self):
        sock, reader = self.connect()
        self.next_of(reader, "auth_ok")
        sock.sendall(b"x" * (orch.MAX_MESSAGE_BYTES + 10))
        self.assertIn("too large", self.next_of(reader, "error")["message"])


GBK_TEXT = "测试成功：原神启动"


class EncodingTests(unittest.TestCase):
    def setUp(self):
        # The child-environment checks must not depend on the shell that runs the tests (some set PYTHONIOENCODING).
        clean = {k: v for k, v in os.environ.items() if k not in ("PYTHONIOENCODING", "PYTHONUTF8")}
        patcher = mock.patch.dict(os.environ, clean, clear=True)
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_decode_bytes_reads_utf8_and_gbk_without_replacement_characters(self):
        for raw in (GBK_TEXT.encode("gb18030"), GBK_TEXT.encode("gbk"), GBK_TEXT.encode("utf-8")):
            self.assertEqual(GBK_TEXT, orch._decode_bytes(raw))
        self.assertEqual("plain ascii", orch._decode_bytes(b"plain ascii"))
        self.assertNotIn("\ufffd", orch._decode_bytes("一条龙和配置组任务结束".encode("gb18030")))

    def test_decode_bytes_never_raises(self):
        self.assertIsInstance(orch._decode_bytes(bytes(range(256))), str)

    def test_output_pump_decodes_each_line_and_keeps_raw_bytes(self):
        raw = GBK_TEXT.encode("gb18030") + b"\r\n" + "第二行 UTF-8 ✓".encode("utf-8") + b"\n"
        target, lines = io.BytesIO(), []
        pump = orch._OutputPump(io.BytesIO(raw), target, "stdout", lambda stream, text: lines.append((stream, text)))
        pump.run()
        self.assertEqual([("stdout", GBK_TEXT), ("stdout", "第二行 UTF-8 ✓")], lines)
        self.assertEqual(raw, target.getvalue(), "step log must keep the tool's bytes unchanged")

    def test_log_tail_decodes_gbk_and_utf8_lines(self):
        with tempfile.TemporaryDirectory() as temp:
            log = Path(temp) / "tool.log"
            log.write_bytes(b"old\n")
            tail = orch._LogTail(log)
            with open(log, "ab") as handle:
                handle.write(GBK_TEXT.encode("gb18030") + b"\r\n" + "一条龙和配置组任务结束".encode("utf-8") + b"\n")
            self.assertEqual([GBK_TEXT, "一条龙和配置组任务结束"], tail.poll())

    def test_child_environment_requests_utf8_but_keeps_explicit_values(self):
        env = orch.child_environment()
        self.assertEqual(("utf-8", "1"), (env["PYTHONIOENCODING"], env["PYTHONUTF8"]))
        env = orch.child_environment({"PYTHONIOENCODING": "gbk"})
        self.assertEqual("gbk", env["PYTHONIOENCODING"])
        with mock.patch.dict(os.environ, {"PYTHONIOENCODING": "utf-8:surrogateescape"}):
            self.assertEqual("utf-8:surrogateescape", orch.child_environment()["PYTHONIOENCODING"], "an inherited value is kept")

    def test_real_child_gbk_and_utf8_output_streams_as_clean_text(self):
        with tempfile.TemporaryDirectory() as temp:
            root, lines = Path(temp), []
            code = ("import os,sys\n"
                    f"sys.stdout.buffer.write({GBK_TEXT.encode('gb18030')!r}+b'\\r\\n')\n"
                    f"sys.stdout.buffer.write({GBK_TEXT.encode('utf-8')!r}+b'\\n')\n"
                    "print('env', os.environ.get('PYTHONIOENCODING'), os.environ.get('PYTHONUTF8'), flush=True)\n")
            outcome = orch.WindowsProcessControl().run([sys.executable, "-c", code], root, root / "o.log", root / "e.log", 30, 1,
                                                       on_line=lambda stream, text: lines.append(text))
            self.assertEqual(0, outcome.exit_code)
            self.assertEqual([GBK_TEXT, GBK_TEXT, "env utf-8 1"], lines)
            self.assertFalse(any("\ufffd" in text for text in lines))


@unittest.skipUnless(WINDOWS, "Job Objects are Windows-only")
class LauncherLifecycleTests(unittest.TestCase):
    """A launcher that hands over to the real tool, and a game that outlives the tool (fake game: a renamed ping.exe)."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.game = f"mdfakegame{os.getpid()}.exe"
        self.game_path = self.root / self.game
        self.game_path.write_bytes(Path(os.environ.get("SystemRoot", r"C:\Windows"), "System32", "PING.EXE").read_bytes())

    def tearDown(self):
        subprocess.run(["taskkill", "/IM", self.game, "/F"], capture_output=True, check=False)
        wait_until(lambda: not self.game_running(), timeout=5)
        self.temp.cleanup()

    def game_running(self) -> bool:
        result = subprocess.run(["tasklist", "/NH", "/FO", "CSV", "/FI", f"IMAGENAME eq {self.game}"], capture_output=True, text=True, check=False)
        return self.game.lower() in result.stdout.lower()

    def launcher(self, then: str) -> list[str]:
        return [sys.executable, "-c", "import subprocess,sys\n" + then]

    def test_launcher_exit_waits_for_the_tool_it_started(self):
        marker = (self.root / "tool-done.txt").as_posix()
        tool = f"import time; time.sleep(2); open('{marker}','w').write('ok')"
        begin = time.monotonic()
        outcome = orch.WindowsProcessControl().run(
            self.launcher(f"subprocess.Popen([sys.executable,'-c',{tool!r}])\nsys.exit(0)"),
            self.root, self.root / "o.log", self.root / "e.log", 30, 1)
        self.assertEqual((0, False, None), (outcome.exit_code, outcome.timed_out, outcome.cancelled))
        self.assertGreaterEqual(time.monotonic() - begin, 1.5, "returned before the tool finished")
        self.assertEqual("ok", Path(marker).read_text(), "the tool was killed when its launcher exited")

    def test_game_left_running_does_not_stall_and_is_closed_before_the_job(self):
        seen = []

        class Recording(orch.WindowsProcessControl):
            def stop_games(inner, names, grace):
                seen.append((tuple(names), self.game_running()))   # still alive: KILL_ON_JOB_CLOSE has not run yet
                return super().stop_games(names, grace)

        begin = time.monotonic()
        outcome = Recording().run(
            self.launcher(f"subprocess.Popen([{str(self.game_path)!r},'-n','120','127.0.0.1'],stdout=subprocess.DEVNULL)\n"
                          "import time; time.sleep(0.5)\nsys.exit(0)"),
            self.root, self.root / "o.log", self.root / "e.log", 60, 1,
            game_names=[self.game.upper()], stop_games_after=True)
        self.assertLess(time.monotonic() - begin, 30, "stalled on the game process")
        self.assertEqual((0, False), (outcome.exit_code, outcome.timed_out))
        self.assertEqual([((self.game.upper(),), True)], seen)
        self.assertIn("closed", outcome.game_stop or "")
        self.assertTrue(wait_until(lambda: not self.game_running()), "game survived stop_game_after_run")

    def test_game_is_kept_open_when_stop_game_after_run_is_false(self):
        outcome = orch.WindowsProcessControl().run(
            self.launcher(f"subprocess.Popen([{str(self.game_path)!r},'-n','120','127.0.0.1'],stdout=subprocess.DEVNULL)\n"
                          "import time; time.sleep(0.5)\nsys.exit(0)"),
            self.root, self.root / "o.log", self.root / "e.log", 60, 1, game_names=[self.game], stop_games_after=False)
        self.assertEqual((0, False, None), (outcome.exit_code, outcome.timed_out, outcome.game_stop))
        time.sleep(1.0)
        self.assertTrue(self.game_running(), "game was killed although stop_game_after_run=false")


class GameAwareControl(FakeControl):
    supports_game_aware_exit = True

    def run(self, command, cwd, stdout_path, stderr_path, timeout, grace, *, watch=None, cancel=None, on_line=None,
            game_names=(), stop_games_after=False):
        self.events.append(("kwargs", tuple(game_names), stop_games_after))
        super().run(command, cwd, stdout_path, stderr_path, timeout, grace)
        return orch.LaunchOutcome(0, False, game_stop="closed by run" if stop_games_after else None)


class GameAwareWiringTests(OrchestratorTestCase):
    def test_orchestrator_passes_game_names_and_uses_the_early_game_stop(self):
        control = GameAwareControl()
        results, _ = self.make(self.config(lambda d: d.__setitem__("steps", d["steps"][:1])), control).run()
        self.assertIn(("kwargs", ("genshin.exe",), True), control.events)
        self.assertNotIn(("stop", ("genshin.exe",)), control.events, "games stopped twice")
        self.assertEqual("closed by run", results[0].game_stop)


if __name__ == "__main__":
    unittest.main()
