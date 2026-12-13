<#
  When the glow is allowed to appear, and when it is allowed to make a sound.

      powershell -ExecutionPolicy Bypass -File test-grace.ps1

  Which window is focused is deliberately not part of the rule. Four chat tabs
  are one editor process, and a terminal in another window is a Claude host too,
  so "a Claude window is frontmost" says nothing about whether you can see the
  session that is asking. Every version that consulted focus swallowed signals
  from sessions in other windows.
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'hooks-lib.ps1')

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace G -Name W -MemberDefinition @'
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);
'@
[G.W]::SetProcessDpiAwarenessContext([IntPtr] -4) | Out-Null

# A throwaway state directory, never the live one. Pointing these at the real
# folder meant an interrupted run could leave a blocked marker behind - and
# blocked markers never expire, so the screen stayed lit with no explanation.
$state = Join-Path $env:TEMP "claude-glow-test-$PID"
$sess  = Join-Path $state 'sessions'
$ini   = Join-Path $state 'settings.ini'
$log   = Join-Path $state 'claude-glow.log'
New-Item -ItemType Directory -Path $sess -Force | Out-Null
# A steady glow: this file is about timing, and the pulse has its own check in
# test-overlay.ps1.
[IO.File]::WriteAllText($ini, "pulse=false`r`n")
$fails = 0
function Assert { param([string] $N, [bool] $C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; $script:fails++ } }

function Get-Edge {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $w = [Math]::Min(400, $b.Width); $h = 24
    $bm = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bm)
    $g.CopyFromScreen($b.X + [int](($b.Width - $w) / 2), $b.Y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $r = 0.0; $gr = 0.0; $bl = 0.0; $n = 0
    for ($y = 0; $y -lt $h; $y += 2) {
        for ($x = 0; $x -lt $w; $x += 4) { $c = $bm.GetPixel($x, $y); $r += $c.R; $gr += $c.G; $bl += $c.B; $n++ }
    }
    $bm.Dispose()
    [pscustomobject] @{ R = $r / $n; G = $gr / $n; B = $bl / $n }
}

# How far the top edge has moved from the dark baseline: Euclidean RGB distance,
# so a blue glow counts as much as an orange one.
function Get-Lift {
    $s = Get-Edge
    [Math]::Sqrt([Math]::Pow($s.R - $base.R, 2) + [Math]::Pow($s.G - $base.G, 2) + [Math]::Pow($s.B - $base.B, 2))
}
function Test-Lit  { (Get-Lift) -gt 20 }
function Test-Dark { (Get-Lift) -lt 10 }
function Get-LogCount([string] $text) {
    @(Select-String -LiteralPath $log -Pattern $text -SimpleMatch -ErrorAction SilentlyContinue).Count }

$exe = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'Glow.cs') `
                     -OutputPath (Join-Path $env:TEMP "claude-glow-grace-$PID.exe")
if (-not $exe) { Write-Host 'FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }

# A fake profile, so the overlay reads Claude Code session files written here
# and never the real %USERPROFILE%\.claude*.
$prof     = Join-Path $state 'profile'
$claudeSs = Join-Path $prof '.claude\sessions'
New-Item -ItemType Directory -Path $claudeSs -Force | Out-Null

# 2s grace, 3s ttl instead of 3s / 5s so the run stays short. -AwayTestMs: never
# idle-away, or a quiet keyboard during the run would stop the sweeping tested
# here; away is driven below by lock and unlock instead.
$savedProfile = $env:USERPROFILE; $savedCfgDir = $env:CLAUDE_CONFIG_DIR
try {
    $env:USERPROFILE = $prof; Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    $p = Start-Process $exe -PassThru -WindowStyle Hidden `
         -ArgumentList '-GraceMs','2000','-DoneTtlMs','3000','-AwayTestMs','2147483647','-StateDir',$state
} finally {
    $env:USERPROFILE = $savedProfile
    if ($null -ne $savedCfgDir) { $env:CLAUDE_CONFIG_DIR = $savedCfgDir }
}
Start-Sleep -Seconds 3
$base = Get-Edge

Write-Host ''
Write-Host '=== a finished turn: brief, then gone by itself ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-done.done') -Force | Out-Null
Start-Sleep -Milliseconds 1200
Assert 'silent inside the grace (1.2s < 2s)'  (Test-Dark)
Start-Sleep -Seconds 2
Assert 'lights up after the grace'            (Test-Lit)
Start-Sleep -Seconds 4
Assert 'expires on its own'                   (Test-Dark)
Assert 'and the spent marker is cleaned up'   (-not (Test-Path (Join-Path $sess 'sess-done.done')))

Write-Host ''
Write-Host '=== a block: stays until dealt with, whatever is focused ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-blocked') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'lights up'                            (Test-Lit)
Start-Sleep -Seconds 6
Assert 'does NOT expire'                      (Test-Lit)
Assert 'its marker survives'                  (Test-Path (Join-Path $sess 'sess-blocked'))

Write-Host ''
Write-Host '=== a session in another window still reaches you ==='
# This is the case focus used to swallow: a block raised by the extension while
# you sit in a terminal, which was also treated as a Claude window.
Assert 'still lit while this very terminal is frontmost' (Test-Lit)

Write-Host ''
Write-Host '=== several sessions are independent ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-other') -Force | Out-Null
Start-Sleep -Seconds 3
Remove-Item (Join-Path $sess 'sess-other') -Force          # you answered that one
Start-Sleep -Seconds 2
Assert 'answering one does not clear the other' (Test-Path (Join-Path $sess 'sess-blocked'))
Assert 'and it is still lit'                    (Test-Lit)

Remove-Item (Join-Path $sess 'sess-blocked') -Force
Start-Sleep -Seconds 2
Assert 'dark once the last one is dealt with'   (Test-Dark)

Write-Host ''
Write-Host '=== a session killed outright: its block is swept ==='
# A stand-in for a Claude Code process, with the session file Claude Code keeps.
$victim = Start-Process ping.exe -ArgumentList '-n', '60', '127.0.0.1' -PassThru -WindowStyle Hidden
$vStart = (Get-Process -Id $victim.Id).StartTime.ToFileTimeUtc()
[IO.File]::WriteAllText((Join-Path $claudeSs "$($victim.Id).json"),
    ('{"pid":' + $victim.Id + ',"sessionId":"killed-sess","procStart":"' + $vStart + '","pidDomain":"win32:x","name":"Killed in a test"}'))
[IO.File]::WriteAllText((Join-Path $sess 'killed-sess'), "C:\work\victim-project`r`n")
New-Item -ItemType File -Path (Join-Path $sess 'unknown-sess') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'a live session''s block stays'                 (Test-Path (Join-Path $sess 'killed-sess'))
Stop-Process -Id $victim.Id -Force
$sw = [Diagnostics.Stopwatch]::StartNew()
while ((Test-Path (Join-Path $sess 'killed-sess')) -and $sw.Elapsed.TotalSeconds -lt 9) { Start-Sleep -Milliseconds 200 }
Write-Host ("  (swept {0:N1}s after the process died)" -f $sw.Elapsed.TotalSeconds)
Assert 'once its process dies, the block is swept within ~7s' (-not (Test-Path (Join-Path $sess 'killed-sess')) -and $sw.Elapsed.TotalSeconds -lt 7.5)
Assert 'logged by its project folder'                   ((Get-LogCount 'swept   victim-project (session ended without SessionEnd)') -eq 1)
# Session names are often written from your prompts, and the log goes into bug
# reports. The name may show in the window and tray, never in the log.
Assert 'and the session name never reaches the log'     ((Get-LogCount 'Killed in a test') -eq 0)
Assert 'a session with no session file is kept'         (Test-Path (Join-Path $sess 'unknown-sess'))
Remove-Item (Join-Path $sess 'unknown-sess') -Force
Start-Sleep -Seconds 1

Write-Host ''
Write-Host '=== away: a finished turn that glowed unseen glows again on return ==='
# Lock and unlock, as the session notifications the overlay registers for.
Add-Type -Namespace A -Name W -MemberDefinition @'
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern System.IntPtr FindWindowEx(System.IntPtr parent, System.IntPtr after, string cls, string title);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
'@
$owner = [IntPtr]::Zero; $h = [IntPtr]::Zero
while (($h = [A.W]::FindWindowEx([IntPtr]::Zero, $h, 'ClaudeGlowWnd', 'claude-glow')) -ne [IntPtr]::Zero) {
    $wpid = 0; [A.W]::GetWindowThreadProcessId($h, [ref] $wpid) | Out-Null
    if ($wpid -eq $p.Id) { $owner = $h; break }
}
Assert 'found the overlay owner window' ($owner -ne [IntPtr]::Zero)
function Send-Session([int] $change) { [A.W]::PostMessage($owner, 0x02B1, [IntPtr] $change, [IntPtr]::Zero) | Out-Null }
$away = Join-Path $sess 'away.done'
Send-Session 7                                             # WTS_SESSION_LOCK
Start-Sleep -Milliseconds 500
New-Item -ItemType File -Path $away -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'while away it still glows'                      (Test-Lit)
Start-Sleep -Seconds 3.5
Assert 'and fades after its TTL'                        (Test-Dark)
Assert 'but its marker is kept, not swept'              (Test-Path $away)
Send-Session 8                                             # WTS_SESSION_UNLOCK
Start-Sleep -Seconds 1
Assert 'back: it glows again'                           (Test-Lit)
Assert 'logged "back    re-showing 1 finished turn(s)"' ((Get-LogCount 'back    re-showing 1 finished turn(s)') -eq 1)
Start-Sleep -Seconds 4
Assert 'for one TTL, then dark'                         (Test-Dark)
Assert 'and swept as normal'                            (-not (Test-Path $away))

Write-Host ''
Write-Host '=== sound: once per new wait, and several at once make one ==='
# Do not disturb holds the sound and logs that instead; either is one decision.
function Get-SoundCount { (Get-LogCount 'sound   blocked') + (Get-LogCount 'sound   skipped (do not disturb)') }
Assert 'sound is off by default: no sound so far' ((Get-LogCount 'sound   ') -eq 0)
[IO.File]::WriteAllText($ini, "pulse=false`r`nsoundBlocked=true`r`n")
Start-Sleep -Seconds 1
$snd = 'snd-a', 'snd-b', 'snd-c' | ForEach-Object { Join-Path $sess $_ }
foreach ($f in $snd) { New-Item -ItemType File -Path $f -Force | Out-Null }
Start-Sleep -Milliseconds 3500
Assert 'three sessions crossing the grace together: exactly one sound' ((Get-SoundCount) -eq 1)
Start-Sleep -Seconds 1
Assert 'no repeat while they keep waiting'                            ((Get-SoundCount) -eq 1)
Remove-Item $snd[0] -Force                                 # dismissed...
Start-Sleep -Milliseconds 600
New-Item -ItemType File -Path $snd[0] -Force | Out-Null    # ...and waiting again
Start-Sleep -Seconds 3
Assert 'a dismissed session that waits again sounds again'            ((Get-SoundCount) -eq 2)

Write-Host ''
Write-Host '=== pause: dark and silent until it ends ==='
$paused = Join-Path $state 'paused'
[IO.File]::WriteAllText($paused, [DateTime]::UtcNow.AddHours(1).ToString('o'))
Start-Sleep -Seconds 1
Assert 'a future pause darkens the edges despite three blocked sessions' (Test-Dark)
New-Item -ItemType File -Path (Join-Path $sess 'snd-d') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'still dark once a fourth crosses the grace'                     (Test-Dark)
Assert 'and silent'                                                     ((Get-LogCount 'sound   ') -eq 2)
[IO.File]::WriteAllText($paused, [DateTime]::UtcNow.AddMinutes(-1).ToString('o'))
Start-Sleep -Milliseconds 2500
Assert 'a past pause lights them again'                                 (Test-Lit)
Assert 'its file is gone'                                               (-not (Test-Path $paused))
Assert 'logged "resumed (pause ended)"'                                 ((Get-LogCount 'resumed (pause ended)') -eq 1)
Assert 'and the end of a pause makes no sound'                          ((Get-LogCount 'sound   ') -eq 2)
Get-ChildItem -LiteralPath $sess -File | Remove-Item -Force
[IO.File]::WriteAllText($ini, "pulse=false`r`n")
Start-Sleep -Seconds 2
Assert 'dark again once they are dismissed'                             (Test-Dark)

Write-Host ''
Write-Host '=== destroying a strip must not take the overlay with it ==='
# Every monitor layout change destroys and rebuilds all the strips. Quitting on
# their WM_DESTROY killed the overlay silently on every plug, unplug or sleep.
Add-Type -Namespace D -Name W -MemberDefinition @'
  public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, System.IntPtr p);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern int GetWindowLong(System.IntPtr h, int i);
  [DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
'@
$strip = [IntPtr]::Zero
$cb = [D.W+EnumProc] {
    param($h, $lp)
    $wpid = 0
    [D.W]::GetWindowThreadProcessId($h, [ref] $wpid) | Out-Null
    if ($wpid -eq $p.Id) {
        $ex = [D.W]::GetWindowLong($h, -20)
        if (($ex -band 0x20) -and ($ex -band 0x80000)) { $script:strip = $h; return $false }
    }
    return $true
}
[D.W]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
Assert 'found a strip window to destroy' ($strip -ne [IntPtr]::Zero)
if ($strip -ne [IntPtr]::Zero) {
    [D.W]::PostMessage($strip, 0x0002, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null   # WM_DESTROY
    Start-Sleep -Seconds 2
    $p.Refresh()
    Assert 'the overlay survives it' (-not $p.HasExited)
}

Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400
Remove-Item $exe -Force -ErrorAction SilentlyContinue
Remove-Item $state -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fails -eq 0) { Write-Host 'all grace-rule checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red
exit 1
