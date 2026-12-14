<#
  Self-check for the settings.json surgery, which is the only part of this repo
  that can quietly eat someone else's config, and for the generated launcher
  scripts, which are what keep two concurrent sessions from clearing each
  other's glow.

      powershell -ExecutionPolicy Bypass -File test-hooks.ps1
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\hooks-lib.ps1')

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

# Three events the first wiring missed. PermissionRequest fires as the dialog
# appears; the permission_prompt notification can arrive seconds later.
# PermissionDenied: nothing used to fire when you said no, so the glow stuck.
# StopFailure replaces Stop when a turn dies on an API error.
$permReq  = @(@($s.hooks.PermissionRequest)[0]['hooks'])[0]
$permDen  = @(@($s.hooks.PermissionDenied)[0]['hooks'])[0]
$stopFail = @(@($s.hooks.StopFailure)[0]['hooks'])[0]
Assert 'a permission request marks it blocked at once'     ($null -ne $permReq -and @($permReq['args'])[-1] -eq 'on')
Assert 'a denied permission clears it'                     ($null -ne $permDen -and @($permDen['args'])[-1] -eq 'off')
Assert 'a turn that died on an API error still glows done' ($null -ne $stopFail -and @($stopFail['args'])[-1] -eq 'done')
# PermissionDenied is the auto-mode classifier saying no. Esc, or No on a
# permission dialog, fires Interrupt instead.
$interrupt = @(@($s.hooks.Interrupt)[0]['hooks'])[0]
Assert 'pressing Esc or saying No (Interrupt) clears it'   ($null -ne $interrupt -and @($interrupt['args'])[-1] -eq 'off')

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

Write-Host 'leaves what is not ours'
$odd = ConvertTo-GlowHashtable (@'
{
  "hooks": {
    "Stop": [ { "hooks": [ { "type": "command", "command": "node C:\\code\\claude-glow-windows\\notify.js" } ] } ],
    "PreToolUse": [ { "matcher": "askuserquestion", "hooks": [ { "type": "command", "command": "say ask" } ] } ],
    "SessionStart": [ { "matcher": "x", "hooks": [] }, { "matcher": "y" } ],
    "Setup": []
  }
}
'@ | ConvertFrom-Json)
$before    = $odd | ConvertTo-Json -Depth 32 -Compress
$oddMerged = Roundtrip (Merge-GlowHook -Settings $odd -LauncherPath $launcher)
Assert 'a hook that only mentions claude-glow in a folder name is not ours' (
    @(@($oddMerged.hooks.Stop)[0]['hooks'] | Where-Object { $_['command'] -like 'node *' }).Count -eq 1)
Assert 'a matcher differing only in case is a different group' (
    @($oddMerged.hooks.PreToolUse).Count -eq 2 -and @(@($oddMerged.hooks.PreToolUse)[0]['hooks']).Count -eq 1)
$oddClean = Roundtrip (Remove-GlowHook -Settings $oddMerged)
Assert 'uninstall puts every one of them back exactly' (($oddClean | ConvertTo-Json -Depth 32 -Compress) -eq $before)
Assert 'an empty hooks object survives an uninstall' (
    (Remove-GlowHook -Settings ([ordered] @{ hooks = [ordered] @{} })).Contains('hooks'))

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
# what happened on the first real install. A fake profile stands in for
# %USERPROFILE%, so the real .claude folders are never read here.
$prof = Join-Path $env:TEMP "claude-glow-profile-$PID"
Remove-Item $prof -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $prof -Force | Out-Null
$savedCfg = $env:CLAUDE_CONFIG_DIR
try {
    Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    $default = [System.IO.Path]::Combine($prof, '.claude\settings.json')
    Assert 'unset gives just the default' (
        (@(Get-GlowSettingsPath -UserProfile $prof).Count -eq 1) -and (@(Get-GlowSettingsPath -UserProfile $prof)[0] -eq $default))
    Assert 'defaults to %USERPROFILE%' (
        @(Get-GlowSettingsPath)[0] -eq [System.IO.Path]::Combine($env:USERPROFILE, '.claude\settings.json'))
    # A drive that does not exist on this machine: the resolver must not care.
    $env:CLAUDE_CONFIG_DIR = 'Q:\alt\.claude-alt'
    $both = @(Get-GlowSettingsPath -UserProfile $prof)
    Assert 'set gives BOTH, so an IDE extension on the default is wired too' ($both.Count -eq 2)
    Assert '  default first'          ($both[0] -eq $default)
    Assert '  CLAUDE_CONFIG_DIR next' ($both[1] -eq 'Q:\alt\.claude-alt\settings.json')
    $env:CLAUDE_CONFIG_DIR = [System.IO.Path]::Combine($prof, '.claude')
    Assert 'pointing at the default is not duplicated' (@(Get-GlowSettingsPath -UserProfile $prof).Count -eq 1)
    $env:CLAUDE_CONFIG_DIR = '   '
    Assert 'blank falls back to the default alone' (@(Get-GlowSettingsPath -UserProfile $prof).Count -eq 1)

    # Other .claude-* config folders (a second account, say) are wired too, but
    # only ones that hold a settings.json: a backup or an empty folder is not a
    # config Claude Code reads.
    Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path (Join-Path $prof '.claude-x'), (Join-Path $prof '.claude-y') -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $prof '.claude-x\settings.json'), '{}')
    $more = @(Get-GlowSettingsPath -UserProfile $prof)
    Assert 'an existing .claude-x\settings.json is included' ($more -contains (Join-Path $prof '.claude-x\settings.json'))
    Assert '  after the default'                             ($more[0] -eq $default -and $more.Count -eq 2)
    Assert '  a .claude-y with no settings.json is not'      (-not ($more -like '*.claude-y*'))
    $env:CLAUDE_CONFIG_DIR = Join-Path $prof '.claude-x'
    Assert '  and CLAUDE_CONFIG_DIR naming it is not doubled' (@(Get-GlowSettingsPath -UserProfile $prof).Count -eq 2)
} finally {
    if ($null -eq $savedCfg) { Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue }
    else { $env:CLAUDE_CONFIG_DIR = $savedCfg }
    Remove-Item $prof -Recurse -Force -ErrorAction SilentlyContinue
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

Write-Host 'wsl detection'
# A stand-in wsl.exe: UTF-16 on stdout like the real one, plus a warning on stderr.
function wsl.exe { cmd.exe /u /c "echo   NAME      STATE           VERSION& echo * Ubuntu    Running         2& echo wsl: a warning 1>&2" }
try { Assert 'a warning on stderr does not hide the default distro' ((Get-WslDefaultDistro) -eq 'Ubuntu') }
finally { Remove-Item Function:\wsl.exe }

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

Invoke-Launcher 'C:/Users/x/proj' 'on'
Assert 'a forward-slash project dir still gets a marker' ((Get-SessionCount) -eq 1)
Invoke-Launcher 'C:/Users/x/proj' 'off'
Invoke-Launcher 'x/../../escaped' 'on'
Assert '  and cannot climb out of sessions\' (-not (Test-Path -LiteralPath (Join-Path $stateDir 'escaped')))
Invoke-Launcher 'x/../../escaped' 'off'

# --- session precision: two sessions in ONE project -------------------------
Write-Host 'glow.cmd keyed on CLAUDE_CODE_SESSION_ID'
function Invoke-Session {
    param([string] $SessionId, [string] $Action, [string] $Project = 'C:\same\repo', [string] $Cmd = $L.Cmd)
    $ps = $env:CLAUDE_CODE_SESSION_ID; $pp = $env:CLAUDE_PROJECT_DIR
    if ($SessionId) { $env:CLAUDE_CODE_SESSION_ID = $SessionId }
    else { Remove-Item Env:\CLAUDE_CODE_SESSION_ID -ErrorAction SilentlyContinue }
    $env:CLAUDE_PROJECT_DIR = $Project
    try { & cmd.exe /c $Cmd $Action 2>&1 | Out-Null }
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

# PermissionRequest and the permission_prompt notification both send "on" for
# one dialog, seconds apart. Rewriting the marker reset its age below the grace:
# the glow went dark, relit, and sounded twice.
$repeat = Join-Path $sessions 'sess-rep'
Invoke-Session 'sess-rep' 'on'
[System.IO.File]::SetLastWriteTimeUtc($repeat, [DateTime]::UtcNow.AddSeconds(-30))
$first = [System.IO.File]::GetLastWriteTimeUtc($repeat)
Invoke-Session 'sess-rep' 'on'
Assert 'a repeated on keeps the first timestamp'         ([System.IO.File]::GetLastWriteTimeUtc($repeat) -eq $first)
Invoke-Session 'sess-rep' 'off'
Invoke-Session 'sess-rep' 'on'
Assert 'after off, a new wait gets a fresh one'           (([DateTime]::UtcNow - [System.IO.File]::GetLastWriteTimeUtc($repeat)).TotalSeconds -lt 10)
Invoke-Session 'sess-rep' 'off'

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

# --- heartbeat ---------------------------------------------------------------
# The settings window's health line reads when a hook last ran from this file.
# Every action touches it, with a cmd builtin: no extra process.
Write-Host 'glow.cmd touches heartbeat'
$heartbeat = Join-Path $stateDir 'heartbeat'
foreach ($action in 'on', 'done', 'off', 'end') {
    if (Test-Path -LiteralPath $heartbeat) { [System.IO.File]::SetLastWriteTimeUtc($heartbeat, [DateTime]::UtcNow.AddHours(-1)) }
    Invoke-Session 'sess-hb' $action
    $age = if (Test-Path -LiteralPath $heartbeat) { ([DateTime]::UtcNow - [System.IO.File]::GetLastWriteTimeUtc($heartbeat)).TotalSeconds } else { 1e9 }
    Assert "  on $action" ($age -lt 10)
}
Assert '  and it stays empty' ((Get-Item -LiteralPath $heartbeat).Length -eq 0)
Invoke-Session 'sess-hb' 'off'

# --- the project in the marker ---------------------------------------------
# The waiting list names each session by its project, read from the marker's one
# line. A project path is user data: it must reach the file unmangled, and the
# marker must appear whatever the path holds, or that session never glows.
Write-Host 'glow.cmd records the project'
# %x% would vanish if cmd re-expanded the value, ^ if it re-parsed it, and ! if
# it ran delayed expansion over it - which "set pd=%CLAUDE_PROJECT_DIR%" does.
$nasty = 'C:\t\a b & c (1) ! %x% ^y'
Invoke-Session 'sess-proj' 'on' $nasty
$marker = Join-Path $sessions 'sess-proj'
Assert 'on creates the marker'                      (Test-Path -LiteralPath $marker)
Assert '  holding the path, every character intact' ((Get-Content -LiteralPath $marker -TotalCount 1) -eq $nasty)
Invoke-Session 'sess-proj' 'done' 'C:\a!b!c\%PATH%\^^x'
Assert 'done records it too, even a !pair! and %PATH%' (
    (Get-Content -LiteralPath "$marker.done" -TotalCount 1) -eq 'C:\a!b!c\%PATH%\^^x')
Invoke-Session 'sess-proj' 'off' ''
Invoke-Session 'sess-proj' 'on' ''
Assert 'no CLAUDE_PROJECT_DIR still creates the marker' (Test-Path -LiteralPath $marker)
Assert '  with an empty line'                           ([System.IO.File]::ReadAllText($marker).Trim() -eq '')
Invoke-Session 'sess-proj' 'off' ''
# Written in the console's OEM code page, so characters outside it become '?'.
# Display only: what matters is that the marker exists.
Invoke-Session 'sess-proj' 'on' "C:\t\caf$([char] 0xE9) $([char] 0x65E5)$([char] 0x672C)"
Assert 'a non-ASCII path still creates the marker' (Test-Path -LiteralPath $marker)
Invoke-Session 'sess-proj' 'off' ''

# The state dir sits under the user profile, and a user name may hold ! or %.
Write-Host 'glow.cmd under a path with ! and %'
$oddDir = Join-Path $env:TEMP "claude-glow-odd $PID !x! 100%"
$O = Write-GlowLauncher -StateDir $oddDir
try {
    Invoke-Session 'sess-odd' 'on' -Cmd $O.Cmd
    Assert 'the marker lands in its own sessions folder' (Test-Path -LiteralPath (Join-Path $oddDir 'sessions\sess-odd'))
    Assert '  and the heartbeat beside it'              (Test-Path -LiteralPath (Join-Path $oddDir 'heartbeat'))
} finally { Remove-Item -LiteralPath $oddDir -Recurse -Force -ErrorAction SilentlyContinue }

# glow.sh is the WSL twin. Git for Windows' sh runs it well enough to check the
# marker; without one, skip.
$sh = Get-Command sh -ErrorAction SilentlyContinue
if ($sh) {
    $prevSid = $env:CLAUDE_CODE_SESSION_ID; $prevPd = $env:CLAUDE_PROJECT_DIR
    $env:CLAUDE_CODE_SESSION_ID = 'sess-sh'; $env:CLAUDE_PROJECT_DIR = '/home/u/my proj'
    [System.IO.File]::SetLastWriteTimeUtc((Join-Path $stateDir 'heartbeat'), [DateTime]::UtcNow.AddHours(-1))
    try { & $sh.Source ($L.Sh -replace '\\', '/') 'on' 2>&1 | Out-Null }
    finally {
        if ($null -eq $prevSid) { Remove-Item Env:\CLAUDE_CODE_SESSION_ID } else { $env:CLAUDE_CODE_SESSION_ID = $prevSid }
        if ($null -eq $prevPd)  { Remove-Item Env:\CLAUDE_PROJECT_DIR }     else { $env:CLAUDE_PROJECT_DIR = $prevPd }
    }
    Assert 'glow.sh records the project too' (
        (Get-Content -LiteralPath (Join-Path $sessions 'sess-sh') -TotalCount 1 -ErrorAction SilentlyContinue) -eq '/home/u/my proj')
    Assert 'glow.sh touches heartbeat too' (
        ([DateTime]::UtcNow - [System.IO.File]::GetLastWriteTimeUtc((Join-Path $stateDir 'heartbeat'))).TotalSeconds -lt 10)
    $shMarker = Join-Path $sessions 'sess-sh'
    [System.IO.File]::SetLastWriteTimeUtc($shMarker, [DateTime]::UtcNow.AddSeconds(-30))
    $shFirst = [System.IO.File]::GetLastWriteTimeUtc($shMarker)
    $env:CLAUDE_CODE_SESSION_ID = 'sess-sh'
    try { & $sh.Source ($L.Sh -replace '\\', '/') 'on' 2>&1 | Out-Null }
    finally { if ($null -eq $prevSid) { Remove-Item Env:\CLAUDE_CODE_SESSION_ID } else { $env:CLAUDE_CODE_SESSION_ID = $prevSid } }
    Assert 'glow.sh: a repeated on keeps the first timestamp' ([System.IO.File]::GetLastWriteTimeUtc($shMarker) -eq $shFirst)
    Remove-Item -LiteralPath $shMarker -Force -ErrorAction SilentlyContinue
} else {
    Write-Host '  skip glow.sh run (no sh on PATH)'
}

Remove-Item $stateDir -Recurse -Force -ErrorAction SilentlyContinue

# --- self-heal --------------------------------------------------------------
# A real Glow.exe beside a real launcher, as install leaves them, in a temp dir.
# Only processes started from exes inside it are ever stopped.
Write-Host 'self-heal'
$heal     = Join-Path $env:TEMP "claude-glow-heal-$PID"
$decoyDir = Join-Path $heal 'decoy'
Remove-Item $heal -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $decoyDir -Force | Out-Null
$H        = Write-GlowLauncher -StateDir $heal
$healExe  = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Glow.cs') -OutputPath (Join-Path $heal 'Glow.exe')
$decoyExe = Join-Path $decoyDir 'Glow.exe'
if (-not $healExe) { Write-Host '  FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }
Copy-Item -LiteralPath $healExe -Destination $decoyExe

# The hook starts a short-lived "Glow.exe --ensure", which starts the real
# overlay through WMI and exits; only the overlay counts. Matched on the exe
# path the way Stop-GlowProcesses does, so 8.3 and long spellings agree.
function Get-Overlay {
    param([string] $Exe)
    $want = [System.IO.Path]::GetFullPath($Exe)
    @(Get-CimInstance Win32_Process -Filter "Name = 'Glow.exe'" -ErrorAction SilentlyContinue | Where-Object {
        $_.ExecutablePath -and $_.CommandLine -notlike '*--ensure*' -and
        [string]::Equals([System.IO.Path]::GetFullPath($_.ExecutablePath), $want, [StringComparison]::OrdinalIgnoreCase)
    } | ForEach-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue })
}
# Polls until a Glow.exe from $Exe is running, or the time is up.
function Wait-Overlay {
    param([string] $Exe, [double] $Seconds = 3)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    do {
        $p = Get-Overlay $Exe
        if ($p.Count) { return $p }
        Start-Sleep -Milliseconds 100
    } while ($sw.Elapsed.TotalSeconds -lt $Seconds)
    return @()
}
function Invoke-Heal {
    param([string] $Action)
    # No pipes. start hands every inheritable handle cmd holds to Glow.exe, so
    # reading cmd's output would wait until the overlay exits.
    $psi = New-Object System.Diagnostics.ProcessStartInfo 'cmd.exe', ('/c "{0}" {1}' -f $H.Cmd, $Action)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables['CLAUDE_CODE_SESSION_ID'] = 'sess-heal'
    $p = [System.Diagnostics.Process]::Start($psi)
    $p.WaitForExit()
    # Gone long before the overlay's 3 s grace, so nothing ever lights the screen.
    Get-ChildItem -LiteralPath (Join-Path $heal 'sessions') -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
    # Once any --ensure it started has exited, an overlay is either up or never will be.
    $want = [System.IO.Path]::GetFullPath($healExe)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt 5 -and @(Get-CimInstance Win32_Process -Filter "Name = 'Glow.exe'" -ErrorAction SilentlyContinue | Where-Object {
               $_.ExecutablePath -and $_.CommandLine -like '*--ensure*' -and
               [string]::Equals([System.IO.Path]::GetFullPath($_.ExecutablePath), $want, [StringComparison]::OrdinalIgnoreCase) }).Count) {
        Start-Sleep -Milliseconds 50
    }
}

try {
    $stoppedFile = Join-Path $heal 'stopped'
    Set-Content -LiteralPath $stoppedFile -Value ''
    Invoke-Heal 'on'; Invoke-Heal 'done'
    Assert 'with stopped present, on and done start nothing' ((Get-Overlay $healExe).Count -eq 0)
    Remove-Item -LiteralPath $stoppedFile -Force

    Invoke-Heal 'off'; Invoke-Heal 'end'
    Assert 'off and end never start one' ((Get-Overlay $healExe).Count -eq 0)

    Invoke-Heal 'on'
    $up = @(Wait-Overlay $healExe)
    Assert 'on with no overlay brings one up within 3 s' ($up.Count -eq 1)
    $pidFile = Join-Path $heal 'pid'
    $deadline = (Get-Date).AddSeconds(2)
    while (-not (Test-Path -LiteralPath $pidFile) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
    $overlayPid = if (Test-Path -LiteralPath $pidFile) { [int] (Get-Content -LiteralPath $pidFile -Raw).Trim() } else { 0 }
    Assert '  on this state dir (its pid file names it)' ($up.Count -eq 1 -and $overlayPid -eq $up[0].Id)
    foreach ($p in $up) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $p.Id -Timeout 5 -ErrorAction SilentlyContinue
    }

    Invoke-Heal 'done'
    $up = @(Wait-Overlay $healExe)
    Assert 'done brings one up too' ($up.Count -eq 1)
    Invoke-Heal 'on'
    # The second launch exits at once on the overlay's mutex.
    $deadline = (Get-Date).AddSeconds(2)
    do { Start-Sleep -Milliseconds 200; $now = @(Get-Overlay $healExe) } while ($now.Count -gt 1 -and (Get-Date) -lt $deadline)
    Assert 'a running overlay is never duplicated' ($now.Count -eq 1 -and $now[0].Id -eq $up[0].Id)

    # --- Stop-GlowProcesses: what install and uninstall run before touching
    # the exe. The overlay is still up from above; add a --settings launch from
    # the same exe, and a decoy: the same file name in another directory.
    Write-Host 'Stop-GlowProcesses'
    Start-Process -FilePath $healExe -ArgumentList '--settings', '-StateDir', ('"{0}"' -f $heal) | Out-Null
    $decoy = Start-Process -FilePath $decoyExe -ArgumentList '-StateDir', ('"{0}"' -f $decoyDir) -PassThru
    Start-Sleep -Milliseconds 500
    $stopped = @(Stop-GlowProcesses -StateDir $heal)
    Assert 'stops every Glow.exe running from the state dir' ((Get-Overlay $healExe).Count -eq 0)
    Assert '  and says which'                                ($stopped -contains $up[0].Id)
    Assert 'never one from elsewhere with the same name'    (-not $decoy.HasExited)
} finally {
    foreach ($exe in $healExe, $decoyExe) {
        foreach ($p in (Get-Overlay $exe)) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            Wait-Process -Id $p.Id -Timeout 5 -ErrorAction SilentlyContinue
        }
    }
}

# --- the icon ---------------------------------------------------------------
# The Start menu entry and Task Manager show the exe's own icon.
Write-Host 'icon'
Add-Type -AssemblyName System.Drawing
# Counts the ring's solid orange pixels and reads the centre's alpha.
function Measure-Ring {
    param([System.Drawing.Bitmap] $Bmp)
    $orange = 0
    for ($y = 0; $y -lt $Bmp.Height; $y++) {
        for ($x = 0; $x -lt $Bmp.Width; $x++) {
            $c = $Bmp.GetPixel($x, $y)
            if ($c.A -gt 200 -and $c.R -gt 220 -and $c.G -gt 80 -and $c.G -lt 150 -and $c.B -lt 60) { $orange++ }
        }
    }
    [pscustomobject] @{ Orange = $orange; CentreAlpha = $Bmp.GetPixel([int] ($Bmp.Width / 2), [int] ($Bmp.Height / 2)).A }
}
$ico = [System.Drawing.Icon]::ExtractAssociatedIcon($healExe)
$bmp = $ico.ToBitmap()
$ring = Measure-Ring $bmp
$bmp.Dispose(); $ico.Dispose()
Assert 'Glow.exe carries the orange ring' ($ring.Orange -gt 20)
Assert '  with a clear centre'            ($ring.CentreAlpha -lt 40)

# The toast's logo and the app id's icon: the same ring, as a 64 px PNG.
Write-Host 'toast icon'
$png = Join-Path $env:TEMP "claude-glow-png-$PID.png"
try {
    Write-GlowPng -Path $png
    $bytes = [System.IO.File]::ReadAllBytes($png)
    Assert 'Write-GlowPng writes a PNG' ($bytes.Length -gt 8 -and
        $bytes[0] -eq 0x89 -and $bytes[1] -eq 0x50 -and $bytes[2] -eq 0x4E -and $bytes[3] -eq 0x47)
    $ms  = New-Object System.IO.MemoryStream (, $bytes)
    $bmp = New-Object System.Drawing.Bitmap $ms
    $ring = Measure-Ring $bmp
    Assert '  64 x 64 by default'      ($bmp.Width -eq 64 -and $bmp.Height -eq 64)
    Assert '  holding the orange ring' ($ring.Orange -gt 100)
    Assert '  with a clear centre'     ($ring.CentreAlpha -lt 40)
    $bmp.Dispose(); $ms.Dispose()
} finally { Remove-Item -LiteralPath $png -Force -ErrorAction SilentlyContinue }

# --- shortcuts ---------------------------------------------------------------
Write-Host 'shortcuts'
$lnkPath = Join-Path $heal 'test.lnk'
New-GlowShortcut -Path $lnkPath -Target $healExe -Arguments '--settings' `
                 -Description 'Screen-edge glow when Claude Code needs you' -Icon $healExe
$read = (New-Object -ComObject WScript.Shell).CreateShortcut($lnkPath)
# TEMP may be an 8.3 path; the .lnk stores the long one.
Assert 'points at the exe'      ($read.TargetPath -eq [System.IO.Path]::GetFullPath($healExe))
Assert '  with its arguments'   ($read.Arguments -eq '--settings')
Assert '  and its description'  ($read.Description -eq 'Screen-edge glow when Claude Code needs you')
Assert '  and the exe icon'     ($read.IconLocation -eq "$healExe,0")

Remove-Item $heal -Recurse -Force -ErrorAction SilentlyContinue

# --- StartupApproved ---------------------------------------------------------
# Task Manager's "disabled" is this value, not the shortcut: a disabled entry
# keeps its .lnk and silently never runs. Round-trip a scratch name only; the
# real "Claude Code Glow.lnk" value is never touched here.
Write-Host 'StartupApproved'
$approvedKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder'
$scratch = "claude-glow-test-$PID.lnk"
$hadKey = Test-Path -LiteralPath $approvedKey
try {
    Set-GlowStartupApproved -Enabled $false -Name $scratch
    $v = (Get-ItemProperty -LiteralPath $approvedKey -Name $scratch).$scratch
    Assert 'disabled writes 03 then 11 zeros' (($v -join ',') -eq '3,0,0,0,0,0,0,0,0,0,0,0')
    Set-GlowStartupApproved -Enabled $true -Name $scratch
    $v = (Get-ItemProperty -LiteralPath $approvedKey -Name $scratch).$scratch
    Assert 'enabled writes 02 then 11 zeros'  (($v -join ',') -eq '2,0,0,0,0,0,0,0,0,0,0,0')
} finally {
    Remove-ItemProperty -LiteralPath $approvedKey -Name $scratch -ErrorAction SilentlyContinue
    if (-not $hadKey) { Remove-Item -LiteralPath $approvedKey -ErrorAction SilentlyContinue }
}

# --- toast registration -------------------------------------------------------
# Windows shows toasts only for an app id it knows, and hands a clicked toast's
# claude-glow: link to whatever the protocol key names. Everything here writes
# under a scratch key; the real HKCU\Software\Classes entries are never touched.
Write-Host 'toast registration'
# The defaults are the production keys, and must match what Glow.exe sends.
function Get-ParamDefault {
    param([string] $Command, [string] $Name)
    @((Get-Command $Command).ScriptBlock.Ast.Body.ParamBlock.Parameters |
        Where-Object { $_.Name.VariablePath.UserPath -eq $Name })[0].DefaultValue.Value
}
$toastCs = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\GlowToast.cs') -Raw
$csAppId  = [regex]::Match($toastCs, 'DefaultAppId\s*=\s*"([^"]+)"').Groups[1].Value
$csScheme = [regex]::Match($toastCs, 'Scheme\s*=\s*"([^"]+)"').Groups[1].Value
foreach ($cmd in 'Register-GlowToastApp', 'Unregister-GlowToastApp') {
    Assert "$cmd defaults to GlowToast.cs's app id ($csAppId)" ((Get-ParamDefault $cmd 'AppId') -eq $csAppId)
}
foreach ($cmd in 'Register-GlowProtocol', 'Unregister-GlowProtocol') {
    Assert "$cmd defaults to GlowToast.cs's scheme ($csScheme)" ((Get-ParamDefault $cmd 'Scheme') -eq $csScheme)
}
foreach ($cmd in 'Register-GlowToastApp', 'Unregister-GlowToastApp', 'Register-GlowProtocol', 'Unregister-GlowProtocol') {
    Assert "$cmd defaults to HKCU:\Software\Classes" ((Get-ParamDefault $cmd 'ClassesRoot') -eq 'HKCU:\Software\Classes')
}

$classes = "HKCU:\Software\claude-glow-test-$([Guid]::NewGuid().ToString('N'))"
$fakeExe = 'C:\Users\test user\AppData\Local\claude-glow\Glow.exe'
$fakePng = 'C:\Users\test user\AppData\Local\claude-glow\glow.png'
try {
    $appKey = "$classes\AppUserModelId\ClaudeCode.Glow"
    Register-GlowToastApp -IconPath $fakePng -ClassesRoot $classes
    Register-GlowToastApp -IconPath $fakePng -ClassesRoot $classes   # re-install
    $app = Get-Item -LiteralPath $appKey -ErrorAction SilentlyContinue
    Assert 'app id key at AppUserModelId\ClaudeCode.Glow' ($null -ne $app)
    Assert '  DisplayName "Claude Code Glow"'             ($app -and $app.GetValue('DisplayName') -eq 'Claude Code Glow')
    Assert '  IconUri is the png'                         ($app -and $app.GetValue('IconUri') -eq $fakePng)
    Unregister-GlowToastApp -ClassesRoot $classes
    Assert 'Unregister-GlowToastApp removes it'           (-not (Test-Path -LiteralPath $appKey))
    $threw = $false; try { Unregister-GlowToastApp -ClassesRoot $classes } catch { $threw = $true }
    Assert '  and is quiet when it is already gone'       (-not $threw)

    $proto = "$classes\claude-glow"
    Register-GlowProtocol -ExePath $fakeExe -ClassesRoot $classes
    Register-GlowProtocol -ExePath $fakeExe -ClassesRoot $classes    # re-install
    $k = Get-Item -LiteralPath $proto -ErrorAction SilentlyContinue
    Assert 'protocol key at claude-glow'                  ($null -ne $k)
    Assert '  (default) "URL:Claude Code Glow"'           ($k -and $k.GetValue('') -eq 'URL:Claude Code Glow')
    Assert '  "URL Protocol" present and empty'           ($k -and ($k.GetValueNames() -contains 'URL Protocol') -and
                                                           $k.GetValue('URL Protocol') -eq '')
    $icon = Get-Item -LiteralPath "$proto\DefaultIcon" -ErrorAction SilentlyContinue
    Assert '  DefaultIcon is the exe, icon 0'             ($icon -and $icon.GetValue('') -eq "$fakeExe,0")
    $open = Get-Item -LiteralPath "$proto\shell\open\command" -ErrorAction SilentlyContinue
    Assert '  shell\open\command, quoted, with --uri "%1"' ($open -and
        $open.GetValue('') -eq '"C:\Users\test user\AppData\Local\claude-glow\Glow.exe" --uri "%1"')
    Assert '  as a plain string, so %1 is left alone'     ($open -and $open.GetValueKind('') -eq 'String')
    Unregister-GlowProtocol -ClassesRoot $classes
    Assert 'Unregister-GlowProtocol removes the whole key' (-not (Test-Path -LiteralPath $proto))
    $threw = $false; try { Unregister-GlowProtocol -ClassesRoot $classes } catch { $threw = $true }
    Assert '  and is quiet when it is already gone'       (-not $threw)

    # An empty name would make the key to delete the classes root itself.
    $threw = $false; try { Unregister-GlowProtocol -Scheme '' -ClassesRoot $classes } catch { $threw = $true }
    Assert 'an empty scheme is refused'                   ($threw -and (Test-Path -LiteralPath $classes))
    $threw = $false; try { Unregister-GlowToastApp -AppId '' -ClassesRoot $classes } catch { $threw = $true }
    Assert 'an empty app id is refused'                   ($threw -and (Test-Path -LiteralPath "$classes\AppUserModelId"))
} finally {
    Remove-Item -LiteralPath $classes -Recurse -Force -ErrorAction SilentlyContinue
}
Assert 'the scratch key is gone' (-not (Test-Path -LiteralPath $classes))

Write-Host ''
if ($fails -eq 0) { Write-Host 'all checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails check(s) failed" -ForegroundColor Red
exit 1
