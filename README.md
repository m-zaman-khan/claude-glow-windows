# Claude Code Glow for Windows

[![Release](https://img.shields.io/github/v/release/m-zaman-khan/claude-glow-windows)](https://github.com/m-zaman-khan/claude-glow-windows/releases/latest)
[![CI](https://github.com/m-zaman-khan/claude-glow-windows/actions/workflows/ci.yml/badge.svg)](https://github.com/m-zaman-khan/claude-glow-windows/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

An ambient glow on your screen edges that tells you when Claude Code is waiting on you.

<p align="center">
  <img src="assets/hero.svg" width="100%" alt="A desktop with a terminal running Claude Code. When Claude asks for permission the screen edges glow orange and pulse slowly; after the answer the glow fades, and when Claude finishes the edges glow blue for a moment.">
</p>

**Install it** by pasting this into PowerShell. No admin rights needed, and it's running in a few seconds:

```powershell
irm https://raw.githubusercontent.com/m-zaman-khan/claude-glow-windows/main/install.ps1 | iex
```

Using Command Prompt, or want options? See [Install](#install).

- **Orange** while Claude needs you: a permission prompt, a question, or an MCP server asking you something. It stays until you deal with it.
- **Blue** for a few seconds when Claude has finished and its answer is ready. If you're away from the keyboard, it stays lit until you're back.

Work in another window and still know the moment Claude needs you: no taskbar flashing, no context switch. Each moment can also play a sound or show a Windows notification, and clicking a waiting session brings its window to the front.

**See it for real:** [a 17-second screen recording](assets/demo.webm) of the actual overlay, and a real screenshot:

<p align="center">
  <img src="assets/glow-needs-you.png" width="100%" alt="A real screenshot: Claude Code asks for permission in a terminal and every edge of the screen glows orange.">
</p>

## Requirements

- Windows 10 1703 or later, or Windows 11
- Windows PowerShell 5.1 (built in) or PowerShell 7, for the installer only
- [Claude Code](https://code.claude.com/docs) on Windows: terminal, VS Code / Cursor / Windsurf, JetBrains or the desktop app. Claude Code inside WSL works too, with `-Wsl`.

Nothing else. There's no .NET SDK, no build step and no prebuilt binary: the installer compiles `Glow.exe` on your machine from the C# in [`src/`](src), using the compiler that ships with Windows.

## Install

**PowerShell**

```powershell
irm https://raw.githubusercontent.com/m-zaman-khan/claude-glow-windows/main/install.ps1 | iex
```

**Command Prompt**

```bat
powershell -NoProfile -ExecutionPolicy Bypass -Command "irm https://raw.githubusercontent.com/m-zaman-khan/claude-glow-windows/main/install.ps1 | iex"
```

No admin rights are needed, and the installer shows each step as it goes:

```
  ● Claude Code Glow  screen-edge glow when Claude Code needs you

  ✓ Download    m-zaman-khan/claude-glow-windows@main  148 KB
  ✓ Compile     Glow.exe  172 KB  1.1s
  ✓ Toasts      registered, off until turned on in Settings
  ✓ Launchers   glow.cmd, glow.sh
  ✓ Hooks       ~\.claude\settings.json  (backup saved)
  ✓ Start menu  Claude Code Glow, opens Settings
  ✓ Apps list   uninstall from Windows Settings > Apps
  ✓ Autostart   starts with Windows
  ✓ Overlay     running  (pid 18244)

  Installed in 2.6s. Open Claude Code sessions pick the hooks up on their own.
```

You don't need to restart Claude Code. It reloads its hooks on its own, in the terminal and in the editor extensions.

**Options.** To pass options to the one-line install, run it as a script block:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/m-zaman-khan/claude-glow-windows/main/install.ps1))) -Wsl
```

| Option | |
| --- | --- |
| `-NoAutoStart` | Don't start with Windows |
| `-Wsl` | Also wire Claude Code inside your default WSL distro. The overlay stays on Windows. |
| `-WslDistro <name>` | Wire that distro instead of the default |
| `-Version <x.y.z>` | Install that release instead of the latest |

**From a clone**

```powershell
git clone https://github.com/m-zaman-khan/claude-glow-windows
cd claude-glow-windows
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

**What it changes.** The installer:

- Compiles `Glow.exe` into `%LOCALAPPDATA%\claude-glow`.
- Adds hook entries to each Claude Code `settings.json` for your user, backing each file up first and leaving your other hooks alone.
- Registers toasts (an app id and a `claude-glow:` link) under `HKCU`.
- Adds a Start menu entry, a Startup shortcut, and an entry in Windows Settings › Apps so you can uninstall it like any app.

It is safe to re-run, and re-running it is how you update: it installs the latest release and keeps your settings. [SECURITY.md](SECURITY.md) lists every file and registry key it touches.

## Using it

Type **glow** in Start to open **Claude Code Glow**.

<table>
  <tr>
    <td><img src="assets/settings-dark.png" alt="The settings window in dark mode: status On, a live preview, two sessions waiting, and one box each for when Claude needs you and when Claude has finished."></td>
    <td><img src="assets/settings-light.png" alt="The same settings window in light mode."></td>
  </tr>
  <tr>
    <td align="center"><sub>Dark, on frosted glass</sub></td>
    <td align="center"><sub>Light</sub></td>
  </tr>
</table>

On the left:

- **Status.** "On", "Paused until 17:45" or "Off", with **Pause for 1 hour**, **Turn off** or **Turn on**. If Claude Code isn't set up somewhere, it says "Not connected to Claude Code" and offers **Fix it**.
- **Live preview.** A small screen glowing in your colour, with **Show on screen** to light your real edges for a few seconds.
- **Waiting for you.** Every session that needs you. Click one to bring its window to the front, or dismiss it.

On the right, one box for each moment:

- **When Claude needs you**: it asks a question or wants your permission.
- **When Claude has finished**: its answer is ready.

Each box has its own **Colour** and switches for **Light up screen edges**, **Play a sound** (the Windows notification sound) and **Show a notification** (a real Windows notification; click it to go to that session). The first box also has **Pulse slowly**.

Under the boxes:

- **Glow appearance** opens Brightness and Width.
- **More** holds the log file and **Reset to defaults**, which asks before it resets anything.

Changes save and apply immediately. On Windows 11 the window is frosted glass and follows your light or dark theme. On Windows 10, or with transparency off, it draws on a solid background.

**Tray icon.** The orange ring in the notification area shows the state: a filled centre means someone is waiting, and a grey ring means paused. Left-click it to dismiss everything that's waiting. Right-click it for the waiting sessions, Settings, Show on screen, Pause, Dismiss all, Open log and Exit.

**Turning it off sticks.** Turn off (or Exit in the tray) keeps it off until you turn it on, run the installer again, or log in with Start with Windows on. If the overlay is closed any other way, such as from Task Manager, the next session that needs you starts it again.

Advanced settings, such as timings, live in `%LOCALAPPDATA%\claude-glow\settings.ini`. See [ARCHITECTURE.md](ARCHITECTURE.md#configuration).

## Uninstall

Any of these removes it completely:

- **From the app:** open Claude Code Glow, then **More** › **Uninstall Claude Code Glow…**, and confirm.
- **From Windows:** **Settings** › **Apps** › **Installed apps**, find **Claude Code Glow**, then **Uninstall**.
- **From a terminal:**

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\claude-glow\uninstall.ps1"
  ```

  In Command Prompt, use `%LOCALAPPDATA%` in place of `$env:LOCALAPPDATA`.

Uninstalling:

- Stops the overlay.
- Removes the shortcuts, the toast registration, the Installed apps entry and the hook entries, backing up each changed `settings.json` first.
- Deletes `%LOCALAPPDATA%\claude-glow`, your settings included.

## Troubleshooting

**Start with the log.** Use **Open log** in the window or the tray, or:

```powershell
Get-Content "$env:LOCALAPPDATA\claude-glow\claude-glow.log" -Tail 40
```

```
2026-12-13 09:12:04  start   pid 97468  blocked #FF7300  done #3D9BFF  intensity 0.55  thickness 42  pulse on  ...
2026-12-13 09:12:04  screens 2 monitor(s), 8 strips for -173,1080,2256,1504;0,0,1920,1080;
2026-12-13 09:31:47  glow    ON   blocked  waiting: project-alpha (blocked), beta (answer ready)
2026-12-13 09:33:02  tray    dismissed by click
2026-12-13 09:33:02  glow    off
```

The log names sessions by project folder only, never by their prompt-derived titles. Please include it in bug reports.

**The glow never appears.** Open Claude Code Glow from Start. The status shows whether it's on (press **Turn on** if not) or paused, and **Fix it** appears if Claude Code isn't connected. Then press **Show on screen**:

- If the edges light, the glow works and Claude Code isn't reaching it. Press **Fix it** if it's shown, or run the installer again.
- If they don't light, something else is covering the edges or the overlay can't draw. Note what the log says, then open an issue with the log.

**The glow won't clear.** Some session is still waiting on you, which is the glow doing its job. The waiting list in the window or the tray menu shows which session it is; dismiss it there, or left-click the tray icon to dismiss everything.

**The overlay comes back after I closed it.** Ending it from Task Manager isn't a deliberate stop. Use **Turn off** in the window or Exit in the tray.

**Notifications don't show.** Windows may have notifications off for the app. The window says so and links to **Settings › System › Notifications**. Turn on **Claude Code Glow** there.

**The installer won't run.** This is usually the PowerShell execution policy. Use the commands above as written: they pass `-ExecutionPolicy Bypass` for that one run only, and the one-line install isn't affected. After installing, nothing runs through PowerShell.

## Known limitations

- **Claude Code on the web isn't covered.** Its hooks run on a remote machine, so nothing can reach your screen.
- **Exclusive-fullscreen apps cover the glow.** Games and some video players bypass the compositor. Borderless fullscreen is fine.
- **Windows Terminal tabs.** For a session in Windows Terminal, the window comes to the front but the tab can't be selected, because Windows Terminal offers no way to do that.
- **Killed sessions.** If a session was killed outright and Claude Code left no session file for it (WSL, older versions, the desktop app), its glow stays until you dismiss it.
- **Self-healing is Windows-only.** WSL hooks don't start the overlay; WSL sessions glow once it's running.
- **Non-ASCII project names.** Characters outside the console code page show as `?` in the waiting list. The glow itself is unaffected.

## Contributing

Bug reports and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) covers building, the tests and the code conventions, and [ARCHITECTURE.md](ARCHITECTURE.md) explains how the pieces fit together. To report a security problem, see [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
