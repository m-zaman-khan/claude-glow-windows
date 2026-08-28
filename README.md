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
- Windows PowerShell 5.1 (ships with Windows) or PowerShell 7 — for install only; the overlay itself needs neither
- [Claude Code](https://code.claude.com/docs) on native Windows

No Hammerspoon-equivalent to install, no .NET SDK, no build step, no `jq`, and
nothing to download but the repo itself. The overlay is a 20 KB native Win32
binary, compiled on your machine at install time.

### Which Claude Code front-ends this covers

The hooks go in user-scope settings — "you, in every project on this machine".
The terminal CLI, the VS Code and JetBrains extensions, and the desktop app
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

Measured idle on a two-monitor mixed-DPI setup:

| | Glow.exe | earlier PowerShell build |
| --- | --- | --- |
| Working set | **30 MB** | 130 MB |
| Private bytes | **20 MB** | 93 MB |
| Idle CPU | **0.31%** | 0.5–0.8% |
| Threads | **7** | 14 |
| Binary | 20 KB | — |

Two decisions account for most of that. **No PowerShell host at runtime** — that
alone is ~67 MB, the floor for anything shipped as a `.ps1`. And **four thin edge
strips per monitor instead of one full-screen surface**: only a 42px band at each
edge is ever non-transparent, so a full-screen overlay spends 12.9 MB of ARGB per
2256×1504 panel to keep a transparent middle. Strips cost 1.2 MB — measured at
3.4 MB against 27 MB across both monitors, **8× less**.

Neither WPF nor WinForms is involved. An early build used WPF; a blank WPF window
alone costs ~90 MB before it draws anything.

## Install

```powershell
irm https://raw.githubusercontent.com/OWNER/claude-glow-windows/main/install.ps1 | iex
```

To wire WSL at the same time, pass arguments through a script block:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/OWNER/claude-glow-windows/main/install.ps1))) -Wsl
```

That downloads the sources to `%LOCALAPPDATA%\claude-glow\app`, compiles the
overlay there, and wires the hooks. No admin rights, no execution-policy change
(piped script blocks aren't subject to it), and nothing prebuilt is downloaded —
the only binary on your machine is the 20 KB one compiled from the `Glow.cs` you
can read in this repo.

Prefer a clone? That works unchanged:

```powershell
git clone https://github.com/OWNER/claude-glow-windows
cd claude-glow-windows
powershell -ExecutionPolicy Bypass -File install.ps1
```

`install.ps1` detects which way it was run: from a clone it uses the sources
beside it, piped from the web it fetches them first.

No restart needed: Claude Code watches its settings files and reloads `hooks`
into running sessions.

The installer:

1. Merges the hook wiring into every user-settings file Claude Code might read
   here — `%USERPROFILE%\.claude\settings.json`, plus `CLAUDE_CONFIG_DIR`'s if
   you have that set (a timestamped backup is written alongside each first).
   Both are wired because `CLAUDE_CONFIG_DIR` is per-process: a terminal
   launched with it set points elsewhere, while an IDE extension started from
   the Start menu still reads the default.
2. Adds a shortcut to your Startup folder so the overlay returns after a reboot
3. Starts the overlay now

It is safe to re-run; existing entries are replaced rather than duplicated, and
hooks belonging to anything else are left alone. Pass `-NoAutoStart` to skip the
Startup shortcut.

The compiled overlay lives in `%LOCALAPPDATA%\claude-glow\`, and the Startup
shortcut points there — not at the clone. Moving or deleting your clone will not
break a running install. To update, re-run the installer.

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

- **Dismiss all** — clear every waiting session at once. Left-clicking the icon does the same thing.
- **Test glow** — raise the flag by hand, to check the overlay without waiting on Claude
- **Pause / Resume** — ignore the flag entirely, for demos and screen shares
- **Open log** — the log described under [Troubleshooting](#troubleshooting)
- **Exit** — stop the overlay (it comes back at next login; use `uninstall.ps1` to remove it for good)

## Uninstall

```powershell
& "$env:LOCALAPPDATA\claude-glow\app\uninstall.ps1"
```

or, if you installed from a clone:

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

Sessions are keyed on `CLAUDE_CODE_SESSION_ID`, which Claude Code exports into
every hook process. That is what lets `cmd` do the whole job — no stdin parser,
no shell, no Windows Script Host:

| Launcher | Keyed on | Cost |
| --- | --- | --- |
| `glow.cmd` | `CLAUDE_CODE_SESSION_ID` | **~22ms** |
| `glow.sh` (WSL) | same, `session_id` from stdin as a middle fallback | — |

The same job costs ~48ms through `cscript` reading the stdin payload, and
~160ms booting PowerShell — both measured. `CLAUDE_CODE_SESSION_ID` is
undocumented, so if it ever disappears the key degrades to `CLAUDE_PROJECT_DIR`
and then to a single shared slot: coarser, never dark.

`glow.cmd` deliberately never reads stdin. Verified against a live hook carrying
a 40 KB payload — it neither stalls Claude Code nor leaves a process behind.

**The overlay** (`Glow.exe`, built from `Glow.cs`) runs resident and puts four
borderless, topmost, click-through strips around each monitor — one per edge.
Each is drawn once into a premultiplied ARGB bitmap and pushed with
`UpdateLayeredWindow`; fading just re-blends that cached bitmap at a different
constant alpha, so nothing repaints after startup. Band thickness is scaled by
each monitor's own DPI, so it looks the same size on a 4K laptop panel as on a
1080p external.

A single 150ms timer watches the session directory and the monitor layout. It is plain Win32 — no WinForms, no WPF.

The strips re-assert `HWND_TOPMOST` whenever the glow comes on, and every couple
of seconds while it is lit. The taskbar is topmost too, and among topmost
windows the order is by who was raised last — without this the taskbar sits over
the bottom band and swallows it completely, while the other three edges look
fine.

`install.ps1` compiles `Glow.cs` with the `csc.exe` that ships with the .NET
Framework (~260ms), so there is no build step for you and no binary for anyone to
download — which also means no SmartScreen prompt and nothing to code-sign. That
compiler is in-box on Windows 10 and 11, and PowerShell's own `Add-Type` uses it,
so a missing one means .NET Framework 4.x is disabled or damaged; install stops
with that diagnosis rather than limping on.

There is deliberately no second implementation to fall back to. An earlier
PowerShell overlay filled that role, but it called `Add-Type` — the same
compiler — so it could not survive the failure it existed for, while costing a
full parallel copy of the behaviour to keep in sync.

### Which events fire the glow

Claude Code has several hooks that *sound* like "the user needs to do something"
but fire for unrelated reasons too. The wiring is narrowed to the events that
actually require input:

There are two kinds of waiting, and they are not the same thing:

| | Meaning | How long it glows |
| --- | --- | --- |
| **Finished** | Your answer is ready. Nothing is blocked. | `-DoneTtlMs`, default **5s**, then fades on its own |
| **Blocked** | Claude cannot continue without you | Until you deal with it |

That distinction is what stops an idle tab holding the screen hostage. A session
you finished with twenty minutes ago is not asking for anything, so it stops
glowing; a permission prompt genuinely is, so it does not.

| Event | Glow | Why |
| --- | --- | --- |
| `Stop` | finished | Claude finished its turn — worth a glance, not a standing demand |
| `Notification` (`permission_prompt`, `elicitation_dialog`, `elicitation_url_dialog`) | blocked | Claude wants a tool permission, or an MCP server is asking you something |
| `PreToolUse` (`AskUserQuestion`) | blocked | Claude is waiting on your selection |
| `UserPromptSubmit` | off | You sent a prompt — Claude is working again |
| `PostToolUse` | off | A tool finished; covers the "you approved a permission" case, since no hook fires at the approve-click moment |
| `SessionEnd` | off | Session closed |
| *left-click the tray icon* | off | You are telling it you have seen everything |

Notable exclusions: `Notification` filters out `idle_prompt` and `auth_success`,
which are informational and would cause false glows. `SubagentStop` is not wired —
subagent completion isn't something you need to react to.

**Which window is focused is not part of the rule.** Earlier versions used it —
first to clear the glow, then to delay it — and both swallowed signals. Four chat
tabs are one `Cursor.exe`, all titled `claude`, and a terminal in another window
is a Claude host too, so "a Claude window is frontmost" says nothing about
whether you can actually see the session that is asking. A block raised in the
editor while you sit in a terminal has to reach you.

So the rule depends only on how long a session has been waiting, and on which
kind of waiting it is:

| | Glows after | Then |
| --- | --- | --- |
| Finished turn | `-GraceMs`, default **3s** | fades by itself after `-DoneTtlMs`, default **5s** |
| Blocked | `-GraceMs`, default **3s** | stays until you deal with it |

The grace means answering straight away never flashes at you. The TTL means a
tab you finished with stops asking for attention. Nothing else is inferred.

When you know you have seen everything, left-click the tray icon (or **Dismiss
all** in its menu) to clear the lot.

## Configuration

Pass values on the command line:

```powershell
& "$env:LOCALAPPDATA\claude-glow\Glow.exe" -Color "#2080FF" -Thickness 60 -Intensity 0.7
```

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Color` | `#FF7300` | Any WPF colour string: `#RRGGBB` or a name like `DeepSkyBlue` |
| `-Intensity` | `0.55` | Peak opacity of the band, 0.0–1.0 |
| `-Thickness` | `42` | Band width in device-independent pixels (scales with monitor DPI) |
| `-FadeMs` | `180` | Fade duration on and off |
| `-PollMs` | `150` | How often the flag file and foreground window are checked |
| `-GraceMs` | `3000` | How long a session must wait before it is worth glowing |
| `-DoneTtlMs` | `5000` | How long a finished turn glows before fading by itself |

To make a change stick, edit the Startup shortcut's arguments
(`shell:startup` → *Claude Code Glow*), or change the defaults at the top of
`Glow.cs` and re-run `install.ps1` to rebuild.

## Tests

```powershell
powershell -ExecutionPolicy Bypass -File test-hooks.ps1     # settings.json merge/unmerge
powershell -ExecutionPolicy Bypass -File test-overlay.ps1   # window geometry, real pixels
powershell -ExecutionPolicy Bypass -File test-grace.ps1     # when the glow is allowed to appear
powershell -ExecutionPolicy Bypass -File test-e2e.ps1       # against a real `claude -p` session
```

`test-hooks.ps1` covers the only part of this repo that can damage an existing
config: it checks that merging is idempotent, that unrelated hooks survive both
install and uninstall, and that uninstall leaves no empty scaffolding behind.

It then drives the real generated launchers rather than trusting they say the
right things: that two sessions in the *same* project get separate slots and one
going quiet leaves its sibling waiting; that a path never survives into a
filename as a colon (which would silently become an NTFS alternate data stream);
that `CLAUDE_CONFIG_DIR` is honoured; and that both fallback rungs — no session
id, then no project dir — still light the screen rather than leaving it dark.

`test-overlay.ps1` builds `Glow.cs` and tests the binary that actually ships. It
asserts four click-through strips per monitor at the correct *physical* pixel
bounds, reports the surface saving against a full-screen overlay, then reads
pixels back off the desktop to confirm the glow is genuinely on screen and leaves
no residue when cleared. That last check matters: `UpdateLayeredWindow` fails
*silently* if the bitmap isn't premultiplied — the window exists, the geometry is
right, and nothing is drawn. Stop claude-glow before running it.

`test-e2e.ps1` runs `claude -p` for real, so Claude Code fires its own hooks with
its own session id, and then watches the screen. Everything else drives the
launcher and overlay directly, which is why nothing else caught `SessionEnd`
wiping a finished-turn marker before it could be seen. It needs the CLI signed
in and spends a few tokens, so it is not in CI.

The rest run in CI on `windows-latest`. The hook tests run twice, under Windows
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
2026-08-29 01:15:25  tray    dismissed by click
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

**Glow won't clear.** Some session is still waiting on you — that is the glow
doing its job. `sessions\` lists which. Left-click the tray icon to dismiss
everything at once.

**Overlay is in the wrong place on a multi-monitor setup.** Run
`test-overlay.ps1` and open an issue with the output — it prints the monitor
layout and the window rects side by side.

**Nothing runs at all.** Execution policy. Every command here passes
`-ExecutionPolicy Bypass`, and so does the Startup shortcut.

## Known limitations

- **Exclusive-fullscreen apps cover the overlay.** Games and some video players
  bypass the compositor entirely. Borderless-fullscreen is fine. The macOS
  version has the same limitation.
- **Sessions are keyed on an undocumented environment variable.** If
  `CLAUDE_CODE_SESSION_ID` ever goes away, tracking silently drops to
  per-project: two sessions in the same folder would then share a slot. The glow
  still works; it just gets coarser.
- **A session killed outright leaves its file behind**, since no `SessionEnd`
  hook runs. The glow stays up until you focus a terminal, which clears every
  waiting session at once.
- **~67 MB of the memory is the PowerShell host.** Removing it means shipping a
  compiled binary, which costs the no-build-step install this repo is built
  around.

## License

MIT
