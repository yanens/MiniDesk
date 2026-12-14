# MiniDesk mouse receiver (3D relative mouse bridge)

## Why this exists

3D games that read mouse movement through Raw Input or DirectInput do not turn the camera over a
loopback RDP session. Examples are Unity games such as *Zenless Zone Zero*.

This was observed with both MiniDesk and Windows' own `mstsc.exe`, with RDP `RelativeMouseMode` on
and off. The RDP client sends absolute cursor positions, and the game ignores them.

## How the bridge works

The bridge sends raw relative mouse deltas from MiniDesk to this small receiver over TCP. The
receiver then replays them with `SendInput` inside the game's own session.

```
MiniDesk (Account A, host)                          Account B RDP session (127.0.0.2)
  foreground Raw Input ──TCP 127.0.0.1:28765──▶  mouse_receiver.py ──SendInput──▶ game
  keyboard stays on the normal RDP channel (WASD, skills, shortcuts)
```

## Safety design

- **Inside the target session only.** You start the receiver yourself, inside the target session.
  MiniDesk never starts it, never opens processes in another session, never uses tokens, and never
  installs services, hooks or drivers.
- **Loopback by default.** It binds to `127.0.0.1` unless you pass `--bind` explicitly.
- **Authenticated clients only.** Every client must send `"MDR1"` plus the SHA-256 of a shared token
  within 3 seconds. The digest is compared in constant time with `hmac.compare_digest`. Any other
  client is closed without a reply.
- **Fixed binary frames.** Packets are fixed 20-byte frames with no strings and no commands.
  - Flags are masked, so `MOUSEEVENTF_ABSOLUTE` (0x8000) and unknown bits can never reach
    `SendInput`.
  - Contradictory or out-of-range packets close the connection.
- **One client at a time.** A newer authenticated client replaces the older one.
- **No stuck buttons.** When a client goes away, every button it still holds is released.

The wire format is documented in `mouse_receiver.py` and in
`MiniDesk.Core/Input/RelativeMouseProtocol.cs`. Shared test vectors check that both sides match.

## Requirements

- Windows, with Python 3.12+ installed **for Account B**. Only the standard library is used.
- MiniDesk 0.5.0-preview.1 or later, with a connection to Account B.

## Setup

1. Copy this folder somewhere **Account B** can read, for example `C:\Tools\mouse-receiver`.
2. In MiniDesk, connect to Account B. In that remote desktop, open a terminal:
   - For games that run **elevated** (Zenless Zone Zero does), open **Terminal (Admin)**. Windows
     UIPI blocks input from a non-elevated process into an elevated window. The receiver prints
     whether it is running as Administrator.
3. Start the receiver.

   With a fresh one-time token, printed for you to copy:

   ```powershell
   python C:\Tools\mouse-receiver\mouse_receiver.py
   ```

   Or with a fixed token from an environment variable (preferred over `--token`, which shows up in
   process listings):

   ```powershell
   $env:MINIDESK_MOUSE_TOKEN = "<16..256 printable ASCII, no spaces>"
   python C:\Tools\mouse-receiver\mouse_receiver.py --token-env MINIDESK_MOUSE_TOKEN
   ```

   It prints the listen address, the Windows **session ID** (Account B's), and the Administrator
   status.
4. In MiniDesk, go to **Connections**, select Account B's connection, then open
   **3D relative mouse bridge**:
   1. Tick **Enable**.
   2. Keep host `127.0.0.1` and port `28765`, unless you changed them.
   3. Use **Set token** to paste the token. It is stored with DPAPI only.
   4. Save.
5. On the connection's tab, click **3D Mouse** or press **Ctrl+Alt+G**. MiniDesk then:
   - focuses the remote keyboard input;
   - hides and confines the local cursor;
   - starts streaming relative mouse movement.

   **Ctrl+Alt+G** again exits. **Ctrl+Alt+Left/Right**, Alt+Tab, switching tabs, view-only, pop-out
   and disconnect also exit.

## Optional: start automatically when Account B signs in (elevated)

1. Sign in as Account B and open Task Scheduler. Choose **Create Task…** (not the basic task).
2. On the **General** tab:
   - User: Account B.
   - Choose **Run only when user is logged on**. The receiver must run in the interactive session.
   - Tick **Run with highest privileges**. Only do this if the game runs elevated.
3. On the **Triggers** tab, add **At log on** of Account B.
4. On the **Actions** tab, add **Start a program**:
   - **Program:** the full path to `python.exe` (or `pythonw.exe`, which runs without a console;
     the generated token is then not visible, so use `--token-env`).
   - **Arguments:** `C:\Tools\mouse-receiver\mouse_receiver.py --token-env MINIDESK_MOUSE_TOKEN`
   - **Start in:** `C:\Tools\mouse-receiver`
5. Set `MINIDESK_MOUSE_TOKEN` as a **user** environment variable of Account B. To do that, run
   **System Properties → Environment Variables** as Account B.

## Troubleshooting

| Symptom in MiniDesk | Cause |
|---|---|
| "Mouse bridge could not connect" | The receiver isn't running, or the port or firewall is wrong. Loopback normally needs no firewall rule. |
| "Mouse bridge handshake rejected" | The token differs between MiniDesk and the receiver. The receiver logs `rejected …`. |
| Cursor locks but the camera doesn't move | The game is elevated and the receiver isn't. Restart the receiver as Administrator in Account B. |
| The camera moves in the wrong session | The receiver is running in the wrong account. Check the session ID it printed against `query session`. |

## Tests

```powershell
cd MiniDesk   # from the repository root
python -m unittest discover -s ..\tools\mouse-receiver\tests
```

The tests use a recording sink and loopback sockets. `SendInput` is never called.

## Verification status

- **Automated:** the unit tests.
- **Not yet verified** with a live game in a `127.0.0.2` session. See the manual steps in the MiniDesk
  README.
