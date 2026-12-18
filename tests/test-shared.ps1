#Requires -Version 5.1
# The GlowShared.cs contract the overlay, settings window and hooks rely on:
# settings, paths, markers, pause, preview, instance identity, the Claude Code
# session index and health. No windows, no overlay.
$ErrorActionPreference = 'Stop'
$here = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
$refs = if ($PSVersionTable.PSEdition -eq 'Core') {
    @('System.Drawing.Primitives', 'System.Drawing.Common', 'System.Collections', 'System.Threading', 'System.Threading.Thread',
      'System.Diagnostics.Process', 'System.Runtime.InteropServices', 'System.ComponentModel.Primitives',
      'System.Text.Encoding.CodePages', 'System.Text.Encoding.Extensions', 'System.Console', 'System.Text.RegularExpressions')
} else { @('System.Drawing') }
try { Add-Type -Path (Join-Path $here 'GlowShared.cs') -ReferencedAssemblies $refs }
catch {
    if ($env:GITHUB_ACTIONS) {
        ($_ | Out-String) -split "`r?`n" | Where-Object { $_ -match 'error CS' } | Select-Object -First 5 |
            ForEach-Object { Write-Host "::error title=test-shared.ps1 compile::$($_.Trim())" }
    }
    throw
}

$script:fail = 0
function Check([string] $name, [bool] $ok) {
    if ($ok) { Write-Host "  ok    $name" } else { Write-Host "  FAIL  $name" -ForegroundColor Red; if ($env:GITHUB_ACTIONS) { Write-Host "::error title=test-shared.ps1::$name" }; $script:fail++ }
}
function Age([string] $path, [double] $seconds) {
    [IO.File]::SetLastWriteTimeUtc($path, [DateTime]::UtcNow.AddSeconds(-$seconds))
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ('glow-shared-' + [Guid]::NewGuid().ToString('N'))
$ses = Join-Path $tmp 'sessions'
New-Item -ItemType Directory -Path $ses -Force | Out-Null
try {
    Write-Host 'settings'
    $d = [GlowConfig]::Load((Join-Path $tmp 'missing.ini'))
    Check 'defaults: blocked #FF7300'   ([GlowConfig]::Hex($d.BlockedColor) -eq '#FF7300')
    Check 'defaults: done #3D9BFF'      ([GlowConfig]::Hex($d.DoneColor) -eq '#3D9BFF')
    Check 'defaults: intensity 0.55'    ($d.Intensity -eq 0.55)
    Check 'defaults: thickness 42'      ($d.Thickness -eq 42)
    Check 'defaults: pulse on, 4000ms'  ($d.Pulse -and $d.PulseMs -eq 4000)
    Check 'defaults: sound off'         (-not $d.SoundBlocked -and -not $d.SoundDone)
    Check 'defaults: glow on for both kinds'  ($d.GlowBlocked -and $d.GlowDone)
    Check 'defaults: toasts off'              (-not $d.ToastBlocked -and -not $d.ToastDone)
    Check 'defaults: grace 3000, ttl 5000' ($d.GraceMs -eq 3000 -and $d.DoneTtlMs -eq 5000)

    $ini = Join-Path $tmp 'settings.ini'
    [IO.File]::WriteAllText($ini, "color=#112233`r`nintensity=7`r`nthickness=abc`r`npulse=off`r`ngarbage line`r`n=#zz`r`n")
    $c = [GlowConfig]::Load($ini)
    Check 'file: color alias sets blocked'   ([GlowConfig]::Hex($c.BlockedColor) -eq '#112233')
    Check 'file: intensity clamped to 1'     ($c.Intensity -eq 1.0)
    Check 'file: bad thickness keeps 42'     ($c.Thickness -eq 42)
    Check 'file: pulse=off'                  (-not $c.Pulse)

    [IO.File]::WriteAllText($ini, "`0`0`0 not a settings file`r`nblockedColor=#GGG`r`n")
    $g = [GlowConfig]::Load($ini)
    Check 'garbage file: defaults survive'   ([GlowConfig]::Hex($g.BlockedColor) -eq '#FF7300')

    [IO.File]::WriteAllText($ini, "intensity=NaN`r`n")
    Check 'NaN intensity keeps the default'   ([GlowConfig]::Load($ini).Intensity -eq 0.55)
    [IO.File]::WriteAllText($ini, "intensity=Infinity`r`n")
    Check 'infinite intensity keeps the default' ([GlowConfig]::Load($ini).Intensity -eq 0.55)

    $a = New-Object GlowConfig
    $a.ApplyArgs([string[]] @('--settings', '-Color', '#445566', '--ensure', '-StateDir', 'C:\x', '-Intensity', '0.7'))
    Check 'args: flags do not swallow values' ([GlowConfig]::Hex($a.BlockedColor) -eq '#445566' -and $a.Intensity -eq 0.7)

    $r = New-Object GlowConfig
    $r.BlockedColor = [Drawing.Color]::FromArgb(1, 2, 3); $r.DoneColor = [Drawing.Color]::FromArgb(4, 5, 6)
    $r.Intensity = 0.3; $r.Thickness = 77; $r.Pulse = $false; $r.SoundBlocked = $true; $r.SoundDone = $true
    $r.GraceMs = 1111; $r.DoneTtlMs = 2222; $r.FadeMs = 333; $r.PollMs = 444; $r.PulseMs = 5555
    $r.GlowBlocked = $false; $r.GlowDone = $true; $r.ToastBlocked = $true; $r.ToastDone = $false
    $r.Save($ini)
    $b = [GlowConfig]::Load($ini)
    Check 'save/load round-trips every field' (
        [GlowConfig]::Hex($b.BlockedColor) -eq '#010203' -and [GlowConfig]::Hex($b.DoneColor) -eq '#040506' -and
        $b.Intensity -eq 0.3 -and $b.Thickness -eq 77 -and -not $b.Pulse -and $b.SoundBlocked -and $b.SoundDone -and
        $b.GraceMs -eq 1111 -and $b.DoneTtlMs -eq 2222 -and $b.FadeMs -eq 333 -and $b.PollMs -eq 444 -and $b.PulseMs -eq 5555 -and
        -not $b.GlowBlocked -and $b.GlowDone -and $b.ToastBlocked -and -not $b.ToastDone)
    Check 'save leaves no temp file' (-not (Test-Path "$ini.tmp"))

    Write-Host 'paths and identity'
    $def = [GlowPaths]::DefaultStateDir
    Check 'Resolve(null) is the default'        ([GlowPaths]::Resolve($null) -eq $def)
    Check 'Resolve(default\) is the default'    ([GlowPaths]::Resolve("$def\") -eq $def)
    Check 'Resolve(default\.) is the default'   ([GlowPaths]::Resolve("$def\.") -eq $def)
    Check 'default mutex is Local\ClaudeCodeGlow' ([GlowPaths]::OverlayMutexName([GlowPaths]::Resolve("$def\.")) -eq 'Local\ClaudeCodeGlow')
    Check 'settings mutex for default'           ([GlowPaths]::SettingsMutexName($def) -eq 'Local\ClaudeCodeGlowSettings')
    Check 'temp dir gets its own mutex'          ([GlowPaths]::OverlayMutexName($tmp) -ne 'Local\ClaudeCodeGlow')
    Check 'temp mutex stable across spellings'   ([GlowPaths]::OverlayMutexName($tmp) -eq [GlowPaths]::OverlayMutexName("$tmp\."))

    Write-Host 'markers'
    $cfg = New-Object GlowConfig
    [IO.File]::WriteAllText((Join-Path $ses 'sess-blocked'), "C:\Users\x\proj one & two (3)`r`n")
    [IO.File]::WriteAllText((Join-Path $ses 'old.done'), "C:\p\old`r`n"); Age (Join-Path $ses 'old.done') 9
    [IO.File]::WriteAllText((Join-Path $ses 'abcdef1234'), '')
    [IO.File]::WriteAllText((Join-Path $ses 'wsl1.done'), "/home/x/repo`n")
    $list = [GlowState]::ListSessions($tmp, $cfg, [DateTime]::UtcNow)
    $byKey = @{}; foreach ($s in $list) { $byKey[$s.Key] = $s }
    Check 'blocked marker named by folder'     ($byKey['sess-blocked'].Name -eq 'proj one & two (3)' -and $byKey['sess-blocked'].Kind -eq [WaitKind]::Blocked)
    Check 'spent .done is not listed'          (-not $byKey.ContainsKey('old'))
    Check 'empty marker named by key prefix'   ($byKey['abcdef1234'].Name -eq 'abcdef12')
    Check 'WSL path named by folder'           ($byKey['wsl1'].Name -eq 'repo' -and $byKey['wsl1'].Kind -eq [WaitKind]::Done)
    Check 'blocked listed before done'         ($list[0].Kind -eq [WaitKind]::Blocked)
    Check 'fresh marker not yet visible'       (-not $byKey['sess-blocked'].Visible)
    Age (Join-Path $ses 'sess-blocked') 4
    $vis = [GlowState]::ListSessions($tmp, $cfg, [DateTime]::UtcNow) | Where-Object { $_.Key -eq 'sess-blocked' }
    Check 'past the grace it is visible'       ($vis.Visible)
    Check 'SweepSpent deletes the spent .done' ([GlowState]::SweepSpent($tmp, $cfg, [DateTime]::UtcNow) -ge 1 -and -not (Test-Path (Join-Path $ses 'old.done')))

    [IO.File]::WriteAllText((Join-Path $ses 'k1'), ''); [IO.File]::WriteAllText((Join-Path $ses 'k1.done'), '')
    [GlowState]::Dismiss($tmp, 'k1')
    Check 'Dismiss removes both of its markers'  (-not (Test-Path (Join-Path $ses 'k1')) -and -not (Test-Path (Join-Path $ses 'k1.done')))
    Check 'Dismiss leaves other sessions'        (Test-Path (Join-Path $ses 'abcdef1234'))
    [IO.File]::WriteAllText((Join-Path $tmp 'glow'), '')
    [GlowState]::DismissAll($tmp)
    Check 'DismissAll empties sessions and flag' ((@(Get-ChildItem $ses).Count -eq 0) -and -not (Test-Path (Join-Path $tmp 'glow')))

    Write-Host 'pause'
    [GlowState]::PauseFor($tmp, [TimeSpan]::FromHours(1))
    $u = [GlowState]::PausedUntil($tmp, [DateTime]::UtcNow)
    Check 'paused for an hour'          ($null -ne $u -and [Math]::Abs(($u - [DateTime]::UtcNow.AddHours(1)).TotalSeconds) -lt 5)
    [IO.File]::WriteAllText((Join-Path $tmp 'paused'), [DateTime]::UtcNow.AddMinutes(-1).ToString('o'))
    Check 'expired pause reads as not paused' ($null -eq [GlowState]::PausedUntil($tmp, [DateTime]::UtcNow))
    [IO.File]::WriteAllText((Join-Path $tmp 'paused'), 'tuesday-ish')
    Check 'garbage pause reads as not paused' ($null -eq [GlowState]::PausedUntil($tmp, [DateTime]::UtcNow))
    [GlowState]::Resume($tmp)
    Check 'Resume deletes the file'      (-not (Test-Path (Join-Path $tmp 'paused')))

    Write-Host 'preview, flag, stopped'
    [GlowState]::TouchPreview($tmp, [WaitKind]::Done)
    Check 'fresh preview reads back'     ([GlowState]::ReadPreview($tmp, [DateTime]::UtcNow) -eq [WaitKind]::Done)
    Age (Join-Path $tmp 'preview') 4
    Check 'stale preview reads as none'  ([GlowState]::ReadPreview($tmp, [DateTime]::UtcNow) -eq [WaitKind]::None)
    Check 'no flag reads as none'        ([GlowState]::ReadFlag($tmp) -eq [WaitKind]::None)
    [IO.File]::WriteAllText((Join-Path $tmp 'glow'), '')
    Check 'empty flag means blocked'     ([GlowState]::ReadFlag($tmp) -eq [WaitKind]::Blocked)
    [IO.File]::WriteAllText((Join-Path $tmp 'glow'), 'done')
    Check 'flag "done" means done'       ([GlowState]::ReadFlag($tmp) -eq [WaitKind]::Done)
    [GlowState]::MarkStopped($tmp)
    Check 'MarkStopped'                  ([GlowState]::IsStopped($tmp))
    [GlowState]::ClearStopped($tmp)
    Check 'ClearStopped'                 (-not [GlowState]::IsStopped($tmp))

    Write-Host 'instance'
    Check 'not running without the mutex' (-not [GlowState]::IsOverlayRunning($tmp))
    $m = New-Object Threading.Mutex($true, [GlowPaths]::OverlayMutexName($tmp))
    Check 'running while the mutex is held' ([GlowState]::IsOverlayRunning($tmp))
    $m.ReleaseMutex(); $m.Dispose()
    Check 'not running once it is released' (-not [GlowState]::IsOverlayRunning($tmp))
    Check 'no pid file reads as 0'          ([GlowState]::ReadPid($tmp) -eq 0)

    Write-Host 'Claude Code session index'
    # A fake profile with fake config dirs: the real %USERPROFILE%\.claude* are
    # never read or written here.
    $prof = Join-Path $tmp 'profile'
    $cc   = Join-Path $prof '.claude\sessions'
    $ccx  = Join-Path $prof '.claude-x\sessions'
    $ccy  = Join-Path $prof '.claude-y\sessions'
    New-Item -ItemType Directory -Path $cc, $ccx, $ccy -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $prof '.claude-x\settings.json'), '{}')
    $myStart = (Get-Process -Id $PID).StartTime.ToFileTimeUtc()
    # A process that has come and gone: its pid is dead.
    $gone = Start-Process cmd.exe -ArgumentList '/c', 'exit' -PassThru -WindowStyle Hidden
    $gone.WaitForExit()
    function Write-Rec([string] $dir, [string] $file, [string] $json) { [IO.File]::WriteAllText((Join-Path $dir $file), $json) }
    Write-Rec $cc "$PID.json" ('{"pid":' + $PID + ',"sessionId":"live-sess","cwd":"C:\\p\\proj","procStart":"' + $myStart + '","pidDomain":"win32:x","name":"Fix \"OAuth\" login \u00e9","nameSource":"user"}')
    Write-Rec $cc "$($gone.Id).json" ('{"pid":' + $gone.Id + ',"sessionId":"dead-sess","procStart":"' + $myStart + '","name":""}')
    Write-Rec $cc 'reused.json' ('{"pid":' + $PID + ',"sessionId":"reused-sess","procStart":"' + ($myStart - 100000000) + '"}')
    Write-Rec $cc 'msepoch.json' ('{"pid":' + $PID + ',"sessionId":"ms-sess","procStart":"1797175760805"}')
    Write-Rec $cc 'wsl.json' ('{"pid":' + $gone.Id + ',"sessionId":"wsl-sess","pidDomain":"linux:box"}')
    Write-Rec $cc 'peer.json' '{"pid":1234,"token":"abc","peerProtocol":1}'
    Write-Rec $cc 'half.json' '{"pid":12'
    Write-Rec $cc '777.abc.key' '{"sessionId":"key-file"}'
    Write-Rec $ccx 'alt.json' ('{"pid":' + $gone.Id + ',"sessionId":"alt-sess","name":"In the alt dir"}')
    Write-Rec $ccy 'other.json' ('{"pid":' + $PID + ',"sessionId":"y-sess"}')

    $dirs = @([GlowHealth]::ConfigDirs($prof, $null))
    Check 'config dirs: .claude first'                  ($dirs[0] -eq (Join-Path $prof '.claude'))
    Check 'config dirs: a .claude-* with settings.json' ($dirs -contains (Join-Path $prof '.claude-x'))
    Check 'config dirs: not one without'                (-not ($dirs -contains (Join-Path $prof '.claude-y')))
    Check 'config dirs: CLAUDE_CONFIG_DIR is not doubled' (@([GlowHealth]::ConfigDirs($prof, (Join-Path $prof '.claude-x\'))).Count -eq 2)
    Check 'config dirs: CLAUDE_CONFIG_DIR elsewhere is added' (@([GlowHealth]::ConfigDirs($prof, 'Q:\elsewhere')) -contains 'Q:\elsewhere')

    $idx = [ClaudeSessions]::Load([string[]] $dirs)
    Check 'index: sessionId, pid and name parsed'      ($idx['live-sess'].Pid -eq $PID -and $idx['live-sess'].Name -eq "Fix `"OAuth`" login $([char] 0xE9)")
    Check 'index: a .claude-* dir is read too'          ($idx.ContainsKey('alt-sess'))
    Check 'index: peer-token, partial and .key files are skipped' (
        $idx.Count -eq 6 -and -not $idx.ContainsKey('key-file') -and -not $idx.ContainsKey('y-sess'))
    Check 'index: keys are case-insensitive'            ($idx.ContainsKey('LIVE-SESS'))
    Check 'alive: this very process'                    ([ClaudeSessions]::IsAlive($idx['live-sess']) -eq $true)
    Check 'dead: a pid that has exited'                 ([ClaudeSessions]::IsAlive($idx['dead-sess']) -eq $false)
    Check 'dead: a live pid with another start time (reused)' ([ClaudeSessions]::IsAlive($idx['reused-sess']) -eq $false)
    Check 'a procStart that is no FILETIME skips the reuse check' ([ClaudeSessions]::IsAlive($idx['ms-sess']) -eq $true)
    Check 'a pid from another domain (WSL) is unknown'  ($null -eq [ClaudeSessions]::IsAlive($idx['wsl-sess']))

    Write-Host 'session names and the dead-session sweep'
    Get-ChildItem -LiteralPath $ses -File | Remove-Item -Force
    [IO.File]::WriteAllText((Join-Path $ses 'live-sess'), "C:\p\proj`r`n")
    [IO.File]::WriteAllText((Join-Path $ses 'dead-sess'), "C:\p\dead`r`n")
    [IO.File]::WriteAllText((Join-Path $ses 'dead-sess.done'), "C:\p\dead`r`n")
    [IO.File]::WriteAllText((Join-Path $ses 'alt-sess.done'), "C:\p\alt`r`n")
    [IO.File]::WriteAllText((Join-Path $ses 'nosuchsession1'), '')
    $list = [GlowState]::ListSessions($tmp, $cfg, [DateTime]::UtcNow, $idx)
    $byKey = @{}; foreach ($s in $list) { $byKey[$s.Key] = $s }
    Check 'named by Claude''s session name when it has one' ($byKey['live-sess'].Name -eq "Fix `"OAuth`" login $([char] 0xE9)")
    Check '  and Project stays the path'                    ($byKey['live-sess'].Project -eq 'C:\p\proj')
    Check 'an empty session name falls back to the folder'  ($byKey['dead-sess'].Name -eq 'dead')
    Check 'no session file falls back to the key prefix'    ($byKey['nosuchsession1'].Name -eq 'nosuchse')
    # The 3-argument form loads the index itself, from %USERPROFILE% - pointed
    # at the fake profile for this one call.
    $savedProfile = $env:USERPROFILE; $savedCfgDir = $env:CLAUDE_CONFIG_DIR
    try {
        $env:USERPROFILE = $prof; Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
        $own = @([GlowState]::ListSessions($tmp, $cfg, [DateTime]::UtcNow)) | Where-Object { $_.Key -eq 'live-sess' }
    } finally {
        $env:USERPROFILE = $savedProfile
        if ($null -ne $savedCfgDir) { $env:CLAUDE_CONFIG_DIR = $savedCfgDir }
    }
    Check 'the 3-argument ListSessions loads the index itself' ($own.Name -eq $byKey['live-sess'].Name)
    $swept = @([GlowState]::SweepDead($list, $idx))
    Check 'SweepDead takes the dead session''s block'       ($swept.Count -eq 1 -and $swept[0].Key -eq 'dead-sess' -and -not (Test-Path (Join-Path $ses 'dead-sess')))
    Check '  but leaves its finished turn to show'          (Test-Path (Join-Path $ses 'dead-sess.done'))
    Check '  and a live session''s block'                   (Test-Path (Join-Path $ses 'live-sess'))
    Check '  and a session with no file (unknown)'          (Test-Path (Join-Path $ses 'nosuchsession1'))
    Get-ChildItem -LiteralPath $ses -File | Remove-Item -Force

    Write-Host 'away: finished turns kept back are re-shown'
    $spent = Join-Path $ses 'spent.done'; $fresh = Join-Path $ses 'fresh.done'; $blk = Join-Path $ses 'blk'
    foreach ($f in $spent, $fresh, $blk) { [IO.File]::WriteAllText($f, '') }
    Age $spent 600; Age $fresh 1; Age $blk 600
    $freshAt = [IO.File]::GetLastWriteTimeUtc($fresh); $blkAt = [IO.File]::GetLastWriteTimeUtc($blk)
    $now = [DateTime]::UtcNow
    Check 'ReshowSpent re-dates the one spent .done'  ([GlowState]::ReshowSpent($tmp, $cfg, $now) -eq 1)
    Check '  to now minus the grace'                   ([Math]::Abs(($now.AddMilliseconds(-$cfg.GraceMs) - [IO.File]::GetLastWriteTimeUtc($spent)).TotalMilliseconds) -lt 50)
    $re = [GlowState]::ListSessions($tmp, $cfg, $now) | Where-Object { $_.Key -eq 'spent' }
    Check '  so it is listed and visible again'        ($null -ne $re -and $re.Visible)
    Check '  a .done still inside its glow is untouched' ([IO.File]::GetLastWriteTimeUtc($fresh) -eq $freshAt)
    Check '  a blocked marker is untouched'            ([IO.File]::GetLastWriteTimeUtc($blk) -eq $blkAt)
    Check '  and it then expires as normal'            ([GlowState]::SweepSpent($tmp, $cfg, $now.AddMilliseconds($cfg.DoneTtlMs)) -eq 1)
    Get-ChildItem -LiteralPath $ses -File | Remove-Item -Force

    Write-Host 'unseen: a finished turn nobody was there for is held'
    $held = Join-Path $ses 'held.done'; $seen = Join-Path $ses 'seen.done'
    foreach ($f in $held, $seen) { [IO.File]::WriteAllText($f, '') }
    Age $seen 900; Age $held 600            # both long past grace + TTL
    $now = [DateTime]::UtcNow
    # Someone was last there after the older one lit, and before the newer one did.
    $presentAt = $now.AddSeconds(-700)
    $spentOut = 0
    $l = @([GlowState]::ListSessions($tmp, $cfg, $now, $null, [ref] $spentOut, $presentAt))
    $h = $l | Where-Object { $_.Key -eq 'held' }
    Check 'one that lit after you were last there stays listed and visible' ($null -ne $h -and $h.Visible)
    Check '  one you were there for has expired'       ($null -eq ($l | Where-Object { $_.Key -eq 'seen' }) -and $spentOut -eq 1)
    Check '  SweepSpent deletes only the seen one'     ([GlowState]::SweepSpent($tmp, $cfg, $now, $presentAt) -eq 1 -and (Test-Path $held) -and -not (Test-Path $seen))
    Check '  without a presence time nothing is held'  (@([GlowState]::ListSessions($tmp, $cfg, $now)).Count -eq 0)
    Get-ChildItem -LiteralPath $ses -File | Remove-Item -Force

    Write-Host 'sound and do not disturb'
    Check 'accepts notifications (5): sound plays'     (-not [GlowState]::DoNotDisturb(5))
    Check 'every other state holds it'                 (@(1, 2, 3, 4, 6, 7 | Where-Object { -not [GlowState]::DoNotDisturb($_) }).Count -eq 0)
    $live = [GlowState]::DoNotDisturb()
    Write-Host "        (this desktop right now: do not disturb = $live)"

    Write-Host 'health'
    $wired = Join-Path $prof '.claude'
    Check 'no settings.json: not wired'                (-not [GlowHealth]::IsWired($wired))
    [IO.File]::WriteAllText((Join-Path $wired 'settings.json'), '{"hooks":{"Stop":[{"hooks":[{"command":"cmd.exe","args":["/c","C:\\Users\\x\\AppData\\Local\\claude-glow\\glow.cmd","done"]}]}]}}')
    Check 'settings.json naming claude-glow: wired'    ([GlowHealth]::IsWired($wired))
    Check 'settings.json without it: not wired'        (-not [GlowHealth]::IsWired((Join-Path $prof '.claude-x')))
    Check 'a missing dir: not wired'                   (-not [GlowHealth]::IsWired((Join-Path $prof '.claude-nope')))
    Check 'no heartbeat: no last signal'               ($null -eq [GlowHealth]::LastSignal($tmp))
    [IO.File]::WriteAllText((Join-Path $tmp 'heartbeat'), '')
    $sig = [GlowHealth]::LastSignal($tmp)
    Check 'heartbeat: last signal is its time'         ($null -ne $sig -and [Math]::Abs(([DateTime]::UtcNow - $sig).TotalSeconds) -lt 5)
} finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

if ($script:fail) { Write-Host "FAIL: $($script:fail) check(s)" -ForegroundColor Red; exit 1 }
Write-Host 'PASS'
exit 0
