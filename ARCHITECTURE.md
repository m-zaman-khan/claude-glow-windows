# Architecture

Claude Code Glow has three parts that never talk to each other directly. They only meet at files in `%LOCALAPPDATA%\claude-glow`:

- **Hooks** (`glow.cmd`, `glow.sh`): Claude Code runs them on hook events. Each one writes or deletes one marker file per waiting session.
- **The overlay** (`Glow.exe`): runs all the time, reads the markers and lights the screen edges.
- **The settings window** (`Glow.exe --settings`): a separate process that runs only while the window is open. It reads and writes the same files.

## State directory

| File | Written by | Meaning |
| --- | --- | --- |
| `sessions\<id>` | hook `on` | That session is blocked on you. The first line is its project folder. |
| `sessions\<id>.done` | hook `done` | That session's answer is ready |
| `settings.ini` | the settings window, or you | See [Configuration](#configuration) |
| `stopped` | Stop, tray Exit | Stopped on purpose; the hooks leave the overlay off |
| `paused` | Pause for 1 hour | The UTC time the pause ends |
| `preview` | the settings window | Light the edges while you adjust. Ignored once older than 3 s, so a crashed window can't leave the screen lit. |
| `glow` | you | Manual test flag. Empty means blocked, `done` means answer ready. Stays until Dismiss all. |
| `heartbeat` | every hook run | Empty. Its timestamp is the last hook run, shown in the window's health line. |
| `glow.png` | the installer | The ring icon used by toasts |
| `installer` | the installer | Path of the `install.ps1` that set this up; **Fix it** runs it with `-HooksOnly` to re-wire the hooks |
| `uninstall.ps1`, `scripts\hooks-lib.ps1` | the installer | A copy of the uninstaller, so **More › Uninstall** and Windows Settings › Apps work after the install folder is gone |
| `pid`, `claude-glow.log` | the overlay | |

## Hooks

The installer writes `glow.cmd` (and `glow.sh` for WSL) and registers it in Claude Code's user `settings.json` in *exec form* (`command` + `args`), so it starts with no shell in front of it. The hooks are `async`, so Claude Code never waits for them. The launcher takes one action: `on`, `done`, `off` or `end`.

It keeps **one marker file per session**, and the overlay glows while any marker has waited long enough. With a single shared flag, one session finishing a tool call would clear a glow raised by another.

Sessions are keyed on `CLAUDE_CODE_SESSION_ID`, which Claude Code exports to every hook process. That lets `glow.cmd` work with `cmd` builtins alone (no stdin parsing, no PowerShell). An event costs about 40 ms, nearly all of it starting `cmd.exe`; hooks run it with `/d` so a `cmd` AutoRun (clink, conda) is skipped. If the variable ever goes away, the key falls back to `CLAUDE_PROJECT_DIR`, then to a single shared slot. That is coarser, but the glow never goes dark.

Each run touches `heartbeat` with a builtin redirect. `on` leaves an existing block's timestamp alone: `PermissionRequest` and the `permission_prompt` notification arrive seconds apart for the same dialog, and resetting the timestamp would restart the grace period.

`on` and `done` write `CLAUDE_PROJECT_DIR` into the marker using delayed expansion, so paths with `&`, `%`, `^`, `!` or parentheses arrive intact. They then run `Glow.exe --ensure` to [revive the overlay](#staying-alive) if it isn't running. `glow.cmd` never reads stdin.

### Which events fire the glow

There are two kinds of waiting:

| | Default colour | Meaning | Glows |
| --- | --- | --- | --- |
| **Blocked** | orange `#FF7300` | Claude can't continue without you | until you deal with it |
| **Answer ready** | blue `#3D9BFF` | Claude finished its turn | for `doneTtlMs` (5 s), then fades; held while nobody is there |

When both are waiting, blocked wins.

| Event | Action | Why |
| --- | --- | --- |
| `Stop`, `StopFailure` | answer ready | The turn finished, or died on an API error (`StopFailure` fires instead of `Stop`) |
| `Notification` (`permission_prompt`, `elicitation_dialog`, `elicitation_url_dialog`) | blocked | A tool permission, or an MCP server asking you something |
| `PreToolUse` (`AskUserQuestion`) | blocked | Claude is waiting on your selection |
| `PermissionRequest` | blocked | The permission dialog appeared. It arrives before the notification. |
| `UserPromptSubmit`, `PostToolUse` | off | Claude is working again. `PostToolUse` covers an approved permission. |
| `PermissionDenied`, `Interrupt` | off | A denial by auto mode, or by you (Esc, or No) |
| `SessionEnd` | off | The session closed |

`Notification` filters out `idle_prompt` and `auth_success`, which are informational. `SubagentStop` isn't wired.

Which window has focus plays no part in the rule. One editor process can host several chat tabs, and a terminal in another window can host a session too, so "a Claude window is in front" doesn't mean you can see the session that is asking. The rule depends only on how long a session has waited:

- **Grace.** Both kinds glow only after `graceMs` (3 s), so answering straight away never flashes.
- **Away.** An answer-ready glow that has had no keyboard or mouse input since it lit, or that lit while the screen was locked, stays lit and its marker is kept. The first input or an unlock gives it one more TTL, then it fades. Someone at the computer sees the plain 5 s.
- **Dead sessions.** Claude Code keeps `<config dir>\sessions\<pid>.json` for each running session. While anything is waiting, the overlay reads those files about every 5 s. It sweeps a block whose process has died, or whose pid now belongs to a newer process. A block with no session file is kept (WSL, older versions). Answer-ready markers are never swept this way, because `claude -p` exits the moment its turn ends. The overlay only ever reads Claude Code's files.

## Overlay

`Glow.exe` puts four borderless, topmost, click-through strips around each monitor, one per edge, instead of one full-screen surface. Only the band at each edge is ever visible, so a full-screen layered window would spend about 13 MB of ARGB per 2256×1504 panel on transparent pixels; the strips cost about 1 MB. Each strip is drawn once into a premultiplied ARGB bitmap and pushed with `UpdateLayeredWindow`. Fading re-blends the cached bitmap at a new constant alpha, so nothing repaints unless the colour or size changes. Band thickness scales with each monitor's DPI.

The overlay is plain Win32 with no WinForms or WPF; a blank WPF window alone costs about 90 MB. One timer polls the session directory, `settings.ini` and the monitor layout: every `pollMs` (150 ms) while anything is waiting, otherwise every 2 s. A change notification on the state directory switches it back to the fast poll as soon as a hook writes there. Marker contents are cached by timestamp and size, so a waiting session costs no file read per tick. The pulse runs a second timer at about 30 fps, only while a blocked glow is lit and pulsing. The strips re-assert `HWND_TOPMOST` when the glow comes on, and every couple of seconds while it is lit. Otherwise the taskbar, which is also topmost, can sit over the bottom band.

**Toasts** use the WinRT `ToastNotificationManager`. It is compiled against the metadata in `%WINDIR%\System32\WinMetadata` and loaded only when a toast is first shown. A clicked toast hands Windows a `claude-glow:jump?session=<id>` link, which runs `Glow.exe --uri`. That works even if the overlay has restarted in the meantime. Toast text names the project folder, never the session title, because toasts can appear on the lock screen.

**Going to a session.** The overlay matches the session id to Claude Code's `sessions\<pid>.json` and works from that process:

- A console session: `AttachConsole` → `GetConsoleWindow` → its root owner.
- Otherwise it walks up the parent processes.
- An editor chat: the editor window whose title names the project, then the extension's `vscode://` / `cursor://` link to select the chat.

`Glow.exe --jump <id>` does the same from a script.

### Staying alive

The glow only helps while the overlay runs, so it is hard to lose:

- **The hooks revive it.** After writing a marker, `on` and `done` run `Glow.exe --ensure`, which exits at once if the overlay is running. If it isn't, `--ensure` starts it through WMI, so it isn't part of Claude Code's process tree, which may be cleaned up when the session ends.
- **A deliberate stop sticks.** Stop and tray Exit write `stopped`, and `--ensure` respects it. A normal start (login, the Start button, the installer) clears it.
- **There is a front door.** The Start menu entry opens the settings window, which shows whether the overlay is running.
- **It has a name and an icon.** Task Manager's Startup apps and Alt-Tab show "Claude Code Glow", so it isn't mistaken for junk. Re-running the installer re-enables a Startup entry that Task Manager disabled.

Only one overlay runs per state directory: every way of starting it shares a named mutex (`Local\ClaudeCodeGlow`). A `-StateDir` pointing at another directory gets its own instance, which is how the tests run alongside a real install.

## Build

`install.ps1` compiles every `src\*.cs` file with the `csc.exe` that ships with the .NET Framework 4.x (`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319`). So there is no build step, no binary to download, no SmartScreen prompt and nothing to sign. That compiler only accepts **C# 5**. Even the icon is drawn at build time.

| File | Contents |
| --- | --- |
| `src/Glow.cs` | Overlay: edge strips, tray icon and menu, timers, argument dispatch |
| `src/GlowShared.cs` | What every part agrees on: settings, state files, Claude Code session files, health |
| `src/GlowJump.cs` | Finding and raising a session's window |
| `src/GlowToast.cs` | Windows toasts and `claude-glow:` links |
| `src/GlowSettings*.cs` | The settings window, split by concern: window, painting, state, theme, controls, colour picker, interop |
| `scripts/hooks-lib.ps1` | Building the exe, writing the launchers, `settings.json` edits, registration |

## Resource usage

Measured idle on a two-monitor, mixed-DPI setup:

| | Glow.exe |
| --- | --- |
| Private memory | about 17 MB |
| Idle CPU | under 0.05% (about 20 ms of CPU time per minute) |
| Launch to first glow | about 150 ms |
| Threads | 6 |

The settings window loads WinForms in its own process, which exits when the window closes; the tests check that the overlay never loads `System.Windows.Forms.dll`. The toast runtime loads only once a toast is shown, and the tests check that it adds under 8 MB of private memory.

## Configuration

Everything the settings window sets, plus timings it doesn't expose, lives in `%LOCALAPPDATA%\claude-glow\settings.ini` as `key=value` lines. The overlay notices changes within about a second. A missing key or a bad value means the default; lines starting with `#` or `;` are comments.

| Key | Default | Meaning |
| --- | --- | --- |
| `blockedColor` | `#FF7300` | Glow while blocked: `#RRGGBB` or a colour name. `color` is an alias. |
| `doneColor` | `#3D9BFF` | Glow when an answer is ready |
| `intensity` | `0.55` | Peak opacity, 0.0–1.0 |
| `thickness` | `42` | Band width in device-independent pixels |
| `pulse` | `true` | Slow pulse while blocked |
| `glowBlocked`, `glowDone` | `true` | Glow for each kind |
| `soundBlocked`, `soundDone` | `false` | Windows notification sound for each kind |
| `toastBlocked`, `toastDone` | `false` | Windows toast for each kind |
| `graceMs` | `3000` | How long a session must wait before it alerts |
| `doneTtlMs` | `5000` | How long an answer-ready glow lasts |
| `fadeMs` | `180` | Fade in and out |
| `pollMs` | `150` | How often the state directory is checked while anything is waiting (2 s otherwise) |
| `pulseMs` | `4000` | Length of one pulse cycle |

Booleans take `true`/`false`, `on`/`off`, `yes`/`no` or `1`/`0`. Every key also works as a command-line flag (`-Key value`), which overrides the file for that run. Command-line flags:

| Flag | |
| --- | --- |
| `--settings` | Open the settings window |
| `--ensure` | Start the overlay unless it is running or stopped on purpose, then exit. Used by the hooks. |
| `--jump <session-id>` | Bring that session's window forward. Exits 0 on success, 1 if it can't. |
| `--uri <claude-glow:...>` | What a clicked toast runs. Every argument after the link is ignored. |
| `-StateDir <dir>` | Use another state directory with its own instance (used by the tests) |

Flags are case-insensitive and take `-`, `--` or `/`.
