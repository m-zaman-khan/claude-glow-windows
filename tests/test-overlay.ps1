<#
  Smoke-check for the overlay: starts it on a throwaway state directory,
  confirms exactly one click-through window lands on each monitor at the right
  physical pixels, reads the glow back off the screen in both colours, then
  drives the settings file, preview, pulse, a monitor change and revival.

      powershell -ExecutionPolicy Bypass -File test-overlay.ps1

  Never touches the live overlay or %LOCALAPPDATA%\claude-glow: the mutex is
  namespaced by state directory, so both can run at once.
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

Add-Type -Namespace V -Name W -MemberDefinition @'
    public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, System.IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern int  GetWindowLong(System.IntPtr h, int i);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern System.IntPtr FindWindowEx(System.IntPtr parent, System.IntPtr after, string cls, string title);
    [DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, ref bool v, uint ini);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern System.IntPtr SendMessageTimeout(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l, uint flags, uint ms, out System.IntPtr result);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] public static extern int GetMenuItemCount(System.IntPtr m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetMenuString(System.IntPtr m, uint item, System.Text.StringBuilder s, int n, uint flags);
    [DllImport("user32.dll")] public static extern bool GetMenuItemInfo(System.IntPtr m, uint item, bool byPosition, ref MENUITEMINFO mi);
    public struct MENUITEMINFO { public uint cbSize, fMask, fType, fState, wID; public System.IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData, dwTypeData; public uint cch; public System.IntPtr hbmpItem; }
    public struct RECT { public int L, T, R, B; }
'@

# Measure from a per-monitor-v2 process or every rect below comes back
# DPI-virtualised and the comparison is meaningless.
[V.W]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null
Add-Type -AssemblyName System.Windows.Forms

# Build and test the binary that actually ships.
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\hooks-lib.ps1')
$overlay = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Glow.cs') `
                         -OutputPath (Join-Path $env:TEMP "claude-glow-test-$PID.exe")
if (-not $overlay) { Write-Host 'FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }
Write-Host "overlay under test: $overlay"
$err     = Join-Path $env:TEMP 'claude-glow-test-stderr.txt'
$out     = Join-Path $env:TEMP 'claude-glow-test-stdout.txt'
$fails   = 0
function Assert { param([string]$N, [bool]$C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; $script:fails++ } }

# Its own throwaway state directory, so a live overlay is neither disturbed nor
# left with markers if this run is interrupted.
$testState = Join-Path $env:TEMP "claude-glow-overlay-$PID"
$sessions  = Join-Path $testState 'sessions'
$flag      = Join-Path $testState 'glow'
$ini       = Join-Path $testState 'settings.ini'
$log       = Join-Path $testState 'claude-glow.log'
$stopped   = Join-Path $testState 'stopped'
Remove-Item $err, $out -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $sessions -Force | Out-Null
function Set-Settings([string] $text) { [IO.File]::WriteAllText($ini, $text) }
function Get-LogCount([string] $text) {
    @(Select-String -LiteralPath $log -Pattern $text -SimpleMatch -ErrorAction SilentlyContinue).Count }

# A steady glow for the colour checks; the pulse case switches it on by itself.
Set-Settings "pulse=false`r`n"
# Any normal start must clear a deliberate stop.
New-Item -ItemType File -Path $stopped -Force | Out-Null

# Grace off: this file is about geometry and pixels. When the glow is allowed to
# appear is a timing question, and test-grace.ps1 owns it. Full intensity so the
# colour checks hold whatever the wallpaper behind the band is.
$p = Start-Process $overlay -PassThru -WindowStyle Hidden -RedirectStandardError $err -RedirectStandardOutput $out `
     -ArgumentList '-GraceMs', '0', '-DoneTtlMs', '600000', '-Intensity', '1', '-StateDir', $testState
Start-Sleep -Seconds 5

if ($p.HasExited) {
    Write-Host "EXITED EARLY" -ForegroundColor Red
    Get-Content $err, $out -Raw -ErrorAction SilentlyContinue
    exit 1
}
Assert 'overlay alive after 5s' $true
Assert 'a normal start clears stopped' (-not (Test-Path $stopped))

# Collect the overlay's real (non-message-only, sized) top-level windows.
$found = New-Object System.Collections.ArrayList
$cb = [V.W+EnumProc] {
    param($h, $lp)
    $wpid = 0
    [V.W]::GetWindowThreadProcessId($h, [ref]$wpid) | Out-Null
    if ($wpid -eq $p.Id) {
        $ex = [V.W]::GetWindowLong($h, -20)
        if (($ex -band 0x20) -and ($ex -band 0x80000)) {      # TRANSPARENT + LAYERED = ours
            $r = New-Object V.W+RECT
            [V.W]::GetWindowRect($h, [ref]$r) | Out-Null
            [void]$found.Add([pscustomobject]@{
                Ex = ('0x{0:X8}' -f $ex); X = $r.L; Y = $r.T; W = ($r.R - $r.L); H = ($r.B - $r.T) })
        }
    }
    return $true
}
[V.W]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null

$screens = @([System.Windows.Forms.Screen]::AllScreens)
Write-Host ''
Write-Host 'monitors (physical px):'
$screens | ForEach-Object { Write-Host ("  {0,-22} {1},{2} {3}x{4}" -f $_.DeviceName, $_.Bounds.X, $_.Bounds.Y, $_.Bounds.Width, $_.Bounds.Height) }
Write-Host 'overlay windows:'
$found | ForEach-Object { Write-Host ("  {0}   {1},{2} {3}x{4}" -f $_.Ex, $_.X, $_.Y, $_.W, $_.H) }
Write-Host ''

# Four thin edge strips per monitor instead of one full-screen surface:
# the middle of a full-screen overlay is transparent and never used.
Assert "four strips per monitor ($($screens.Count) monitor(s))" ($found.Count -eq 4 * $screens.Count)
$surface = 0; foreach ($f in $found) { $surface += $f.W * $f.H }
$fullArea = 0; foreach ($s in $screens) { $fullArea += $s.Bounds.Width * $s.Bounds.Height }
Write-Host ('surface: {0:N1} MB of ARGB vs {1:N1} MB full-screen ({2:N1}x less)' -f `
    ($surface*4/1MB), ($fullArea*4/1MB), ($fullArea/[double]$surface))
Assert 'strips use far less surface than full screen' ($surface -lt $fullArea / 4)
foreach ($s in $screens) {
    $onIt = @($found | Where-Object {
        $_.X -ge $s.Bounds.X -and $_.Y -ge $s.Bounds.Y -and
        $_.X -lt ($s.Bounds.X + $s.Bounds.Width) -and $_.Y -lt ($s.Bounds.Y + $s.Bounds.Height) })
    Assert "four strips on $($s.DeviceName)" ($onIt.Count -eq 4)
    Assert "strips span the full width of $($s.DeviceName)" (
        @($onIt | Where-Object { $_.W -eq $s.Bounds.Width }).Count -eq 2)
    Assert "strips span the full height of $($s.DeviceName)" (
        @($onIt | Where-Object { $_.H -eq $s.Bounds.Height }).Count -eq 2)
}
foreach ($f in $found) {
    Assert "$($f.Ex): click-through + toolwindow + noactivate + topmost" (
        ($f.Ex -band 0x20) -and ($f.Ex -band 0x80) -and ($f.Ex -band 0x08000000) -and ($f.Ex -band 0x8))
}

# Sample the real screen. UpdateLayeredWindow fails silently when the bitmap
# is not premultiplied: the window exists, the geometry is right, and nothing
# is drawn. Only reading pixels back off the desktop catches that.
Add-Type -AssemblyName System.Drawing
function Get-EdgeSample {
    param([ValidateSet('Top','Bottom')] [string] $Edge = 'Top')
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $w = [Math]::Min(400, $b.Width); $h = 24
    $x = $b.X + [int](($b.Width - $w) / 2)
    # The bottom band shares space with the taskbar, which is also topmost. Only
    # sampling the top edge is how that went unnoticed.
    $y = if ($Edge -eq 'Top') { $b.Y } else { $b.Y + $b.Height - $h }
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $sr = 0.0; $sg = 0.0; $sb = 0.0; $n = 0
    for ($iy = 0; $iy -lt $h; $iy += 2) {
        for ($ix = 0; $ix -lt $w; $ix += 4) {
            $c = $bmp.GetPixel($ix, $iy); $sr += $c.R; $sg += $c.G; $sb += $c.B; $n++
        }
    }
    $bmp.Dispose()
    [pscustomobject] @{ R = $sr / $n; G = $sg / $n; B = $sb / $n }
}

# Euclidean RGB distance. "Lit" is distance from the dark baseline; "which
# colour" is which expected colour the sample sits nearer to. Warmth (red minus
# blue) used to stand in for both, and cannot see a blue glow at all.
function Get-Rgb([string] $hex) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($hex); [pscustomobject] @{ R = $c.R; G = $c.G; B = $c.B } }
function Get-Distance($a, $b) {
    [Math]::Sqrt([Math]::Pow($a.R - $b.R, 2) + [Math]::Pow($a.G - $b.G, 2) + [Math]::Pow($a.B - $b.B, 2)) }
function Test-Lit($s, $base)  { (Get-Distance $s $base) -gt 25 }
function Test-Dark($s, $base) { (Get-Distance $s $base) -lt 8 }
function Test-Nearer($s, $want, $other) { (Get-Distance $s $want) -lt (Get-Distance $s $other) }
function Format-Sample($s, $base) {
    'R{0,6:N1} G{1,6:N1} B{2,6:N1}  lift {3,6:N1}' -f $s.R, $s.G, $s.B, (Get-Distance $s $base) }
$blocked = Get-Rgb '#FF7300'
$done    = Get-Rgb '#3D9BFF'
$green   = Get-Rgb '#20C060'

$before = Get-EdgeSample
New-Item -ItemType File -Path $flag -Force | Out-Null
Start-Sleep -Seconds 2
$during = Get-EdgeSample
Assert 'survives glow on' (-not $p.HasExited)

Remove-Item $flag -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$after = Get-EdgeSample
Assert 'survives glow off' (-not $p.HasExited)

Write-Host ''
Write-Host ('top-edge pixels   off: ' + (Format-Sample $before $before))
Write-Host ('                   on: ' + (Format-Sample $during $before))
Write-Host ('              cleared: ' + (Format-Sample $after $before))
Write-Host ''

Assert 'glow is actually visible on screen' (Test-Lit $during $before)
Assert 'the manual flag glows in the blocked colour' (Test-Nearer $during $blocked $done)
Assert 'glow leaves no residue when cleared' (Test-Dark $after $before)

# The bottom edge specifically: the taskbar is WS_EX_TOPMOST too, and it will
# sit above these strips unless the overlay re-asserts topmost.
$bBefore = Get-EdgeSample -Edge Bottom
New-Item -ItemType File -Path $flag -Force | Out-Null
Start-Sleep -Seconds 2
$bDuring = Get-EdgeSample -Edge Bottom
Remove-Item $flag -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$bAfter = Get-EdgeSample -Edge Bottom
Write-Host ''
Write-Host ('bottom edge       off: ' + (Format-Sample $bBefore $bBefore))
Write-Host ('                   on: ' + (Format-Sample $bDuring $bBefore))
Write-Host ('              cleared: ' + (Format-Sample $bAfter $bBefore))
Write-Host ''
Assert 'bottom band is visible, not hidden behind the taskbar' (Test-Lit $bDuring $bBefore)
Assert 'bottom band clears too' (Test-Dark $bAfter $bBefore)

# Two concurrent sessions. The bug this guards: one session finishing a tool
# call used to delete the single shared flag and drop the other session's
# request for attention on the floor.
Get-ChildItem -LiteralPath $sessions -File -EA SilentlyContinue | Remove-Item -Force -EA SilentlyContinue

New-Item -ItemType File -Path (Join-Path $sessions 'C_code_project-alpha') -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $sessions 'D_work_beta') -Force | Out-Null
Start-Sleep -Seconds 2
$twoWaiting = Get-EdgeSample

Remove-Item (Join-Path $sessions 'D_work_beta') -Force
Start-Sleep -Seconds 2
$oneWaiting = Get-EdgeSample

Remove-Item (Join-Path $sessions 'C_code_project-alpha') -Force
Start-Sleep -Seconds 2
$noneWaiting = Get-EdgeSample

Write-Host ('two sessions waiting  ' + (Format-Sample $twoWaiting $before))
Write-Host ('one clears, one waits ' + (Format-Sample $oneWaiting $before) + '   <- used to go dark here')
Write-Host ('both cleared          ' + (Format-Sample $noneWaiting $before))
Write-Host ''

Assert 'glows while two sessions wait'            (Test-Lit $twoWaiting $before)
Assert 'STAYS lit when only one of them clears'   (Test-Lit $oneWaiting $before)
Assert 'goes dark once the last one clears'       (Test-Dark $noneWaiting $before)

Write-Host ''
Write-Host '=== two colours: answer ready is blue, blocked is orange and wins ==='
$before = Get-EdgeSample
New-Item -ItemType File -Path (Join-Path $sessions 'sess-done.done') -Force | Out-Null
Start-Sleep -Seconds 2
$doneLit = Get-EdgeSample
New-Item -ItemType File -Path (Join-Path $sessions 'sess-blocked') -Force | Out-Null
Start-Sleep -Seconds 2
$bothLit = Get-EdgeSample
Remove-Item (Join-Path $sessions 'sess-blocked') -Force
Start-Sleep -Seconds 2
$doneAgain = Get-EdgeSample
Write-Host ('answer ready only     ' + (Format-Sample $doneLit $before))
Write-Host ('plus a blocked one    ' + (Format-Sample $bothLit $before))
Write-Host ('the block cleared     ' + (Format-Sample $doneAgain $before))
Assert 'answer ready glows'                          (Test-Lit $doneLit $before)
Assert 'answer ready is nearer #3D9BFF than #FF7300' (Test-Nearer $doneLit $done $blocked)
Assert 'blocked wins: nearer #FF7300 than #3D9BFF'   (Test-Nearer $bothLit $blocked $done)
Assert 'back to answer ready once the block clears'  (Test-Nearer $doneAgain $done $blocked)

Write-Host ''
Write-Host '=== a monitor change while answer ready is lit ==='
# Every layout change rebuilds every strip. The rebuild must keep the colour
# that is showing, not fall back to the blocked one.
$owner = [IntPtr]::Zero
$h = [IntPtr]::Zero
while (($h = [V.W]::FindWindowEx([IntPtr]::Zero, $h, 'ClaudeGlowWnd', 'claude-glow')) -ne [IntPtr]::Zero) {
    $wpid = 0; [V.W]::GetWindowThreadProcessId($h, [ref]$wpid) | Out-Null
    if ($wpid -eq $p.Id) { $owner = $h; break }
}
Assert 'found the overlay owner window' ($owner -ne [IntPtr]::Zero)
$rebuilds = Get-LogCount 'screens '
[V.W]::PostMessage($owner, 0x007E, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null   # WM_DISPLAYCHANGE
Start-Sleep -Seconds 3
$hot = Get-EdgeSample
Write-Host ('after WM_DISPLAYCHANGE ' + (Format-Sample $hot $before))
Assert 'WM_DISPLAYCHANGE rebuilt the strips'           ((Get-LogCount 'screens ') -gt $rebuilds)
Assert 'still lit after the rebuild'                   (Test-Lit $hot $before)
Assert 'still the answer-ready colour after the rebuild' (Test-Nearer $hot $done $blocked)
Remove-Item (Join-Path $sessions 'sess-done.done') -Force
Start-Sleep -Seconds 2

Write-Host ''
Write-Host '=== settings.ini applies live ==='
$before = Get-EdgeSample
New-Item -ItemType File -Path (Join-Path $sessions 'sess-blocked') -Force | Out-Null
Start-Sleep -Seconds 2
$orange = Get-EdgeSample
Set-Settings "pulse=false`r`nblockedColor=#20C060`r`n"
Start-Sleep -Milliseconds 1500
$reloaded = Get-EdgeSample
Write-Host ('blocked, defaults     ' + (Format-Sample $orange $before))
Write-Host ('blockedColor=#20C060  ' + (Format-Sample $reloaded $before))
Assert 'lit in the default blocked colour'                   (Test-Nearer $orange $blocked $green)
Assert 'within 1.5s the edges are nearer #20C060 than #FF7300' (Test-Nearer $reloaded $green $blocked)
Assert 'and nearer #20C060 than #3D9BFF'                     (Test-Nearer $reloaded $green $done)
Set-Settings "pulse=false`r`n"
Start-Sleep -Milliseconds 1500

Write-Host ''
Write-Host '=== the breathing pulse ==='
function Measure-Breath([double] $seconds) {
    $vals = New-Object System.Collections.Generic.List[double]
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) { $vals.Add((Get-Distance (Get-EdgeSample) $before)) }
    $m = $vals | Measure-Object -Maximum -Minimum
    [pscustomobject] @{ Max = $m.Maximum; Min = $m.Minimum; N = $vals.Count
                        Swing = ($m.Maximum - $m.Minimum) / [Math]::Max(1.0, $m.Maximum) }
}
$animations = $false
[V.W]::SystemParametersInfo(0x1042, 0, [ref] $animations, 0) | Out-Null   # SPI_GETCLIENTAREAANIMATION
Set-Settings "pulse=true`r`n"
Start-Sleep -Milliseconds 800
$p.Refresh(); $cpu0 = $p.TotalProcessorTime
$breathing = Measure-Breath 4.5
$p.Refresh(); $cpuPulse = ($p.TotalProcessorTime - $cpu0).TotalMilliseconds / 4500 / [Environment]::ProcessorCount * 100
Set-Settings "pulse=false`r`n"
Start-Sleep -Milliseconds 1200
$steady = Measure-Breath 4.5
Write-Host ('pulse on   lift {0,6:N1} .. {1,6:N1}  swing {2:P0}  ({3} samples)  overlay CPU {4:N2}%' -f `
    $breathing.Min, $breathing.Max, $breathing.Swing, $breathing.N, $cpuPulse)
Write-Host ('pulse off  lift {0,6:N1} .. {1,6:N1}  swing {2:P0}  ({3} samples)' -f `
    $steady.Min, $steady.Max, $steady.Swing, $steady.N)
if ($animations) {
    Assert 'pulse on: max - min is over 25% of max' ($breathing.Swing -gt 0.25)
} else {
    Write-Host '  (Windows animation effects are off here, so the pulse must hold steady)'
    Assert 'animation effects off: no pulse' ($breathing.Swing -lt 0.05)
}
Assert 'pulse=false: steady, under 5% of max' ($steady.Swing -lt 0.05)
Remove-Item (Join-Path $sessions 'sess-blocked') -Force
Start-Sleep -Seconds 2

Write-Host ''
Write-Host '=== the preview expires by itself ==='
# The settings window touches it on every change. A crashed window must not be
# able to leave the screen lit.
$preview = Join-Path $testState 'preview'
$before = Get-EdgeSample
[IO.File]::WriteAllText($preview, 'done')
Start-Sleep -Milliseconds 800
$fresh = Get-EdgeSample
Start-Sleep -Milliseconds 3500
$expired = Get-EdgeSample
# Backdated before it lands, so the overlay never sees it young.
$stale = "$preview.stale"
[IO.File]::WriteAllText($stale, 'blocked')
[IO.File]::SetLastWriteTimeUtc($stale, [DateTime]::UtcNow.AddSeconds(-4))
Move-Item -LiteralPath $stale -Destination $preview -Force
Start-Sleep -Seconds 1
$old = Get-EdgeSample
Write-Host ('fresh preview         ' + (Format-Sample $fresh $before))
Write-Host ('4.3s later            ' + (Format-Sample $expired $before))
Write-Host ('backdated 4s          ' + (Format-Sample $old $before))
Assert 'a fresh preview lights the edges'           (Test-Lit $fresh $before)
Assert 'a "done" preview uses the answer-ready colour' (Test-Nearer $fresh $done $blocked)
Assert 'and goes dark by itself after ~3s'          (Test-Dark $expired $before)
Assert 'a preview backdated 4s leaves the edges dark' (Test-Dark $old $before)
Remove-Item -LiteralPath $preview -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host '=== tray Show on screen is a 3 s preview, not a flag ==='
# A flag stays until Dismiss all, and one written while paused lit the screen
# indefinitely the moment the pause ended.
$before = Get-EdgeSample
[V.W]::PostMessage($owner, 0x0111, [IntPtr] 100, [IntPtr]::Zero) | Out-Null   # WM_COMMAND, CMD_TEST
Start-Sleep -Milliseconds 800
$shown = Get-EdgeSample
Assert 'it writes a blocked preview'   ((Test-Path $preview) -and ([IO.File]::ReadAllText($preview).Trim() -eq 'blocked'))
Assert 'and no manual flag'            (-not (Test-Path $flag))
Assert 'the edges light'               (Test-Lit $shown $before)
Start-Sleep -Milliseconds 3500
Assert 'and go dark by themselves'     (Test-Dark (Get-EdgeSample) $before)
Remove-Item -LiteralPath $preview -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host '=== garbage in settings.ini ==='
$errors = Get-LogCount 'ERROR'
$rng = New-Object byte[] 512
(New-Object Random 7).NextBytes($rng)
[IO.File]::WriteAllBytes($ini, $rng)
Start-Sleep -Milliseconds 700
[IO.File]::WriteAllText($ini, '')
Start-Sleep -Milliseconds 700
# Bad values must keep their defaults - NaN included, which parses as a double.
[IO.File]::WriteAllText($ini, "pulse=false`r`n[section]`r`nblockedColor=#nothex`r`n=`r`nthickness=-`r`nintensity=NaN`r`nsoundBlocked=maybe`r`n")
Start-Sleep -Seconds 1
$before = Get-EdgeSample
New-Item -ItemType File -Path $flag -Force | Out-Null
Start-Sleep -Seconds 2
$junkLit = Get-EdgeSample
Remove-Item $flag -Force
$p.Refresh()
Write-Host ('flag over a junk file ' + (Format-Sample $junkLit $before))
Assert 'overlay alive after garbage settings' (-not $p.HasExited)
Assert 'at most one ERROR line for it'        (((Get-LogCount 'ERROR') - $errors) -le 1)
Assert 'bad keys keep their defaults: still glows, in #FF7300' (
    (Test-Lit $junkLit $before) -and (Test-Nearer $junkLit $blocked $done))
Set-Settings "pulse=false`r`n"
Start-Sleep -Seconds 1

Write-Host ''
Write-Host '=== each kind lights the edges only while its glow is on ==='
# Sound and toasts decide for themselves: a kind with its glow off still sounds.
Get-ChildItem -LiteralPath $sessions -File -EA SilentlyContinue | Remove-Item -Force -EA SilentlyContinue
function Get-DoneSounds { (Get-LogCount 'sound   answer ready') + (Get-LogCount 'sound   skipped (do not disturb)') }
Set-Settings "pulse=false`r`nglowDone=false`r`nsoundDone=true`r`n"
Start-Sleep -Milliseconds 1500
$before = Get-EdgeSample
$sounds = Get-DoneSounds
New-Item -ItemType File -Path (Join-Path $sessions 'kind-done.done') -Force | Out-Null
Start-Sleep -Seconds 2
$doneOff = Get-EdgeSample
Write-Host ('glowDone=false, answer ready   ' + (Format-Sample $doneOff $before))
Assert 'glowDone=false: an answer ready leaves the edges dark' (Test-Dark $doneOff $before)
Assert 'but with soundDone=true it still logs "sound   answer ready"' ((Get-DoneSounds) -eq $sounds + 1)
Set-Settings "pulse=false`r`nglowBlocked=false`r`n"
Start-Sleep -Milliseconds 1500
New-Item -ItemType File -Path (Join-Path $sessions 'kind-blocked') -Force | Out-Null
Start-Sleep -Seconds 2
$doneOnly = Get-EdgeSample
Write-Host ('glowBlocked=false, both wait   ' + (Format-Sample $doneOnly $before))
Assert 'glowBlocked=false with both kinds waiting: still lit' (Test-Lit $doneOnly $before)
Assert 'in the answer-ready colour, nearer #3D9BFF than #FF7300' (Test-Nearer $doneOnly $done $blocked)
Set-Settings "pulse=false`r`nglowBlocked=false`r`nglowDone=false`r`n"
Start-Sleep -Milliseconds 1500
$bothOff = Get-EdgeSample
Write-Host ('both glows off, both wait      ' + (Format-Sample $bothOff $before))
Assert 'both glows off: dark while both kinds wait' (Test-Dark $bothOff $before)
New-Item -ItemType File -Path $flag -Force | Out-Null
Start-Sleep -Seconds 2
$flagLit = Get-EdgeSample
Write-Host ('both off, manual flag          ' + (Format-Sample $flagLit $before))
Assert 'the manual flag still glows, in #FF7300' ((Test-Lit $flagLit $before) -and (Test-Nearer $flagLit $blocked $done))
Remove-Item $flag -Force
Get-ChildItem -LiteralPath $sessions -File -EA SilentlyContinue | Remove-Item -Force -EA SilentlyContinue
Set-Settings "pulse=false`r`n"
Start-Sleep -Milliseconds 1500

Write-Host ''
Write-Host '=== stays lean ==='
$p.Refresh()
$winforms = @($p.Modules | Where-Object { $_.ModuleName -like 'System.Windows.Forms*' })
# Toasts are off by default, so their runtime must not have loaded either:
# wpnapps.dll is Windows' notification client, the first toast maps it.
$winrt = @($p.Modules | Where-Object { $_.ModuleName -in 'wpnapps.dll', 'Windows.ApplicationModel.dll' -or $_.ModuleName -like 'System.Runtime.WindowsRuntime*' })
$ws = $p.WorkingSet64 / 1MB
Write-Host ('working set {0:N1} MB, {1} modules' -f $ws, @($p.Modules).Count)
Assert 'System.Windows.Forms is not loaded in overlay mode' ($winforms.Count -eq 0)
Assert 'the toast runtime is not loaded while toasts are off' ($winrt.Count -eq 0)
Assert 'working set under 45 MB' ($ws -lt 45)

Write-Host ''
Write-Host '=== the tray menu: native, dark when apps are dark, with icons ==='
[IO.File]::WriteAllText((Join-Path $sessions 'menu-alpha'), "C:\work\claude-glow-windows`r`n")
[IO.File]::WriteAllText((Join-Path $sessions 'menu-beta.done'), "C:\work\ledger-sync`r`n")
Start-Sleep -Seconds 1
function Find-MenuWindow {
    $script:menuWnd = [IntPtr]::Zero
    $mcb = [V.W+EnumProc] {
        param($h, $lp)
        $wpid = 0
        [V.W]::GetWindowThreadProcessId($h, [ref]$wpid) | Out-Null
        if ($wpid -eq $p.Id -and [V.W]::IsWindowVisible($h)) {
            $sb = New-Object System.Text.StringBuilder 64
            [V.W]::GetClassName($h, $sb, 64) | Out-Null
            if ($sb.ToString() -eq '#32768') { $script:menuWnd = $h; return $false }
        }
        return $true
    }
    [V.W]::EnumWindows($mcb, [IntPtr]::Zero) | Out-Null
    $script:menuWnd
}
[V.W]::AllowSetForegroundWindow($p.Id) | Out-Null
[V.W]::PostMessage($owner, 0x8000, [IntPtr]::Zero, [IntPtr] 0x0205) | Out-Null   # WM_TRAY, WM_RBUTTONUP
$menu = [IntPtr]::Zero
for ($i = 0; $i -lt 30 -and $menu -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 100; $menu = Find-MenuWindow }
Assert 'right-click opens the menu' ($menu -ne [IntPtr]::Zero)
if ($menu -ne [IntPtr]::Zero) {
    Start-Sleep -Milliseconds 400                      # the menu fades in
    $r = New-Object V.W+RECT
    [V.W]::GetWindowRect($menu, [ref]$r) | Out-Null
    $mw = $r.R - $r.L; $mh = $r.B - $r.T
    $shot = New-Object System.Drawing.Bitmap $mw, $mh
    $g = [System.Drawing.Graphics]::FromImage($shot)
    $g.CopyFromScreen($r.L, $r.T, 0, 0, (New-Object System.Drawing.Size($mw, $mh)))
    $g.Dispose()
    $menuPng = Join-Path $env:TEMP 'glow-tray-menu.png'
    $shot.Save($menuPng, [System.Drawing.Imaging.ImageFormat]::Png)
    $lum = 0.0; $n = 0
    for ($y = 2; $y -lt $mh - 2; $y += 3) { for ($x = 2; $x -lt $mw - 2; $x += 3) {
        $c = $shot.GetPixel($x, $y); $lum += 0.2126 * $c.R + 0.7152 * $c.G + 0.0722 * $c.B; $n++ } }
    $shot.Dispose()
    $lum = $lum / [Math]::Max(1, $n)
    $appsLight = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -EA SilentlyContinue).AppsUseLightTheme
    Write-Host ('menu {0}x{1} px, mean luminance {2:N0}, AppsUseLightTheme {3}; screenshot {4}' -f $mw, $mh, $lum, $appsLight, $menuPng)
    # Its items, read back through the menu window's HMENU (MN_GETHMENU).
    $hmenu = [IntPtr]::Zero
    [V.W]::SendMessageTimeout($menu, 0x01E1, [IntPtr]::Zero, [IntPtr]::Zero, 2, 2000, [ref]$hmenu) | Out-Null
    $items = @(for ($i = 0; $i -lt [V.W]::GetMenuItemCount($hmenu); $i++) {
        $sb = New-Object System.Text.StringBuilder 256
        [V.W]::GetMenuString($hmenu, $i, $sb, 256, 0x400) | Out-Null           # MF_BYPOSITION
        $mi = New-Object V.W+MENUITEMINFO
        $mi.cbSize = [Runtime.InteropServices.Marshal]::SizeOf([type] [V.W+MENUITEMINFO]); $mi.fMask = 0x80   # MIIM_BITMAP
        [V.W]::GetMenuItemInfo($hmenu, $i, $true, [ref]$mi) | Out-Null
        [pscustomobject] @{ Text = $sb.ToString(); Icon = $mi.hbmpItem -ne [IntPtr]::Zero }
    })
    $items | ForEach-Object { Write-Host ('  {0} {1}' -f $(if ($_.Icon) { '[icon]' } else { '      ' }), ($_.Text -replace "`t", '  |  ')) }
    $mid = [char] 0x00B7
    $want = @("Claude Code Glow $mid Running $mid 2 waiting", '', 'Waiting now', 'claude-glow-windows', 'ledger-sync', '',
              'Settings', 'Show on screen', 'Pause for 1 hour', 'Dismiss all', 'Open log', '', 'Exit')
    $texts = @($items | ForEach-Object { ($_.Text -split "`t")[0] })
    Assert 'header, waiting rows (blocked first), actions and Exit, as the mockup' (($texts -join '|') -eq ($want -join '|'))
    Assert 'each row ends in a tab and its age' (($items[3].Text -match "`t\d+s$") -and ($items[4].Text -match "`t\d+s$"))
    $iconAt = 0, 3, 4, 6, 7, 8, 9, 10, 12
    Assert 'the header, the rows and every action carry a bitmap' (@($iconAt | Where-Object { $items.Count -gt $_ -and $items[$_].Icon }).Count -eq $iconAt.Count)
    if ($appsLight -eq 0) { Assert 'dark, since Windows apps are dark' ($lum -lt 90) }
    else { Assert 'light, since Windows apps are light' ($lum -gt 150) }
    # Cancelling a menu: WM_CANCELMODE to its owner, as EndMenu's documentation says.
    $res = [IntPtr]::Zero
    [V.W]::SendMessageTimeout($owner, 0x001F, [IntPtr]::Zero, [IntPtr]::Zero, 2, 2000, [ref]$res) | Out-Null
    Start-Sleep -Milliseconds 500
    Assert 'and it closes again' ((Find-MenuWindow) -eq [IntPtr]::Zero)
}
Get-ChildItem -LiteralPath $sessions -File -EA SilentlyContinue | Remove-Item -Force -EA SilentlyContinue
$p.Refresh()
Assert 'overlay alive after the menu' (-not $p.HasExited)

Write-Host ''
Write-Host '=== --uri: a toast click for a session that cannot be found opens the window ==='
$psi = New-Object Diagnostics.ProcessStartInfo $overlay, "--uri `"claude-glow:jump?session=no-such-session`" -StateDir `"$testState`""
$psi.UseShellExecute = $false
$u = [Diagnostics.Process]::Start($psi)
$uExited = $u.WaitForExit(10000)
Assert '--uri exits, with 0' ($uExited -and $u.ExitCode -eq 0)
$exeName = [IO.Path]::GetFileName($overlay)
$win = $null
for ($i = 0; $i -lt 40 -and -not $win; $i++) {
    Start-Sleep -Milliseconds 200
    $cand = @(Get-CimInstance Win32_Process -Filter "Name='$exeName'" | Where-Object { $_.CommandLine -match '--settings' })
    foreach ($c in $cand) {
        $sp = Get-Process -Id $c.ProcessId -ErrorAction SilentlyContinue
        if ($sp -and $sp.MainWindowTitle -eq 'Claude Code Glow') { $win = $sp }
    }
}
# By its folder name: the overlay passes the full path on, and %TEMP% may be
# spelled with 8.3 short names here but expanded there.
Assert 'and the settings window opens, on the same state dir' (
    $win -and ((Get-CimInstance Win32_Process -Filter "ProcessId=$($win.Id)").CommandLine -like "*$(Split-Path $testState -Leaf)*"))
if ($win) {
    $win.CloseMainWindow() | Out-Null
    if (-not $win.WaitForExit(5000)) { Stop-Process -Id $win.Id -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
Write-Host '=== --ensure revives the overlay, unless stopped ==='
$rev = Join-Path $env:TEMP "claude-glow-revive-$PID"
$revPidFile = Join-Path $rev 'pid'
New-Item -ItemType Directory -Path $rev -Force | Out-Null
# Started the way glow.cmd's start does it: with inheritable stdout. Claude Code
# waits on the hook's pipes, so an overlay that inherited them would hold the
# hook open for its whole life.
$psi = New-Object Diagnostics.ProcessStartInfo $overlay, "--ensure -StateDir `"$rev`""
$psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$e = [Diagnostics.Process]::Start($psi)
$eofInTime = $e.StandardOutput.ReadToEndAsync().Wait(5000)
$e.WaitForExit(10000) | Out-Null
Assert '--ensure exits, with 0' ($e.HasExited -and $e.ExitCode -eq 0)
Assert 'its stdout reaches EOF within 5s: the overlay holds no inherited pipe' $eofInTime
$revPid = 0
for ($i = 0; $i -lt 25 -and $revPid -eq 0; $i++) {
    Start-Sleep -Milliseconds 200
    if (Test-Path $revPidFile) { [int]::TryParse((Get-Content $revPidFile -Raw).Trim(), [ref] $revPid) | Out-Null }
}
$revProc = if ($revPid) { Get-CimInstance Win32_Process -Filter "ProcessId=$revPid" } else { $null }
$ours = $revProc -and ([IO.Path]::GetFileName($revProc.ExecutablePath) -eq [IO.Path]::GetFileName($overlay))
Write-Host ("revived pid {0}, parent {1}, this test {2}, --ensure {3}: {4}" -f `
    $revPid, $(if ($revProc) { $revProc.ParentProcessId }), $PID, $e.Id, $(if ($revProc) { $revProc.CommandLine }))
Assert 'an overlay is running on that state dir' $ours
Assert 'its parent is neither this test nor --ensure' (
    $ours -and $revProc.ParentProcessId -ne $PID -and $revProc.ParentProcessId -ne $e.Id)
Assert 'it was started --revived' ($ours -and $revProc.CommandLine -match '--revived')
if ($ours) { Stop-Process -Id $revPid -Force; Start-Sleep -Milliseconds 300 }

Remove-Item $revPidFile -Force -ErrorAction SilentlyContinue
New-Item -ItemType File -Path (Join-Path $rev 'stopped') -Force | Out-Null
$e = Start-Process $overlay -PassThru -WindowStyle Hidden -ArgumentList '--ensure', '-StateDir', $rev
$e.WaitForExit(10000) | Out-Null
$r = Start-Process $overlay -PassThru -WindowStyle Hidden -ArgumentList '--revived', '-StateDir', $rev
$rExited = $r.WaitForExit(3000)
Start-Sleep -Seconds 3
Assert 'with stopped present, --ensure starts no overlay' (-not (Test-Path $revPidFile))
Assert '--revived with stopped present exits at once'    $rExited
Assert 'and neither clears stopped'                      (Test-Path (Join-Path $rev 'stopped'))
if (-not $rExited) { Stop-Process -Id $r.Id -Force -ErrorAction SilentlyContinue }
if (-not $e.HasExited) { Stop-Process -Id $e.Id -Force -ErrorAction SilentlyContinue }

Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 300
Remove-Item -LiteralPath $overlay -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $testState, $rev -Recurse -Force -ErrorAction SilentlyContinue
$stderr = if (Test-Path $err) { (Get-Content $err -Raw) } else { '' }
Assert 'no stderr output' ([string]::IsNullOrWhiteSpace($stderr))
if (-not [string]::IsNullOrWhiteSpace($stderr)) { Write-Host $stderr }

Write-Host ''
if ($fails -eq 0) { Write-Host 'overlay checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red; exit 1
