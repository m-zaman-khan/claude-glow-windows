# When the glow, its sound and its toasts may appear: grace, expiry, sweeps, away,
# pause. Focus is deliberately not part of the rule: one editor hosts many chat
# tabs, so a frontmost Claude window says nothing about the session asking.
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\hooks-lib.ps1')

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace G -Name W -MemberDefinition @'
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(System.IntPtr h, System.IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern void DisableProcessWindowsGhosting();
'@
[G.W]::SetProcessDpiAwarenessContext([IntPtr] -4) | Out-Null

# A throwaway state dir: an interrupted run must not leave a blocked marker,
# which never expires, in the live one.
$state = Join-Path $env:TEMP "claude-glow-test-$PID"
$sess  = Join-Path $state 'sessions'
$ini   = Join-Path $state 'settings.ini'
$log   = Join-Path $state 'claude-glow.log'
New-Item -ItemType Directory -Path $sess -Force | Out-Null
# A steady glow; the pulse is test-overlay.ps1's.
[IO.File]::WriteAllText($ini, "pulse=false`r`n")
$fails = 0
function Assert { param([string] $N, [bool] $C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; if ($env:GITHUB_ACTIONS) { Write-Host "::error title=test-grace.ps1::$N" }; $script:fails++ } }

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

# Euclidean RGB distance from the dark baseline, so blue counts as much as orange.
function Get-Lift {
    $s = Get-Edge
    [Math]::Sqrt([Math]::Pow($s.R - $base.R, 2) + [Math]::Pow($s.G - $base.G, 2) + [Math]::Pow($s.B - $base.B, 2))
}
function Test-Lit  { (Get-Lift) -gt 20 }
function Test-Dark { (Get-Lift) -lt 10 }
function Get-LogCount([string] $text) {
    @(Select-String -LiteralPath $log -Pattern $text -SimpleMatch -ErrorAction SilentlyContinue).Count }

$exe = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Glow.cs') `
                     -OutputPath (Join-Path $env:TEMP "claude-glow-grace-$PID.exe")
if (-not $exe) { Write-Host 'FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }

# A fake profile, so the overlay reads Claude Code session files written here
# and never the real %USERPROFILE%\.claude*.
$prof     = Join-Path $state 'profile'
$claudeSs = Join-Path $prof '.claude\sessions'
New-Item -ItemType Directory -Path $claudeSs -Force | Out-Null

# Toasts go to a throwaway app id, registered for the run and deleted in the
# finally below; the real ClaudeCode.Glow entry is never touched.
$toastId  = "ClaudeCode.Glow.Test$PID"
$toastReg = "HKCU:\Software\Classes\AppUserModelId\$toastId"
$toastKeys = 'toast-blk', 'toast-done', 'toast-paused'
try {
New-Item -Path $toastReg -Force | Out-Null
New-ItemProperty -LiteralPath $toastReg -Name 'DisplayName' -PropertyType String -Value 'Claude Code Glow (test)' -Force | Out-Null
# The notification centre is read through GlowToast itself, loaded from the
# built exe's bytes so the file is not locked against the cleanup.
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
$gt  = $asm.GetType('GlowToast')
$gt.GetField('AppId').SetValue($null, $toastId)
function Get-ToastCount([string] $key) { [int] $gt.GetMethod('CountInHistory').Invoke($null, @($key)) }

# A 2 s grace and 3 s TTL keep the run short. Never idle-away, or a quiet keyboard
# would stop the sweeping tested here; away is driven by lock and unlock instead.
$savedProfile = $env:USERPROFILE; $savedCfgDir = $env:CLAUDE_CONFIG_DIR
try {
    $env:USERPROFILE = $prof; Remove-Item Env:\CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
    $p = Start-Process $exe -PassThru -WindowStyle Hidden `
         -ArgumentList '-GraceMs','2000','-DoneTtlMs','3000','-AwayTestMs','2147483647','-StateDir',$state,'-ToastAppId',$toastId
} finally {
    $env:USERPROFILE = $savedProfile
    if ($null -ne $savedCfgDir) { $env:CLAUDE_CONFIG_DIR = $savedCfgDir }
}
Start-Sleep -Seconds 3
# A black backdrop under the sampled patch, opened after the overlay so its
# strips sit above it; otherwise whatever window is up there moves the pixels by
# itself. Never pumped, so ghosting is off for it.
[G.W]::DisableProcessWindowsGhosting()
$pb = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bw = [Math]::Min(440, $pb.Width)
$backdrop = New-Object System.Windows.Forms.Form
$backdrop.FormBorderStyle = 'None'; $backdrop.ShowInTaskbar = $false; $backdrop.BackColor = [System.Drawing.Color]::Black
[G.W]::SetWindowPos($backdrop.Handle, [IntPtr] -1, $pb.X + [int](($pb.Width - $bw) / 2), $pb.Y, $bw, 40, 0x0050) | Out-Null   # TOPMOST; SHOWWINDOW | NOACTIVATE
[System.Windows.Forms.Application]::DoEvents()
Start-Sleep -Milliseconds 300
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
# Session names come from your prompts and the log goes into bug reports: the
# window and tray may show a name, the log never.
Assert 'and the session name never reaches the log'     ((Get-LogCount 'Killed in a test') -eq 0)
Assert 'a session with no session file is kept'         (Test-Path (Join-Path $sess 'unknown-sess'))
Remove-Item (Join-Path $sess 'unknown-sess') -Force
Start-Sleep -Seconds 1

Write-Host ''
Write-Host '=== away: a finished turn stays lit until you are back ==='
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
Assert 'and stays lit past its TTL while you are away'  (Test-Lit)
Assert 'its marker is kept, not swept'                  (Test-Path $away)
Send-Session 8                                             # WTS_SESSION_UNLOCK
Start-Sleep -Seconds 1
Assert 'back: still lit'                                (Test-Lit)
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
Write-Host '=== toasts: one per wait, removed once it no longer applies ==='
Assert 'toasts are off by default: none so far' ((Get-LogCount 'toast   ') -eq 0)
# The real launcher, so a block is cleared exactly the way a hook clears it.
$L = Write-GlowLauncher -StateDir $state
function Invoke-Hook([string] $Action, [string] $Key, [string] $Project) {
    # This process inherits Claude Code's own session id; put it back afterwards.
    $ps = $env:CLAUDE_CODE_SESSION_ID; $pp = $env:CLAUDE_PROJECT_DIR
    $env:CLAUDE_CODE_SESSION_ID = $Key; $env:CLAUDE_PROJECT_DIR = $Project
    try { & cmd.exe /c $L.Cmd $Action 2>&1 | Out-Null }
    finally {
        if ($null -eq $ps) { Remove-Item Env:\CLAUDE_CODE_SESSION_ID -ErrorAction SilentlyContinue } else { $env:CLAUDE_CODE_SESSION_ID = $ps }
        if ($null -eq $pp) { Remove-Item Env:\CLAUDE_PROJECT_DIR -ErrorAction SilentlyContinue } else { $env:CLAUDE_PROJECT_DIR = $pp }
    }
}
$p.Refresh(); $privateBefore = $p.PrivateMemorySize64
[IO.File]::WriteAllText($ini, "pulse=false`r`ntoastBlocked=true`r`ntoastDone=true`r`n")
Start-Sleep -Seconds 1
Invoke-Hook 'on' 'toast-blk' 'C:\work\toast-proj'
Start-Sleep -Milliseconds 1200
Assert 'no toast inside the grace'                          ((Get-ToastCount 'toast-blk') -eq 0)
Start-Sleep -Seconds 2
Assert 'past the grace: exactly one toast with its tag'     ((Get-ToastCount 'toast-blk') -eq 1)
Assert 'logged "toast   blocked toast-proj", by folder'     ((Get-LogCount 'toast   blocked toast-proj') -eq 1)
Start-Sleep -Seconds 1.5
Assert 'no repeat while it keeps waiting'                   ((Get-ToastCount 'toast-blk') -eq 1 -and (Get-LogCount 'toast   blocked') -eq 1)
Invoke-Hook 'off' 'toast-blk' 'C:\work\toast-proj'
Start-Sleep -Seconds 1
Assert 'answered through the hook: its toast is removed'    ((Get-ToastCount 'toast-blk') -eq 0)
Assert 'logged "toast   cleared toast-proj"'                ((Get-LogCount 'toast   cleared toast-proj') -eq 1)

Invoke-Hook 'done' 'toast-done' 'C:\work\done-proj'
Start-Sleep -Seconds 2.8
Assert 'an answer ready gets a toast too'                   ((Get-ToastCount 'toast-done') -eq 1)
Assert 'logged "toast   answer ready done-proj"'            ((Get-LogCount 'toast   answer ready done-proj') -eq 1)
Start-Sleep -Seconds 4
Assert 'its marker expires by TTL and is swept'             (-not (Test-Path (Join-Path $sess 'toast-done.done')))
Assert 'but its toast stays in the notification centre'     ((Get-ToastCount 'toast-done') -eq 1)
Invoke-Hook 'on' 'toast-done' 'C:\work\done-proj'
Start-Sleep -Milliseconds 800
Assert 'the session waits again: the answer toast goes'     ((Get-ToastCount 'toast-done') -eq 0)
Start-Sleep -Seconds 2
Assert 'and the new block gets its own toast'               ((Get-ToastCount 'toast-done') -eq 1)
Invoke-Hook 'off' 'toast-done' 'C:\work\done-proj'
Start-Sleep -Seconds 1
Assert 'which goes once that block is answered'             ((Get-ToastCount 'toast-done') -eq 0)

[IO.File]::WriteAllText($paused, [DateTime]::UtcNow.AddHours(1).ToString('o'))
Start-Sleep -Seconds 1
Invoke-Hook 'on' 'toast-paused' 'C:\work\paused-proj'
Start-Sleep -Seconds 3
Assert 'paused: no toast'                                   ((Get-ToastCount 'toast-paused') -eq 0 -and (Get-LogCount 'toast   blocked paused-proj') -eq 0)
Invoke-Hook 'off' 'toast-paused' 'C:\work\paused-proj'
Remove-Item -LiteralPath $paused -Force
Start-Sleep -Seconds 1

Write-Host ''
Write-Host '=== still lean after showing toasts ==='
$p.Refresh()
$ws = $p.WorkingSet64 / 1MB
$grew = ($p.PrivateMemorySize64 - $privateBefore) / 1MB
Write-Host ('working set {0:N1} MB, private memory +{1:N1} MB across the toasts, {2} modules' -f $ws, $grew, @($p.Modules).Count)
# The first toast maps Windows' shared notification DLLs into the working set;
# the overlay's own cost is its private memory.
Assert 'private memory grew under 8 MB'            ($grew -lt 8)
Assert 'System.Windows.Forms is still not loaded'  (@($p.Modules | Where-Object { $_.ModuleName -like 'System.Windows.Forms*' }).Count -eq 0)
[IO.File]::WriteAllText($ini, "pulse=false`r`n")

Write-Host ''
Write-Host '=== destroying a strip must not take the overlay with it ==='
# Every monitor change destroys and rebuilds the strips; a strip's WM_DESTROY
# must not quit the overlay.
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

Write-Host ''
Write-Host '=== nobody there: a finished turn stays lit until a key or the mouse ==='
# The default rule, with no -AwayTestMs: no input since it lit means nobody saw
# it. Moving the mouse during these few seconds counts as being there.
Stop-Process -Id $p.Id -Force; [void]$p.WaitForExit(3000)
Get-ChildItem -LiteralPath $sess -File | Remove-Item -Force
try {
    $env:USERPROFILE = $prof
    $p = Start-Process $exe -PassThru -WindowStyle Hidden -ArgumentList '-GraceMs','2000','-DoneTtlMs','3000','-StateDir',$state,'-ToastAppId',$toastId
} finally { $env:USERPROFILE = $savedProfile }
Start-Sleep -Seconds 2.5
Add-Type -Namespace K -Name B -MemberDefinition '[DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, System.UIntPtr extra);'
$idle = Join-Path $sess 'idle.done'
New-Item -ItemType File -Path $idle -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'it lights after the grace'                      (Test-Lit)
Start-Sleep -Seconds 3.5
Assert 'with no key or mouse since, it stays lit'       (Test-Lit)
Assert 'and its marker is kept'                         (Test-Path $idle)
[K.B]::keybd_event(0x10, 0, 0, [UIntPtr]::Zero); [K.B]::keybd_event(0x10, 0, 2, [UIntPtr]::Zero)   # Shift: someone is back
Start-Sleep -Seconds 1
Assert 'a key press: still lit, for one more TTL'       (Test-Lit)
Start-Sleep -Seconds 3.5
Assert 'then dark'                                      (Test-Dark)
Assert 'and swept'                                      (-not (Test-Path $idle))

} finally {
    if ($p) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    if ($backdrop) { $backdrop.Dispose() }
    Start-Sleep -Milliseconds 400
    # The log is about to go with the state directory; on a failure it says why.
    if ($fails -gt 0 -and (Test-Path -LiteralPath $log)) { Write-Host ''; Write-Host '--- overlay log ---'; Get-Content -LiteralPath $log -Tail 60 }
    # Every toast this run could have shown, then the throwaway id itself, and
    # the notification settings Windows created for it on its first toast.
    if ($gt) { $waitKind = $asm.GetType('WaitKind') }
    if ($gt) { foreach ($k in $toastKeys) {
        foreach ($kind in 'Blocked', 'Done') { $gt.GetMethod('Remove').Invoke($null, @([Enum]::Parse($waitKind, $kind), $k)) | Out-Null }
    } }
    Remove-Item -LiteralPath $toastReg -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\$toastId" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $exe -Force -ErrorAction SilentlyContinue
    Remove-Item $state -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host ''
if ($fails -eq 0) { Write-Host 'all grace-rule checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red
exit 1
