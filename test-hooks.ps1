<#
  Self-check for the settings.json surgery, which is the only part of this repo
  that can quietly eat someone else's config, and for the generated launcher
  scripts, which are what keep two concurrent sessions from clearing each
  other's glow.

      powershell -ExecutionPolicy Bypass -File test-hooks.ps1
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'hooks-lib.ps1')

$launcher = 'C:\Users\test user\AppData\Local\claude-glow\glow.cmd'
$fails = 0

function Assert {
    param([string] $Name, [bool] $Condition)
    if ($Condition) {
        Write-Host "  ok   $Name"
    } else {
        Write-Host "  FAIL $Name" -ForegroundColor Red
        $script:fails++
    }
}

# Round-trip through JSON the way install.ps1 does, so the test exercises the
# real ConvertTo-Json / ConvertFrom-Json shapes rather than in-memory hashtables.
function Roundtrip {
    param($Settings)
    return ConvertTo-GlowHashtable (($Settings | ConvertTo-Json -Depth 32) | ConvertFrom-Json)
}

function Count-GlowHook {
    param($Settings)
    $n = 0
    if ($Settings.Contains('hooks')) {
        foreach ($event in $Settings['hooks'].Keys) {
            foreach ($group in @($Settings['hooks'][$event])) {
                foreach ($h in @($group['hooks'])) { if (Test-GlowHook $h) { $n++ } }
            }
        }
    }
    return $n
}

$wiringCount = (Get-GlowWiring -LauncherPath $launcher).Count

Write-Host 'empty settings'
$s = Roundtrip (Merge-GlowHook -Settings ([ordered] @{}) -LauncherPath $launcher)
Assert 'adds one hook per wiring entry' ((Count-GlowHook $s) -eq $wiringCount)
Assert 'Stop group has no matcher'      (-not @($s.hooks.Stop)[0].Contains('matcher'))
Assert 'PreToolUse matcher is set'      (@($s.hooks.PreToolUse)[0]['matcher'] -eq 'AskUserQuestion')
Assert 'exec form, not shell form'      ($null -ne @(@($s.hooks.Stop)[0]['hooks'])[0]['args'])
Assert 'launcher path passed as argv, so its space needs no quoting' (
    @(@(@($s.hooks.Stop)[0]['hooks'])[0]['args']) -contains $launcher)

Write-Host 'finished vs blocked'
# Stop means "your answer is ready", not "Claude is blocked" - an idle tab must
# not hold the screen, while a real block must.
$stopHook = @(@($s.hooks.Stop)[0]['hooks'])[0]
$askHook  = @(@($s.hooks.PreToolUse)[0]['hooks'])[0]
$notifHook= @(@($s.hooks.Notification)[0]['hooks'])[0]
$endHook  = @(@($s.hooks.SessionEnd)[0]['hooks'])[0]
$offHook  = @(@($s.hooks.UserPromptSubmit)[0]['hooks'])[0]
Assert 'Stop marks the turn finished'        (@($stopHook['args'])[-1] -eq 'done')
Assert 'AskUserQuestion marks it blocked'    (@($askHook['args'])[-1]  -eq 'on')
Assert 'permission prompts mark it blocked'  (@($notifHook['args'])[-1] -eq 'on')
Assert 'answering clears'                    (@($offHook['args'])[-1]  -eq 'off')
# SessionEnd is not the same as answering: with claude -p the session ends the
# instant the turn does, and clearing the finished marker there would kill the
# signal before it could ever show.
Assert 'SessionEnd only drops the block'     (@($endHook['args'])[-1]  -eq 'end')

Write-Host 'idempotent'
$twice = Roundtrip (Merge-GlowHook -Settings $s -LauncherPath $launcher)
Assert 're-running adds nothing' ((Count-GlowHook $twice) -eq $wiringCount)

Write-Host 'preserves unrelated config'
$existing = ConvertTo-GlowHashtable (@'
{
  "model": "opus",
  "hooks": {
    "PostToolUse": [
      { "matcher": "Edit", "hooks": [ { "type": "command", "command": "prettier --write" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "say done" } ] }
    ]
  }
}
'@ | ConvertFrom-Json)

$merged = Roundtrip (Merge-GlowHook -Settings $existing -LauncherPath $launcher)
Assert 'top-level keys survive'      ($merged['model'] -eq 'opus')
Assert 'foreign matcher group kept'  (@($merged.hooks.PostToolUse | Where-Object { $_['matcher'] -eq 'Edit' }).Count -eq 1)
Assert 'foreign hook not displaced'  (@(@($merged.hooks.Stop)[0]['hooks'] | Where-Object { $_['command'] -eq 'say done' }).Count -eq 1)
Assert 'joined the matcherless Stop group, did not fork one' (@($merged.hooks.Stop).Count -eq 1)
Assert 'glow hooks all present'      ((Count-GlowHook $merged) -eq $wiringCount)

Write-Host 'uninstall'
$clean = Roundtrip (Remove-GlowHook -Settings $merged)
Assert 'no glow hooks left'         ((Count-GlowHook $clean) -eq 0)
Assert 'foreign hooks still there'  (@(@($clean.hooks.Stop)[0]['hooks'] | Where-Object { $_['command'] -eq 'say done' }).Count -eq 1)
Assert 'prettier still there'       (@($clean.hooks.PostToolUse).Count -eq 1)
Assert 'emptied events dropped'     (-not $clean.hooks.Contains('UserPromptSubmit'))
Assert 'top-level keys survive'     ($clean['model'] -eq 'opus')

Write-Host 'wsl wiring'
$wslScript = '/mnt/c/Users/test user/AppData/Local/claude-glow/glow.sh'
$w = Roundtrip (Merge-GlowHook -Settings ([ordered] @{}) -LauncherPath $wslScript -ShExe '/bin/sh')
$wslDone = @(@($w.hooks.Stop)[0]['hooks'])[0]
$wslOn   = @(@($w.hooks.PreToolUse)[0]['hooks'])[0]
$wslOff  = @(@($w.hooks.UserPromptSubmit)[0]['hooks'])[0]
$wslEnd  = @(@($w.hooks.SessionEnd)[0]['hooks'])[0]
Assert 'runs the distro sh'              ($wslDone['command'] -eq '/bin/sh')
Assert 'passes the script path first'    (@($wslDone['args'])[0] -eq $wslScript)
Assert 'Stop passes done'                (@($wslDone['args'])[1] -eq 'done')
Assert 'a block passes on'               (@($wslOn['args'])[1]   -eq 'on')
Assert 'off passes off'                  (@($wslOff['args'])[1]  -eq 'off')
Assert 'SessionEnd passes end'           (@($wslEnd['args'])[1]  -eq 'end')
Assert 'recognised as ours'            ((Count-GlowHook $w) -eq $wiringCount)
Assert 'uninstall strips wsl entries'  ((Count-GlowHook (Roundtrip (Remove-GlowHook -Settings $w))) -eq 0)

Write-Host 'settings path resolution'
# Claude Code honours CLAUDE_CONFIG_DIR. Ignoring it writes the hooks somewhere
# Claude Code never reads, and the glow silently never fires - which is exactly
# what happened on the first real install.
$savedCfg = $env:CLAUDE_CONFIG_DIR
try {
    Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    $default = [System.IO.Path]::Combine($env:USERPROFILE, '.claude\settings.json')
    Assert 'unset gives just the default' (
        (@(Get-GlowSettingsPath).Count -eq 1) -and (@(Get-GlowSettingsPath)[0] -eq $default))
    # A drive that does not exist on this machine: the resolver must not care.
    $env:CLAUDE_CONFIG_DIR = 'Q:\alt\.claude-alt'
    $both = @(Get-GlowSettingsPath)
    Assert 'set gives BOTH, so an IDE extension on the default is wired too' ($both.Count -eq 2)
    Assert '  default first'          ($both[0] -eq $default)
    Assert '  CLAUDE_CONFIG_DIR next' ($both[1] -eq 'Q:\alt\.claude-alt\settings.json')
    $env:CLAUDE_CONFIG_DIR = [System.IO.Path]::Combine($env:USERPROFILE, '.claude')
    Assert 'pointing at the default is not duplicated' (@(Get-GlowSettingsPath).Count -eq 1)
    $env:CLAUDE_CONFIG_DIR = '   '
    Assert 'blank falls back to the default alone' (@(Get-GlowSettingsPath).Count -eq 1)
} finally {
    if ($null -eq $savedCfg) { Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue }
    else { $env:CLAUDE_CONFIG_DIR = $savedCfg }
}

Write-Host 'settings file encoding'
$tmp = Join-Path $env:TEMP "claude-glow-bom-$PID.json"
Write-GlowSettings -Settings (Merge-GlowHook -Settings ([ordered] @{ model = 'opus' }) -LauncherPath $launcher) -Path $tmp
$bytes = [System.IO.File]::ReadAllBytes($tmp)
# A leading BOM makes Node's JSON.parse throw, and this file is read by Node.
Assert 'no UTF-8 BOM' (-not ($bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF))
Assert 'round-trips as valid JSON' (
    ((Get-Content -LiteralPath $tmp -Raw | ConvertFrom-Json).model) -eq 'opus')
Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host 'uninstall from a file we never touched'
$virgin = ConvertTo-GlowHashtable ('{"model":"opus"}' | ConvertFrom-Json)
$after  = Remove-GlowHook -Settings $virgin
Assert 'no-op' ($after['model'] -eq 'opus' -and -not $after.Contains('hooks'))

# ---------------------------------------------------------------------------
# The launcher is what actually fixes the multi-session bug, so drive the real
# generated script rather than trusting that it says the right things.
Write-Host 'launcher scripts (CLAUDE_PROJECT_DIR fallback path)'
$stateDir = Join-Path $env:TEMP "claude-glow-launcher-$PID"
Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue
$L = Write-GlowLauncher -StateDir $stateDir
$sessions = Join-Path $stateDir 'sessions'

function Invoke-Launcher {
    param([string] $Project, [string] $Action)
    $prev = $env:CLAUDE_PROJECT_DIR
    # This test process inherits CLAUDE_CODE_SESSION_ID from the Claude Code
    # session running it. Leaving it set would key every call on that one id and
    # quietly test nothing, so clear it to exercise the project fallback.
    $prevSid = $env:CLAUDE_CODE_SESSION_ID
    Remove-Item Env:\CLAUDE_CODE_SESSION_ID -ErrorAction SilentlyContinue
    $env:CLAUDE_PROJECT_DIR = $Project
    try { & cmd.exe /c $L.Cmd $Action 2>&1 | Out-Null }
    finally {
        if ($null -eq $prev) { Remove-Item Env:\CLAUDE_PROJECT_DIR -ErrorAction SilentlyContinue }
        else { $env:CLAUDE_PROJECT_DIR = $prev }
        if ($prevSid) { $env:CLAUDE_CODE_SESSION_ID = $prevSid }
    }
}
function Get-SessionCount { @(Get-ChildItem -LiteralPath $sessions -File -ErrorAction SilentlyContinue).Count }

$projA = 'C:\Users\test user\code\project-alpha'
$projB = 'D:\work\beta'

Invoke-Launcher $projA 'on'
Assert 'glow on creates one session file' ((Get-SessionCount) -eq 1)

Invoke-Launcher $projA 'on'
Assert 'same project twice is still one file' ((Get-SessionCount) -eq 1)

Invoke-Launcher $projB 'on'
Assert 'a second project adds a second file' ((Get-SessionCount) -eq 2)

# The actual bug: B finishing a tool call used to wipe the single shared flag
# and silently drop A's request for attention.
Invoke-Launcher $projB 'off'
Assert 'one project going off leaves the other waiting' ((Get-SessionCount) -eq 1)
Assert 'and it is the right one' (
    @(Get-ChildItem -LiteralPath $sessions -File)[0].Name -like '*project-alpha*')

Invoke-Launcher $projA 'off'
Assert 'last project going off clears everything' ((Get-SessionCount) -eq 0)

# A path is not a filename. Colons and separators must not survive, or the
# write silently becomes an NTFS alternate data stream and nothing appears.
Invoke-Launcher $projA 'on'
$name = @(Get-ChildItem -LiteralPath $sessions -File)[0].Name
Assert 'session filename has no colon or backslash' (
    ($name -notmatch ':') -and ($name -notmatch '\\'))
Assert 'session filename is within the 255-char limit' ($name.Length -le 255)
Invoke-Launcher $projA 'off'

# Unset CLAUDE_PROJECT_DIR must degrade to a shared slot, never to a broken
# command that leaves the glow permanently dark.
$saved = $env:CLAUDE_PROJECT_DIR
Remove-Item Env:\CLAUDE_PROJECT_DIR -ErrorAction SilentlyContinue
& cmd.exe /c $L.Cmd 'on' 2>&1 | Out-Null
Assert 'still works with no CLAUDE_PROJECT_DIR' ((Get-SessionCount) -eq 1)
& cmd.exe /c $L.Cmd 'off' 2>&1 | Out-Null
Assert 'and clears again' ((Get-SessionCount) -eq 0)
if ($saved) { $env:CLAUDE_PROJECT_DIR = $saved }

# --- session precision: two sessions in ONE project -------------------------
Write-Host 'glow.cmd keyed on CLAUDE_CODE_SESSION_ID'
function Invoke-Session {
    param([string] $SessionId, [string] $Action, [string] $Project = 'C:\same\repo')
    $ps = $env:CLAUDE_CODE_SESSION_ID; $pp = $env:CLAUDE_PROJECT_DIR
    if ($SessionId) { $env:CLAUDE_CODE_SESSION_ID = $SessionId }
    else { Remove-Item Env:\CLAUDE_CODE_SESSION_ID -ErrorAction SilentlyContinue }
    $env:CLAUDE_PROJECT_DIR = $Project
    try { & cmd.exe /c $L.Cmd $Action 2>&1 | Out-Null }
    finally {
        if ($null -eq $ps) { Remove-Item Env:\CLAUDE_CODE_SESSION_ID -ErrorAction SilentlyContinue } else { $env:CLAUDE_CODE_SESSION_ID = $ps }
        if ($null -eq $pp) { Remove-Item Env:\CLAUDE_PROJECT_DIR     -ErrorAction SilentlyContinue } else { $env:CLAUDE_PROJECT_DIR = $pp }
    }
}

Get-ChildItem -LiteralPath $sessions -File -EA SilentlyContinue | Remove-Item -Force

# Same project for both: glow.cmd would once have given them a single slot.
Invoke-Session 'sess-aaa' 'on'
Invoke-Session 'sess-bbb' 'on'
Assert 'two sessions in one project get two slots' ((Get-SessionCount) -eq 2)
Invoke-Session 'sess-ccc' 'done'
Assert 'a finished turn is marked separately' (
    Test-Path (Join-Path $sessions 'sess-ccc.done'))
Invoke-Session 'sess-ccc' 'off'
Assert 'off clears the finished marker too' (
    -not (Test-Path (Join-Path $sessions 'sess-ccc.done')))

Invoke-Session 'sess-ddd' 'done'
Invoke-Session 'sess-ddd' 'on'
Invoke-Session 'sess-ddd' 'end'
Assert 'end drops the block'                 (-not (Test-Path (Join-Path $sessions 'sess-ddd')))
Assert 'but leaves the finished turn to show' (Test-Path (Join-Path $sessions 'sess-ddd.done'))
Invoke-Session 'sess-ddd' 'off'
Assert 'keyed on the session id, not the project'  (
    @(Get-ChildItem -LiteralPath $sessions -File).Name -contains 'sess-aaa')

Invoke-Session 'sess-bbb' 'off'
Assert 'one session going off leaves its sibling waiting' ((Get-SessionCount) -eq 1)
Assert 'and the survivor is the right session' (
    @(Get-ChildItem -LiteralPath $sessions -File)[0].Name -eq 'sess-aaa')

Invoke-Session 'sess-aaa' 'off'
Assert 'last session going off clears everything' ((Get-SessionCount) -eq 0)

# If the (undocumented) variable ever disappears, this must degrade to
# per-project rather than to a screen that never lights up.
Invoke-Session $null 'on' 'C:\some\project'
Assert 'no session id degrades to the project' ((Get-SessionCount) -eq 1)
Assert 'and that name is sanitised' (
    (@(Get-ChildItem -LiteralPath $sessions -File)[0].Name -notmatch ':') -and
    (@(Get-ChildItem -LiteralPath $sessions -File)[0].Name -notlike '*\*'))
Invoke-Session $null 'off' 'C:\some\project'
Assert 'degraded path clears too' ((Get-SessionCount) -eq 0)

$shBytes = [System.IO.File]::ReadAllBytes($L.Sh)
# /bin/sh rejects a shebang line ending in CR, and this file is written from Windows.
Assert 'glow.sh has LF line endings' (-not ($shBytes -contains [byte] 13))
Assert 'glow.sh has no BOM' (-not ($shBytes[0] -eq 0xEF -and $shBytes[1] -eq 0xBB -and $shBytes[2] -eq 0xBF))

Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
if ($fails -eq 0) { Write-Host 'all checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails check(s) failed" -ForegroundColor Red
exit 1
