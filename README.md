# claude-glow (Windows)

An ambient screen-border glow that tells you when Claude Code is waiting on you.

The edges of every monitor glow soft orange whenever Claude Code is blocked on your
input — a finished turn, a permission prompt, an `AskUserQuestion`, or an MCP
elicitation dialog. The glow clears the moment you unblock it, either by acting in
the terminal or just by focusing a terminal window, so you can acknowledge the
signal without losing your place. No toasts, no taskbar flashing, no context
switch — just a peripheral-vision signal so you can work in another window and
know the instant Claude needs you.

A Windows port of [noahkirsch/Claude-Code-Glow](https://github.com/noahkirsch/Claude-Code-Glow),
which does the same thing on macOS via Hammerspoon.

## Requirements

- Windows 10 1703+ or Windows 11
- Windows PowerShell 5.1 (ships with Windows) or PowerShell 7
- [Claude Code](https://code.claude.com/docs) on native Windows

No Hammerspoon-equivalent to install, no .NET SDK, no build step, no `jq`. The
overlay is a single PowerShell script drawing through Win32 directly.

### Which Claude Code front-ends this covers

The hooks go in `%USERPROFILE%\.claude\settings.json` — *user* scope, "you, in
every project on this machine". The terminal CLI, the VS Code and JetBrains
extensions, and the desktop app
[all read the same settings files](https://code.claude.com/docs/en/settings), so
one install covers all of them:

| | |
| --- | --- |
| Terminal (PowerShell, Windows Terminal, Git Bash…) | ✅ |
| VS Code / Cursor / Windsurf extension panel | ✅ |
| JetBrains plugin | ✅ |
| Claude desktop app | ✅ |
| Claude Code inside WSL | ✅ with `-Wsl`, see [WSL](#wsl) |
| [Claude Code on the web](https://code.claude.com/docs/en/claude-code-on-the-web) | ❌ runs on a different machine |

A cloud session's hooks fire on Anthropic's machine, not yours, so nothing can
reach your screen. That one is not fixable from here.

Note that the glow is raised by *events* — a finished turn, a permission prompt —
not by Claude Code starting up. Opening a session does nothing until Claude
actually needs you.

### Resource usage

Measured on a two-monitor mixed-DPI setup (1920×1080 + 2256×1504), idle:

| | |
| --- | --- |
| CPU | ~0.55% |
| Working set | ~147 MB |
| Private bytes | ~102 MB |

Roughly 67 MB of that is the Windows PowerShell host itself, which is the floor
for anything written as a `.ps1`. The drawing layer deliberately does not use
WPF: an earlier build did, and WPF's render stack plus per-window backbuffers
cost an extra ~70 MB and about double the idle CPU, for four gradient rectangles
that change twice a minute.

## Install

```powershell
git clone https://github.com/<you>/claude-glow-windows
cd claude-glow-windows
powershell -ExecutionPolicy Bypass -File install.ps1
```

No restart needed: Claude Code watches its settings files and reloads `hooks`
into running sessions.

The installer:

1. Merges the hook wiring into `%USERPROFILE%\.claude\settings.json`
   (a timestamped backup is written alongside first)
2. Adds a shortcut to your Startup folder so the overlay returns after a reboot
3. Starts the overlay now

It is safe to re-run; existing entries are replaced rather than duplicated, and
hooks belonging to anything else are left alone. Pass `-NoAutoStart` to skip the
Startup shortcut.

The overlay runs from wherever you cloned it, so `git pull` is enough to update
and moving or deleting the clone will break the Startup shortcut.

### WSL

Claude Code running inside WSL fires its hooks in Linux, so they need Linux paths
pointing at the same flag file. Add `-Wsl`:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 -Wsl
```

That wires your WSL **default** distro in addition to Windows; pass
`-WslDistro Ubuntu` to choose another. The overlay itself still runs on the
Windows side — only the hooks go into the distro, at
`~/.claude/settings.json`, reached over `\\wsl.localhost\`.

The Linux hooks run that distro's own `sh`, resolved at install time with
`command -v`, so busybox distros work too.

`uninstall.ps1` cleans WSL hooks automatically whether or not you used `-Wsl`.

## Tray icon

The overlay puts a dot in the notification area, coloured to match your glow.
Right-click it for:

- **Test glow** — raise the flag by hand, to check the overlay without waiting on Claude
- **Pause / Resume** — ignore the flag entirely, for demos and screen shares
- **Open log** — the log described under [Troubleshooting](#troubleshooting)
- **Exit** — stop the overlay (it comes back at next login; use `uninstall.ps1` to remove it for good)

## Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

Stops the overlay, removes the Startup shortcut, strips the hook entries, and
deletes the state directory. A backup of `settings.json` is written first.

## How it works

Two halves that only meet at a flag file:

**The hooks** run a small generated launcher with `on` or `off`, using hook
*exec form* (`command` + `args`) so the launcher is spawned directly with no
shell in front of it. They are marked `async`, so Claude Code never waits on
them.

The launcher touches or deletes **one file per session** under
`%LOCALAPPDATA%\claude-glow\sessions\`, and the overlay glows while that
directory is non-empty. That refcount is the whole point: with a single shared
flag, any session finishing a tool call would delete a glow another session had
raised, and you would miss the signal entirely.

Sessions are keyed on `session_id`, which arrives only in the hook's stdin
payload. `cmd` cannot parse stdin, so `glow.js` runs under `cscript` — about
48ms, against ~160ms to boot PowerShell for the same job:

| Launcher | Keyed on | Cost | Used when |
| --- | --- | --- | --- |
| `glow.js` | `session_id` (stdin) | ~48ms | default |
| `glow.cmd` | `CLAUDE_PROJECT_DIR` (env) | ~20ms | Windows Script Host disabled |
| `glow.sh` | `session_id` (stdin, via `sed`) | — | WSL |

`install.ps1` runs `glow.js` once and checks it produced the file it should
have, because group policy disables Windows Script Host on plenty of managed
machines — better to fall back to the coarser per-project launcher than to wire
hooks that silently do nothing. It prints which one it chose. Either way, a
missing or unreadable payload degrades to the project, then to a single shared
slot, rather than to a screen that never lights up.

**The overlay** (`ClaudeGlow.ps1`) runs resident and puts one borderless,
topmost, click-through window on each monitor. Each surface — four gradient bands
fading from the glow colour at the screen edge to fully transparent inward — is
drawn once into a premultiplied ARGB bitmap and pushed with
`UpdateLayeredWindow`. Fading in and out just re-blends that cached bitmap at a
different constant alpha, so nothing repaints after startup. Band thickness is
scaled by each monitor's own DPI, so it looks the same size on a 4K laptop panel
as on a 1080p external.

A single 150ms timer watches the flag file, the foreground window, and the
monitor layout.

### Which events fire the glow

Claude Code has several hooks that *sound* like "the user needs to do something"
but fire for unrelated reasons too. The wiring is narrowed to the events that
actually require input:

| Event | Glow | Why |
| --- | --- | --- |
| `Stop` | on | Claude finished its turn and is waiting for your next prompt |
| `Notification` (`permission_prompt`, `elicitation_dialog`, `elicitation_url_dialog`) | on | Claude wants a tool permission, or an MCP server is asking you something |
| `PreToolUse` (`AskUserQuestion`) | on | Claude is waiting on your selection |
| `UserPromptSubmit` | off | You sent a prompt — Claude is working again |
| `PostToolUse` | off | A tool finished; covers the "you approved a permission" case, since no hook fires at the approve-click moment |
| `SessionEnd` | off | Session closed |
| *focus moves to a terminal* | off | You came back — signal acknowledged, no typing required |

Notable exclusions: `Notification` filters out `idle_prompt` and `auth_success`,
which are informational and would cause false glows. `SubagentStop` is not wired —
subagent completion isn't something you need to react to.

Only a *transition* into a terminal clears the glow. If a terminal was already
frontmost when Claude stopped, the glow stays up; you may well be looking
somewhere else.

## Configuration

Edit the `param()` block at the top of `ClaudeGlow.ps1`, or pass values on the
command line:

```powershell
powershell -File ClaudeGlow.ps1 -Color '#2080FF' -Thickness 60 -Intensity 0.7
```

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Color` | `#FF7300` | Any WPF colour string: `#RRGGBB` or a name like `DeepSkyBlue` |
| `-Intensity` | `0.55` | Peak opacity of the band, 0.0–1.0 |
| `-Thickness` | `42` | Band width in device-independent pixels (scales with monitor DPI) |
| `-FadeMs` | `180` | Fade duration on and off |
| `-PollMs` | `150` | How often the flag file and foreground window are checked |
| `-TerminalProcesses` | see below | Focusing any of these clears the glow |

If you change the defaults, re-run `install.ps1` so the Startup shortcut is
rebuilt — or edit the shortcut's arguments directly.

### Which apps count as "a terminal"

```
WindowsTerminal, powershell, pwsh, cmd, mintty,
alacritty, wezterm-gui, kitty, Hyper, Tabby, WarpTerminal,
Code, Code - Insiders, Cursor, windsurf, Kiro,
idea64, pycharm64, webstorm64, phpstorm64, rider64,
goland64, clion64, rubymine64, studio64,
Claude
```

Process names, without `.exe`. To find one, focus the app and run
`Get-Process | Where-Object MainWindowTitle | Select-Object ProcessName, MainWindowTitle`.

The editors and IDEs are there because Claude Code runs *inside* them — the
extension panel is not a terminal, so focusing the window is the only
acknowledgement gesture available.

`conhost` and `OpenConsole` are deliberately **not** in that list. They host
consoles for every background CLI tool on the machine, not just terminals you sit
in, so matching them risks clearing the glow when you never touched a terminal —
there are typically dozens running at any moment. On Windows 11 a `cmd` window is
owned by `WindowsTerminal` anyway. Add `conhost` back if you have set the legacy
Windows Console Host as your default terminal.

Matching is per-process, so for editors with integrated terminals (VS Code,
Cursor) the glow clears whenever the app comes to the front, whether or not the
terminal pane specifically has focus. Drop those names if that's too aggressive.

## Tests

```powershell
powershell -ExecutionPolicy Bypass -File test-hooks.ps1     # settings.json merge/unmerge
powershell -ExecutionPolicy Bypass -File test-overlay.ps1   # window geometry per monitor
```

`test-hooks.ps1` covers the only part of this repo that can damage an existing
config: it checks that merging is idempotent, that unrelated hooks survive both
install and uninstall, and that uninstall leaves no empty scaffolding behind.

It then drives the real generated launchers rather than trusting they say the
right things: that two sessions in the *same* project get separate slots and one
going quiet leaves its sibling waiting; that a path never survives into a
filename as a colon (which would silently become an NTFS alternate data stream);
and that a missing payload or unset `CLAUDE_PROJECT_DIR` degrades to a shared
slot rather than a dark screen.

`test-overlay.ps1` starts the overlay, asserts that exactly one click-through
window lands on each monitor at the correct *physical* pixel bounds, then reads
pixels back off the desktop to confirm the glow is genuinely on screen and leaves
no residue when cleared. That last check matters: `UpdateLayeredWindow` fails
*silently* if the bitmap isn't premultiplied — the window exists, the geometry is
right, and nothing is drawn. Stop claude-glow before running it.

Both run in CI on `windows-latest`. The hook tests run twice, under Windows
PowerShell 5.1 and PowerShell 7, because the two differ on `ConvertTo-Json`. The
overlay job needs a desktop session, which GitHub's runners provide but do not
guarantee, so it is informational and does not gate the build.

## Troubleshooting

**Start with the log.** The overlay runs unattended with no console, so it writes
everything interesting to `%LOCALAPPDATA%\claude-glow\claude-glow.log`:

```powershell
Get-Content "$env:LOCALAPPDATA\claude-glow\claude-glow.log" -Tail 40
```

```
2026-08-28 19:08:04  start   pid 97468  color #FF7300  intensity 0.55  thickness 42  poll 150ms
2026-08-28 19:08:04          terminals: WindowsTerminal, powershell, pwsh, cmd, ...
2026-08-28 19:08:05  screens 2 window(s) for -173,1080,2256,1504;0,0,1920,1080
2026-08-28 19:08:09  glow    ON   waiting: C_code_project-alpha, D_work_beta
2026-08-28 19:08:11  clear   focus moved to a terminal
2026-08-28 19:08:11  glow    off
```

`waiting:` names the projects holding the glow up — useful when it won't clear
and you want to know which session is still asking for you. The files are in
`%LOCALAPPDATA%\claude-glow\sessions\`; deleting them clears the glow by hand.

Startup config, the monitor layout it detected, and every glow transition. Repeated
errors are collapsed to one line with a count, and the log is truncated at 1 MB on
startup. Please include it in bug reports.

**Glow never appears.** Check the overlay is running:
`Get-Process -Id (Get-Content "$env:LOCALAPPDATA\claude-glow\pid")`. If it is,
test the overlay in isolation with
`New-Item -ItemType File -Force "$env:LOCALAPPDATA\claude-glow\glow"` — if the
glow appears, the problem is on the Claude Code side, so check that
`%USERPROFILE%\.claude\settings.json` contains the hook entries and that you
restarted Claude Code.

**Glow appears but doesn't clear.** Likely a denied permission, since no hook
fires on denial. It clears on the next tool call, the next turn, or as soon as
you focus a terminal.

**Glow doesn't clear when I focus my terminal.** Your terminal isn't in
`-TerminalProcesses`. Add its process name.

**Overlay is in the wrong place on a multi-monitor setup.** Run
`test-overlay.ps1` and open an issue with the output — it prints the monitor
layout and the window rects side by side.

**Nothing runs at all.** Execution policy. Every command here passes
`-ExecutionPolicy Bypass`, and so does the Startup shortcut.

## Known limitations

- **Exclusive-fullscreen apps cover the overlay.** Games and some video players
  bypass the compositor entirely. Borderless-fullscreen is fine. The macOS
  version has the same limitation.
- **With Windows Script Host disabled, tracking drops to per-project.** Two
  sessions in the same folder then share one slot. `install.ps1` detects this
  and says so; sessions in different folders stay independent either way.
- **A session killed outright leaves its file behind**, since no `SessionEnd`
  hook runs. The glow stays up until you focus a terminal, which clears every
  waiting session at once.
- **~67 MB of the memory is the PowerShell host.** Removing it means shipping a
  compiled binary, which costs the no-build-step install this repo is built
  around.

## License

MIT
