<#
.SYNOPSIS
  Remove Claude Code Glow: stop it, drop the shortcuts and toast registration,
  unwire the hooks and delete its state directory.

.DESCRIPTION
  Each settings.json that held our hooks is backed up first; other hooks stay.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Keep the window open at the end, for when the app or Windows started it.
    [switch] $Wait
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $root 'scripts\hooks-lib.ps1')
# This copy may live in the folder it deletes, and Windows won't delete a working directory.
Set-Location -LiteralPath $env:TEMP

$rich = -not [Console]::IsOutputRedirected -and ($env:WT_SESSION -or $env:TERM_PROGRAM -eq 'vscode')
$mark = if ($rich) { @{ ok = [char]0x2713; skip = [char]0x2013; fail = [char]0x2717 } } else { @{ ok = '+'; skip = '-'; fail = 'x' } }
$tint = @{ ok = 'Green'; skip = 'DarkGray'; fail = 'Red' }

function Write-Step([string] $Name, [string] $Detail, [string] $State = 'ok') {
    Write-Host ('  {0} ' -f $mark[$State]) -NoNewline -ForegroundColor $tint[$State]
    Write-Host ('{0,-12}' -f $Name) -NoNewline
    Write-Host $Detail -ForegroundColor DarkGray
}

function Format-Path([string] $Path) {
    $home_ = [Environment]::GetFolderPath('UserProfile')
    if ($Path.StartsWith($home_, [StringComparison]::OrdinalIgnoreCase)) { return '~' + $Path.Substring($home_.Length) }
    $Path
}

$stateDir      = Join-Path $env:LOCALAPPDATA 'claude-glow'
$settingsPaths = @(Get-GlowSettingsPath)
$startupLink   = Join-Path ([Environment]::GetFolderPath('Startup'))  'Claude Code Glow.lnk'
$startMenuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'Claude Code Glow.lnk'

Write-Host ''
Write-Host '  Uninstalling Claude Code Glow'
Write-Host ''

# "stopped" first, so a hook firing mid-uninstall can't revive the overlay.
$closed = @()
if (Test-Path -LiteralPath $stateDir) {
    [IO.File]::WriteAllText((Join-Path $stateDir 'stopped'), '')
    $closed = @(Stop-GlowProcesses -StateDir $stateDir)
}
if ($closed.Count) { Write-Step 'Overlay' "stopped  (pid $($closed -join ', '))" }
else               { Write-Step 'Overlay' 'not running' 'skip' }

foreach ($lnk in $startupLink, $startMenuLink) {
    if (Test-Path -LiteralPath $lnk) { Remove-Item -LiteralPath $lnk -Force }
}
# Task Manager's enabled/disabled state for the Startup entry outlives the .lnk.
Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder' `
                    -Name 'Claude Code Glow.lnk' -ErrorAction SilentlyContinue
Write-Step 'Shortcuts' 'Start menu and Startup removed'

Unregister-GlowProtocol
Unregister-GlowToastApp
# Windows adds this for the app id on its first toast.
Remove-Item -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\ClaudeCode.Glow' `
            -Recurse -Force -ErrorAction SilentlyContinue
Write-Step 'Toasts' 'unregistered'

Unregister-GlowUninstallEntry
Write-Step 'Apps list' 'removed from Windows Settings'

# WSL hooks too, whether or not install ran with -Wsl.
$distro = Get-WslDefaultDistro
if ($distro) {
    $target = Get-WslGlowTarget -Distro $distro -WindowsScriptPath (Join-Path $stateDir 'glow.sh')
    if ($target) { $settingsPaths += $target.SettingsPath }
}
$unwired = 0
foreach ($settingsPath in $settingsPaths) {
    if (-not (Test-Path -LiteralPath $settingsPath)) { continue }
    try {
        $settings = Read-GlowSettings -Path $settingsPath
        $before   = $settings | ConvertTo-Json -Depth 32
        $settings = Remove-GlowHook -Settings $settings
        # A file with none of our hooks is left byte for byte as it was.
        if (($settings | ConvertTo-Json -Depth 32) -eq $before) { continue }
        Copy-Item -LiteralPath $settingsPath -Destination "$settingsPath.claude-glow-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
        Write-GlowSettings -Settings $settings -Path $settingsPath
        Write-Step 'Hooks' ((Format-Path $settingsPath) + '  (backup saved)')
        $unwired++
    } catch {
        Write-Step 'Hooks' "$(Format-Path $settingsPath): $($_.Exception.Message). Remove its claude-glow hooks by hand." 'fail'
    }
}
if (-not $unwired) { Write-Step 'Hooks' 'none found' 'skip' }

if (Test-Path -LiteralPath $stateDir) {
    Remove-Item -LiteralPath $stateDir -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $stateDir) { Write-Step 'Files' "could not remove all of $stateDir; something still has a file in it open" 'fail' }
    else                                  { Write-Step 'Files' "$stateDir deleted" }
}

Write-Host ''
Write-Host '  Removed. ' -NoNewline -ForegroundColor Green
Write-Host 'Open Claude Code sessions drop the hooks on their own.'
Write-Host ''
if ($Wait -and -not [Console]::IsInputRedirected) {
    Write-Host '  Press any key to close this window.' -ForegroundColor DarkGray
    [void][Console]::ReadKey($true)
}
