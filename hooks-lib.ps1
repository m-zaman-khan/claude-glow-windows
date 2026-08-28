<#
  Shared settings.json surgery for install.ps1, uninstall.ps1 and test-hooks.ps1.
  Dot-source it; it defines functions and does nothing on its own.
#>

# Every hook entry we add runs cmd.exe against a path under \claude-glow\, which
# is how we recognise our own entries later without tagging them.
$script:GlowMarker = 'claude-glow'

function ConvertTo-GlowHashtable {
    <#
      ConvertFrom-Json hands back PSCustomObjects, which are painful to mutate,
      and PowerShell 5.1 has no -AsHashtable. Recurse once and work with
      hashtables the rest of the way.
    #>
    param($InputObject)

    if ($InputObject -is [System.Management.Automation.PSCustomObject]) {
        $h = [ordered] @{}
        foreach ($p in $InputObject.PSObject.Properties) {
            $h[$p.Name] = ConvertTo-GlowHashtable $p.Value
        }
        return $h
    }
    if ($InputObject -is [object[]]) {
        # The leading comma stops PowerShell unrolling a single-element array.
        return , @($InputObject | ForEach-Object { ConvertTo-GlowHashtable $_ })
    }
    return $InputObject
}

function Get-GlowHookPair {
    <#
      The two hook bodies, per platform. Both use exec form (command + args),
      which spawns the executable directly with no shell in front of it, and
      sidesteps quoting entirely - which matters, because the flag path sits
      under a user profile that may well contain a space.
    #>
    param(
        [ValidateSet('Windows', 'Wsl')] [string] $Platform = 'Windows',
        [Parameter(Mandatory)] [string] $FlagPath,
        # Resolved at install time from the distro itself, so this works on
        # busybox distros where the coreutils live in /bin rather than /usr/bin.
        [string] $TouchExe = '/usr/bin/touch',
        [string] $RmExe    = '/usr/bin/rm'
    )

    if ($Platform -eq 'Wsl') {
        return @{
            On  = [ordered] @{ type = 'command'; command = $TouchExe; args = @($FlagPath);       async = $true }
            Off = [ordered] @{ type = 'command'; command = $RmExe;    args = @('-f', $FlagPath); async = $true }
        }
    }

    # cmd.exe is ~10ms, versus ~300ms to boot PowerShell on every PostToolUse.
    # 'type nul>' rather than 'echo on>' because cmd treats `echo on` as the
    # echo-mode command, not as text.
    return @{
        On  = [ordered] @{ type = 'command'; command = 'cmd.exe'
                           args = @('/c', "type nul>`"$FlagPath`"");        async = $true }
        Off = [ordered] @{ type = 'command'; command = 'cmd.exe'
                           args = @('/c', "del /q /f `"$FlagPath`" 2>nul"); async = $true }
    }
}

function Get-GlowWiring {
    <#
      The event -> glow mapping, mirroring the macOS version. Notification and
      PreToolUse are narrowed by matcher so the glow only fires on events that
      genuinely need a human.
    #>
    param(
        [Parameter(Mandatory)] [string] $FlagPath,
        [ValidateSet('Windows', 'Wsl')] [string] $Platform = 'Windows',
        [string] $TouchExe = '/usr/bin/touch',
        [string] $RmExe    = '/usr/bin/rm'
    )

    $pair = Get-GlowHookPair -Platform $Platform -FlagPath $FlagPath -TouchExe $TouchExe -RmExe $RmExe
    $on   = $pair.On
    $off  = $pair.Off

    return @(
        # Glow on: Claude is blocked on you.
        [pscustomobject] @{ Event = 'Stop';         Matcher = $null; Hook = $on }
        [pscustomobject] @{ Event = 'Notification'
                            Matcher = 'permission_prompt|elicitation_dialog|elicitation_url_dialog'
                            Hook = $on }
        [pscustomobject] @{ Event = 'PreToolUse';   Matcher = 'AskUserQuestion'; Hook = $on }

        # Glow off: you have unblocked it, or the session is over.
        [pscustomobject] @{ Event = 'UserPromptSubmit'; Matcher = $null; Hook = $off }
        # PostToolUse covers the approved-a-permission case; no hook fires at the
        # moment you click approve.
        [pscustomobject] @{ Event = 'PostToolUse';      Matcher = $null; Hook = $off }
        [pscustomobject] @{ Event = 'SessionEnd';       Matcher = $null; Hook = $off }
    )
}

function Test-GlowHook {
    # Ours iff it points at something under \claude-glow\ - true for the Windows
    # cmd.exe form and the WSL touch/rm form alike, so no tagging is needed.
    param($Hook)
    if ($null -eq $Hook) { return $false }
    $text = (@($Hook.command) + @($Hook.args)) -join ' '
    return ($text -like "*$script:GlowMarker*")
}

function Merge-GlowHook {
    <#
      Add our hook entries to a settings hashtable, leaving every other hook
      alone. Safe to run repeatedly: an existing claude-glow entry in the right
      group is replaced rather than duplicated. Returns the same hashtable.
    #>
    param(
        [Parameter(Mandatory)] $Settings,
        [Parameter(Mandatory)] [string] $FlagPath,
        [ValidateSet('Windows', 'Wsl')] [string] $Platform = 'Windows',
        [string] $TouchExe = '/usr/bin/touch',
        [string] $RmExe    = '/usr/bin/rm'
    )

    if (-not $Settings.Contains('hooks')) { $Settings['hooks'] = [ordered] @{} }
    $hooks = $Settings['hooks']

    foreach ($w in (Get-GlowWiring -FlagPath $FlagPath -Platform $Platform -TouchExe $TouchExe -RmExe $RmExe)) {
        if (-not $hooks.Contains($w.Event)) { $hooks[$w.Event] = @() }

        # A group is ours to join when its matcher is identical; anything else is
        # somebody else's wiring and must not be touched.
        $group = @($hooks[$w.Event]) | Where-Object {
            $existing = if ($_.Contains('matcher')) { $_['matcher'] } else { $null }
            $existing -eq $w.Matcher
        } | Select-Object -First 1

        if (-not $group) {
            $group = [ordered] @{}
            if ($w.Matcher) { $group['matcher'] = $w.Matcher }
            $group['hooks'] = @()
            $hooks[$w.Event] = @(@($hooks[$w.Event]) + $group)
        }

        $kept = @(@($group['hooks']) | Where-Object { -not (Test-GlowHook $_) })
        $group['hooks'] = @($kept + $w.Hook)
    }

    return $Settings
}

function Remove-GlowHook {
    <#
      Strip every claude-glow entry back out, then drop any group or event array
      we emptied so uninstalling leaves no litter behind.
    #>
    param([Parameter(Mandatory)] $Settings)

    if (-not $Settings.Contains('hooks')) { return $Settings }
    $hooks = $Settings['hooks']

    foreach ($event in @($hooks.Keys)) {
        $groups = @()
        foreach ($group in @($hooks[$event])) {
            $kept = @(@($group['hooks']) | Where-Object { -not (Test-GlowHook $_) })
            if ($kept.Count -gt 0) {
                $group['hooks'] = @($kept)
                $groups += $group
            }
        }
        if ($groups.Count -gt 0) { $hooks[$event] = @($groups) } else { $hooks.Remove($event) }
    }

    if ($hooks.Count -eq 0) { $Settings.Remove('hooks') }
    return $Settings
}

function Read-GlowSettings {
    param([Parameter(Mandatory)] [string] $Path)
    if (-not (Test-Path -LiteralPath $Path)) { return [ordered] @{} }
    $raw = Get-Content -LiteralPath $Path -Raw
    if ([string]::IsNullOrWhiteSpace($raw)) { return [ordered] @{} }
    return ConvertTo-GlowHashtable ($raw.TrimStart([char] 0xFEFF) | ConvertFrom-Json)
}

function Write-GlowSettings {
    param(
        [Parameter(Mandatory)] $Settings,
        [Parameter(Mandatory)] [string] $Path
    )
    $dir = Split-Path -Parent $Path
    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    # Depth well past anything a settings file nests to; the default of 2 would
    # silently stringify our hook objects.
    $json = $Settings | ConvertTo-Json -Depth 32
    # UTF-8 with NO BOM. Set-Content -Encoding UTF8 emits one on PowerShell 5.1,
    # and a leading BOM makes JSON.parse throw - this file is read by Node.
    [System.IO.File]::WriteAllText($Path, $json, (New-Object System.Text.UTF8Encoding $false))
}

# --- WSL -------------------------------------------------------------------
# Claude Code running inside WSL fires its hooks in Linux, so they need Linux
# paths pointing at the same flag file on the Windows side.

function Get-WslDefaultDistro {
    if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) { return $null }
    try {
        # wsl.exe emits UTF-16LE. PowerShell 5.1 decodes it as ANSI and hands
        # back strings full of NULs unless the console encoding is set first.
        $prev = [Console]::OutputEncoding
        [Console]::OutputEncoding = [System.Text.Encoding]::Unicode
        try   { $lines = @(& wsl.exe -l -v 2>$null) }
        finally { [Console]::OutputEncoding = $prev }
    } catch { return $null }

    foreach ($line in $lines) {
        # The default distro is the one flagged with a leading asterisk.
        if ($line -match '^\s*\*\s+(\S+)') { return $Matches[1] }
    }
    return $null
}

function Get-WslGlowTarget {
    <#
      Everything install/uninstall needs for one distro, or $null if that distro
      cannot host the overlay hooks. Never throws: a broken or stopped distro
      should skip, not abort the whole install.
    #>
    param(
        [Parameter(Mandatory)] [string] $Distro,
        [Parameter(Mandatory)] [string] $WindowsFlagPath
    )

    function Invoke-Wsl {
        param([string[]] $WslArgs)
        $prev = [Console]::OutputEncoding
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        try   { return (@(& wsl.exe -d $Distro -e @WslArgs 2>$null) | Select-Object -First 1) }
        finally { [Console]::OutputEncoding = $prev }
    }

    try {
        $wslHome = (Invoke-Wsl @('sh', '-c', 'echo $HOME'))
        $flag    = (Invoke-Wsl @('wslpath', '-a', $WindowsFlagPath))
        $touch   = (Invoke-Wsl @('sh', '-c', 'command -v touch'))
        $rm      = (Invoke-Wsl @('sh', '-c', 'command -v rm'))
    } catch { return $null }

    foreach ($v in @($wslHome, $flag, $touch, $rm)) {
        if ([string]::IsNullOrWhiteSpace($v)) { return $null }
    }
    $wslHome = $wslHome.Trim(); $flag = $flag.Trim(); $touch = $touch.Trim(); $rm = $rm.Trim()

    # \\wsl.localhost\ is the Windows 11 share; older builds only answer to \\wsl$\.
    $settings = $null
    foreach ($prefix in @('\\wsl.localhost\', '\\wsl$\')) {
        $candidate = $prefix + $Distro + ($wslHome -replace '/', '\') + '\.claude\settings.json'
        $parent    = Split-Path -Parent $candidate
        if (Test-Path -LiteralPath $parent) { $settings = $candidate; break }
        # .claude may not exist yet, but the home directory tells us the share works.
        $grand = Split-Path -Parent $parent
        if (Test-Path -LiteralPath $grand) { $settings = $candidate; break }
    }
    if (-not $settings) { return $null }

    return [pscustomobject] @{
        Distro       = $Distro
        SettingsPath = $settings
        FlagPath     = $flag
        TouchExe     = $touch
        RmExe        = $rm
    }
}
