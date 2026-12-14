<#
.SYNOPSIS
  Install Claude Code Glow: build Glow.exe, wire the Claude Code hooks, add the
  Start menu and Startup entries, and start the overlay.

.DESCRIPTION
  Safe to re-run. settings.ini is kept, every settings.json is backed up before
  it changes, and "start with Windows" is re-enabled if Task Manager disabled it.
  Claude Code reloads hooks on its own, so open sessions pick them up.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Wire the hooks but don't start with Windows.
    [switch] $NoAutoStart,

    # Also wire Claude Code inside WSL. The overlay itself stays on Windows.
    [switch] $Wsl,

    # WSL distro to wire. Defaults to the default distro.
    [string] $WslDistro,

    # Only re-wire the Claude Code hooks. The settings window's Fix it runs this.
    [switch] $HooksOnly,

    # Where to download the sources from when this script is piped from the web.
    [string] $Repo   = 'm-zaman-khan/claude-glow-windows',
    [string] $Branch = 'main',

    # A release to install, like 1.0.0. Piped from the web, the latest release
    # is installed by default (or -Branch, when given).
    [string] $Version,

    [Parameter(DontShow)] [long] $StartedAt
)

# Piped through `irm | iex`, this runs in the caller's own scope; the block keeps
# its preferences and helpers from leaking into their session.
$here  = if ($PSCommandPath) { Split-Path -Parent $PSCommandPath } else { '' }
$bound = $PSBoundParameters
& {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference    = 'SilentlyContinue'   # Windows PowerShell's progress bar slows downloads badly

    # ------------------------------------------------------------------ output
    $started = if ($StartedAt) { New-Object DateTime $StartedAt } else { [DateTime]::UtcNow }
    $tty  = -not [Console]::IsOutputRedirected
    $rich = $tty -and ($env:WT_SESSION -or $env:TERM_PROGRAM -eq 'vscode')
    $mark = if ($rich) { @{ run = [char]0x25CB; ok = [char]0x2713; skip = [char]0x2013; fail = [char]0x2717 } }
            else       { @{ run = '.'; ok = '+'; skip = '-'; fail = 'x' } }
    $tint = @{ run = 'DarkGray'; ok = 'Green'; skip = 'DarkGray'; fail = 'Red' }
    $ui   = @{ Name = ''; Clock = $null }

    function Write-Live([string] $Text) {
        if (-not $tty) { return }
        $w = [Math]::Max(20, [Console]::BufferWidth - 1)
        if ($Text.Length -gt $w) { $Text = $Text.Substring(0, $w) }
        Write-Host ("`r" + $Text.PadRight($w) + "`r") -NoNewline -ForegroundColor DarkGray
    }

    function Start-Step([string] $Name, [string] $Detail) {
        $ui.Name  = $Name
        $ui.Clock = [Diagnostics.Stopwatch]::StartNew()
        Write-Live ('  {0} {1,-12}{2}' -f $mark.run, $Name, $Detail)
    }

    function Update-Step([string] $Detail) { Write-Live ('  {0} {1,-12}{2}' -f $mark.run, $ui.Name, $Detail) }

    function Complete-Step([string] $Detail, [string] $State = 'ok') {
        Write-Live ''
        $secs = $ui.Clock.Elapsed.TotalSeconds
        if ($State -eq 'ok' -and $secs -ge 0.3) { $Detail += ('  {0:N1}s' -f $secs) }
        Write-Host ('  {0} ' -f $mark[$State]) -NoNewline -ForegroundColor $tint[$State]
        Write-Host ('{0,-12}' -f $ui.Name) -NoNewline
        Write-Host $Detail -ForegroundColor DarkGray
        $ui.Name = ''
    }

    function Write-Failure($Err) {
        if ($ui.Name) { Complete-Step 'failed' 'fail' }
        $ex = $Err.Exception
        if ($ex -is [Management.Automation.MethodInvocationException] -and $ex.InnerException) { $ex = $ex.InnerException }
        Write-Host ''
        foreach ($line in ($ex.Message -split "`r?`n")) { Write-Host "  $line" -ForegroundColor Red }
        Write-Host ''
    }

    function Format-Path([string] $Path) {
        $home_ = [Environment]::GetFolderPath('UserProfile')
        if ($Path.StartsWith($home_, [StringComparison]::OrdinalIgnoreCase)) { return '~' + $Path.Substring($home_.Length) }
        $Path
    }

    if (-not $StartedAt -and -not $HooksOnly) {
        $esc = [char]27
        Write-Host ''
        if ($rich) { Write-Host "  $esc[38;2;224;120;47m$([char]0x25CF)$esc[0m " -NoNewline }
        else       { Write-Host '  * ' -NoNewline -ForegroundColor DarkYellow }
        Write-Host 'Claude Code Glow' -NoNewline
        Write-Host '  screen-edge glow when Claude Code needs you' -ForegroundColor DarkGray
        Write-Host ''
    }

    # --------------------------------------------------------------- bootstrap
    # No sources beside this script means it was piped from the web: download the
    # repo, then hand over to the copy on disk in a child process, so the user's
    # execution policy and session are left alone.
    if (-not $here -or -not (Test-Path -LiteralPath (Join-Path $here 'src\Glow.cs'))) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $app = Join-Path $env:LOCALAPPDATA 'claude-glow\app'
        $tmp = Join-Path $env:TEMP ('claude-glow-' + [Guid]::NewGuid().ToString('N'))
        $zip = "$tmp.zip"
        try {
            Start-Step 'Download' $Repo
            # The latest release unless a version or a branch was asked for; a repo
            # with no release yet falls back to the branch.
            $ref = "refs/heads/$Branch"; $what = $Branch
            if ($Version) { $what = 'v' + $Version.TrimStart('v'); $ref = "refs/tags/$what" }
            elseif (-not $bound.ContainsKey('Branch')) {
                try {
                    $probe = [Net.HttpWebRequest]::Create("https://github.com/$Repo/releases/latest")
                    $probe.AllowAutoRedirect = $false
                    $probe.UserAgent = 'claude-glow-installer'
                    $r = $probe.GetResponse()
                    try { $loc = $r.Headers['Location'] } finally { $r.Dispose() }
                    if ($loc -match '/releases/tag/([^/?#]+)$') { $what = $Matches[1]; $ref = "refs/tags/$what" }
                } catch { }
            }
            Update-Step "$Repo $what"
            $req = [Net.HttpWebRequest]::Create("https://github.com/$Repo/archive/$ref.zip")
            $req.UserAgent = 'claude-glow-installer'
            try { $res = $req.GetResponse() }
            catch [Net.WebException] {
                if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) { throw "Not found on GitHub: $Repo $what." }
                throw "Could not reach GitHub: $($_.Exception.Message)"
            }
            try {
                $in  = $res.GetResponseStream()
                $out = [IO.File]::Create($zip)
                try {
                    $buf = New-Object byte[] 65536
                    $got = 0
                    while (($n = $in.Read($buf, 0, $buf.Length)) -gt 0) {
                        $out.Write($buf, 0, $n)
                        $got += $n
                        if ($res.ContentLength -gt 0) { Update-Step ('{0} {1}  {2:N0} / {3:N0} KB' -f $Repo, $what, ($got / 1KB), ($res.ContentLength / 1KB)) }
                        else                          { Update-Step ('{0} {1}  {2:N0} KB' -f $Repo, $what, ($got / 1KB)) }
                    }
                } finally { $out.Dispose() }
            } finally { $res.Dispose() }

            Update-Step 'unpacking'
            Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force
            $src = Get-ChildItem -LiteralPath $tmp -Directory | Select-Object -First 1
            if (-not $src -or -not (Test-Path -LiteralPath (Join-Path $src.FullName 'install.ps1'))) {
                throw "The archive downloaded from $Repo has no install.ps1."
            }
            # Replace the app folder wholesale so an upgrade can't leave stale files behind.
            Remove-Item -LiteralPath $app -Recurse -Force -ErrorAction SilentlyContinue
            New-Item -ItemType Directory -Path $app -Force | Out-Null
            Copy-Item -Path (Join-Path $src.FullName '*') -Destination $app -Recurse -Force
            Complete-Step ('{0} {1}  {2:N0} KB' -f $Repo, $what, ($got / 1KB))
        } catch {
            Write-Failure $_
            return
        } finally {
            Remove-Item -LiteralPath $zip, $tmp -Recurse -Force -ErrorAction SilentlyContinue
        }

        $argv = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $app 'install.ps1'), '-StartedAt', $started.Ticks)
        if ($bound.NoAutoStart) { $argv += '-NoAutoStart' }
        if ($bound.Wsl)         { $argv += '-Wsl' }
        if ($bound.WslDistro)   { $argv += @('-WslDistro', $WslDistro) }
        if ($bound.HooksOnly)   { $argv += '-HooksOnly' }
        & (Get-Process -Id $PID).Path @argv
        return
    }

    # ----------------------------------------------------------------- install
    . (Join-Path $here 'scripts\hooks-lib.ps1')

    $stateDir      = Join-Path $env:LOCALAPPDATA 'claude-glow'
    $glowExe       = Join-Path $stateDir 'Glow.exe'
    $flagPath      = Join-Path $stateDir 'glow'
    $stoppedPath   = Join-Path $stateDir 'stopped'
    $startupLink   = Join-Path ([Environment]::GetFolderPath('Startup'))  'Claude Code Glow.lnk'
    $startMenuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'Claude Code Glow.lnk'
    $description   = 'Screen-edge glow when Claude Code needs you'

    New-Item -ItemType Directory -Path $stateDir -Force | Out-Null

    if ($HooksOnly) {
        $cmd = Join-Path $stateDir 'glow.cmd'
        if (-not (Test-Path -LiteralPath $cmd)) { $cmd = (Write-GlowLauncher -StateDir $stateDir).Cmd }
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        foreach ($settingsPath in @(Get-GlowSettingsPath)) {
            if (Test-Path -LiteralPath $settingsPath) { Copy-Item -LiteralPath $settingsPath -Destination "$settingsPath.claude-glow-backup-$stamp" }
            Write-GlowSettings -Settings (Merge-GlowHook -Settings (Read-GlowSettings -Path $settingsPath) -LauncherPath $cmd) -Path $settingsPath
        }
        return
    }

    try {
        # "stopped" first so a hook firing mid-install can't revive the overlay, then
        # close every running Glow.exe: each holds a lock on the exe being replaced.
        Start-Step 'Compile' 'Glow.exe'
        [IO.File]::WriteAllText($stoppedPath, '')
        Stop-GlowProcesses -StateDir $stateDir | Out-Null
        $before = if (Test-Path -LiteralPath $glowExe) { (Get-Item -LiteralPath $glowExe).LastWriteTimeUtc } else { $null }
        $exe = Build-GlowExe -SourcePath (Join-Path $here 'src\Glow.cs') -OutputPath $glowExe
        if (-not $exe) {
            throw @"
Could not compile Glow.exe.

This needs csc.exe from the .NET Framework 4.x, normally at
  %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
It ships with Windows 10 and 11; a missing one usually means .NET Framework 4.x
is disabled or damaged. Re-run with -Verbose to see the compiler output.
"@
        }
        # Build-GlowExe keeps the old exe when it can't swap the new one in, and the
        # old exe doesn't understand the launcher written below.
        if ($before -and (Get-Item -LiteralPath $glowExe).LastWriteTimeUtc -eq $before) {
            throw "Could not replace $glowExe - something still has it open (an elevated copy of the overlay?). Close it and run the installer again."
        }
        $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
        Complete-Step ('Glow.exe {0}  {1:N0} KB' -f $version, ((Get-Item -LiteralPath $exe).Length / 1KB))

        Start-Step 'Toasts' 'registering'
        $toastIcon = Join-Path $stateDir 'glow.png'
        Write-GlowPng -Path $toastIcon
        Register-GlowToastApp -IconPath $toastIcon
        Register-GlowProtocol -ExePath $exe
        Complete-Step 'registered, off until turned on in Settings'

        Start-Step 'Launchers' 'writing'
        $launcher = Write-GlowLauncher -StateDir $stateDir
        [IO.File]::WriteAllText((Join-Path $stateDir 'installer'), (Join-Path $here 'install.ps1'))
        Complete-Step 'glow.cmd, glow.sh'

        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        foreach ($settingsPath in @(Get-GlowSettingsPath)) {
            Start-Step 'Hooks' (Format-Path $settingsPath)
            $note = ''
            if (Test-Path -LiteralPath $settingsPath) {
                Copy-Item -LiteralPath $settingsPath -Destination "$settingsPath.claude-glow-backup-$stamp"
                $note = '  (backup saved)'
            }
            $settings = Merge-GlowHook -Settings (Read-GlowSettings -Path $settingsPath) -LauncherPath $launcher.Cmd
            Write-GlowSettings -Settings $settings -Path $settingsPath
            Complete-Step ((Format-Path $settingsPath) + $note)
        }

        if ($Wsl) {
            Start-Step 'WSL' 'looking for a distro'
            $distro = if ($WslDistro) { $WslDistro } else { Get-WslDefaultDistro }
            $target = if ($distro) { Get-WslGlowTarget -Distro $distro -WindowsScriptPath $launcher.Sh } else { $null }
            if (-not $distro) {
                Complete-Step 'skipped: no WSL distro found' 'skip'
            } elseif (-not $target) {
                Complete-Step "skipped: could not reach '$distro'" 'skip'
            } else {
                if (Test-Path -LiteralPath $target.SettingsPath) {
                    Copy-Item -LiteralPath $target.SettingsPath -Destination "$($target.SettingsPath).claude-glow-backup-$stamp"
                }
                $wslSettings = Merge-GlowHook -Settings (Read-GlowSettings -Path $target.SettingsPath) `
                                              -LauncherPath $target.ScriptPath -ShExe $target.ShExe
                Write-GlowSettings -Settings $wslSettings -Path $target.SettingsPath
                Complete-Step "$($target.Distro)  (backup saved)"
            }
        }

        Start-Step 'Start menu' 'Claude Code Glow'
        New-GlowShortcut -Path $startMenuLink -Target $exe -Arguments '--settings' -Description $description -Icon $exe
        Complete-Step 'Claude Code Glow, opens Settings'

        Start-Step 'Apps list' 'Windows Settings'
        Copy-GlowUninstaller -SourceRoot $here -StateDir $stateDir
        Register-GlowUninstallEntry -ExePath $exe -StateDir $stateDir -Version $version
        Complete-Step 'uninstall from Windows Settings > Apps'

        Start-Step 'Autostart' 'Startup folder'
        if ($NoAutoStart) {
            Complete-Step 'skipped (-NoAutoStart)' 'skip'
        } else {
            New-GlowShortcut -Path $startupLink -Target $exe -Description $description
            Set-GlowStartupApproved -Enabled $true   # undo a Task Manager "Disable"
            Complete-Step 'starts with Windows'
        }

        # Start dark: session markers left from an earlier run belong to sessions
        # that are long gone. settings.ini is kept.
        Start-Step 'Overlay' 'starting'
        Remove-Item -LiteralPath $flagPath -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath (Join-Path $stateDir 'sessions') -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $stoppedPath -Force -ErrorAction SilentlyContinue
        $proc = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru
        Complete-Step "running  (pid $($proc.Id))"
    } catch {
        # Never leave the user with no overlay and self-heal blocked.
        Remove-Item -LiteralPath $stoppedPath -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $glowExe) { Start-Process -FilePath $glowExe -WindowStyle Hidden }
        Write-Failure $_
        Write-Host '  Install failed; the previous overlay was restarted.' -ForegroundColor DarkGray
        Write-Host ''
        exit 1
    }

    $total = ([DateTime]::UtcNow - $started).TotalSeconds
    Write-Host ''
    Write-Host ('  Installed in {0:N1}s. ' -f $total) -NoNewline -ForegroundColor Green
    Write-Host 'Open Claude Code sessions pick the hooks up on their own.'
    Write-Host ''
    Write-Host '    Settings   ' -NoNewline -ForegroundColor DarkGray; Write-Host 'Start menu > Claude Code Glow'
    Write-Host '    Try it     ' -NoNewline -ForegroundColor DarkGray; Write-Host "New-Item -ItemType File -Force '$flagPath'"
    Write-Host '    Uninstall  ' -NoNewline -ForegroundColor DarkGray; Write-Host 'Settings > More > Uninstall, or Windows Settings > Apps'
    Write-Host ''
}
