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
    [string] $WslDistro,

    # Only used when this script is piped straight from the web, where there is
    # no clone to read the sources from.
    [string] $Repo   = 'OWNER/claude-glow-windows',
    [string] $Branch = 'main'
)

$ErrorActionPreference = 'Stop'

# --- Bootstrap --------------------------------------------------------------
# Run from a clone, $PSCommandPath points at this file and the sources sit
# beside it. Piped in with `irm ... | iex` there is no file and no sources, so
# fetch the repo first and hand over to the copy on disk.
$root = if ($PSCommandPath) { Split-Path -Parent $PSCommandPath } else { $null }
if (-not $root -or -not (Test-Path -LiteralPath (Join-Path $root 'Glow.cs'))) {
    if ($Repo -like 'OWNER/*') {
        throw 'No repository is configured in this copy. Clone the repo and run install.ps1 from it, or pass -Repo <owner>/<name>.'
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $app = Join-Path $env:LOCALAPPDATA 'claude-glow\app'
    $zip = Join-Path $env:TEMP ('claude-glow-{0}.zip' -f [Guid]::NewGuid().ToString('N'))
    $ext = Join-Path $env:TEMP ('claude-glow-{0}'     -f [Guid]::NewGuid().ToString('N'))

    Write-Host "Downloading $Repo ($Branch)..."
    Invoke-WebRequest -Uri "https://github.com/$Repo/archive/refs/heads/$Branch.zip" -OutFile $zip -UseBasicParsing
    Expand-Archive -LiteralPath $zip -DestinationPath $ext -Force
    $src = Get-ChildItem -LiteralPath $ext -Directory | Select-Object -First 1
    if (-not $src) { throw "The archive downloaded from $Repo looked empty." }

    # Replace the app folder wholesale, so upgrading cannot leave stale files
    # behind - an earlier version of this project shipped hooks pointing at a
    # launcher that no longer existed, and they failed silently.
    Remove-Item -LiteralPath $app -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    Copy-Item -Path (Join-Path $src.FullName '*') -Destination $app -Recurse -Force
    Remove-Item -LiteralPath $zip, $ext -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Sources in $app"

    $forward = @{}
    foreach ($k in 'NoAutoStart', 'Wsl', 'WslDistro') {
        if ($PSBoundParameters.ContainsKey($k)) { $forward[$k] = $PSBoundParameters[$k] }
    }
    & (Join-Path $app 'install.ps1') @forward
    return
}

. (Join-Path $root 'hooks-lib.ps1')

$glowSource   = Join-Path $root 'Glow.cs'
$stateDir     = Join-Path $env:LOCALAPPDATA 'claude-glow'
$glowExe      = Join-Path $stateDir 'Glow.exe'
$flagPath     = Join-Path $stateDir 'glow'
$settingsPaths = @(Get-GlowSettingsPath)
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Code Glow.lnk'

if (-not (Test-Path -LiteralPath $glowSource)) {
    throw "Glow.cs not found next to install.ps1 (looked in $root)."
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
$runTarget = Build-GlowExe -SourcePath $glowSource -OutputPath $glowExe
if (-not $runTarget) {
    throw @"
Could not compile Glow.cs.

This needs csc.exe from the .NET Framework, normally at
  %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
It ships in-box with Windows 10 and 11, and PowerShell's Add-Type uses it too,
so a missing one usually means .NET Framework 4.x is disabled or damaged.

Re-run with -Verbose to see the compiler output.
"@
}
Write-Host "Overlay:  Glow.exe (~30 MB) - compiled to $runTarget"

# --- 0. Launcher scripts ---------------------------------------------------
# The hooks call these rather than writing the flag inline, so each session gets
# its own file and no session can clear another's glow.
$launcher = Write-GlowLauncher -StateDir $stateDir
$winLauncher = $launcher.Cmd
Write-Host 'Launcher: glow.cmd (per session, ~20ms)'

# --- 1. Hooks --------------------------------------------------------------
# Every settings file Claude Code might read on this machine: the default one,
# which the VS Code / Cursor extension uses, and CLAUDE_CONFIG_DIR's when a
# terminal is launched pointing somewhere else. Wiring only one leaves the
# other's sessions with no glow.
foreach ($settingsPath in $settingsPaths) {
    if (Test-Path -LiteralPath $settingsPath) {
        $backup = "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        Copy-Item -LiteralPath $settingsPath -Destination $backup
    }
    $settings = Read-GlowSettings -Path $settingsPath
    $settings = Merge-GlowHook -Settings $settings -LauncherPath $winLauncher
    Write-GlowSettings -Settings $settings -Path $settingsPath
    Write-Host "Wired hooks into $settingsPath"
}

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
Start-Process -FilePath $runTarget -WindowStyle Hidden

Write-Host ''
Write-Host 'claude-glow is running. Claude Code reloads hooks on its own -'
Write-Host 'no restart needed, in the terminal or in the VS Code / Cursor extension.'
Write-Host "Test it now with:  New-Item -ItemType File -Force '$flagPath'"
Write-Host ('Remove it any time:  & "{0}"' -f (Join-Path $root 'uninstall.ps1'))
