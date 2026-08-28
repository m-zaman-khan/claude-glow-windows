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

function Get-GlowWiring {
    <#
      The event -> glow mapping, mirroring the macOS version. Notification and
      PreToolUse are narrowed by matcher so the glow only fires on events that
      genuinely need a human.
    #>
    param([Parameter(Mandatory)] [string] $FlagPath)

    # Exec form (command + args) spawns cmd.exe directly with no shell in front
    # of it: about 10ms, versus ~300ms to boot PowerShell on every PostToolUse.
    # 'type nul>' rather than 'echo on>' because cmd treats `echo on` as the
    # echo-mode command, not as text.
    $on  = [ordered] @{ type = 'command'; command = 'cmd.exe'
                        args = @('/c', "type nul>`"$FlagPath`"");        async = $true }
    $off = [ordered] @{ type = 'command'; command = 'cmd.exe'
                        args = @('/c', "del /q /f `"$FlagPath`" 2>nul"); async = $true }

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
    param($Hook)
    if ($null -eq $Hook) { return $false }
    $argText = @($Hook.args) -join ' '
    return ($Hook.command -eq 'cmd.exe' -and $argText -like "*$script:GlowMarker*")
}

function Merge-GlowHook {
    <#
      Add our hook entries to a settings hashtable, leaving every other hook
      alone. Safe to run repeatedly: an existing claude-glow entry in the right
      group is replaced rather than duplicated. Returns the same hashtable.
    #>
    param(
        [Parameter(Mandatory)] $Settings,
        [Parameter(Mandatory)] [string] $FlagPath
    )

    if (-not $Settings.Contains('hooks')) { $Settings['hooks'] = [ordered] @{} }
    $hooks = $Settings['hooks']

    foreach ($w in (Get-GlowWiring -FlagPath $FlagPath)) {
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
    return ConvertTo-GlowHashtable ($raw | ConvertFrom-Json)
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
    ($Settings | ConvertTo-Json -Depth 32) | Set-Content -LiteralPath $Path -Encoding UTF8
}
