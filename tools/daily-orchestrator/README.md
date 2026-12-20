# Daily Orchestrator

A small, standalone Python 3.12+ script with **no third-party dependencies**. It runs your
already-installed game automation tools **strictly one after another**, one game at a time. For each
step it:

- captures stdout/stderr into daily log files,
- enforces a per-step timeout,
- can close the game afterwards,
- writes a JSON summary and prints a console summary.

It works on its own (CLI), or as the **companion runner** behind the MiniDesk **Tasks** page
(`--serve`, see below). A typical setup runs it inside one Windows account (for example a bot account
connected through MiniDesk to `127.0.0.2`), by hand or started at sign-in by Task Scheduler.

## Boundaries

- It drives each tool **only as an external executable**, at the path you configure. It does not
  copy, import or bundle any code from BetterGI, March7thAssistant or ZenlessZoneZero-OneDragon, all
  of which are GPL-3.0.
- It uses only `subprocess`, Windows Job Objects (`kernel32`, for the processes it launched itself),
  `taskkill` and `tasklist`:
  - no input injection,
  - no global hooks,
  - no elevation,
  - no system changes.
- Game closing is scoped to **the current Windows logon session** (`/FI "SESSION eq <id>"`). Games
  running in other RDP sessions are never touched.
- A lock file (`<log_dir>/.orchestrator.lock`) makes a second concurrent run exit with code 3.
- Every step runs in its own **Job Object** with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`.
  - **When a step is over (`process_exit`)**: the launched process has exited **and** no *non-game*
    process is left in the job. A launcher (`OneDragon-RuntimeLauncher.exe`, `MaaPetit.exe`, a `.bat`)
    that starts the real tool and exits therefore does not end the step: the orchestrator keeps
    waiting for the tool (still honouring timeout, skip and stop). Processes named in
    `game_process_names` never hold a step open, so a game the tool left running does not stall the
    step until the timeout. Image names are looked up with `tasklist` (this session only), once per new
    process id and only after the launched process has exited.
  - **After a normal end**: with `stop_game_after_run: true` the games are closed gracefully
    (`taskkill /IM`, then `/F` after `kill_grace_seconds`) *before* the job is closed, so the game gets a
    chance to save instead of being ended hard by `KILL_ON_JOB_CLOSE`; closing the job then sweeps any
    leftover helper. With `stop_game_after_run: false` the job's kill-on-close flag is cleared and the
    game keeps running.
  - **Timeout, skip, stop, completion pattern**: the whole tree is closed (games included): first a
    normal close request (`taskkill /PID <pid> /T`), then after `kill_grace_seconds`
    `TerminateJobObject`. If a job cannot be created, it falls back to `taskkill /T` and then `/F`.
  - The exit code reported is the launched process's (for a launcher, the launcher's).
- **Output encoding**: child processes get `PYTHONIOENCODING=utf-8` and `PYTHONUTF8=1` unless already
  set (Python-based tools then write UTF-8). Step logs (`*.stdout.log` / `*.stderr.log`) keep the tool's
  bytes exactly as written. Lines streamed to MiniDesk and matched by `completion_pattern` are decoded per
  line: strict UTF-8 first, otherwise the Windows ANSI code page (GBK / CP936 on Chinese Windows;
  GB18030 if Python itself runs in UTF-8 mode), so Chinese output is never shown as mojibake.
- No shell is used. Launchers by file type:

  | Type | Command |
  |---|---|
  | `.exe` | `<exe> args…` |
  | `.bat`, `.cmd` | `cmd.exe /c <file> args…` |
  | `.ps1` | `powershell.exe -NoProfile -ExecutionPolicy Bypass -File <file> args…` |
  | `.py` | `<this python> <file> args…` |
  | anything else | the step is FAILED |

## Files

| File | Purpose |
|---|---|
| `orchestrator.py` | The CLI and the `--serve` companion runner. |
| `game_accounts.py` | Game login snapshots (registry + DPAPI store) used by `--serve` and by `game_account_id`. |
| `daily-schedule.example.json` | Example config. Copy it to `daily-schedule.json` and edit. |
| `tests/test_orchestrator.py`, `tests/test_accounts_and_config.py` | Unit tests (`unittest`). They never start a real game or tool, never write the real `HKCU` and never touch the real tool folders. |

## Configuration

```jsonc
{
  "schemaVersion": 1,
  "log_dir": "logs",              // relative to the config file
  "kill_grace_seconds": 20,       // graceful close -> forced terminate wait (0..300)
  "stop_on_failure": false,       // true: skip remaining steps after a FAILED/TIMED_OUT step
  "steps": [ { ... }, ... ]       // executed in this order, one at a time
}
```

| Step field | Meaning |
|---|---|
| `id` | `genshin`, `hsr`, `zzz` or any lowercase id. Used by `--only` and in log names. |
| `enabled` | `false` → reported as SKIPPED. |
| `name` | Display name. |
| `working_dir` | Tool folder. Absolute, or relative to the config file. `%VARS%` are expanded. |
| `executable` | Absolute, or relative to `working_dir`. |
| `args` | List of arguments passed verbatim. Allowed placeholders: `{working_dir}`, `{date}`, `{log_dir}`, `{step_id}`. Any other `{...}` is a config error. |
| `timeout_minutes` | Greater than 0 and at most 1440. Decimals are allowed. On timeout the launched process tree is closed (`taskkill /T`), then force-terminated after `kill_grace_seconds`. |
| `game_process_names` | Image names such as `StarRail.exe`. Check them in Task Manager → Details for your install and region. |
| `stop_game_after_run` | After the step (pass or fail): `taskkill /IM <name>` (a normal close request), wait up to `kill_grace_seconds`, then `taskkill /F`. |
| `cooldown_seconds` | Pause before the next step (0..3600). It is not applied after the last step. |
| `completion_mode` | Optional. `process_exit` (default): exit code 0 is PASS. `log_pattern`: see below. |
| `completion_pattern` | Python regex (at most 512 chars). Required, and validated, for `log_pattern`. |
| `completion_log_path` | Optional, for `log_pattern`: a log file the tool writes (relative to `working_dir`). |
| `tool_type`, `game_id`, `config_path`, `game_account_id` | Optional metadata written by MiniDesk (`bettergi`/`march7th`/`zzz_onedragon`/`maapetit`/`custom`; `genshin_cn`/`hsr_cn`/`zzz_os`/`petit_cn`). They do not change how the step runs. |

### `log_pattern` completion

Some tools never exit after their daily routine; others start a GUI and return at once. For those set
`"completion_mode": "log_pattern"` and a `completion_pattern`. The step is **PASS** on the first line
that matches, from:

- the tool's stdout or stderr (decoded as described under *Output encoding*), or
- `completion_log_path`, if given. Only lines **appended after the step started** count: reading starts
  at the file's size at that moment (0 if it doesn't exist), so yesterday's "done" line never
  matches. It is polled about every 0.5 s, and reading restarts from 0 if the file shrinks (rotation).

On a match, the detail is "matched completion pattern", the process tree is closed as above and then
the game is closed if `stop_game_after_run` is set. If the tool exits with no match (and nothing
else of it is still running in its job), the step is FAILED. If nothing matches before
`timeout_minutes`, it is TIMED_OUT.

BetterGI 0.68 writes `一条龙和配置组任务结束` to `log\better-genshin-impact<yyyyMMdd>.log` when One-Dragon
finishes. That file name changes every day, and `completion_log_path` takes a fixed path, so for BetterGI
use `process_exit` with its exit-after-run setting (below) instead.

### Verified launch settings for the four tools

Checked (read-only) against the installed BetterGI 0.68.0, March7thAssistant v2026.12.12,
ZZZ-OneDragon v2.6.2 and MaaPetit v0.2.6-beta.3, and the queue definitions OK-Manager ships for them.
MiniDesk's task templates use the same values. Paths are relative to the tool folder.

| Tool | `executable` | `args` | `game_process_names` | `config_path` |
|---|---|---|---|---|
| BetterGI | `BetterGI.exe` | `startOneDragon` | `YuanShen.exe` | `User/config.json` |
| March7thAssistant | `March7th Assistant.exe` | `main --non-interactive --after-finish Exit` | `StarRail.exe` | `userdata/config.yaml` |
| ZZZ-OneDragon | `OneDragon-RuntimeLauncher.exe` | `--onedragon --close-game` | `ZenlessZoneZero.exe` | `config/01/one_dragon/_group.yml` |
| MaaPetit | `MaaPetit.exe` | `--autostart --quit-after-run` | `PetitPlanet.exe` | `config/mxu-MaaPetit.json` |

All four use `process_exit`. What still has to be set up in each tool:

1. **BetterGI**: `startOneDragon` runs the active One-Dragon profile, but BetterGI only exits afterwards if
   that profile's completion action (完成后操作) is set to exit BetterGI (for example "关闭游戏和软件").
   With it empty, BetterGI stays open and the step ends as TIMED_OUT. Choose which tasks run inside
   BetterGI's One-Dragon page.
2. **March7thAssistant**: `--after-finish Exit` makes it exit when done. Choose the tasks in its settings.
3. **ZZZ-OneDragon**: the runtime launcher starts the bundled Python tool and exits; the orchestrator
   follows the tool in its job. `--close-game` closes the game at the end. Choose the run list in its
   One-Dragon page.
4. **MaaPetit**: `--autostart` runs the current instance's task list, `--quit-after-run` exits after it.
   The game process name comes from OK-Manager's definition; check it in Task Manager → Details once.

Image names depend on region and install: check them in Task Manager → Details.

If a tool does not exit by itself when it finishes, the step ends as **TIMED_OUT**. Fix this in the
tool's settings rather than with a short timeout.

## Usage

```powershell
cd tools\daily-orchestrator   # from the repository root
Copy-Item daily-schedule.example.json daily-schedule.json   # then edit paths
python orchestrator.py --dry-run                      # validate + print plan, launches nothing
python orchestrator.py --dry-run --only hsr
python orchestrator.py                                 # live run, all enabled steps in order
python orchestrator.py --only zzz --config D:\cfg\daily.json
```

**Exit codes:**

| Code | Meaning |
|---|---|
| 0 | Every executed step passed. A dry-run plan that validated also returns 0; warnings such as a missing exe are printed. |
| 1 | At least one step was FAILED or TIMED_OUT. |
| 2 | Config or usage error. |
| 3 | Another run holds the lock. |

**Output** goes to `<log_dir>/<YYYY-MM-DD>/`:

- `HHMMSS-<id>.stdout.log` and `HHMMSS-<id>.stderr.log`, one pair per step;
- `summary-HHMMSS.json`, which has `overall`, `counts`, and for each step `status`, `duration_seconds`,
  `exit_code`, `detail`, `command`, the log paths and `game_stop`.

**Statuses:**

| Status | Meaning |
|---|---|
| `PASS` | Exit code 0. |
| `FAILED` | Non-zero exit, launch error, or missing exe or folder. |
| `TIMED_OUT` | The step exceeded `timeout_minutes`. |
| `SKIPPED` | Disabled, not selected by `--only`, skipped by `stop_on_failure`, a dry-run, or (with `--serve`) skipped or not reached after Stop. |
| `CANCELLED` | `--serve` only: the step that was running when you pressed Stop. The run's `overall` is then `CANCELLED`. |

### Task Scheduler (optional)

Create a basic task in the bot account with "Run only when user is logged on":

- **Program:** `python` (or the full path to `python.exe`).
- **Arguments:** `orchestrator.py`
- **Start in:** this folder.

The games need an interactive desktop, so keep the session connected (for example a MiniDesk tab).

## Companion runner for the MiniDesk Tasks page (`--serve`)

MiniDesk runs in Account A; the games run in Account B's RDP session. MiniDesk cannot start
processes in another session, by design. Instead, this script runs **inside Account B** as a small
control server, and the MiniDesk **Tasks** page talks to it over loopback TCP:

```text
MiniDesk (Account A)  ──JSON-Lines over TCP 127.0.0.1:28766──▶  orchestrator.py --serve (Account B) ──▶ tools
```

It sits next to the 3D mouse receiver (port 28765) and is set up the same way.

```powershell
python C:\Tools\daily-orchestrator\orchestrator.py --serve --token-file C:\Users\<AccountB>\minidesk-runner.token
```

| Flag | Meaning |
|---|---|
| `--serve` | Run the control server instead of a config file. Queues come from MiniDesk. |
| `--host` | `127.0.0.1` (default), `::1` or `localhost`. **Anything else is refused** (exit code 2). |
| `--port` | Default `28766`. |
| `--token` | Shared secret (16..256 printable ASCII). It is visible in the process list, so prefer one of the next two. |
| `--token-file` | A file whose first line is the secret. Keep it in Account B's profile. |
| (env) `MINIDESK_RUNNER_TOKEN` | Used when neither flag is given. |
| (none of these) | A random 32-character token is generated and printed **once** to the console, never to a log. |
| `--log-dir` | Step logs and summaries (default: `logs` next to the script). |

Then in MiniDesk, open **Tasks** and set **Mode = Runner**, host `127.0.0.1` and port `28766`. Choose
**Set token** and paste the same secret. It is stored only as DPAPI ciphertext for Account A. Then
choose **Test connection**.

Protocol (v1, one JSON object per line, UTF-8):

- **Authentication.** The first line must arrive within 5 s:
  `{"type":"auth","version":1,"tokenHash":"<sha256 hex of the UTF-8 token>"}`. The raw token is never
  sent. It is compared in constant time (`hmac.compare_digest`). On failure the server replies
  `auth_error` and closes the connection.
- **Commands:**
  - `ping` → `pong` with `running` and `activeRunId`;
  - `start_queue` (`runId` plus a config in the same format as above; `log_dir` is decided by the
    server and `working_dir` must be absolute) → `queue_started`, or `error` with
    "queue already running";
  - `skip_current` and `stop_queue` → `ack`;
  - `accounts_list`, `accounts_capture`, `accounts_switch`, `accounts_refresh`, `accounts_rename`, `accounts_delete` (see the
    next section). Errors carry a `code`.
    Every command that changes something is refused with code `queue_running` while a queue runs.
- **Capabilities.** `auth_ok` and `pong` list `"capabilities": ["queue","job_object","log_pattern","accounts","accounts_refresh"]`.
- **Request/reply clients.** An `auth` with `"role":"rpc"` is answered like any other but never takes over the
  event stream of a running queue (MiniDesk uses this for the account commands).
- **Size.** One message is at most 1 MiB.
- **Events:** `step_started`, `step_log` (at most 2048 chars per line, and at most 200 lines per second;
  extra lines are counted as suppressed), `step_finished` and `run_finished`.
- **One queue at a time.** A newer authenticated client replaces the older one. If MiniDesk disconnects,
  the run continues, and reconnecting (or `ping`) shows it.

Elevation: if a tool or game runs as Administrator, the runner must also be elevated in Account B
(UIPI), the same rule as the mouse receiver.

### Game accounts (`accounts_*`, `game_account_id`)

HoYoverse PC clients remember the signed-in account in `HKCU` values whose names start with
`MIHOYOSDK_ADL_PROD_`. The runner can save a copy of them per account and write a saved copy back, **inside
the Windows account it runs in** (Account B). Keys (checked read-only on the target machine):

| `game_id` | Key under `HKCU` | Value prefix | Game process |
|---|---|---|---|
| `genshin_cn` | `Software\miHoYo\原神` | `MIHOYOSDK_ADL_PROD_CN_h` | `YuanShen.exe` |
| `hsr_cn` | `Software\miHoYo\崩坏：星穹铁道` | `MIHOYOSDK_ADL_PROD_CN_h` | `StarRail.exe` |
| `zzz_os` | `Software\miHoYo\ZenlessZoneZero` (fallback `Software\Cognosphere\ZenlessZoneZero`) | `MIHOYOSDK_ADL_PROD_OVERSEA_h` | `ZenlessZoneZero.exe` |
| `petit_cn` | `Software\miHoYo\星布谷地` | `MIHOYOSDK_ADL_PROD_CN_h` | `PetitPlanet.exe` |

- **Capture** copies every value with that prefix (name, registry type and bytes). If there is none yet, sign
  in to the game once first. Capturing the same sign-in again refreshes the saved copy.
- **Storage**: `%LOCALAPPDATA%\MiniDesk\game-accounts.json` of the runner's account, saved atomically. The
  values are DPAPI CurrentUser ciphertext (`CRYPTPROTECT_UI_FORBIDDEN`, entropy derived from
  `MiniDesk/GameAccount/v1`, the same as MiniDesk's local mode, which uses the same file format). A SHA-256
  fingerprint of the values marks which saved account is signed in now.
- **Switch** refuses while the game runs in this session ("Close the game before switching accounts"). It
  writes the saved values and removes other values with the same prefix; nothing else in the key changes.
- **What leaves the runner**: id, game, label, timestamps and "active" only. Registry values, ciphertext and
  fingerprints are never sent or logged.
- **In a queue**: a step with `game_id` and `game_account_id` switches before the tool starts. If the game is
  running, it is closed first when `stop_game_after_run` is true; otherwise, or if it will not close, the step
  is FAILED and nothing is written. The log says `Switched <game_id> account to '<label>'`.
- **Rolling refresh after PASS** (Phase 7A): HoYoverse clients rotate the saved login token, so an old snapshot
  can stop working after 2–3 days. When a step with `game_account_id` ends **PASS**, after the game was closed,
  the runner reads the live values. It replaces that account's saved copy **in place** (same `id` and label,
  so bound tasks keep working) only when all of these hold:
  - the game is no longer running;
  - the values changed;
  - they do not belong to a different saved account.
  The log says `Refreshed saved account snapshot '<label>'`. FAILED, TIMED_OUT, CANCELLED and SKIPPED steps,
  and steps whose switch failed, never refresh. A refresh error is logged as one line and never fails the step.
  A switch never writes to the store.
- **`accounts_refresh`** (`accountId`) → `account_saved`. This is the explicit "Update snapshot": after you sign
  in to that account again by hand, it overwrites the saved copy with the current sign-in, keeping `id`, label
  and `createdAt`. It is refused with `duplicate_login` when the current sign-in is already saved as a
  different account, and with `no_login` when nobody is signed in. Older runners answer `unknown message
  type`, and MiniDesk then asks you to update and restart the runner.

### Start it when Account B signs in (Task Scheduler)

1. Sign in as **Account B**, open Task Scheduler and choose **Create Task…**.
2. On the **General** tab, set the user to Account B and choose **Run only when user is logged on**. The
   tools need the interactive desktop. Tick **Run with highest privileges** only if the tools run
   elevated.
3. On the **Triggers** tab, add **At log on** of Account B.
4. On the **Actions** tab, add **Start a program**:
   - **Program:** the full path to `python.exe`;
   - **Arguments:** `C:\Tools\daily-orchestrator\orchestrator.py --serve --token-file "%USERPROFILE%\minidesk-runner.token"`;
   - **Start in:** `C:\Tools\daily-orchestrator`.
5. On the **Settings** tab, untick **Stop the task if it runs longer than…**.

The same task from an elevated PowerShell **in Account B** (adjust the paths):

```powershell
$action  = New-ScheduledTaskAction -Execute "C:\Python312\python.exe" -Argument 'C:\Tools\daily-orchestrator\orchestrator.py --serve --token-file "%USERPROFILE%\minidesk-runner.token"' -WorkingDirectory "C:\Tools\daily-orchestrator"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName "MiniDesk Task Runner" -Action $action -Trigger $trigger -Settings $settings -RunLevel Limited
```

Use `-RunLevel Highest` instead of `Limited` only for elevated tools. The trigger only *starts the
runner*. Nothing runs until you press **Start queue** or **Run step** in MiniDesk: there is no
scheduler or timer.

## Tests

```powershell
cd MiniDesk   # from the repository root
python -m unittest discover -s ..\tools\daily-orchestrator\tests
```

The tests cover:

- config validation,
- dry-run planning (nothing launched, no log folder created),
- `--only`,
- serial order with game stop and cooldown,
- failure and timeout handling,
- `stop_on_failure`,
- the JSON and console summary,
- the run lock,
- launcher resolution by file type,
- Job Object tree cleanup (skip; a helper left behind is waited for, then closed at the timeout),
- launchers: the step waits for the tool a launcher started; a game left running does not stall the
  step and is closed gracefully before the job is closed (or kept with `stop_game_after_run: false`),
- output decoding: UTF-8 and GBK / GB18030 Chinese lines from pipes and log files, raw bytes kept in logs,
- game accounts with a fake registry and fake DPAPI (plus one in-memory DPAPI round trip): capture, list,
  active fingerprint, switch, rename, delete, refusal while the game runs, the pre-step switch, in-place
  refresh (duplicate guard) and the rolling refresh after PASS only,
- every `accounts_*` command over loopback TCP, including the refusal while a queue runs,
- `log_pattern` on stdout and stderr and on an appended log file (stale lines ignored, rotation),
- skip and stop of a queue,
- `--serve` authentication (wrong token, wrong version, silence), streaming, concurrent-run
  rejection, invalid queues, disconnect and reconnect, and the loopback-only host check.

The process tests start short-lived `python -c` child processes, never a game.

## Verification status

- **Automated:** the unit tests and the CLI dry-run against the example config.
- **Not verified here:** `--serve` across two real Windows accounts, live runs of BetterGI, March7thAssistant and ZZZ-OneDragon, and closing the
  real game processes. Do these yourself:
  1. Run `--dry-run` with your real paths. It should show no WARNING lines.
  2. Run `--only hsr` (or any single step) once and watch it through to the end.
  3. Check that the step's `.stdout.log` is non-empty and that the summary status matches what
     happened.
  4. Check that the game closed and that games in other RDP sessions kept running.
  5. Only then run all steps.
