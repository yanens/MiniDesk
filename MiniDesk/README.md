# MiniDesk P5

MiniDesk is a standard multi-connection RDP workbench for Windows 11 x64, built on .NET 10 and WPF.
Current source version: **0.5.0-preview.1 (unsigned preview)**.

Typical targets:

- multiple local accounts at `127.0.0.2:3389`;
- LAN test machines;
- local virtual machines.

MiniDesk is only a client and does nothing invasive to the system:

- It never modifies `termsrv.dll` or any other system DLL.
- It never installs RDP Wrapper or patches.
- It never changes Windows policies or services, and never elevates itself.

You prepare and maintain the host-side multi-session environment yourself.

## Running

No P5 release package exists yet. Build from source and run
`src/MiniDesk.App/bin/Release/net10.0-windows/win-x64/MiniDesk.App.exe`. The packages under
`artifacts/P4.1` are the old 0.4.1-preview.3 Child Session build. Do not mix them up with P5.

## Features

- **Four pages:** Workbench, Connections, Logs and Settings. The UI is available in Chinese,
  Japanese and English, with Light, Dark and System themes. Dark mode uses a native dark title bar.
- **Workbench**
  - Launcher cards grouped by connection group. Opening a connection that is already open switches
    to its tab.
  - A tab strip that can hold several connections at once (up to 16). Each connection has:
    - its own toolbar: 3D Mouse (when enabled), view-only, pop-out, fullscreen, reconnect, disconnect;
    - its own status bar: state, endpoint, resolution, mode, connection time.
  - Each connection is an independent `MsRdpClient10` ActiveX control. Disconnecting or closing one
    tab never affects the others. Closing a tab **only disconnects**; it never signs out the remote
    account.
- **Detached windows:** several connections can each be popped out into their own `DesktopWindow`.
  Moving a connection between the main window and a detached window:
  1. disconnects it;
  2. waits 1 s;
  3. creates a fresh ActiveX host;
  4. reconnects once.

  If that fails, it falls back to the main window.
- **Windows logon screen:** in prompt mode the remote sign-in screen appears as soon as the transport
  connects (`TransportConnected`). You can click it and type into it; it stays sized to the window.
  Zoom and SmartSizing still wait for `LoginComplete`.
- **View-only lock:** disables the RDP input window and the AxHost, so you can watch automation
  without clicking into it by accident. It is re-applied after login, survives pop-out and return,
  and unlocking re-enables every nested input window. It can be set as the default for each
  connection.
- **3D relative mouse bridge (opt-in, per connection):** loopback RDP cannot turn Raw Input or
  DirectInput game cameras. This was confirmed with MiniDesk and with `mstsc.exe`, with
  `RelativeMouseMode` both on and off. The bridge works around it:
  - **3D Mouse** (or Ctrl+Alt+G) captures the local mouse with foreground-only Raw Input and streams
    relative deltas over TCP to
    [`tools/mouse-receiver`](../tools/mouse-receiver/README.md), which you run yourself inside the
    target session.
  - The keyboard stays on RDP.
  - Exits: Ctrl+Alt+G, Ctrl+Alt+Left/Right, Alt+Tab or deactivation, a tab or page switch,
    view-only, pop-out, disconnect, a receiver drop, or the 250 ms watchdog. Every exit frees the
    cursor first.
- **Immersive fullscreen (F11 / button):** hides the navigation, tab strip and status bar. Only an
  auto-hiding floating bar remains, centred at the top.
- **Connections page**
  - Name, group, host and port. Entering `localhost`, `127.0.0.1` or `::1` shows a hint to use
    `127.0.0.2` instead.
  - User and domain.
  - Credentials: either the system prompt, or a password saved with DPAPI.
  - Resolution, display mode and fullscreen preference.
  - Settings for game input:
    - relative mouse mode (for 3D view control);
    - keyboard hook mode and the Windows key;
    - audio (local, remote or mute) and clipboard;
    - authentication level;
    - start in view-only;
    - **3D relative mouse bridge:** enable, receiver host (default `127.0.0.1`), port (default
      `28765`), and Set/Clear token (stored with DPAPI).
- **Display modes:** Fit, Actual, Fill and Dynamic. Dynamic uses a 350 ms debounce plus a 4 s wait
  for the remote side to confirm. Resolutions are limited to 800–3840 × 600–2160.

## Security and data

- User data is in `%LOCALAPPDATA%\MiniDesk`:
  - `connections.json` (`schemaVersion` 1) is written atomically. If it is corrupt, it is backed up
    as `connections.json.corrupt-*.bak` and defaults are loaded.
  - `settings.json` v3, `Logs` and `Diagnostics`.
  - The legacy `profiles.json` is never read, overwritten or deleted.
- Passwords are saved only as DPAPI (`CurrentUser`) ciphertext with per-purpose entropy. Another
  Windows account cannot decrypt them.
  - Decryption happens only inside `Connect()`. The password is passed to the RDP control as a BSTR
    and then zeroed.
  - Passwords are never written to logs or diagnostic exports. The diagnostic redactor also masks
    `encryptedPassword`.
  - Duplicating a connection does not copy its password.
- The bridge token is stored only as DPAPI ciphertext (`encryptedBridgeToken`, purpose
  `MiniDesk/RelativeMouseToken/v1`). It is redacted from diagnostics and never copied by
  Duplicate. The receiver sees only its SHA-256.
- MiniDesk installs no global keyboard or mouse hooks (`WH_*_LL`) and does no cross-session process,
  token or injection work. A test checks that MiniDesk declares no P/Invoke to
  `SetWindowsHookEx`, `OpenProcess`, `WTSEnumerateProcesses`, token APIs or `SendInput`.
  - The mouse bridge uses foreground-only Raw Input (`dwFlags=0`), `SetCapture` and `ClipCursor` on
    its own window.
  - `SendInput` happens only in the receiver, which you start inside the target session.

## Daily orchestrator (separate tool)

[`../tools/daily-orchestrator`](../tools/daily-orchestrator/README.md) is a Python 3.12 script that
uses only the standard library and is independent of MiniDesk. It runs BetterGI, March7thAssistant
and ZZZ-OneDragon one after another, as external programs at the paths you configure. It has:

- per-step timeouts and logs;
- closing the game after each step;
- a JSON summary;
- `--dry-run` and `--only <id>`.

It contains no code from those projects.

## Build and verification

Run in this directory:

```powershell
dotnet build MiniDesk.sln -c Release -warnaserror -p:UseSharedCompilation=false -m:1
dotnet test MiniDesk.sln -c Release --no-build
./scripts/Check-Source.ps1
python scripts/Verify-Icons.py
python -m unittest discover -s ..\tools\mouse-receiver\tests
python -m unittest discover -s ..\tools\daily-orchestrator\tests
```

Automated results on 2026-12-09:

- The build has 0 warnings and 0 errors.
- 192 tests pass (Core 186, Integration 6). They include:
  - the logon-screen surface (`TransportConnected` shows the surface sized to the viewport, no visual
    scaling before `LoginComplete`, placeholder returns on failure);
  - idempotent view-only lock and unlock with nested native windows, and the lock carried across
    `ReplaceDisplayHost`;
  - the bridge protocol (20-byte vectors shared with Python, ABSOLUTE stripping, invalid frames,
    handshake), the loopback TCP client (coalescing, order, backpressure, wrong token, timeout,
    drop), and capture fail-open (registration flags, clip release, capture loss);
  - v1 `connections.json` without bridge fields, bridge validation and token redaction;
  - connection store validation;
  - DPAPI round-trip;
  - session pool concurrency and isolation;
  - setting and reading back every setting on a real MsRdpClient10;
  - the disconnected `TrySetVisualScale` guard;
  - WPF templates and `DesktopWindow` in both themes;
  - three-locale parity.
- The source and icon checks pass.
- The 19 mouse-receiver and 20 orchestrator unit tests pass.

**None of the following has been verified on a real machine yet.** Passing automated tests does not
mean these pass. Check them by hand:

1. **Multiple `127.0.0.2` accounts at once**
   1. Prepare at least two local standard accounts. The host must already allow multiple sessions;
      MiniDesk does not configure this.
   2. Create two connections (Host `127.0.0.2`, different users) and connect both.
   3. Check:
      - both tabs reach Connected;
      - the remote desktops are independent;
      - disconnecting one leaves the other connected.
   4. Pop both out into detached windows, then return them.
   5. Close MiniDesk, then check with `query session` that both accounts are disconnected but not
      signed out.
2. **Saved credentials**
   1. Save a password and connect. There should be no prompt.
   2. Change the password to a wrong one. Windows' native credential prompt should appear.
   3. Confirm that neither `connections.json` nor the logs contain the plaintext password.
3. **Logon screen (prompt mode, no saved password)**
   1. Connect. The Windows sign-in screen should appear within a few seconds, not after 32 s.
   2. Resize the window while it is shown. It should stay filled.
   3. Click it and type the password. Login should complete.
   4. Disconnect or cancel. The placeholder should return.
4. **View-only**
   1. Turn on view-only. Clicking and typing inside the remote desktop should have no effect.
   2. Turn it on and off several times. Input should work every time it is off.
   3. With it on, pop out and return. It should still be on afterwards.
   4. Reconnect. The lock should still be on. Turn it off, and input should work again.
5. **3D mouse bridge with a real game.** `RelativeMouseMode` alone is a confirmed limitation, not a
   test.
   1. In Account B's session, open an **elevated** terminal and run
      `python <path>\mouse_receiver.py`. Note the printed session ID (it should match Account B in
      `query session`), `Administrator: yes`, and the one-time token.
   2. In MiniDesk, go to Connections, select Account B, and open **3D relative mouse bridge**.
      Enable it, keep `127.0.0.1:28765`, set the token, and save.
   3. Start the game in Account B. Click **3D Mouse** or press Ctrl+Alt+G. Check:
      - the local cursor is hidden;
      - moving the mouse turns the camera;
      - left and right click and the wheel work;
      - WASD, Space, Shift and skill keys still work.
   4. Hold the left button and press Ctrl+Alt+G. The cursor should be released and the game must
      not keep firing.
   5. Repeat the release check with Alt+Tab, a tab switch, view-only, pop-out and disconnect. Also
      stop the receiver with Ctrl+C. Each time, the local cursor must be free immediately and no
      button may stay stuck.
   6. Check that Ctrl+Alt+G still works while the game is focused. If the RDP keyboard hook swallows
      it, use Ctrl+Alt+Left/Right, which RDP handles itself.
   7. Use a wrong token. MiniDesk should show "handshake rejected" and log a `MouseBridge` warning.
      The receiver should log `rejected`.
6. **Immersive fullscreen / dark title bar**
   - F11 and Esc enter and exit fullscreen.
   - The floating bar shows when the mouse reaches the top edge and hides after 2.5 s.
   - Neither window has a white title bar in Dark theme.
7. **Orchestrator:** use the dry-run and single-step live run described in the
   [orchestrator README](../tools/daily-orchestrator/README.md).

[Docs index](docs/README.md) · [Scripts index](scripts/README.md) · [Artifacts index](artifacts/README.md) · [History archive](archive/README.md) · [CHANGELOG](CHANGELOG.md)

No formal signing certificate exists and nothing has been published as a stable release. The source
license still awaits the owner's choice. Third-party notices are in `THIRD-PARTY-NOTICES.md`.
