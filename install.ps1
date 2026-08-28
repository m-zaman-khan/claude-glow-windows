<#
.SYNOPSIS
  Wire claude-glow into Claude Code and start it.

.DESCRIPTION
  1. Merges the hook entries into %USERPROFILE%\.claude\settings.json
     (a timestamped backup is written alongside first)
  2. Adds a Startup shortcut so the overlay comes back after a reboot
  3. Starts the overlay now

  Safe to re-run; steps already applied are skipped.
  Claude Code watches its settings files and reloads hooks without a restart,
  so running sessions pick the wiring up on their own.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Wire the hooks but do not add a Startup shortcut.
    [switch] $NoAutoStart,

    # Also wire Claude Code running inside WSL. The overlay itself stays on the
    # Windows side; only the hooks are installed in the distro.
    [switch] $Wsl,

    # Which distro to wire. Defaults to your WSL default distro.
    [string] $WslDistro
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $root 'hooks-lib.ps1')

$overlayPs1   = Join-Path $root 'ClaudeGlow.ps1'
$glowSource   = Join-Path $root 'Glow.cs'
$stateDir     = Join-Path $env:LOCALAPPDATA 'claude-glow'
$glowExe      = Join-Path $stateDir 'Glow.exe'
$flagPath     = Join-Path $stateDir 'glow'
$settingsPath = Join-Path $env:USERPROFILE '.claude\settings.json'
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Code Glow.lnk'

if (-not (Test-Path -LiteralPath $overlayPs1)) {
    throw "ClaudeGlow.ps1 not found next to install.ps1 (looked in $root)."
}

New-Item -ItemType Directory -Path $stateDir -Force | Out-Null

# Stop a running copy first: it holds a lock on its own exe, and a second one
# would exit on the mutex anyway.
$pidFile = Join-Path $stateDir 'pid'
if (Test-Path -LiteralPath $pidFile) {
    $prevPid = (Get-Content -LiteralPath $pidFile -Raw).Trim()
    if ($prevPid) { Stop-Process -Id $prevPid -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 400 }
}

# --- 0a. Overlay ------------------------------------------------------------
# Native Win32 build: ~30MB against ~130MB for the PowerShell overlay, because
# it drops the PowerShell host and draws four thin edge strips per monitor
# instead of a full-screen surface. Compiled here by the csc.exe that ships with
# Windows, so nothing is downloaded and nothing needs signing.
$built = Build-GlowExe -SourcePath $glowSource -OutputPath $glowExe
if ($built) {
    $runTarget = $built
    $runArgs   = ''
    Write-Host "Overlay:  Glow.exe (native, ~30 MB) - compiled to $built"
} else {
    $runTarget = (Get-Command powershell.exe).Source
    $runArgs   = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$overlayPs1`""
    Write-Host 'Overlay:  ClaudeGlow.ps1 (PowerShell, ~130 MB) - could not compile Glow.cs.'
}

# --- 0. Launcher scripts ---------------------------------------------------
# The hooks call these rather than writing the flag inline, so each session gets
# its own file and no session can clear another's glow.
$launcher = Write-GlowLauncher -StateDir $stateDir

# glow.js keys on session_id, which is exact. It needs Windows Script Host,
# which group policy disables on plenty of managed machines - so prove it works
# here rather than wiring hooks that silently do nothing.
if (Test-GlowJsLauncher -JsPath $launcher.Js) {
    $winLauncher = $launcher.Js
    Write-Host 'Launcher: glow.js (per session)'
} else {
    $winLauncher = $launcher.Cmd
    Write-Host 'Launcher: glow.cmd (per project) - Windows Script Host unavailable.'
    Write-Host '          Two sessions in the same folder will share one slot.'
}

# --- 1. Hooks --------------------------------------------------------------
if (Test-Path -LiteralPath $settingsPath) {
    $backup = "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Copy-Item -LiteralPath $settingsPath -Destination $backup
    Write-Host "Backed up settings to $backup"
}

$settings = Read-GlowSettings -Path $settingsPath
$settings = Merge-GlowHook -Settings $settings -LauncherPath $winLauncher
Write-GlowSettings -Settings $settings -Path $settingsPath
Write-Host "Wired hooks into $settingsPath"

# --- 1b. WSL ---------------------------------------------------------------
if ($Wsl) {
    $distro = if ($WslDistro) { $WslDistro } else { Get-WslDefaultDistro }
    if (-not $distro) {
        Write-Warning 'No WSL distro found; skipping WSL wiring.'
    } else {
        $target = Get-WslGlowTarget -Distro $distro -WindowsScriptPath $launcher.Sh
        if (-not $target) {
            Write-Warning "Could not reach WSL distro '$distro'; skipping WSL wiring."
        } else {
            if (Test-Path -LiteralPath $target.SettingsPath) {
                $wslBackup = "$($target.SettingsPath).claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
                Copy-Item -LiteralPath $target.SettingsPath -Destination $wslBackup
                Write-Host "Backed up WSL settings to $wslBackup"
            }
            $wslSettings = Read-GlowSettings -Path $target.SettingsPath
            $wslSettings = Merge-GlowHook -Settings $wslSettings -LauncherPath $target.ScriptPath `
                -ShExe $target.ShExe
            Write-GlowSettings -Settings $wslSettings -Path $target.SettingsPath
            Write-Host "Wired WSL hooks for '$($target.Distro)' -> $($target.ScriptPath)"
        }
    }
}

# --- 2. Autostart ----------------------------------------------------------
if ($NoAutoStart) {
    Write-Host 'Skipped Startup shortcut (-NoAutoStart).'
} else {
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($shortcutPath)
    $lnk.TargetPath = $runTarget
    $lnk.Arguments  = $runArgs
    $lnk.WorkingDirectory = $root
    $lnk.WindowStyle = 7    # minimised
    $lnk.Description = 'Ambient screen glow when Claude Code needs you'
    $lnk.Save()
    Write-Host "Added Startup shortcut at $shortcutPath"
}

# --- 3. Start it -----------------------------------------------------------
# The overlay holds a named mutex, so a second copy exits on its own.
# Start dark. Session files from a previous run belong to sessions that are long
# gone, and a glow nobody can explain is worse than no glow.
Remove-Item -LiteralPath $flagPath -Force -ErrorAction SilentlyContinue
Get-ChildItem -LiteralPath (Join-Path $stateDir 'sessions') -File -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue
if ($runArgs) {
    Start-Process -FilePath $runTarget -WindowStyle Hidden -ArgumentList $runArgs
} else {
    Start-Process -FilePath $runTarget -WindowStyle Hidden
}

Write-Host ''
Write-Host 'claude-glow is running. Claude Code reloads hooks on its own -'
Write-Host 'no restart needed, in the terminal or in the VS Code / Cursor extension.'
Write-Host "Test it now with:  New-Item -ItemType File -Force '$flagPath'"
