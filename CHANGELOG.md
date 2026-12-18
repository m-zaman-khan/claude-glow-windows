# Changelog

Each version's changes, newest first. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [1.0.1] - 2026-12-18

### Fixed

- A finished turn now stays lit while nobody is at the computer, instead of glowing for 5 s to an empty room. The first key press, mouse move or unlock gives it one more 5 s, then it fades. Before, the glow came back only after 2 minutes of no input, and a turn that finished sooner was lost.

## [1.0.0] - 2026-12-14

The first public release.

### The glow

- The screen edges glow orange while Claude Code needs you (a permission prompt, a question, an MCP server asking something) and blue for a few seconds when Claude has finished.
- A slow pulse while Claude needs you, and the glow returns for finished turns you missed while away from the computer.
- One marker per session, so one session going quiet never clears another's glow; sessions that are killed outright are swept.
- Works with the terminal, the VS Code, Cursor, Windsurf and JetBrains extensions, the desktop app, and Claude Code inside WSL.
- A native Win32 overlay: four click-through strips per monitor, about 17 MB of memory and near-zero CPU when idle.

### Alerts

- For each moment, choose any mix of the glow, the Windows notification sound and a Windows notification. Clicking a notification brings that session's window to the front.
- Do Not Disturb is respected, and the window warns when Windows has notifications turned off for the app.

### The settings window

- Opened from Start: a live preview, the sessions waiting for you, and one box for each moment with its colour and switches.
- A colour picker with a tuned palette, hex input and a custom colour square.
- Text drawn with DirectWrite on frosted glass, in the Windows 11 type ramp; light, dark and High Contrast themes.
- "Fix it" re-connects Claude Code when a settings folder isn't wired; More holds the log, Reset to defaults and Uninstall.

### Install and uninstall

- A one-line install for PowerShell or Command Prompt that compiles Glow.exe on your machine, with no admin rights and nothing prebuilt to trust.
- Step-by-step install output; re-running it updates and keeps your settings.
- Uninstall from the app, from Windows Settings > Apps, or with one command.

[1.0.1]: https://github.com/m-zaman-khan/claude-glow-windows/releases/tag/v1.0.1
[1.0.0]: https://github.com/m-zaman-khan/claude-glow-windows/releases/tag/v1.0.0
