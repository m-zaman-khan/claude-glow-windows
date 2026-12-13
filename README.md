# claude-glow (Windows)

An ambient screen-border glow that tells you when Claude Code is waiting on you.

The edges of every monitor glow when Claude Code needs you: **orange** while it
is blocked on your input — a permission prompt, an `AskUserQuestion`, or an MCP
elicitation dialog — and **blue** for a few seconds when a turn finishes and an
answer is ready. A blocked glow stays until you deal with it, by acting in that
session or by dismissing it. No taskbar flashing, no context switch — just a
peripheral-vision signal so you can work in another window and know the instant
Claude needs you. If you want more, or instead, each kind of wait can also play a
sound or show a Windows toast; both are off until you turn them on.

Type "glow" in Start to open **Claude Code Glow**: whether it is running, which
sessions are waiting, the colours and pulse, and how each kind of wait reaches
you.

A Windows port of [noahkirsch/Claude-Code-Glow](https://github.com/noahkirsch/Claude-Code-Glow),
which does the same thing on macOS via Hammerspoon.

## Requirements

- Windows 10 1703+ or Windows 11
- Windows PowerShell 5.1 (ships with Windows) or PowerShell 7 — for install only; the overlay itself needs neither
- [Claude Code](https://code.claude.com/docs) on native Windows

No Hammerspoon-equivalent to install, no .NET SDK, no build step, no `jq`, and
nothing to download but the repo itself. `Glow.exe` is a native Win32 binary,
compiled on your machine at install time.

### Which Claude Code front-ends this covers

The hooks go in user-scope settings — "you, in every project on this machine".
The terminal CLI, the VS Code and JetBrains extensions, and the desktop app
[all read the same settings files](https://code.claude.com/docs/en/settings), so
one install covers all of them:

| | |
| --- | --- |
| Terminal (PowerShell, Windows Terminal, Git Bash…) | Yes |
| VS Code / Cursor / Windsurf extension panel | Yes |
| JetBrains plugin | Yes |
| Claude desktop app | Yes |
| Claude Code inside WSL | Yes, with `-Wsl`, see [WSL](#wsl) |
| [Claude Code on the web](https://code.claude.com/docs/en/claude-code-on-the-web) | No, it runs on a different machine |

A cloud session's hooks fire on Anthropic's machine, not yours, so nothing can
reach your screen. That one is not fixable from here.

Note that the glow is raised by *events* — a finished turn, a permission prompt —
not by Claude Code starting up. Opening a session does nothing until Claude
actually needs you.

### Resource usage

The overlay, measured idle on a two-monitor mixed-DPI setup:

| | Glow.exe | earlier PowerShell build |
| --- | --- | --- |
| Working set | **30 MB** | 130 MB |
| Private bytes | **20 MB** | 93 MB |
| Idle CPU | **0.31%** | 0.5–0.8% |
| Threads | **7** | 14 |

Two decisions account for most of that. **No PowerShell host at runtime** — that
alone is ~67 MB, the floor for anything shipped as a `.ps1`. And **four thin edge
strips per monitor instead of one full-screen surface**: only a 42px band at each
edge is ever non-transparent, so a full-screen overlay spends 12.9 MB of ARGB per
2256×1504 panel to keep a transparent middle. Strips cost 1.2 MB — measured at
3.4 MB against 27 MB across both monitors, **8× less**.

The overlay loads neither WPF nor WinForms. An early build used WPF; a blank WPF
window alone costs ~90 MB before it draws anything.

The settings window does use WinForms, so it is kept out of the overlay's
process. It is the same exe started as `Glow.exe --settings`, a separate process
that runs only while the window is open; closing the window ends it.
`test-overlay.ps1` checks that the running overlay never loads
`System.Windows.Forms.dll`. The background overlay stays at about 30 MB.

[Toasts](#toasts) use Windows' own notification runtime, which the overlay loads
only when a toast is first shown, never while toasts are off. Showing or taking
back a toast maps about 10 MB of Windows DLLs, nearly all of it shared pages used
for that moment, so the overlay hands them back straight afterwards; what it
keeps is about 2–3 MB of private memory.

## Install

```powershell
irm https://raw.githubusercontent.com/OWNER/claude-glow-windows/main/install.ps1 | iex
```

To wire WSL at the same time, pass arguments through a script block:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/OWNER/claude-glow-windows/main/install.ps1))) -Wsl
```

That downloads the sources to `%LOCALAPPDATA%\claude-glow\app`, compiles
`Glow.exe` into `%LOCALAPPDATA%\claude-glow`, and wires the hooks. No admin
rights, no execution-policy change (piped script blocks aren't subject to it),
and nothing prebuilt is downloaded — the only binary on your machine is the one
compiled from the C# you can read in `src/`: `Glow.cs` (the overlay),
`GlowSettings.cs` (the settings window), `GlowShared.cs` (what the two
share), `GlowJump.cs` (going to a session) and `GlowToast.cs` (toasts). Even
its icon is drawn at build time.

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

1. Closes any running overlay and settings window so `Glow.exe` can be replaced,
   holding the hooks off until it is done
2. Merges the hook wiring into every user-settings file Claude Code might read
   here — `%USERPROFILE%\.claude\settings.json`, `CLAUDE_CONFIG_DIR`'s if you
   have that set, and each other `%USERPROFILE%\.claude-*` folder that holds a
   `settings.json`, such as a second account's (a timestamped backup is written
   alongside each first). They are all wired because `CLAUDE_CONFIG_DIR` is
   per-process: a terminal launched with it set points elsewhere, while an IDE
   extension started from the Start menu still reads the default. A `.claude-*`
   folder with no `settings.json`, such as a backup, is left alone.
3. Adds **Claude Code Glow** to the Start menu, opening the settings window
4. Adds a shortcut to your Startup folder so the overlay returns after a reboot,
   and marks it enabled — if Task Manager's Startup apps had switched it off,
   this switches it back on
5. Registers the app with Windows for [toasts](#toasts): an app id with the ring
   as its icon (`glow.png`), and the `claude-glow:` link a clicked toast opens.
   Both are per-user keys under `HKCU\Software\Classes`; toasts stay off until
   you turn them on
6. Starts the overlay, clearing any earlier [deliberate stop](#staying-alive)

It is safe to re-run; existing entries are replaced rather than duplicated,
hooks belonging to anything else are left alone, and your `settings.ini` is
kept. Pass `-NoAutoStart` to skip the Startup shortcut.

`Glow.exe` lives in `%LOCALAPPDATA%\claude-glow\`, and both shortcuts point
there — not at the clone. Moving or deleting your clone will not break a running
install. To update, re-run the installer.

### WSL

Claude Code running inside WSL fires its hooks in Linux, so they need Linux paths
pointing at the same session directory. Add `-Wsl`:

```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 -Wsl
```

That wires your WSL **default** distro in addition to Windows; pass
`-WslDistro Ubuntu` to choose another. The overlay itself still runs on the
Windows side — only the hooks go into the distro, at
`~/.claude/settings.json`, reached over `\\wsl.localhost\`.

The Linux hooks run that distro's own `sh`, resolved at install time with
`command -v`, so busybox distros work too. They record the project name like
the Windows ones, but they do not [revive the overlay](#staying-alive): WSL
sessions glow once the Windows-side overlay is running.

`uninstall.ps1` cleans WSL hooks automatically whether or not you used `-Wsl`.

## Settings window

Open **Claude Code Glow** from the Start menu. On the left: a live miniature of
your screen showing your glow, the status, and the waiting list. On the right, the
controls:

- **Status** — Running, Starting…, Paused until HH:MM, or Stopped, with
  **Start** or **Stop**. If a start has not taken after 5 s, the reason appears
  under the status with a link to the log.
- **Show on screen** — lights the real screen edges for about 3 s in the colour
  selected under the preview, blocked or answer ready. Unavailable while stopped.
- **Colours** — one swatch for blocked, one for answer ready, each opening the
  Windows colour dialog. A colour applies when you press OK.
- **Intensity** and **Thickness**
- **Slow pulse while blocked** — see [The pulse](#the-pulse)
- **Alerts** — for each kind of wait, Claude is blocked and Answer is ready, three
  chips: **Glow**, **Sound** and **Toast**. See [Alerts](#alerts)
- **Pause for 1 hour** / **Resume**
- **Start with Windows** — on when the Startup shortcut exists and is not
  switched off in Task Manager. Turning it on creates the shortcut and switches
  it on; turning it off deletes it.
- **Open log** and **Reset to defaults** (which deletes `settings.ini`)
- **Waiting now** — every waiting session. Click a row to go to that session's
  window; its ✕ (or Delete) dismisses it. See [The waiting list](#the-waiting-list)
  and [Going to a session](#going-to-a-session).

Every change is saved to `settings.ini` at once and applied live: the real
screen edges light for about 3 s in the colour you are editing, so you judge the
result on your own desktop. Nothing needs a restart. The grace, TTL, fade, poll
and pulse timings are not in the window; they are
[settings.ini keys](#configuration).

One window at a time: starting it again brings the open one forward. Every
control works from the keyboard — Tab, Space or Enter, and the arrow keys on
sliders.

On Windows 11 22H2 and later the window is frosted glass (Acrylic), dark or light
to follow your Windows app theme. On Windows 10, with Transparency effects off,
or if the glass cannot be enabled, it draws the same layout on a solid
background; in High Contrast it uses your system colours. Theme and transparency
changes apply while it is open. Windows itself swaps the glass for a solid fill
when the window loses focus.

## Tray icon

The overlay also puts the app's orange ring in the notification area, drawn for
your screen's scaling rather than scaled up from a small bitmap. The ring shows
the state:

| Ring | Means |
| --- | --- |
| Orange ring | Running, nothing waiting |
| Orange ring with a filled centre | Someone is waiting. The centre is the colour of the most urgent kind waiting: your blocked colour, else your answer-ready colour |
| Grey ring | Paused |
| No icon | The overlay isn't running |

The ring itself stays brand orange whatever glow colours you choose. The centre
counts sessions past the grace whose kind reaches you some way — glow, sound or
toast — so a kind with all three off doesn't mark the tray, and while paused it
stays a plain grey ring. Hovering shows how many sessions are waiting
("Claude Code Glow · 2 waiting"), and left-clicking dismisses all of them.

Right-click it for Windows' own menu, dark when your Windows apps use dark mode,
with an icon on each item:

- **Claude Code Glow · Running · 2 waiting** — a status line, or *Paused until
  HH:MM*. Windows draws it greyed, as it does every item you can't click
- **Waiting now** — one row per waiting session: a dot in its kind's colour, its
  name, and how long it has waited, e.g. `3m 12s`. Click a row to go to that
  session's window. Dismiss one at a time from the settings window
- **Settings** — open the settings window
- **Show on screen** — light the edges in the blocked colour for about 3 s, to
  check the overlay without waiting on Claude. Like the window's, it shows even
  while paused
- **Pause for 1 hour / Resume** — no glow, sound or toast for an hour, for demos
  and screen shares. The window shows the same pause, and it survives an overlay
  restart. For longer, stop it.
- **Dismiss all** — clear every waiting session at once, the same as a left-click
- **Open log** — the log described under [Troubleshooting](#troubleshooting)
- **Exit** — stop the overlay on purpose. The hooks will not bring it back; it
  returns when you press Start in the settings window, re-run the installer, or
  log in again with Start with Windows on. `uninstall.ps1` removes it for good.

The dark menu uses two undocumented `uxtheme.dll` exports, by ordinal, that
Windows' own apps use (`SetPreferredAppMode`, `FlushMenuThemes`). They exist from
Windows 10 1809; on anything older the menu is simply light.

## Uninstall

```powershell
& "$env:LOCALAPPDATA\claude-glow\app\uninstall.ps1"
```

or, if you installed from a clone:

```powershell
powershell -ExecutionPolicy Bypass -File uninstall.ps1
```

Stops the overlay and any open settings window, removes the Start menu entry and
the Startup shortcut, removes the toast app id and the `claude-glow:` link, strips
the hook entries, and deletes the state directory, `settings.ini` included. A
backup of `settings.json` is written first.

## How it works

Three parts that only meet at files in `%LOCALAPPDATA%\claude-glow`: the hooks
write one marker per waiting session, the overlay reads them and lights the
screen, and the settings window reads and writes the rest.

| File | Written by | Means |
| --- | --- | --- |
| `sessions\<id>` | hook `on` | That session is blocked on you. Its first line is the project folder. |
| `sessions\<id>.done` | hook `done` | That session's answer is ready |
| `settings.ini` | the settings window, or you | See [Configuration](#configuration) |
| `stopped` | Stop, tray Exit | Stopped on purpose: the hooks leave it off |
| `paused` | Pause for 1 hour | The UTC time the pause ends |
| `preview` | the settings window | Light the edges while you adjust. Ignored once older than 3 s, so a crashed window cannot leave the screen lit. |
| `glow` | you | Manual test flag. Empty means blocked, `done` means answer ready. Stays until Dismiss all. |
| `heartbeat` | every hook action | Empty. Its timestamp is when a hook last ran, for the window's health line. |
| `glow.png` | the installer | The ring at 64 px: the toasts' logo and the toast app id's icon |
| `pid`, `claude-glow.log` | the overlay | |

**The hooks** run a small generated launcher with `on`, `done`, `off` or `end`,
using hook *exec form* (`command` + `args`) so the launcher is spawned directly
with no shell in front of it. They are marked `async`, so Claude Code never
waits on them.

The launcher writes or deletes **one file per session** under `sessions\`, and
the overlay glows while any of them has waited long enough. That refcount is the
whole point: with a single shared flag, any session finishing a tool call would
delete a glow another session had raised, and you would miss the signal
entirely.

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

Every action first touches `heartbeat`, with a `cmd` builtin redirect, so it
costs no extra process. `on` leaves a block that is already there alone:
`PermissionRequest` and the `permission_prompt` notification both send it for one
dialog, seconds apart, and a fresh timestamp would drop the wait back under the
grace, so the glow went dark, relit and sounded twice.

`on` and `done` also write `CLAUDE_PROJECT_DIR` into the marker — that is where
the [waiting list](#the-waiting-list) gets its names — with `cmd`'s delayed
expansion, so it costs no extra process and survives spaces, `&` and
parentheses. Then they start a short-lived `Glow.exe --ensure` to
[revive the overlay](#staying-alive) if it is not running. `off` and `end` are
unchanged.

`glow.cmd` deliberately never reads stdin. Verified against a live hook carrying
a 40 KB payload — it neither stalls Claude Code nor leaves a process behind.

**The overlay** (`Glow.exe`) runs resident and puts four borderless, topmost,
click-through strips around each monitor — one per edge. Each is drawn once into
a premultiplied ARGB bitmap and pushed with `UpdateLayeredWindow`; fading just
re-blends that cached bitmap at a different constant alpha, so nothing repaints
unless the colour changes. Band thickness is scaled by each monitor's own DPI, so
it looks the same size on a 4K laptop panel as on a 1080p external.

A single 150ms timer watches the session directory, `settings.ini` and the
monitor layout. It is plain Win32 — no WinForms, no WPF. The pulse runs a second
timer at about 30 fps, only while the blocked glow is lit and pulsing, and it
re-pushes the cached bitmaps at a new alpha without redrawing them.

The strips re-assert `HWND_TOPMOST` whenever the glow comes on, and every couple
of seconds while it is lit. The taskbar is topmost too, and among topmost
windows the order is by who was raised last — without this the taskbar sits over
the bottom band and swallows it completely, while the other three edges look
fine.

`install.ps1` compiles the five sources with the `csc.exe` that ships with the
.NET Framework, so there is no build step for you and no binary for anyone to
download — which also means no SmartScreen prompt and nothing to code-sign.
Toasts compile against the Windows metadata already in
`%WINDIR%\System32\WinMetadata` and the .NET Framework's own
`System.Runtime.WindowsRuntime.dll`, so they add nothing to download either. That
compiler is in-box on Windows 10 and 11, and PowerShell's own `Add-Type` uses it,
so a missing one means .NET Framework 4.x is disabled or damaged; install stops
with that diagnosis rather than limping on.

There is deliberately no second implementation to fall back to. An earlier
PowerShell overlay filled that role, but it called `Add-Type` — the same
compiler — so it could not survive the failure it existed for, while costing a
full parallel copy of the behaviour to keep in sync.

### Staying alive

The glow is only useful while the overlay runs, and on the author's machine it
was dead for two months without anyone noticing. Its Startup entry had been
switched off in Task Manager's Startup apps, where an exe with no name, publisher
or icon reads as junk, and it had been closed from the tray. Nothing else could
start it — there was no Start menu entry, and the tray icon went with it — while
the hooks kept writing markers nobody read. So now:

- **The hooks revive it.** After writing its marker, `on` or `done` runs
  `Glow.exe --ensure`, unless you stopped the overlay on purpose. `--ensure`
  exits at once if the overlay is running. Otherwise it starts one through WMI,
  so the overlay is not a child of Claude Code's process tree (Claude Code may
  clean that up when the session ends), and exits. The marker is written first,
  so the event that caused the revival still glows. The cost is one short-lived
  process per `on` or `done`, inside an async hook, and nothing while stopped.
- **A deliberate stop sticks.** Stop in the settings window and Exit in the tray
  write the `stopped` marker, and the hooks leave the overlay off while it
  exists. A normal start — login, the window's Start button, the installer —
  deletes it. So Stop means off until you start it again, or until next login if
  Start with Windows is on, as with any other tray app.
- **There is a front door.** The Start menu entry opens the settings window,
  whose status says whether the overlay is running, with a Start button if not.
- **It has a name.** The exe carries a version resource and an icon, so Start,
  Task Manager's Startup apps and Alt-Tab show "Claude Code Glow" from publisher
  "claude-glow" rather than a nameless exe.
- **The Startup entry is repaired.** Re-running the installer, or turning on
  Start with Windows, switches the Startup entry back on if Task Manager had
  switched it off.

There is one overlay however it was started: login, the Start button, the
installer and the hooks all share one instance identity (a named mutex), and a
second copy exits at once. A `-StateDir` naming another directory gets its own
instance, which is how the tests run beside a live install.

### Which events fire the glow

Claude Code has several hooks that *sound* like "the user needs to do something"
but fire for unrelated reasons too. The wiring is narrowed to the events that
actually require input.

There are two kinds of waiting, and they are not the same thing:

| | Colour | Meaning | How long it glows |
| --- | --- | --- | --- |
| **Answer ready** | blue `#3D9BFF` | Claude finished its turn. Nothing is blocked. | `doneTtlMs`, default **5s**, then fades on its own |
| **Blocked** | orange `#FF7300` | Claude cannot continue without you | Until you deal with it |

That distinction is what stops an idle tab holding the screen hostage. A session
you finished with twenty minutes ago is not asking for anything, so it stops
glowing; a permission prompt genuinely is, so it does not. When both kinds are
waiting, blocked wins and the edges are orange. Both colours can be changed, and
either kind's glow can be switched off (see [Alerts](#alerts)); blocked then wins
only among the kinds still glowing.

| Event | Glow | Why |
| --- | --- | --- |
| `Stop` | answer ready | Claude finished its turn — worth a glance, not a standing demand |
| `StopFailure` | answer ready | The turn died on an API error (rate limit, overload). It fires instead of `Stop`, so without it these turns never glowed |
| `Notification` (`permission_prompt`, `elicitation_dialog`, `elicitation_url_dialog`) | blocked | Claude wants a tool permission, or an MCP server is asking you something |
| `PreToolUse` (`AskUserQuestion`) | blocked | Claude is waiting on your selection |
| `PermissionRequest` | blocked | The permission dialog just appeared. The notification above can arrive seconds later and stays only as a backstop |
| `UserPromptSubmit` | off | You sent a prompt — Claude is working again |
| `PostToolUse` | off | A tool finished; covers the "you approved a permission" case, since no hook fires at the approve-click moment |
| `PermissionDenied` | off | Auto mode's classifier denied a call. It does not fire when you deny a dialog yourself |
| `Interrupt` | off | You pressed Esc or said No to a permission dialog. Without it a denied permission left the glow lit until the next tool call. Claude Code 2.1.346 accepts this hook; that it fires on a real click is not verified live |
| `SessionEnd` | off | Session closed |
| *dismiss, in the window or the tray* | off | You are telling it you have seen it |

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
| Answer ready | `graceMs`, default **3s** | fades by itself after `doneTtlMs`, default **5s** |
| Blocked | `graceMs`, default **3s** | stays until you deal with it |

The grace means answering straight away never flashes at you. The TTL means a
tab you finished with stops asking for attention. Nothing else is inferred.

**An answer that arrives while you are away still glows when you are back.**
Away means the workstation is locked, or there has been no keyboard or mouse
input for 2 minutes. While you are away, finished-turn markers are kept rather
than swept; when you return, each one kept back glows again for one TTL and the
log says `back    re-showing 2 finished turn(s)`. A night away ends in one 5 s
blue glow. Blocks need none of this, as they never expire.

**A session killed outright no longer holds the screen.** Claude Code keeps a
small file per running session, `<config dir>\sessions\<pid>.json`, with its
session id, process id and process start time. While anything is waiting, the
overlay reads those files every 5 s or so, in `.claude`, each `.claude-*` folder
and `CLAUDE_CONFIG_DIR`. A block whose session's process has died — or whose pid
now belongs to a newer process — is swept, and the log says
`swept   <name> (session ended without SessionEnd)`. A block with no session file
is kept, which covers WSL, older Claude Code versions and anything else that does
not write one. Finished turns are never swept this way: with `claude -p` the
process ends the moment the turn does, and that answer must still show. The
overlay only reads Claude Code's files, and never changes them.

When you know you have seen everything, left-click the tray icon (or **Dismiss
all**) to clear the lot, or dismiss sessions one at a time from the waiting list.

### The waiting list

The settings window's **Waiting now** section and the tray menu list every
waiting session. Each row shows the project's folder name (the window shows the
full path in a tooltip), whether it is blocked or has an answer ready, and how
long it has waited, e.g. `3m 12s`.

Each row is named after the session's own name in Claude Code — the one you
gave it, or the title Claude Code generated — read from the same session files as
the [dead-session sweep](#which-events-fire-the-glow). Without one, it falls back
to the project folder, which the hook writes into the session's marker from
`CLAUDE_PROJECT_DIR`. A marker with neither — from an older launcher, or with the
variable unset — shows the first 8 characters of the session id. The overlay's
`glow ON` log line uses the same names.

Dismissing a row — its button in the window, or a click in the tray — deletes
that session's markers only, and the glow updates on the next tick. If that
session starts waiting again, it is listed again.

Answer-ready rows last only as long as their glow, so in practice the list is
mostly blocked sessions.

### Going to a session

Click a waiting session - in the settings window, the tray or a
[toast](#toasts) - and its window comes to the front. Claude Code keeps a small file for each running session
that links the session id the markers use to its process; from the process:

| Where the session runs | What comes forward |
| --- | --- |
| A terminal (classic console or Windows Terminal) | That terminal window. In a Windows Terminal window with several tabs, the window comes forward but the tab can't be selected - Windows Terminal offers no way to |
| A terminal inside an editor | The editor window whose title names the session's project folder |
| A Claude Code chat in VS Code, Cursor or Windsurf | That editor window, then the extension's open-session link selects the chat tab. With several windows open on the same folder, only the window comes forward, since the link would open a duplicate in the wrong one |
| The Claude desktop app | The app's window; there is no verified way to select the session |

When a window can't be found - the session has ended, or it runs where this
can't see (WSL, another machine) - the row says "couldn't find its window" for
a few seconds. `Glow.exe --jump <session-id>` does the same from a script and
exits 0 if it jumped, 1 if it couldn't.

### Alerts

The window's **Alerts** section decides how each kind of wait reaches you. Each
kind, *Claude is blocked* and *Answer is ready*, has three independent chips:

| Chip | Default | What it does |
| --- | --- | --- |
| **Glow** | on | Lights the screen edges in that kind's colour |
| **Sound** | off | Plays the Windows notification sound |
| **Toast** | off | Shows a Windows toast |

Any mix works: glow only (the default, and what every earlier version did), a
toast instead of a glow, glow for blocked but only a toast for answers, or all
three. Sound and toast fire once per wait, when the session has waited out the
grace, and don't depend on whether that kind glows. When a kind's three chips are
all off, its hint line turns into a warning saying so ("Answers will arrive
silently…"), so a kind never goes quiet without the window telling you.

**Pause** silences all three, for both kinds. Show on screen and the window's
previews still light the edges, and so does the manual `glow` flag, whatever the
Glow chips say. With every channel off the overlay keeps running, for the tray,
going to a session, self-heal and the window's health line.

#### Sound

It plays the Windows notification sound, so it follows your sound scheme and
volume; no sound files are shipped. It plays once when a session starts visibly
waiting (after the grace), never on repeat, and several sessions arriving within
about 2 s play one sound. It is silent while paused or stopped, and for Show on
screen and previews. Turning a Sound chip on plays it once, so you know what you
chose.

It also holds off whenever Windows says it is not taking notifications
(`SHQueryUserNotificationState` anything but "accepts notifications"): a
presentation, a full-screen app, quiet hours, a locked screen. The glow still
shows, and the log says `sound   skipped (do not disturb)`. How Windows 11's Do
Not Disturb maps onto that state is best effort, not verified on every build.

#### Toasts

Real Windows toasts, drawn by Windows itself: they follow Do Not Disturb, land in
the notification centre, and on Windows 11 with Transparency effects on, Windows
frosts them. Nothing here styles them.

| | Claude is blocked | Answer is ready |
| --- | --- | --- |
| Title | Claude is blocked | Answer ready |
| Text | *folder* is waiting on you. | *folder* finished its turn. |

*folder* is the project folder, never Claude's name for the session: toasts can
show on the lock screen, and session names are often written from your prompts.
It is the same rule the log follows. Toasts are silent — sound comes only from the
Sound chip, so an alert never plays twice.

Clicking a toast, or its **Go to session** button, brings that session's window
forward, exactly like clicking a row in the waiting list. The click arrives as a
`claude-glow:jump?session=…` link that Windows hands to `Glow.exe --uri`, so it
works even after the overlay has restarted. If the session can't be found any
more, the settings window opens instead. **Dismiss** just closes the toast.
Turning a Toast chip on shows a sample toast, "Toasts are on", which proves
notifications reach you and brings up any Windows prompt straight away; clicking
it opens the window.

There is one toast per wait, and toasts don't go stale:

- A **blocked** toast is taken back the moment the block clears — answered,
  dismissed, or swept because its session died — and the log says
  `toast   cleared <folder>`.
- An **answer-ready** toast outlives its few-second glow, because the
  notification centre is where people who use toasts instead of the glow find
  it. It is replaced by that session's next toast, taken back once that session
  starts waiting again (you acted in between), and otherwise expires after 12 h.

**Toasts not showing?** If Windows has notifications off for the app, the overlay
logs `toast   unavailable: <reason>` once, and the window's Alerts section says
"Windows notifications are off for Claude Code Glow", with a link to the setting.
To turn them back on: **Settings › System › Notifications**, make sure
Notifications is on, then find **Claude Code Glow** in the list of senders and
switch it on (`ms-settings:notifications` opens that page). Do Not Disturb holds
the banners back but still collects the toasts in the notification centre.

### The pulse

**The pulse is on by default, for blocked only.** The glow eases between about
half and full intensity on a 4 s cycle (`pulseMs`), so "needs you" shows as
motion as well as colour. Answer ready stays steady: it shows for 5 s, too short
for a slow breath to read. With Windows "Animation effects" off, the glow stays
steady.

## Configuration

Everything the settings window sets, plus the timings it leaves out, lives in
`%LOCALAPPDATA%\claude-glow\settings.ini` — plain `key=value` lines, safe to edit
by hand:

```ini
blockedColor=#FF7300
doneColor=#3D9BFF
intensity=0.55
thickness=42
pulse=true
```

The overlay checks the file's timestamp on every poll and applies a change within
about a second, with no restart. A missing file, a missing key or a bad value
means the default; lines starting with `#` or `;` are comments.

| Key | Default | Meaning |
| --- | --- | --- |
| `blockedColor` | `#FF7300` | Glow while Claude is blocked on you: `#RRGGBB` or a colour name like `DeepSkyBlue`. `color` is accepted as an alias. |
| `doneColor` | `#3D9BFF` | Glow when an answer is ready |
| `intensity` | `0.55` | Peak opacity of the band, 0.0–1.0 |
| `thickness` | `42` | Band width in device-independent pixels (scales with monitor DPI) |
| `pulse` | `true` | Slow pulse while blocked |
| `glowBlocked` | `true` | Glow while a session is blocked |
| `glowDone` | `true` | Glow when an answer is ready |
| `soundBlocked` | `false` | Sound when a session becomes blocked |
| `soundDone` | `false` | Sound when an answer is ready |
| `toastBlocked` | `false` | Toast when a session becomes blocked |
| `toastDone` | `false` | Toast when an answer is ready |
| `graceMs` | `3000` | How long a session must wait before it is worth glowing |
| `doneTtlMs` | `5000` | How long an answer-ready glow lasts before fading by itself |
| `fadeMs` | `180` | Fade duration on and off |
| `pollMs` | `150` | How often the session directory and `settings.ini` are checked |
| `pulseMs` | `4000` | Length of one pulse cycle |

Booleans take `true`/`false`, `on`/`off`, `yes`/`no` or `1`/`0`.

Every key also works on the command line as `-Key value`, and the order is
defaults, then `settings.ini`, then the command line — a command-line value wins
over the file, and over the window, for as long as that overlay runs. The
shortcuts the installer creates pass none, so in normal use `settings.ini` is the
only source; the command line is mainly for the tests. Only one overlay runs per
state directory, so stop the running one before starting another with different
arguments.

| Flag | |
| --- | --- |
| `--settings` | Open the settings window instead of the overlay. The Start menu entry runs this. |
| `--ensure` | Start the overlay if it is not running and was not stopped on purpose, then exit. The hooks run this. |
| `--jump <session-id>` | Bring that Claude Code session's window to the front, then exit: 0 if it jumped, 1 if it couldn't. |
| `--uri <claude-glow:...>` | What a clicked toast runs. `claude-glow:jump?session=<id>` goes to that session, or opens the settings window if it can't be found; `claude-glow:settings` opens the window. Always exits 0. |
| `-StateDir <dir>` | Use another state directory, with its own settings, sessions, log and instance. The tests use this so they never touch a real install. |
| `-AwayTestMs <ms>` | Tests only: how long without input counts as away, instead of 2 minutes. |
| `-ToastAppId <id>` | Tests only: show toasts under this app id instead of `ClaudeCode.Glow`, so a test never touches your real notification centre entry. |

Keys and flags are case-insensitive, and take `-`, `--` or `/`.

## Project layout

```
src/        the C# that compiles into Glow.exe
  Glow.cs           the overlay: edge strips, tray icon and menu, timers
  GlowSettings.cs   the settings window (Glow.exe --settings)
  GlowShared.cs     what the overlay and the window agree on: settings, state files, sessions
  GlowJump.cs       bringing a session's window to the front
  GlowToast.cs      Windows toast notifications
scripts/    hooks-lib.ps1: building the exe, the hook launchers, settings.json surgery, registration
tests/      one PowerShell script per area, no framework
install.ps1, uninstall.ps1   at the root, so the one-line install can fetch install.ps1 directly
```

## Tests

```powershell
powershell -ExecutionPolicy Bypass -File tests\test-shared.ps1    # settings, markers, pause, instance identity
powershell -ExecutionPolicy Bypass -File tests\test-hooks.ps1     # settings.json merge/unmerge, launchers, self-heal
powershell -ExecutionPolicy Bypass -File tests\test-overlay.ps1   # window geometry, real pixels, per-kind glow, tray menu, --uri
powershell -ExecutionPolicy Bypass -File tests\test-grace.ps1     # when the glow, sound and toasts are allowed to appear
powershell -ExecutionPolicy Bypass -File tests\test-settings.ps1  # the settings window
powershell -ExecutionPolicy Bypass -File tests\test-jump.ps1      # finding and raising a session's window
powershell -ExecutionPolicy Bypass -File tests\test-e2e.ps1       # against a real `claude -p` session
```

`test-shared.ps1` checks the contract the overlay, the settings window and the
hooks all rely on, compiled straight from `GlowShared.cs` with no window and no
overlay: that a garbage `settings.ini` keeps its defaults and the command line
wins over the file; that saving and loading round-trips every key; that every
spelling of the default state directory is the same instance while a temp
directory is another; that markers name their project, `&` and parentheses
included; that spent answer-ready markers are swept; and that pause and preview
expire when they should. Against fake Claude Code session files in a temp
profile, it checks the session index — names, live, dead and reused pids, peer
token files skipped — the dead-session sweep, the re-dating of finished turns
after you were away, the do-not-disturb rule, and the health data.

`test-hooks.ps1` covers the only part of this repo that can damage an existing
config: it checks that merging is idempotent, that unrelated hooks survive both
install and uninstall, and that uninstall leaves no empty scaffolding behind.

It then drives the real generated launchers rather than trusting they say the
right things: that two sessions in the *same* project get separate slots and one
going quiet leaves its sibling waiting; that a path never survives into a
filename as a colon (which would silently become an NTFS alternate data stream);
that `CLAUDE_CONFIG_DIR` and other `.claude-*` folders are honoured; that every
action touches `heartbeat` and a repeated `on` keeps the block's first
timestamp; and that both fallback rungs — no session
id, then no project dir — still light the screen rather than leaving it dark.
With a real `Glow.exe` copied in, it checks the self-heal: `on` starts an overlay
when none is running, `stopped` prevents it, and `off` and `end` never start one.
It also checks that a project path full of `&`, `%`, `^`, `!` and parentheses
reaches the marker exactly as written.

`test-overlay.ps1` builds the sources and tests the binary that actually ships.
It asserts four click-through strips per monitor at the correct *physical* pixel
bounds, reports the surface saving against a full-screen overlay, then reads
pixels back off the desktop to confirm the glow is genuinely on screen and leaves
no residue when cleared. That last check matters: `UpdateLayeredWindow` fails
*silently* if the bitmap isn't premultiplied — the window exists, the geometry is
right, and nothing is drawn. Stop or pause claude-glow before running it: your
real sessions light the same screen edges the test reads.

Between them, `test-overlay.ps1` and `test-grace.ps1` also check, by pixel
colour, both glow colours and that blocked wins; that a kind with its glow off
leaves the edges dark yet still sounds, that the other kind's colour shows
instead, and that the manual flag glows with both off; a live `settings.ini`
change; pause and preview expiry; the pulse; one sound for several sessions at
once; the colour surviving a monitor change; a killed session's block swept
within seconds; a finished turn re-shown after a lock and unlock; and that the
overlay never loads WinForms, nor the toast runtime while toasts are off.
`test-grace.ps1` samples the top edge over a black backdrop of its own, so a
window title changing behind the strip can't fail a check.

`test-overlay.ps1` also opens the tray menu on its test overlay and reads it
back: the status line, the waiting rows (blocked first, each with its age), every
action in order with its icon, and a dark menu when Windows apps are dark. It
saves a screenshot to `%TEMP%\glow-tray-menu.png` for checking by eye. And it
runs `Glow.exe --uri` for a session that doesn't exist, which must exit 0 and
open the settings window.

`test-grace.ps1` checks toasts against a throwaway app id (`-ToastAppId`),
registered for the run and deleted afterwards, reading the notification centre
through `GlowToast` itself: exactly one toast for a block once it passes the
grace, none inside it, none repeated; the block cleared through the real
`glow.cmd off` takes its toast back; an answer's toast survives its marker
expiring and goes once that session waits again; nothing while paused; and the
overlay's private memory grows by under 8 MB and WinForms stays out. Every toast
it shows is removed again.

`test-settings.ps1` opens the settings window on a temp state directory and
checks that it appears, that a second launch leaves one window, that an overlay
can still start beside it, that it uses under 100 ms of CPU over 5 s idle, and
that closing it ends the process. It saves a screenshot to
`%TEMP%\glow-settings.png` for checking by eye.

`test-e2e.ps1` runs `claude -p` for real, so Claude Code fires its own hooks with
its own session id, and then watches the screen. Everything else drives the
launcher and overlay directly, which is why nothing else caught `SessionEnd`
wiping a finished-turn marker before it could be seen. It also kills the overlay
first, and checks that the session's hooks bring it back and that it outlives
the session. It needs the CLI signed in and spends a few tokens, so it is not in
CI.

The rest run in CI on `windows-latest`. The hook and shared-contract tests run
twice, under Windows PowerShell 5.1 and PowerShell 7, because the two differ on
`ConvertTo-Json`. The overlay and settings-window tests need a desktop session,
which GitHub's runners provide but do not guarantee, so they are informational
and do not gate the build.

## Troubleshooting

**Start with the log.** The overlay runs unattended with no console, so it writes
everything interesting to `%LOCALAPPDATA%\claude-glow\claude-glow.log`. **Open
log**, in the window or the tray, opens it; or:

```powershell
Get-Content "$env:LOCALAPPDATA\claude-glow\claude-glow.log" -Tail 40
```

```
2026-12-13 09:12:04  start   pid 97468  blocked #FF7300  done #3D9BFF  intensity 0.55  thickness 42  pulse on  glow on/on  sound on/off  toast on/off  poll 150ms  (native)
2026-12-13 09:12:04          grace 3000ms; a finished turn shows for 5000ms, a block stays until dealt with
2026-12-13 09:12:04  screens 2 monitor(s), 8 strips for -173,1080,2256,1504;0,0,1920,1080;
2026-12-13 09:31:47  glow    ON   blocked  waiting: project-alpha (blocked), beta (answer ready)
2026-12-13 09:31:47  sound   blocked
2026-12-13 09:31:47  toast   blocked project-alpha
2026-12-13 09:33:02  tray    dismissed by click
2026-12-13 09:33:02  toast   cleared project-alpha
2026-12-13 09:33:02  glow    off
2026-12-13 18:02:11  exit    stopped on purpose (tray Exit or Stop)
```

The start line's `glow`, `sound` and `toast` are each *blocked/answer ready*.
`glow ON` names the colour showing and the sessions holding it up — useful when
it won't clear and you want to know which session is still asking for you. The
window's Waiting now list shows the same thing live.

Startup config, the monitor layout it detected, every glow transition, sounds,
toasts shown and taken back, toast clicks, swept sessions, turns re-shown after
you were away, and tray actions. Repeated
errors are collapsed to one line with a count, and the log is truncated at 1 MB
on startup. Please include it in bug reports.

**Glow never appears.** Open **Claude Code Glow** from Start: the status says
whether the overlay is running (Start brings it up) or paused. Then press **Show
on screen**. If the edges light, the overlay is fine and the problem is on the
Claude Code side, so check that `%USERPROFILE%\.claude\settings.json` contains
the hook entries.

**Glow appears but doesn't clear.** Saying No to a permission dialog, or
pressing Esc, clears it through `Interrupt`, and an auto-mode denial through
`PermissionDenied`. On a Claude Code version without those hooks, it clears on
the next tool call or turn instead. Either way, you can dismiss that session
from the waiting list.

**Glow won't clear.** Some session is still waiting on you — that is the glow
doing its job. The waiting list, in the window or the tray menu, says which;
dismiss it there, or left-click the tray icon to dismiss everything.

**The overlay comes back after I closed it.** Ending it from Task Manager is not
a deliberate stop, so the next session that needs you revives it. Use Stop in the
window or Exit in the tray.

**Overlay is in the wrong place on a multi-monitor setup.** Run
`test-overlay.ps1` and open an issue with the output — it prints the monitor
layout and the window rects side by side.

**The installer won't run.** Execution policy. Every command here passes
`-ExecutionPolicy Bypass`, and the one-line web install is not subject to it.
Once installed, nothing runs through PowerShell: the shortcuts and hooks start
`Glow.exe` and `glow.cmd` directly.

## Known limitations

- **Exclusive-fullscreen apps cover the overlay.** Games and some video players
  bypass the compositor entirely. Borderless-fullscreen is fine. The macOS
  version has the same limitation.
- **Sessions are keyed on an undocumented environment variable.** If
  `CLAUDE_CODE_SESSION_ID` ever goes away, tracking silently drops to
  per-project: two sessions in the same folder would then share a slot. The glow
  still works; it just gets coarser.
- **A session killed outright is swept only if Claude Code left a session file
  for it.** Claude Code's `sessions\<pid>.json` files are undocumented; a block
  from a session without one (WSL, an older version, the desktop app) stays lit
  until you dismiss it from the settings window or the tray, as before.
- **A call Claude Code auto-denies can light a brief orange glow.**
  `PermissionRequest` also fires when Claude Code would deny a call that cannot
  prompt, such as a tool that is not allowed in a scripted `claude -p` run. That
  glow lasts until the next tool call completes or the session ends. It stays
  wired because it lights every real prompt seconds sooner.
- **The newer hook events need a recent Claude Code.** `PermissionRequest`,
  `PermissionDenied`, `Interrupt` and `StopFailure` were tested on 2.1.346; an
  older version ignores the ones it does not know, and the glow then clears a
  little later, on the next tool call or turn.
- **Self-healing is Windows-side only.** WSL hooks do not start the overlay; WSL
  sessions glow once it is running.
- **A real toast click is checked by hand.** The tests run `Glow.exe --uri`
  themselves; Windows handing it a click on a toast needs a person to click.
- **The overlay remembers its toasts in memory.** It picks up blocked toasts
  still waiting when it starts, but a block that clears while the overlay is not
  running leaves its toast in the notification centre until you dismiss it.
- **Non-ASCII project names outside the console code page show as `?`** in the
  waiting list. `cmd` writes the marker in the console's OEM code page, and
  switching it would cost an extra process on every hook. The marker is always
  created; only the displayed name is affected.

## License

MIT
