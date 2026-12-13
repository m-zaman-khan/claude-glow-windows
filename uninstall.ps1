<#
.SYNOPSIS
  Remove claude-glow: stop it, drop the shortcuts and toast registration, unwire the hooks.

.DESCRIPTION
  A timestamped backup of settings.json is written before the hooks are removed.
  Other hooks in the file are left untouched.
#>
#Requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $root 'scripts\hooks-lib.ps1')

$stateDir     = Join-Path $env:LOCALAPPDATA 'claude-glow'
$settingsPaths = @(Get-GlowSettingsPath)
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Code Glow.lnk'
$startMenuPath = Join-Path ([Environment]::GetFolderPath('Programs')) 'Claude Code Glow.lnk'

# --- Stop it ---------------------------------------------------------------
# "stopped" first, so a hook firing mid-uninstall cannot revive the overlay.
# Then close every Glow.exe running from the state dir - the overlay and any
# open settings window - matched by full path, never by name, so another copy
# of Glow.exe elsewhere is left alone.
if (Test-Path -LiteralPath $stateDir) {
    [System.IO.File]::WriteAllText((Join-Path $stateDir 'stopped'), '')
    $closed = @(Stop-GlowProcesses -StateDir $stateDir)
    if ($closed.Count) { Write-Host "Stopped Glow.exe (pid $($closed -join ', '))." }
}

# --- Shortcuts -------------------------------------------------------------
foreach ($lnk in $shortcutPath, $startMenuPath) {
    if (Test-Path -LiteralPath $lnk) {
        Remove-Item -LiteralPath $lnk -Force
        Write-Host "Removed $lnk"
    }
}

# --- Toasts ----------------------------------------------------------------
# The claude-glow: link and the toast app id. Quiet if they were never there.
Unregister-GlowProtocol
Unregister-GlowToastApp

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
