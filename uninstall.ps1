<#
.SYNOPSIS
  Remove claude-glow: stop it, drop the shortcuts and toast registration, unwire the hooks.

.DESCRIPTION
  Each settings.json that held our hooks is backed up first; other hooks stay.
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

# "stopped" first, so a hook firing mid-uninstall cannot revive the overlay.
if (Test-Path -LiteralPath $stateDir) {
    [System.IO.File]::WriteAllText((Join-Path $stateDir 'stopped'), '')
    $closed = @(Stop-GlowProcesses -StateDir $stateDir)
    if ($closed.Count) { Write-Host "Stopped Glow.exe (pid $($closed -join ', '))." }
}

foreach ($lnk in $shortcutPath, $startMenuPath) {
    if (Test-Path -LiteralPath $lnk) {
        Remove-Item -LiteralPath $lnk -Force
        Write-Host "Removed $lnk"
    }
}
# Task Manager's enabled/disabled state for the Startup entry outlives the .lnk.
Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder' `
                    -Name 'Claude Code Glow.lnk' -ErrorAction SilentlyContinue

Unregister-GlowProtocol
Unregister-GlowToastApp
# Windows adds this for the app id on its first toast.
Remove-Item -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\ClaudeCode.Glow' `
            -Recurse -Force -ErrorAction SilentlyContinue

# WSL hooks too, whether or not install ran with -Wsl.
$distro = Get-WslDefaultDistro
if ($distro) {
    $target = Get-WslGlowTarget -Distro $distro -WindowsScriptPath (Join-Path $stateDir 'glow.sh')
    if ($target) { $settingsPaths += $target.SettingsPath }
}
foreach ($settingsPath in $settingsPaths) {
    if (-not (Test-Path -LiteralPath $settingsPath)) { continue }
    # One unreadable file must not stop the rest of the uninstall.
    try {
        $settings = Read-GlowSettings -Path $settingsPath
        $before   = $settings | ConvertTo-Json -Depth 32
        $settings = Remove-GlowHook -Settings $settings
        # A file with none of our hooks is left byte for byte as it was.
        if (($settings | ConvertTo-Json -Depth 32) -eq $before) { continue }
        $backup = "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        Copy-Item -LiteralPath $settingsPath -Destination $backup
        Write-GlowSettings -Settings $settings -Path $settingsPath
        Write-Host "Unwired hooks from $settingsPath (backup: $backup)"
    } catch {
        Write-Warning "Could not unwire $settingsPath - remove its claude-glow hooks by hand. $_"
    }
}

if (Test-Path -LiteralPath $stateDir) {
    Remove-Item -LiteralPath $stateDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $stateDir) { Write-Warning "Could not remove all of $stateDir; something still has a file in it open." }
}

Write-Host ''
Write-Host 'claude-glow removed. Restart Claude Code to drop the hooks.'
