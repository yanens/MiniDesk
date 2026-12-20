# Changelog

## 0.6.1 — 2026-12-20: Rolling game-account snapshot refresh and "Update snapshot" (Phase 7A)

**Fixed: saved HoYoverse sign-ins expiring after 2–3 days**
- The games rotate the login token in `MIHOYOSDK_ADL_PROD_*`, so an old snapshot stopped working.
- When a task bound to a game account ends **PASS** and the game is closed, the companion runner (and local mode) reads the current sign-in. It replaces that account's saved snapshot **in place**, keeping the same id and name, so bound tasks keep working. This happens only when all of these hold:
  - the game is closed;
  - the values changed;
  - they do not belong to a different saved account.
- The step log says `Refreshed saved account snapshot '<name>'`. Values, ciphertext and fingerprints are never logged or sent.
- FAILED, TIMED_OUT, CANCELLED and SKIPPED steps, and steps whose account switch failed, never refresh.
- A refresh error is one log line and never fails a PASS step. Switching an account never writes to the store.

**New: Update snapshot (Game accounts tab)**
- After you sign in again by hand, **Update snapshot** overwrites the selected account with the game's current sign-in, keeping its id and name. Before, this created a duplicate account and every bound task had to be edited.
- It is refused when the game is signed in to a different saved account, so account A can't be overwritten with account B.
- Works through the companion runner (`accounts_refresh`, new capability `accounts_refresh`) and in local mode.
- A runner from before 7A gets a clear "update and restart the companion runner" message.

**Compatibility:** `game-accounts.json` stays schema 1, with the same records and fields.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 299 + 6. New: in-place refresh, the duplicate guard, refresh-only-when-changed, local-mode refresh after PASS but not after FAILED, `accounts_refresh` over loopback including the old-runner message, and the **Update snapshot** button in both themes.
- Python tests: 89 + 19. New: refresh, the refresh-if-changed guards, the orchestrator hook for PASS against FAILED / TIMED_OUT / CANCELLED / SKIPPED / failed switch, refresh errors that keep PASS, no secret leaks, and `accounts_refresh` over `--serve` including `queue_running` and `duplicate_login`.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- `CompositionTests.cs` is unchanged.
- Locales: 411 keys each.
- Not tried against a real game: whether the live games keep a sign-in alive across days with the rolling refresh.

## 0.6.0 — 2026-12-15

First full release combining the P5 standard multi-connection RDP workbench and the complete Phase 6 feature set (6A–6F):

- **Fluent 2 UI & Standalone RDP Windows (6D / 6E):**
  - Replaced the 5-page sidebar with a compact 48 px top bar (quick connection pill, switcher, Edit/More/New, Start/Skip/Stop queue, Settings) over a full-height task workspace.
  - Right-hand 3-tab workspace defaults to **Execution log**, alongside **Task settings** and **Game accounts**.
  - Every RDP connection opens in its own standalone window with a 6 px / 1 px narrow frame (0 in fullscreen) and a 3-choice close prompt (**Minimize (keep running)**, **Disconnect**, **Cancel**) supporting background rendering with `RemoteDesktop_SuppressWhenMinimized = 2`.
  - Dedicated **Connection editor** and 3-tab **Settings** window (General, Logs & Diagnostics, Updates & About) in Light, Dark, and System themes across `zh-CN`, `ja-JP`, and `en-US` (405 keys in parity).
- **Manual Task Queue & Companion Runner (6A / 6B / 6C):**
  - Manual sequential runner for BetterGI, March7th Assistant, ZZZ OneDragon, MaaPetit, and custom scripts (`tools/daily-orchestrator/orchestrator.py --serve` on loopback `127.0.0.1:28766` with Job Object process-tree cleanup, UTF-8/GBK decoding, and `process_exit` / `log_pattern` completion).
  - Duplicate tasks for running multiple accounts of the same game; DPAPI-protected game account capture and automatic pre-step switching (`genshin_cn`, `hsr_cn`, `zzz_os`, `petit_cn`).
- **3D Mouse Bridge & Configurable Hotkey (P5 / 6F):**
  - Foreground-only Raw Input capture streaming relative mouse deltas to `tools/mouse-receiver`, plus remote system-key forwarding (`Alt+Tab` / `Win`) and toolbar **Remote keys** (`SendKeys`).
  - Global configurable 3D Mouse toggle shortcut in **Settings › General › Shortcuts** (default **`Alt+F12`**) with interactive key recorder, conflict warning, live apply, and toolbar label display.
- **Packaging & Release Metadata:**
  - Unified `0.6.0` version across `Directory.Build.props`, `ProductViewModel`, `app.manifest`, `MiniDesk.iss`, release metadata scripts, and `.github/workflows/release.yml`.

### Detailed Phase 6 milestones (included in 0.6.0)

#### Phase 6F (2026-12-15) — Configurable 3D mouse shortcut (default Alt+F12)

**Changed: 3D mouse toggle shortcut**
- The shortcut is no longer fixed to Ctrl+Alt+G. It is set in **Settings › General › Shortcuts** and defaults to **Alt+F12**.
- The recorder box: click it and press the new shortcut. Esc cancels, Backspace or Delete clears it. **Default (Alt+F12)** and **Clear** buttons sit beside it.
- Only safe combinations are accepted:
  - F1–F12, except Alt+F4, F11 alone (fullscreen) and F12 alone (reserved by Windows);
  - letters, digits and `` ` - = [ ] `` only with Ctrl or Alt;
  - never the Win key.
- Saving applies the new shortcut to every open remote desktop window at once.
- The shortcut still works only while a remote desktop window is the active window. Ctrl+Alt+Left/Right still always leaves 3D mouse capture.

**New: the toolbar shows the shortcut**
- The 3D mouse button in the remote desktop toolbar and the fullscreen bar now reads "3D Mouse (Alt+F12)", and its tooltip names the shortcut.
- If another program already owns the shortcut, the tooltip says so, and the log gets one warning line with the Win32 error. It used to fail silently.

**Settings file:** `settings.json` stays schema 3.
- A file without `"shortcuts"` loads with Alt+F12.
- An empty value means no shortcut.
- An invalid value fails validation.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 295 + 6, including new hotkey parsing and settings round-trip tests, real `RegisterHotKey` arm, switch and conflict tests, and recorder and toolbar checks in both themes.
- Python tests: 79 + 19.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- `CompositionTests.cs` is unchanged.
- Locales: 405 keys each.
- Not tried in the running app: pressing Alt+F12 in a live RDP window.

#### Phase 6E (2026-12-15) — Execution log tab, account picker fix, minimize and keep running

**Changed: Tasks page**
- The run log moved from the bottom pane into the right-hand tabs as the first, default tab, **Execution log**. The task list and the log now use the full height.
- The tabs are **Execution log**, **Task settings** and **Game accounts**.
  - Starting a queue or a step shows **Execution log**.
  - **Add** and **Duplicate** show **Task settings**.
  - Selecting a task keeps the current tab.
- The log scrolls to the newest line as lines arrive and when you return to the tab. **Copy** and **Clear display** are in its header.
- The bottom log splitter and the collapse button are gone. `logPaneHeight` in `tasks.json` still loads and is saved unchanged.
- **Task settings** now uses the full tab width instead of a centered column.

**Fixed: the game account picker was blank after accounts loaded**
- The task list showed `Tool · yan`, but the picker was empty.
- Cause: when the account list arrived, the picker's placeholder entry "Unknown (id)" was removed and a new entry was added. WPF then lost the selection.
- Entries are now matched by id and renamed in place, also on language change. The picker shows the account name, and the task does not look edited.

**New: Minimize (keep running) for remote desktop windows**
- Closing a connected remote desktop window now offers three choices:
  - **Minimize (keep running)** (default): the session stays connected and keeps rendering, so background game automation continues. This needs `RemoteDesktop_SuppressWhenMinimized = 2` on this PC.
  - **Disconnect**: pauses the remote graphics.
  - **Cancel**.
- Neither choice signs out the remote account.
- Minimizing leaves fullscreen first and always releases the 3D mouse. Clicking the connection pill in the top bar restores the window.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 251 + 6. The account test reproduces the live race: placeholder first, then the label `yan`, with the same selected entry and no unsaved edit. With the old remove-and-add update it fails.
- Python tests: 79 + 19.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- `CompositionTests.cs` is unchanged.
- Locales: 389 keys each.
- Not tried in the running app: the minimize prompt and live RDP rendering while minimized were not tested.

#### Phase 6D (2026-12-15) — Fluent UI overhaul (no sidebar, top bar, standalone windows)

**Changed: main window**
- The left sidebar and its five pages (Workbench, Connections, Tasks, Logs, Settings) are gone. The main window is a 48 px top bar above the task queue.
- Top bar, left: MiniDesk icon and name, then the quick connection strip:
  - a pill with a status dot and the connection name (click: open its window and connect);
  - a connection switcher (shown with more than one connection);
  - **Edit**, **More** (Disconnect, Duplicate, Set as Default, Delete) and **New**.
- Top bar, right: **Start queue**, **Skip**, **Stop**, and **Settings**.
- Tray: **Settings** opens Settings › General, the logs item opens Settings › Logs & Diagnostics, **Connect default** opens the default connection's own window.
- The first task is selected when the queue loads; it does not count as an unsaved edit.

**Changed: remote desktops always open in their own window**
- Each connection has one standalone window (its own taskbar entry, no owner). There is no embedded desktop and no move between tab and window, so the **Return** button is gone.
- Kept: the 6 px / 1 px frame (none in fullscreen), scaling menu, remote keys, 3D mouse, view-only, F11/Esc fullscreen, reconnect/disconnect, saved window position and the logon screen display.
- Closing the window (X) asks first when connected, then disconnects. It never signs out the remote account.

**New: connection editor and Settings window**
- **Edit** / **New** open a connection editor (640×660, resizable). Cards: General & Endpoint, Credentials, Display, Input & Audio, 3D Mouse Bridge, Security. **Save** stays at the bottom; the editor closes only after a valid save. Cancel/Esc ask before dropping changes.
- **Settings** is one window with three tabs:
  - **General**: theme, language, window behavior, startup.
  - **Logs & Diagnostics**: log options, the live log viewer, open the log folder, export diagnostics.
  - **Updates & About**: version, updates, system information.
- The sidebar option "expanded navigation" is no longer shown. It stays in `settings.json` so existing files load and save unchanged.

**Changed: Tasks**
- The task status is a tinted pill: green done, blue running, red failed or timed out, grey ready.
- The log pane is 200 px high by default (still 72–480 px, collapsible). A new **Copy** button copies the whole task log.
- Game account names load in the background after a successful **Test connection**, and when a companion-runner queue starts or ends.
- New BetterGI tasks finish when BetterGI prints `一条龙和配置组任务结束` (completion: log pattern, no log file). Saved tasks in `tasks.json` are not changed.

**Changed: look**
- Darker dark theme; tinted badge colors in both themes; 6 px corners; 32 px controls; 28 px toolbar controls.
- Texts for the removed pages were deleted and new ones added; English, Chinese and Japanese have the same 388 keys.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 251 + 6. They now check the top bar layout, the standalone window frame, the editor and Settings windows in both themes, the BetterGI template and the 200 px default.
- Python tests: 79 + 19.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- `CompositionTests.cs` is unchanged.
- Not tried in the running app: no live RDP connection or game run was made.

#### Phase 6C (2026-12-13) — Tasks page layout, Tool config removed

**Fixed: "Discard unsaved changes?" appeared after selecting a task without editing it**
- Cause: the account picker got a new list on every refresh. WPF then set its selection to empty, which cleared the task's account in the editor, so the task looked edited.
- The account list is now one collection updated in place. While the editor loads a task, writes from the pickers are ignored, and an empty selection never counts as a choice.
- The "changed?" check now ignores whitespace, letter case in ids and process names, and empty list entries.

**Removed: Tool config tab**
- The Tasks page now has two tabs: **Task settings** and **Game accounts**.
- Removed the editor, its service in MiniDesk and in the companion runner (`tool_config.py`), the `config_read` / `config_save` / `config_restore` commands, the `tool_config` capability and the unused texts.
- `configPath` in existing `tasks.json` files still loads and is saved unchanged; it is only hidden from the form.

**Changed: Tasks page layout**
- The run log has its own card. Drag the bar above it to resize it (72–480 px); the height is saved in `tasks.json` as `logPaneHeight` (default 160). **Collapse** folds the log to its header; it opens again when a queue or step starts.
- Drag the bar between the task list and the tabs to resize the list (220–460 px).
- The task list is a card: a **Task queue** header with **Reset today**, and one row of buttons at the bottom.
- **Save**, **Revert**, **Apply template** and **Run step** stay visible at the bottom of **Task settings** while the form scrolls.
- Queue and companion runner settings are in a collapsible section. It opens by itself while the runner has no token.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 251 + 6 (Integration includes a check that selecting saved tasks with accounts never looks edited).
- Python tests: 79 + 19 (79 after the Tool config tests were removed). The two encoding tests no longer depend on `PYTHONIOENCODING` / `PYTHONUTF8` being unset in the shell; the suite passes with and without them.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- The new layout was not tried in the running app.

#### Phase 6B fix (2026-12-13) — several accounts of one game

**Fixed: adding a second task for the same game could overwrite the first one**
- Clicking another task while a new task was unsaved silently dropped the draft. A later **Save** then changed the task that was selected instead. Now, switching tasks, choosing **Add** or choosing **Duplicate** with unsaved changes asks before discarding them.
- **Add** now:
  - opens the **Task settings** tab;
  - numbers the name if it is taken (`原神 (BetterGI) 2`);
  - copies the working folder from an existing task of the same tool, and its config path if that was customized.
- Validation and save errors now also appear in red right under **Save**, not only in the status line at the bottom.

**New: Duplicate** (task list toolbar)
- Saves a copy of the selected task right below it, keeping the folder, executable, arguments, game processes, timeouts and config path.
- The copy gets a new id from the same stem (`genshin` → `genshin-2` → `genshin-3`; duplicating `genshin-2` gives `genshin-3`) and a numbered name.
- Its account is left empty on purpose, so the same account is never run twice by accident.

**New: account on each task row**
- The task list shows the bound account after the tool, for example `BetterGI · 大号`.
- Labels refresh when accounts load or are saved, renamed or deleted. If any task has an account, the list is fetched once in the background at startup; an offline runner only leaves a note in the Game accounts tab.

**Verification**
- Release build with `-warnaserror`: 0 warnings, 0 errors.
- .NET tests: 254 + 6.
- Python tests: 89 + 19.
- `Check-Source.ps1` and `Verify-Icons.py` pass.
- The new behaviour was not clicked through in the running app.

#### Phase 6B (2026-12-13) — game accounts and tool settings

**New: Game accounts** (Tasks → **Game accounts** tab, and `accounts_*` in the companion runner)
- Save the account a game is signed in with, then switch between saved accounts. Supported: `genshin_cn`, `hsr_cn`, `zzz_os`, `petit_cn`.
- This works on the HKCU `MIHOYOSDK_ADL_PROD_*` values (checked read-only on this machine):
  - Genshin: `miHoYo\原神`;
  - Star Rail: `miHoYo\崩坏：星穹铁道`;
  - Petit Planet: `miHoYo\星布谷地`;
  - ZZZ: `miHoYo\ZenlessZoneZero`, with `Cognosphere\ZenlessZoneZero` as a fallback (the spec said Cognosphere, but the sign-in is under miHoYo here).
- The values stay in the Windows account that runs the games (Account B through `orchestrator.py --serve`, or this account in local mode). They are kept in `%LOCALAPPDATA%\MiniDesk\game-accounts.json` as DPAPI ciphertext (`MiniDesk/GameAccount/v1`), saved atomically. The runner and MiniDesk use one shared file format.
- Only id, game, label, dates and "active" are sent or shown. "Active" comes from a SHA-256 fingerprint of the values, and the fingerprint never leaves the store. Registry values, ciphertext and fingerprints are never sent over TCP or logged; the diagnostics redactor also hides them.
- Switching is refused while the game runs ("Close the game before switching accounts").
- **Task settings:** the account field is now a list ("Don't switch (keep the current account)" by default). With an account chosen, both runners switch to it before the tool starts:
  - a running game is closed first only when the task may close the game;
  - otherwise the step fails and nothing is written;
  - the log names only the label.

**New: Tool config** (Tasks → **Tool config** tab, and `config_*` in the companion runner)
- Reads and edits the task's real config file: quick settings plus a searchable full editor.
- Quick settings are offered only for keys that exist in the file:
  - BetterGI (12): `User/config.json` and `User/OneDragon/*.json`;
  - March7th (8);
  - ZZZ OneDragon (8 `app_list` entries);
  - MaaPetit (6).
- **Guards:**
  - the file must be inside the working folder, be `.json` / `.yaml` / `.yml`, and be at most 512 KB;
  - it is read-only while the queue or the tool runs;
  - every save first writes `<file>.minidesk.bak`, then replaces the file atomically; **Restore backup** puts the backup back.
- JSON saves keep untouched keys, indentation, CRLF and BOM. YAML is edited line by line, so comments, including Chinese ones, survive. Standard library only, no new packages.

**Protocol (still version 1)**
- `auth_ok` / `pong` list `capabilities` (`queue`, `job_object`, `log_pattern`, `accounts`, `tool_config`).
- New commands: `accounts_list` / `capture` / `switch` / `rename` / `delete` and `config_read` / `save` / `restore`. Changes are refused with code `queue_running` during a run.
- `"role":"rpc"` connections never take over a running queue's event stream. MiniDesk uses one short-lived rpc connection per call and makes none while it is following a run.
- The message limit is now 1 MiB on both sides. `MaxLogLine` is unchanged.

**Changed**
- The ZZZ OneDragon template's config path is now `config/01/one_dragon/_group.yml`, the real daily-task file. The hotfix entry below still shows the old path. Saved tasks are not changed.
- Fixed a stale Python test that still expected three example steps. The hotfix's report of "58 OK" was wrong: that test failed once the fourth example (MaaPetit) was added.

**Verification**
- Automated gates only:
  - Release build: 0 warnings;
  - .NET tests: 251 + 6;
  - Python tests: 89 + 19;
  - `Check-Source.ps1`, `Verify-Icons.py` and the example dry-run.
- Tests use a fake registry and temporary folders; one DPAPI round trip runs in memory only. No real game account was captured or switched, and no live tool run was done.

#### Phase 6A hotfix (2026-12-13) — first live test

**Fixed: a BetterGI task stayed "Running" and never started the game**
- The template had no arguments, so BetterGI only opened its window. All four templates now carry launch settings checked (read-only) against the installed tools and OK-Manager's queue definitions:
  - **BetterGI:** `BetterGI.exe startOneDragon`, game `YuanShen.exe`.
  - **March7th Assistant:** `March7th Assistant.exe main --non-interactive --after-finish Exit`, `StarRail.exe`, config `userdata/config.yaml`.
  - **ZZZ OneDragon:** `OneDragon-RuntimeLauncher.exe --onedragon --close-game`, `ZenlessZoneZero.exe`, config `config/one_dragon.yml`.
  - **MaaPetit:** `MaaPetit.exe --autostart --quit-after-run`, `PetitPlanet.exe`, config `config/mxu-MaaPetit.json`. It now closes the game afterwards.
- **New: Apply template defaults** (task editor). It fills an existing task with its tool's recommended executable, arguments, completion and game process, keeping the folder, name, timeout and account. Nothing is saved until **Save**. Saved tasks in `tasks.json` are never changed automatically.

**Fixed: Chinese text in the run log showed as mojibake**
- Both runners decode each output line as strict UTF-8 first, then fall back to the Windows ANSI code page (GBK / CP936 on Chinese Windows).
- Tools also get `PYTHONIOENCODING=utf-8` and `PYTHONUTF8=1` unless those are already set.
- Step log files keep the tool's bytes unchanged. Local mode uses the in-box `CodePagesEncodingProvider`, so there is no new package.

**Fixed: companion runner launcher and game lifecycle (`orchestrator.py`)**
- A launcher that starts the real tool and exits no longer ends the step or kills the tool: the step waits until no non-game process is left in its Job Object.
- A game still running after the tool finished no longer holds the step until the timeout.
- With `stop_game_after_run` the game is closed gracefully *before* the Job Object is closed. Without it, the game is released from the job and keeps running.
- Timeout, skip, stop and pattern matches still close the whole tree.
- Changed test: a helper left behind is now waited for and closed at the timeout. Before, it was killed as soon as the root process exited.

**Notes**
- **BetterGI** exits after One-Dragon only if its One-Dragon profile's completion action (完成后操作) is set to exit. That profile is currently empty on this machine.
- **Local mode** still does not follow processes that outlive the launched root process.
- **Verification:** automated gates only. No live run of any tool was done here.

#### Phase 6A (2026-12-13) — manual task queue

**New: Tasks page (计划执行), between Connections and Logs**
- A manual queue of game automation tools that run one at a time.
  - **Nothing is scheduled.** A run starts only from **Start queue** (all enabled tasks, in order) or **Run step** (the selected task). There is no timer, cron or wall-clock trigger.
  - **Templates:** BetterGI (Genshin CN), March7th Assistant (HSR CN), ZZZ OneDragon (Global), maapetit, and a custom script. You browse to the paths; nothing is bundled or downloaded.
  - **Editing:** add, edit, enable or disable, move up or down, delete.
  - **Per-task settings:** working folder, executable (`.exe` / `.bat` / `.cmd` / `.ps1` / `.py`), arguments one per line, timeout, cooldown, closing the game afterwards (this session only), and the reserved config path and game account ID.
  - **Completion:** process exit, or a log pattern (a regex matched on stdout/stderr or on lines appended to a log file after the step starts).
  - **While a run is active:** live status badges and elapsed time, a run log capped at 1000 lines, and **Skip current** / **Stop**. Editing is locked during a run.
  - **Done today:** tasks that pass are marked done for the local date. **Skip tasks already done today** (on by default) and **Reset today** control reruns.
  - **Auto view-only (optional):** the bound connection's session is set to view-only while the queue runs. It is restored in `finally`, only if the queue set it; a session you had already made view-only is never unlocked.
- **Two ways to run:**
  - **Companion runner (default).** `tools/daily-orchestrator/orchestrator.py --serve` runs inside the target account (Account B), next to the 3D mouse receiver. MiniDesk connects over loopback TCP 127.0.0.1:28766 (JSON-Lines protocol v1).
  - **Local.** The tools run in MiniDesk's own account and session, using the managed `System.Diagnostics.Process` and `Kill(entireProcessTree)`.
- **Persistence:** `%LOCALAPPDATA%\MiniDesk\tasks.json` (schemaVersion 1).
  - It is written atomically. A corrupt file is kept, and copied to `tasks.json.corrupt-*.bak`.
  - At most 20 tasks; validation mirrors the orchestrator, so a saved queue is always accepted by it.
- **Runner token:** stored only as DPAPI CurrentUser ciphertext under `CredentialVault.TaskRunnerTokenPurpose` (`MiniDesk/TaskRunnerToken/v1`).
  - It is decrypted into a `char[]` only to compute its SHA-256, then zeroed. Only the hash is sent.
  - Diagnostics redact `encryptedRunnerToken`, `encryptedToken` and `tokenHash`. The diagnostic export includes a sanitized task summary: counts, modes and statuses only, with no paths or names.
- **Navigation:** Tasks is sidebar index 2, so Logs moved to 3 and Settings to 4. The tray's Settings and Logs entries follow the new indices.
- **No new P/Invoke in MiniDesk.** `CompositionTests.ProductDeclaresNoHookInjectionOrCrossSessionNativeCalls` is unchanged and green.

**daily-orchestrator**
- **Job Objects.** Every step runs in its own Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
  - Termination is a graceful `taskkill /PID /T`, then after `kill_grace_seconds` `TerminateJobObject`. If no job can be created, it falls back to `taskkill /T /F`.
  - Helpers a tool leaves behind are closed when the step ends.
- **Launchers by file type, without `shell=True`:** `.exe`, `.bat` / `.cmd` (`cmd.exe /c`), `.ps1` (`powershell.exe -NoProfile -ExecutionPolicy Bypass -File`), `.py` (the current interpreter). Any other type fails the step.
- **`log_pattern` completion:**
  - matches on stdout/stderr lines (UTF-8, invalid bytes replaced), and/or on lines appended to `completion_log_path` after the step starts, polled about every 0.5 s;
  - stale lines are ignored, and reading restarts if the file rotates;
  - on a match the step is PASS ("matched completion pattern"), then the tree is closed and the game stopped.
- **New optional step keys** (`completion_mode`, `completion_pattern`, `completion_log_path`, `tool_type`, `game_id`, `config_path`, `game_account_id`) default cleanly. Existing configs, the CLI, `--dry-run`, `--only` and exit codes 0/1/2/3 are unchanged.
- **`--serve`:**
  - **Binding:** `--host` is loopback only; any other host is refused with exit code 2. Default port 28766.
  - **Token:** from `--token`, `--token-file` or `MINIDESK_RUNNER_TOKEN`. Otherwise a 32-character token is generated and printed once to the console, never to a log.
  - **Authentication:** the first line must be `{"type":"auth","version":1,"tokenHash":"<sha256 hex>"}` within 5 s, compared with `hmac.compare_digest`.
  - **Commands:** `ping`, `start_queue`, `skip_current`, `stop_queue`.
  - **Events:** `step_started`, `step_log` (lines capped at 2048 characters and 200 lines per second), `step_finished`, `run_finished`.
  - **Behaviour:** one queue at a time ("queue already running"). The run survives a client disconnect, and the client resumes following it after reconnecting.
  - **New status `CANCELLED`** for the step running when Stop was pressed.
- **README:** covers `--serve`, the token, Task Scheduler in Account B (next to the mouse receiver) and `log_pattern`.

**Fixed while testing**
- A skip requested immediately after `step_started` could be lost: the skip flag was cleared after the event was sent. Both runners now clear it before emitting `step_started`.

**Tests**
- **daily-orchestrator:** 48 tests, the 20 existing ones unchanged.
  - Job Object kill-on-close and tree cleanup.
  - Launcher resolution.
  - `log_pattern` on stdout, on stderr and on an appended file (stale lines ignored, rotation).
  - Skip and stop.
  - `--serve` authentication failures, streaming, concurrent-run rejection, invalid queues, disconnect and resume, controller replacement, oversized messages, and the loopback-only host check.
- **.NET:** 234 tests (Core 228, Integration 6).
  - `TaskQueueTests`: store, corrupt backup, validation, templates, done-today, the token hash vector shared with Python, the wire format, redaction, locale keys and navigation order.
  - `TaskRunnerClientTests` against an in-process mock runner: hash-only authentication, rejection, DPAPI purpose, streaming plus skip, busy/refused, reconnect and resume.
  - `LocalTaskQueueRunnerTests` with `cmd.exe` scripts: process exit, log pattern, a log file with a stale line, stop, skip, stop_on_failure, and bad inputs.
  - `WpfResourceTests` instantiates `TasksView` in both themes.
- **Locales:** 346 keys each, at parity.
- **Not verified here:**
  - `--serve` across two real Windows accounts;
  - live BetterGI / March7th / OneDragon / maapetit runs;
  - real game shutdown;
  - auto view-only on a live RDP session.

#### Remote system keys (2026-12-10)

**Fixed: Alt+Tab, Win and Win+D acted on this computer instead of the remote session**
- **Root cause.** `RawMouseCaptureControl` registered keyboard Raw Input (usage 0x01/0x06) to watch for Ctrl+Alt+G. Raw Input registrations are per process, so this replaced the RDP control's own registration whenever MiniDesk was in the foreground.
  - MiniDesk now never registers keyboard Raw Input. Mouse Raw Input is registered only while 3D capture is active.
  - Ctrl+Alt+G is now a `RegisterHotKey`. It is registered only while the bridge's window is the active foreground window, and removed on deactivate, view-only, disconnect and dispose.
  - If another program already owns Ctrl+Alt+G, registration fails quietly and the toolbar toggle still works.
  - Ctrl+Alt+Left/Right is handled by the RDP control's own `FocusReleased` event.
- **Focus chain**
  - `WindowsFormsHost.EnableWindowsFormsInterop()` is called at startup.
  - `TryFocusDesktop` selects the AxHost, UI-activates it (`OLEIVERB_UIACTIVATE`), then puts Win32 focus on `IHWindowClass`. Focus on the AxHost window itself no longer counts as "focused".
  - While the remote has focus, WPF access keys are scoped to the display host, so Alt+letter reaches the remote instead of MiniDesk's own buttons.
- **Settings apply on Reconnect.** Edits saved on the Connections page now take effect on the next connect or Reconnect without closing the tab. This covers keyboard hook mode, the Windows key, audio, clipboard and relative mouse. The controller applies them only while disconnected.
- **Keyboard hook mode 2 relabelled** as "only in native RDP full screen". It never activates in MiniDesk's borderless WPF full screen. A hint now recommends mode 1. The schema is unchanged and 0/1/2 still validate.
- **`EnableWindowsKey` read-back.** `AdvancedSettings2.EnableWindowsKey` is now read back after it is set, like `KeyboardHookMode`.
- **New diagnostic log line**, written once after login and on each focus transition (repeats suppressed):
  `RDP keyboard focus: hookMode=<n> winKey=<0|1> focusClass=<cls> containsFocus=<bool> rawKb=<none|cls:0xFLAGS>`.

**Remote Keys menu**
- A keyboard button in the tab toolbar, the detached window and the fullscreen bar sends these shortcuts to the remote session through `IMsRdpClientNonScriptable::SendKeys`:
  - Win
  - Win+Tab
  - Alt+Tab
  - Win+D
  - Ctrl+Shift+Esc
  - Ctrl+Alt+End
- It needs no local hook and no `SendInput`, and works with any keyboard hook mode.
- It is disabled while disconnected or view-only, and returns focus to the remote after sending.
- **Slot.** `SendKeys` is vtable slot 14 (after `NotifyRedirectDeviceChange` at 13), read from the type library in `C:\Windows\System32\mstscax.dll`, and called on the base interface.
- **Key data.** Each `plKeyData` entry is a `WM_KEYDOWN` `lParam`, as Microsoft documents it:
  - bits 0–15: repeat count (1);
  - bits 16–23: scan code;
  - bit 24: extended key (used for Win and End);
  - bit 29: Alt held;
  - bits 30–31: set to 1 on key-up.
- A disconnected control answers `E_FAIL` for any key count. The encoding has not been verified against a live session yet.

**Verification**
- Build: 0 warnings, 0 errors.
- 213 .NET tests pass (Core 207, Integration 6). New tests cover:
  - `RemoteKeySequenceTests`;
  - the type-library slot test;
  - real-control `SendKeys` HRESULTs;
  - profile refresh;
  - hotkey ownership with no keyboard Raw Input registered;
  - the Remote Keys menus in both themes.
- The reflection guard now also requires `RegisterHotKey` and forbids `GetAsyncKeyState` and `SetWinEventHook`.
- `Check-Source.ps1`, `Verify-Icons.py`, three-locale parity (227 keys) and the 19 receiver tests pass.
- **Not verified live:** Alt+Tab, Win and Win+D in a real 127.0.0.2 session, and the Remote Keys menu against a live server.

#### Live-test fixes + 3D relative mouse bridge (2026-12-09)

**Fixed after the live tests on 127.0.0.2**
- **The logon screen was hidden until `LoginComplete`.** A `prompt`-mode connection showed the black placeholder until winlogon timed out (`Disconnected=2`, `ExtendedDisconnectReason=12`).
  - The surface now appears on `TransportConnected`, sized to the viewport, and stays sized while you resize.
  - Clicks and keyboard focus reach the logon screen.
  - `transportConnected` resets on every connect, move, failure and disconnect.
  - Visual COM scaling stays deferred. `RdpActiveXHost.TrySetVisualScale` now also requires the new `IsLoginComplete`, because `Connected` is already non-zero during the logon screen.
- **The view-only lock could not be undone.**
  - `RdpSessionController.SetViewOnly` is now the only code that locks the ActiveX control. `DesktopDisplayHost.SetViewOnly` only mirrors the state for focus handling and restores focus on unlock.
  - Repeated locks never walk up to the parent container.
  - Unlocking re-enables saved handles that are still inside the control, plus every disabled descendant.
  - `ReplaceDisplayHost` (pop-out and return) carries the lock to the rebuilt control.
- Removed the temporary hotfix build at `artifacts/P5/preview`.

**3D relative mouse bridge (Phase 2)**

This is opt-in per connection. It exists because loopback RDP does not turn Raw Input or DirectInput game cameras; this was confirmed with both MiniDesk and `mstsc.exe`.
- **Protocol** (`MiniDesk.Core/Input/RelativeMouseProtocol.cs`):
  - Handshake: `"MDR1"` + SHA-256(token), compared in constant time, answered with `"MDOK"`.
  - Packets: fixed 20-byte little-endian frames.
  - Flags are limited to `AllowedMask` 0x19FF, so `MOUSEEVENTF_ABSOLUTE` can never be sent. Contradictory or out-of-range packets are rejected.
- **Receiver:** `tools/mouse-receiver/mouse_receiver.py` (Python 3.12 standard library only). You start it yourself inside the target account's session.
  - It binds to `127.0.0.1` by default and requires a token.
  - It serves one client at a time and closes unauthenticated clients after 3 s.
  - It releases every held button on disconnect.
  - It reports the session ID and whether it runs as Administrator. Elevated games need an elevated receiver because of UIPI.
- **MiniDesk host side**
  - `RelativeMouseClient`: TCP with `NoDelay`, a 3 s connect and handshake timeout, and a bounded `DropOldest` queue drained by a background writer.
    - The writer merges consecutive pure moves and keeps button and wheel events exactly in order.
    - When the socket stalls, moves are dropped first so button events are never lost.
  - `RawMouseCaptureControl`: Raw Input registered foreground-only (`dwFlags=0`) for the mouse and the hotkeys, plus `SetCapture`, mouse messages swallowed, a 4×4 `ClipCursor` box and a hidden cursor.
  - `MouseBridgeSession`: the fail-open coordinator. Capture ends on any of:
    - Ctrl+Alt+G or Ctrl+Alt+Left/Right;
    - `WM_CAPTURECHANGED`;
    - deactivate or minimize;
    - a tab or page switch, or view-only;
    - pop-out, return, disconnect or close;
    - a socket error;
    - the 250 ms foreground watchdog.

    Every path frees `ClipCursor` first, then releases capture and the mouse registration, sends button-up events, and closes the socket.
- **Profile:** optional fields `relativeBridgeEnabled`, `relativeBridgeHost`, `relativeBridgePort` and `encryptedBridgeToken` (DPAPI, purpose `MiniDesk/RelativeMouseToken/v1`).
  - Existing v1 files load unchanged with the bridge off.
  - `Duplicate` drops the token.
  - Diagnostics redact the token.
- **UI:** a "3D Mouse" toggle in the tab toolbar, the detached window and the fullscreen bar. It is mutually exclusive with view-only.
  - The Connections page has a bridge section with Set/Clear token.
  - Failures show an actionable error and are logged under `MouseBridge`.
  - The three locales have 216 keys each.
- **Guard test:** MiniDesk assemblies must declare no P/Invoke to `SetWindowsHookEx`, `OpenProcess`, token or `WTSEnumerateProcesses` APIs, or `SendInput`.

**Verification**
- Automated:
  - Build: 0 warnings, 0 errors.
  - 192 .NET tests pass (Core 186, Integration 6).
  - `Check-Source.ps1` and `Verify-Icons.py` pass.
  - Receiver: 19 tests. Orchestrator: 20 tests.
- **Not verified live:**
  - the logon-screen fix and the view-only unlock on a real 127.0.0.2 session;
  - the mouse bridge with a real 3D game.

  The steps are in README.md.

## 0.5.0-preview.1 — 2026-12-09 (P5, unsigned preview)

Standard multi-connection RDP workbench. Child Session is gone.

**Removed**
- The Child Session backend and its WTS/Win32 native helpers.
- The session state reader.
- The child mouse bridge (`--mouse-bridge`) and the raw mouse capture control.
- `ProfileStore` / `ProfilesView`, `IDesktopBackend` and `DesktopRuntime`.
- `artifacts/P4.1/dev-3dmouse`. Nothing in `archive/` was touched.

**Connections**
- New `connections.json` (`schemaVersion` 1) in `%LOCALAPPDATA%\MiniDesk`. It has strict validation and is written atomically (`.tmp` + WriteThrough + `Flush(true)` + `File.Move`).
- A corrupt file is preserved and copied to `.corrupt-*.bak`, then defaults are loaded. The legacy `profiles.json` is never read, overwritten or deleted.
- Saved passwords are stored only as DPAPI `CurrentUser` ciphertext with per-purpose entropy (`CredentialVault`).
- A password is decrypted only inside `Connect()` and passed to `IMsTscNonScriptable.ClearTextPassword` as a BSTR, then zeroed. Passwords are never logged or exported. The diagnostic redactor also masks `encryptedPassword`.
- `Duplicate` never copies credentials.

**RDP engine**
- `RdpActiveXHost` (MsRdpClient10) configures these settings:
  - server and port;
  - user and domain;
  - CredSSP, AuthenticationLevel and the credential prompts;
  - KeyboardHookMode, EnableWindowsKey, AudioRedirectionMode and RedirectClipboard;
  - RelativeMouseMode, with readback.
- A view-only lock that disables the input window and the AxHost.
- The stability guards are kept: no ZoomLevel or SmartSizing change while disconnected; FocusReleased (23) and MouseInputModeChanged (26).
- New `RdpSessionController`, a per-connection `ISessionBackend`.
- New `SessionPool`. Each connection is deduplicated by Id, has a capacity limit, and has its own manager, resolution, resize, presentation and view-only state.

**Workbench UI**
- Tab strip and grouped launcher cards, with a toolbar and status bar for each connection.
- Several detached `DesktopWindow`s at once. Moving a connection between the main window and a detached window disconnects, waits 1 s, creates a fresh ActiveX host, then reconnects once.
- New Connections page with draft editing, a loopback hint, and saving or clearing a DPAPI password.
- Immersive fullscreen with an auto-hiding floating bar.
- Dark DWM title bar.
- Tray actions: connect default, disconnect all.
- The zh-CN, en-US and ja-JP catalogs are kept in sync (190 keys).

**Daily orchestrator**
- New standalone tool in `..\tools\daily-orchestrator`, using the Python 3.12 standard library only.
- It runs external tools serially, with timeouts, logs and a JSON summary. No third-party code is copied.

**Fixes**
- `DiagnosticRedactor.Sanitize` no longer throws on objects nested in arrays.

**Verification**
- Automated:
  - `dotnet build -c Release -warnaserror` gives 0 warnings and 0 errors.
  - 129 tests pass (Core 125, Integration 4). These include the real MsRdpClient10 readback and the WPF dark and light templates.
  - `Check-Source.ps1` and `Verify-Icons.py` pass.
  - The 20 orchestrator unit tests pass.
- **Not verified on a real machine:**
  - live `127.0.0.2` multi-account connections;
  - view-only during a live session;
  - 3D RelativeMouseMode in a game;
  - pop-out with live sessions;
  - live orchestrator runs with the real tools.

  The steps are in README.md.

## 0.4.1-preview.3 — 2026-11-21

- Defer visual COM mutations until the child has completed login; prevent the native ZoomLevel crash during Checking.
- Preserve the mutually exclusive zoom/SmartSizing state across disconnect and reconnect.
- Add a real disconnected AxHost regression; 93 tests pass. Real initial connect and same-session reconnect verified.

## 0.4.1-preview.2 — 2026-11-20

- Restore remote Windows shortcuts with KeyboardHookMode=1 and verified COM readback before connect.
- Stop intercepting F11/Escape in the RDP content; keep MiniDesk shortcuts scoped to local UI focus.
- Preserve Child Session identity, display modes and logoff protections. Reconnect to apply the keyboard policy.

## 0.4.1-preview.1 — 2026-11-20

- Fluent dictionaries and palettes, consistent controls, original SVG/PNG/ICO and tray-state icons.
- Session-driven home/progress/connected layouts; compact profiles, searchable logs and navigation preference.
- Fix delayed template token lookup and ComboBox display; real WPF regression in both themes.
- Build and 92 tests pass; real startup, theme/language switching, Session 2 connection/disconnect observed. See docs/P4.1-Test-Report.md for remaining acceptance work.

## 0.4.0-preview.1 — 2026-11-20

- Remove Agent, cross-account command IPC and remote process/application management; migrate profiles to schema 2 while preserving desktop identity and preferences.
- Four-page WPF shell, one shared Child Session, detached display and explicit disconnect/reconnect when moving its single ActiveX host.
- Fit, Actual, Fill and Dynamic modes; physical-pixel layout, confirmed remote resolution, debounced resizing and checked ActiveX zoom.
- Real Windows 11 connection, same-session pop-out/return and dynamic-resolution verification; 91 automated tests pass.
- Native RDP focus still prevents reliable F11 handling. Use the fullscreen button. Mixed-DPI and extended lifecycle testing remain outstanding.

See docs/P4-Test-Report.md and docs/P4-Known-Issues.md. Unsigned preview; not full production acceptance.

## 0.3.0-preview.1 — 2026-11-19

Unsigned local preview; not a signed public production release.

- Five-page WPF shell, per-user single instance, tray, explicit per-user startup and window close policy.
- Runtime Simplified Chinese, Japanese and English; light, dark, system and high-contrast brushes.
- Versioned atomic settings migration, asynchronous logs, optional Agent, resume identity recheck.
- Stable-channel GitHub release check, local redacted diagnostics and self-contained publishing scripts.
- Preserve native Child Session and cross-account IPC security from P1. No P2 acceptance evidence was present.

See docs/P3-Test-Report.md for verification and release blockers.
