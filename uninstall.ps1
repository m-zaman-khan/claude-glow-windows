<#
.SYNOPSIS
  Remove claude-glow: stop the overlay, drop the Startup shortcut, unwire the hooks.

.DESCRIPTION
  A timestamped backup of settings.json is written before the hooks are removed.
  Other hooks in the file are left untouched.
#>
#Requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $root 'hooks-lib.ps1')

$stateDir     = Join-Path $env:LOCALAPPDATA 'claude-glow'
$pidPath      = Join-Path $stateDir 'pid'
$settingsPaths = @(Get-GlowSettingsPath)
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Code Glow.lnk'

# --- Stop the overlay ------------------------------------------------------
# Kill by recorded PID rather than by process name; the overlay is a plain
# powershell.exe and killing those by name would take the user's shells with it.
if (Test-Path -LiteralPath $pidPath) {
    $overlayPid = (Get-Content -LiteralPath $pidPath -Raw).Trim()
    $proc = Get-Process -Id $overlayPid -ErrorAction SilentlyContinue
    if ($proc) {
        Stop-Process -Id $overlayPid -Force -ErrorAction SilentlyContinue
        Write-Host "Stopped overlay (pid $overlayPid)."
    }
}

# --- Startup shortcut ------------------------------------------------------
if (Test-Path -LiteralPath $shortcutPath) {
    Remove-Item -LiteralPath $shortcutPath -Force
    Write-Host 'Removed Startup shortcut.'
}

# --- Hooks -----------------------------------------------------------------
foreach ($settingsPath in $settingsPaths) {
    if (-not (Test-Path -LiteralPath $settingsPath)) { continue }
    $backup = "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Copy-Item -LiteralPath $settingsPath -Destination $backup

    $settings = Read-GlowSettings -Path $settingsPath
    $settings = Remove-GlowHook -Settings $settings
    Write-GlowSettings -Settings $settings -Path $settingsPath
    Write-Host "Unwired hooks from $settingsPath"
}

# --- WSL hooks -------------------------------------------------------------
# Cleaned automatically whether or not -Wsl was used at install time, so an
# uninstall never leaves hooks pointing at a flag file nothing writes.
$distro = Get-WslDefaultDistro
if ($distro) {
    $target = Get-WslGlowTarget -Distro $distro -WindowsScriptPath (Join-Path $stateDir 'glow.sh')
    if ($target -and (Test-Path -LiteralPath $target.SettingsPath)) {
        $wslSettings = Read-GlowSettings -Path $target.SettingsPath
        $wslBefore   = ($wslSettings | ConvertTo-Json -Depth 32)
        $wslSettings = Remove-GlowHook -Settings $wslSettings
        if (($wslSettings | ConvertTo-Json -Depth 32) -ne $wslBefore) {
            $wslBackup = "$($target.SettingsPath).claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
            Copy-Item -LiteralPath $target.SettingsPath -Destination $wslBackup
            Write-GlowSettings -Settings $wslSettings -Path $target.SettingsPath
            Write-Host "Unwired WSL hooks for '$($target.Distro)' (backup: $wslBackup)"
        }
    }
}

# --- State -----------------------------------------------------------------
if (Test-Path -LiteralPath $stateDir) {
    Remove-Item -LiteralPath $stateDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host 'claude-glow removed. Restart Claude Code to drop the hooks.'
