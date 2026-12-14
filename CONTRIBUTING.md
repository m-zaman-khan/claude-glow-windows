# Contributing

Thanks for helping. Start with [ARCHITECTURE.md](ARCHITECTURE.md) for how the pieces fit together.

## Layout

```
src/            C# compiled into Glow.exe (every *.cs file here)
scripts/        hooks-lib.ps1: build, hook launchers, settings.json edits, registration
tests/          one PowerShell script per area, no framework
install.ps1     at the root so the one-line install can fetch it directly
uninstall.ps1
```

## Building

There is no project file. `Build-GlowExe` in `scripts/hooks-lib.ps1` calls the .NET Framework's in-box `csc.exe`, the same way the installer does:

```powershell
. .\scripts\hooks-lib.ps1
Build-GlowExe -SourcePath .\src\Glow.cs -OutputPath $env:TEMP\glow-dev\Glow.exe -Verbose
```

Run your build against a scratch state directory so it never touches your real install:

```powershell
& $env:TEMP\glow-dev\Glow.exe -StateDir $env:TEMP\glow-dev\state
& $env:TEMP\glow-dev\Glow.exe --settings -StateDir $env:TEMP\glow-dev\state
```

Constraints that come from building with the in-box compiler:

- **C# 5 only.** No string interpolation (`$""`), `?.`, expression-bodied members, `nameof` or `out var`.
- **No NuGet packages.** Reference only assemblies that ship with the .NET Framework or Windows (`System.Runtime.WindowsRuntime` and `WinMetadata` for toasts).
- **The overlay never loads WinForms or WPF.** Only `--settings` uses WinForms; `tests/test-overlay.ps1` checks this.
- **Scripts must run on Windows PowerShell 5.1** as well as PowerShell 7.

## Tests

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-shared.ps1    # settings, markers, pause, instance identity, session files
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-hooks.ps1     # settings.json merge/unmerge, launchers, self-heal
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-overlay.ps1   # strip geometry, real pixels, tray menu, --uri
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-grace.ps1     # when glow, sound and toasts may appear
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-settings.ps1  # the settings window: launch, single instance, idle CPU
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-jump.ps1      # finding and raising a session's window
powershell -NoProfile -ExecutionPolicy Bypass -File tests\test-e2e.ps1       # a real `claude -p` session (needs a signed-in CLI)
```

Every test uses its own temp state directory, profile and registry keys, so it never touches a real install. Two of them read real screen pixels: `test-overlay.ps1` and `test-grace.ps1`. Before running those, pause your installed overlay (tray › Pause for 1 hour) so your real sessions don't light the same edges the test is reading.

CI (`.github/workflows/ci.yml`) runs on `windows-latest`. The hook and shared tests run under both Windows PowerShell 5.1 and PowerShell 7, because the two differ in `ConvertTo-Json`. The tests that need a desktop are informational: GitHub's runners usually provide one but don't guarantee it.

## Conventions

- **Comments** explain *why*: a platform quirk, a workaround, a non-obvious invariant. Don't restate the code or narrate history.
- **Keep the overlay cheap.** It runs all day, so measure idle CPU and private memory before and after anything that touches its tick.
- **Logs and toasts** name sessions by project folder only, never by session title.
- **Commit messages**: a short imperative subject, a blank line, then `-` bullets saying what changed and why.

## Releasing

1. Bump `GlowVersion.Text` in `src/GlowShared.cs`, following [Semantic Versioning](https://semver.org/).
2. Add a section for that version at the top of `CHANGELOG.md`. `test-hooks.ps1` fails until the two agree.
3. Commit, then tag and push: `git tag -a v1.2.3 -m "Claude Code Glow 1.2.3"` and `git push origin main v1.2.3`.

The release workflow then:

- checks that the tag matches the code;
- publishes the GitHub release, with that version's changelog section as its notes.

The one-line install picks up the new release from then on.

## Pull requests

1. Fork, then branch from `main`.
2. Make the change, with a test if it changes behaviour.
3. Run `test-shared.ps1` and `test-hooks.ps1`, plus the suites for the area you touched.
4. Open the PR and say what you tested by hand. Some things can't be automated, such as clicking a real toast.
