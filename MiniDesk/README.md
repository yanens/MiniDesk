# MiniDesk

MiniDesk is a standard multi-connection RDP workbench and manual game-daily task queue manager for Windows 11 x64, built on .NET 10 and WPF.

Current version: **0.6.1**.

Typical targets:

- multiple local Windows accounts at `127.0.0.2:3389`;
- LAN machines;
- local virtual machines.

MiniDesk is strictly a client and never modifies Windows system files or policies:

- It never modifies `termsrv.dll` or any other system DLL.
- It never installs RDP Wrapper or system patches.
- It never installs global keyboard/mouse hooks (`WH_*_LL`), never performs cross-session process/token injection, and never elevates itself.

You prepare and maintain the host-side multi-session environment yourself.

## Installation & Running

- **Installer:** run `MiniDesk-Setup-win-x64.exe` (installs per-user to `%LOCALAPPDATA%\Programs\MiniDesk`, no admin required; user data in `%LOCALAPPDATA%\MiniDesk` is preserved across upgrades and uninstalls).
- **Portable:** extract `MiniDesk-Portable-win-x64.zip` and run `MiniDesk.App.exe`.
- **From source:** run `dotnet build MiniDesk.sln -c Release` and launch `src/MiniDesk.App/bin/Release/net10.0-windows/win-x64/MiniDesk.App.exe`.

## Features

### 1. Fluent 2 Main Window & Task Queue
- **Compact 48 px top bar:** quick connection pill with live status dot (click to open/focus standalone RDP window), connection switcher, Edit / More / New actions, queue controls (**Start queue**, **Skip**, **Stop**), and **Settings**.
- **Full-height task queue + 3-tab right pane:**
  - **Execution log (default tab):** full-height virtualized monospace log with auto-scroll, line-count badge, **Copy**, and **Clear display**. Starting a queue or step automatically switches here.
  - **Task settings:** add from templates (BetterGI, March7th Assistant, ZZZ OneDragon, MaaPetit, Custom), duplicate tasks for multiple accounts of the same game, configure working folder, executable, arguments, completion mode (`process_exit` or `log_pattern` regex), game process cleanup, and companion runner settings.
  - **Game accounts:** capture, switch, update snapshot in place, rename, and delete saved login sessions (`genshin_cn`, `hsr_cn`, `zzz_os`, `petit_cn`). After a bound task passes and the game exits, rotated `MIHOYOSDK_ADL_PROD_*` tokens are automatically refreshed in place. Switching is refused while the game is running unless the task is allowed to close it first.
- **Strictly manual execution:** nothing runs on a timer or schedule; tasks only run when you click **Start queue** or **Run step**.
- **Companion runner (`tools/daily-orchestrator/orchestrator.py --serve`):** runs inside the target Windows account (e.g. Account B) over loopback TCP `127.0.0.1:28766`, executes each step inside a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), decodes UTF-8/GBK output cleanly, and switches accounts inside Account B without cross-session access. Local mode is also supported for single-account use.

### 2. Standalone RDP Windows & Background Keep-Alive
- Each connection opens in its own standalone unowned `DesktopWindow` with a narrow 6 px / 1 px frame in windowed mode and zero frame in immersive fullscreen (`F11` / `Esc`).
- **Minimize (keep running):** closing a connected RDP window offers **Minimize (keep running)** (default), **Disconnect**, or **Cancel**. Neither disconnects nor signs out the remote account.
  - To keep visual automation rendering while the RDP window is minimized, set `RemoteDesktop_SuppressWhenMinimized = 2` (`DWORD`) under `HKCU\Software\Microsoft\Terminal Server Client` and `HKCU\Software\Wow6432Node\Microsoft\Terminal Server Client` in the main Windows account, then reconnect once:
    ```powershell
    foreach ($p in @(
      "HKCU:\Software\Microsoft\Terminal Server Client",
      "HKCU:\Software\Wow6432Node\Microsoft\Terminal Server Client"
    )) {
      if (-not (Test-Path $p)) { New-Item -Path $p -Force | Out-Null }
      New-ItemProperty -Path $p -Name "RemoteDesktop_SuppressWhenMinimized" -Value 2 -PropertyType DWord -Force | Out-Null
    }
    ```
- **Windows logon screen:** in prompt mode, the interactive remote sign-in screen appears as soon as `TransportConnected` fires, while COM scaling (`ZoomLevel` / `SmartSizing`) waits for `LoginComplete`.
- **View-only lock:** disables RDP input windows cleanly (idempotent lock/unlock) and can auto-engage while a task queue runs.
- **Remote system keys:** supports sending `Alt+Tab` and `Win` directly to the remote (`KeyboardHookMode = 1`) plus a toolbar **Remote keys** menu (`IMsRdpClientNonScriptable::SendKeys`) for `Win`, `Win+Tab`, `Alt+Tab`, `Win+D`, `Ctrl+Shift+Esc`, and `Ctrl+Alt+End`.
- **Display scaling:** `Fit`, `Actual`, `Fill`, and `Dynamic` (350 ms debounce + 4 s confirmation), plus Chinese (`zh-CN`), Japanese (`ja-JP`), and English (`en-US`) UI in Light, Dark, and System themes with native DWM dark title bars.

### 3. 3D Relative Mouse Bridge (Opt-In)
Loopback RDP cannot turn Raw Input / DirectInput 3D game cameras natively. MiniDesk provides an opt-in bridge:
- Captures local physical mouse deltas using foreground-only Raw Input (`dwFlags = 0`, `SetCapture`, `ClipCursor`) and streams 20-byte binary packets over loopback TCP to [`tools/mouse-receiver`](../tools/mouse-receiver/README.md) running in the target session.
- **Configurable global shortcut (default `Alt+F12`):** configured in **Settings › General › Shortcuts** via an interactive key recorder (with conflict detection, Clear, and Restore Default). Registered with foreground-scoped `RegisterHotKey` only while an RDP window is active, and shown directly on the toolbar button (`3D Mouse (Alt+F12)`).
- **Fail-open release:** `Alt+F12` (or custom shortcut), `Ctrl+Alt+Left/Right`, `Alt+Tab` / deactivation, minimize, view-only, disconnect, receiver drop, or the 250 ms watchdog always calls `ClipCursor(NULL)` first and releases held buttons.

## Security and Data

All user data lives in `%LOCALAPPDATA%\MiniDesk` (written atomically with `.corrupt-*.bak` preservation on parse failure):

- `connections.json` (schema v1): RDP passwords (`encryptedPassword`) and mouse-bridge tokens (`encryptedBridgeToken`) are stored only as Windows DPAPI `CurrentUser` ciphertext with per-purpose entropy.
- `tasks.json` (schema v1): task queue definitions and DPAPI-encrypted runner token (`MiniDesk/TaskRunnerToken/v1`).
- `settings.json` (schema v3): appearance, window behavior, startup, updates, diagnostics, and global shortcuts (`shortcuts.mouseBridgeToggle`).
- `game-accounts.json` (inside the account running the games): DPAPI-encrypted registry login blobs (`MiniDesk/GameAccount/v1`); raw tokens and fingerprints never leave the store or cross TCP.
- Diagnostics exports redact passwords, tokens, ciphertext, and hashes automatically.
- `CompositionTests` verifies via reflection that MiniDesk declares no P/Invoke to `SetWindowsHookEx`, `OpenProcess`, `WTSEnumerateProcesses`, token duplication APIs, `SendInput`, `GetAsyncKeyState`, or `SetWinEventHook`.

## Build, Verification & Packaging

Run in this directory (`MiniDesk/`):

```powershell
dotnet build MiniDesk.sln -c Release -warnaserror
dotnet test MiniDesk.sln -c Release --no-build
./scripts/Check-Source.ps1
python scripts/Verify-Icons.py
python -m unittest discover -s ..\tools\mouse-receiver\tests
python -m unittest discover -s ..\tools\daily-orchestrator\tests
```

Build self-contained portable ZIP, Inno Setup installer, CycloneDX SBOM, and SHA-256 verification:

```powershell
./scripts/Build-Portable.ps1
./scripts/Build-Installer.ps1
./scripts/Generate-ReleaseMetadata.ps1
./scripts/Verify-Release.ps1
```

Outputs are written to `artifacts/current/release/`:
- `MiniDesk-Portable-win-x64.zip`
- `MiniDesk-Setup-win-x64.exe`
- `MiniDesk-SBOM.cdx.json`
- `release-manifest.json`
- `SHA256SUMS.txt`

[Docs index](docs/README.md) · [Scripts index](scripts/README.md) · [CHANGELOG](CHANGELOG.md) · [Third-party notices](THIRD-PARTY-NOTICES.md)
