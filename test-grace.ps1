<#
  When the glow is allowed to appear.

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
New-Item -ItemType Directory -Path $sess -Force | Out-Null
$fails = 0
function Assert { param([string] $N, [bool] $C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; $script:fails++ } }

function Get-Warmth {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $w = [Math]::Min(400, $b.Width); $h = 24
    $bm = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bm)
    $g.CopyFromScreen($b.X + [int](($b.Width - $w) / 2), $b.Y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $s = 0.0; $n = 0
    for ($y = 0; $y -lt $h; $y += 2) {
        for ($x = 0; $x -lt $w; $x += 4) { $c = $bm.GetPixel($x, $y); $s += ($c.R - $c.B); $n++ }
    }
    $bm.Dispose()
    return $s / $n
}

$exe = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'Glow.cs') `
                     -OutputPath (Join-Path $env:TEMP "claude-glow-grace-$PID.exe")
if (-not $exe) { Write-Host 'FAIL could not compile Glow.cs' -ForegroundColor Red; exit 1 }

# 2s grace, 3s ttl instead of 3s / 5s so the run stays short.
$p = Start-Process $exe -PassThru -WindowStyle Hidden `
     -ArgumentList '-GraceMs','2000','-DoneTtlMs','3000','-StateDir',$state
Start-Sleep -Seconds 3
$base = Get-Warmth

Write-Host ''
Write-Host '=== a finished turn: brief, then gone by itself ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-done.done') -Force | Out-Null
Start-Sleep -Milliseconds 1200
Assert 'silent inside the grace (1.2s < 2s)'  (((Get-Warmth) - $base) -lt 8)
Start-Sleep -Seconds 2
Assert 'lights up after the grace'            (((Get-Warmth) - $base) -gt 8)
Start-Sleep -Seconds 4
Assert 'expires on its own'                   (((Get-Warmth) - $base) -lt 8)
Assert 'and the spent marker is cleaned up'   (-not (Test-Path (Join-Path $sess 'sess-done.done')))

Write-Host ''
Write-Host '=== a block: stays until dealt with, whatever is focused ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-blocked') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'lights up'                            (((Get-Warmth) - $base) -gt 8)
Start-Sleep -Seconds 6
Assert 'does NOT expire'                      (((Get-Warmth) - $base) -gt 8)
Assert 'its marker survives'                  (Test-Path (Join-Path $sess 'sess-blocked'))

Write-Host ''
Write-Host '=== a session in another window still reaches you ==='
# This is the case focus used to swallow: a block raised by the extension while
# you sit in a terminal, which was also treated as a Claude window.
Assert 'still lit while this very terminal is frontmost' (((Get-Warmth) - $base) -gt 8)

Write-Host ''
Write-Host '=== several sessions are independent ==='
New-Item -ItemType File -Path (Join-Path $sess 'sess-other') -Force | Out-Null
Start-Sleep -Seconds 3
Remove-Item (Join-Path $sess 'sess-other') -Force          # you answered that one
Start-Sleep -Seconds 2
Assert 'answering one does not clear the other' (Test-Path (Join-Path $sess 'sess-blocked'))
Assert 'and it is still lit'                    (((Get-Warmth) - $base) -gt 8)

Remove-Item (Join-Path $sess 'sess-blocked') -Force
Start-Sleep -Seconds 2
Assert 'dark once the last one is dealt with'   ([Math]::Abs((Get-Warmth) - $base) -lt 6)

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
