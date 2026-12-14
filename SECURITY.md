# Security

## Reporting a vulnerability

Please report security problems privately through GitHub's **Report a vulnerability** button on the repository's [Security tab](https://github.com/m-zaman-khan/claude-glow-windows/security), not in a public issue. Include the steps to reproduce it and the Windows and Claude Code versions you used. You'll get an answer within a week.

Only the latest version on `main` gets fixes. Updating means running the installer again.

## What the installer changes

Everything is per-user. Nothing needs admin rights, and nothing outside this list is modified.

| What | Where |
| --- | --- |
| The app and its state | `%LOCALAPPDATA%\claude-glow\` (`Glow.exe`, the hook launchers, a copy of `uninstall.ps1` and its library, `settings.ini`, session markers, the log; plus `app\` for one-line installs) |
| Claude Code hook entries | each user `settings.json` under `%USERPROFILE%\.claude*` and `CLAUDE_CONFIG_DIR`, with a timestamped `.claude-glow-backup-*` copy written first. Other hooks and settings are left untouched. |
| WSL hook entries (`-Wsl` only) | `~/.claude/settings.json` in the distro, backed up the same way |
| Toast app id | `HKCU\Software\Classes\AppUserModelId\ClaudeCode.Glow` |
| `claude-glow:` link handler | `HKCU\Software\Classes\claude-glow` |
| Windows Settings › Apps entry | `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeCodeGlow`, which runs the uninstaller kept in the state directory |
| Start menu and Startup shortcuts | `Claude Code Glow.lnk`, plus its Startup-approved entry under `HKCU\...\Explorer\StartupApproved\StartupFolder` |

`uninstall.ps1` removes all of it.

## Trust boundaries

- **No prebuilt binary.** `Glow.exe` is compiled on your machine from the sources in `src/` by the .NET Framework's own `csc.exe`. The one-line installer downloads this repository's source archive from GitHub over HTTPS and nothing else.
- **No network access at runtime.** The overlay, settings window and hooks never open a connection.
- **The `claude-glow:` link is untrusted input.** Any web page or program can open a `claude-glow:` link. `Glow.exe --uri` ignores every argument after the link, so a crafted link can't add switches. It understands two links:
  - `jump`, with a session id of letters, digits, `.`, `_` and `-` (at most 128 characters). The id is only looked up among Claude Code's own session files.
  - `settings`, which opens the settings window. So does anything else.

  A `-StateDir` that is a UNC path, or isn't a valid path, falls back to the default directory, so a link can't point the app at a network share.
- **Claude Code's files are read, never written.** The overlay reads `sessions\<pid>.json` to find session windows and detect ended sessions.
- **Privacy.** The log and toasts name sessions by project folder only. Session titles, which Claude Code often derives from your prompts, never reach the log or the lock screen.
