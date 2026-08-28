<#
.SYNOPSIS
  Wire claude-glow into Claude Code and start it.

.DESCRIPTION
  1. Merges the hook entries into %USERPROFILE%\.claude\settings.json
     (a timestamped backup is written alongside first)
  2. Adds a Startup shortcut so the overlay comes back after a reboot
  3. Starts the overlay now

  Safe to re-run; steps already applied are skipped.
  Restart Claude Code afterwards so it picks up the new hook wiring.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Wire the hooks but do not add a Startup shortcut.
    [switch] $NoAutoStart
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $root 'hooks-lib.ps1')

$overlay      = Join-Path $root 'ClaudeGlow.ps1'
$stateDir     = Join-Path $env:LOCALAPPDATA 'claude-glow'
$flagPath     = Join-Path $stateDir 'glow'
$settingsPath = Join-Path $env:USERPROFILE '.claude\settings.json'
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Code Glow.lnk'

if (-not (Test-Path -LiteralPath $overlay)) {
    throw "ClaudeGlow.ps1 not found next to install.ps1 (looked in $root)."
}

New-Item -ItemType Directory -Path $stateDir -Force | Out-Null

# --- 1. Hooks --------------------------------------------------------------
if (Test-Path -LiteralPath $settingsPath) {
    $backup = "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Copy-Item -LiteralPath $settingsPath -Destination $backup
    Write-Host "Backed up settings to $backup"
}

$settings = Read-GlowSettings -Path $settingsPath
$settings = Merge-GlowHook -Settings $settings -FlagPath $flagPath
Write-GlowSettings -Settings $settings -Path $settingsPath
Write-Host "Wired hooks into $settingsPath"

# --- 2. Autostart ----------------------------------------------------------
if ($NoAutoStart) {
    Write-Host 'Skipped Startup shortcut (-NoAutoStart).'
} else {
    $shell = New-Object -ComObject WScript.Shell
    $lnk = $shell.CreateShortcut($shortcutPath)
    $lnk.TargetPath = (Get-Command powershell.exe).Source
    $lnk.Arguments  = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$overlay`""
    $lnk.WorkingDirectory = $root
    $lnk.WindowStyle = 7    # minimised
    $lnk.Description = 'Ambient screen glow when Claude Code needs you'
    $lnk.Save()
    Write-Host "Added Startup shortcut at $shortcutPath"
}

# --- 3. Start it -----------------------------------------------------------
# The overlay holds a named mutex, so a second copy exits on its own.
Remove-Item -LiteralPath $flagPath -Force -ErrorAction SilentlyContinue
# -ArgumentList joins the array with spaces and quotes nothing, so the script
# path has to carry its own quotes or a profile under C:\Users\First Last breaks.
Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
    '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "`"$overlay`""
)

Write-Host ''
Write-Host 'claude-glow is running. Restart Claude Code to activate the hooks.'
Write-Host "Test it now with:  New-Item -ItemType File -Force '$flagPath'"
