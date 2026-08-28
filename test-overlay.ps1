<#
  Smoke-check for the overlay: starts it, confirms exactly one click-through
  window lands on each monitor at the right physical pixels, toggles the flag,
  then shuts it down.

      powershell -ExecutionPolicy Bypass -File test-overlay.ps1

  Stops a running claude-glow first, since the single-instance mutex would
  otherwise turn the copy this test starts straight back off.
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
    public struct RECT { public int L, T, R, B; }
'@

# Measure from a per-monitor-v2 process or every rect below comes back
# DPI-virtualised and the comparison is meaningless.
[V.W]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null
Add-Type -AssemblyName System.Windows.Forms

# Build and test the binary that actually ships.
. (Join-Path $PSScriptRoot 'hooks-lib.ps1')
$overlay = Build-GlowExe -SourcePath (Join-Path $PSScriptRoot 'Glow.cs') `
                         -OutputPath (Join-Path $env:TEMP "claude-glow-test-$PID.exe")
if (-not $overlay) { Write-Host 'FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }
Write-Host "overlay under test: $overlay"
$flag    = Join-Path $env:TEMP "claude-glow-overlay-$PID\glow"
$err     = Join-Path $env:TEMP 'claude-glow-test-stderr.txt'
$out     = Join-Path $env:TEMP 'claude-glow-test-stdout.txt'
$fails   = 0
function Assert { param([string]$N, [bool]$C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; $script:fails++ } }

Remove-Item $flag, $err, $out -Force -ErrorAction SilentlyContinue

# Its own throwaway state directory, so a live overlay is neither disturbed nor
# left with markers if this run is interrupted. The mutex is namespaced by state
# directory, so both can run at once.
$testState = Join-Path $env:TEMP "claude-glow-overlay-$PID"
New-Item -ItemType Directory -Path (Join-Path $testState 'sessions') -Force | Out-Null

# Grace off: this file is about geometry and pixels. When the glow is allowed to
# appear is a timing question, and test-grace.ps1 owns it.
$p = Start-Process $overlay -PassThru -WindowStyle Hidden -RedirectStandardError $err -RedirectStandardOutput $out `
     -ArgumentList '-GraceMs', '0', '-DoneTtlMs', '600000', '-StateDir', $testState
Start-Sleep -Seconds 5

if ($p.HasExited) {
    Write-Host "EXITED EARLY" -ForegroundColor Red
    Get-Content $err, $out -Raw -ErrorAction SilentlyContinue
    exit 1
}
Assert 'overlay alive after 5s' $true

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
    [pscustomobject] @{ R = $sr / $n; G = $sg / $n; B = $sb / $n; Warmth = ($sr - $sb) / $n }
}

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
Write-Host ('top-edge pixels   off: R{0,6:N1} G{1,6:N1} B{2,6:N1}  warmth {3,7:N1}' -f $before.R, $before.G, $before.B, $before.Warmth)
Write-Host ('                   on: R{0,6:N1} G{1,6:N1} B{2,6:N1}  warmth {3,7:N1}' -f $during.R, $during.G, $during.B, $during.Warmth)
Write-Host ('              cleared: R{0,6:N1} G{1,6:N1} B{2,6:N1}  warmth {3,7:N1}' -f $after.R, $after.G, $after.B, $after.Warmth)
Write-Host ''

# Warmth (red minus blue) rather than raw brightness, so the check does not
# depend on what the wallpaper happens to be behind the band.
Assert 'glow is actually visible on screen' (($during.Warmth - $before.Warmth) -gt 8)
Assert 'glow leaves no residue when cleared' ([Math]::Abs($after.Warmth - $before.Warmth) -lt 6)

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
Write-Host ('bottom edge       off: warmth {0,7:N1}' -f $bBefore.Warmth)
Write-Host ('                   on: warmth {0,7:N1}' -f $bDuring.Warmth)
Write-Host ('              cleared: warmth {0,7:N1}' -f $bAfter.Warmth)
Write-Host ''
Assert 'bottom band is visible, not hidden behind the taskbar' (
    ($bDuring.Warmth - $bBefore.Warmth) -gt 8)
Assert 'bottom band clears too' ([Math]::Abs($bAfter.Warmth - $bBefore.Warmth) -lt 6)

# Two concurrent sessions. The bug this guards: one session finishing a tool
# call used to delete the single shared flag and drop the other session's
# request for attention on the floor.
$sessions = Join-Path $env:TEMP "claude-glow-overlay-$PID\sessions"
New-Item -ItemType Directory -Path $sessions -Force | Out-Null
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

Write-Host ('two sessions waiting  warmth {0,7:N1}' -f $twoWaiting.Warmth)
Write-Host ('one clears, one waits warmth {0,7:N1}   <- used to go dark here' -f $oneWaiting.Warmth)
Write-Host ('both cleared          warmth {0,7:N1}' -f $noneWaiting.Warmth)
Write-Host ''

Assert 'glows while two sessions wait'            (($twoWaiting.Warmth - $before.Warmth) -gt 8)
Assert 'STAYS lit when only one of them clears'   (($oneWaiting.Warmth - $before.Warmth) -gt 8)
Assert 'goes dark once the last one clears'       ([Math]::Abs($noneWaiting.Warmth - $before.Warmth) -lt 6)

Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 300
Remove-Item -LiteralPath $overlay -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $testState -Recurse -Force -ErrorAction SilentlyContinue
$stderr = if (Test-Path $err) { (Get-Content $err -Raw) } else { '' }
Assert 'no stderr output' ([string]::IsNullOrWhiteSpace($stderr))
if (-not [string]::IsNullOrWhiteSpace($stderr)) { Write-Host $stderr }

Write-Host ''
if ($fails -eq 0) { Write-Host 'overlay checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red; exit 1
