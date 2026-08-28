<#
  When the glow is allowed to appear.

  Focus is used only to DELAY the glow, never to clear it: four Claude tabs are
  one editor process, so "the editor is focused" is no evidence you have seen any
  particular session. A wrong guess here makes the glow late, never lost.

      powershell -ExecutionPolicy Bypass -File test-grace.ps1

  Windows refuses SetForegroundWindow from a background process, so this does not
  try to move focus around - it would skip or, worse, silently assert against a
  state it never reached. Instead focus is left alone and -Hosts is pointed at,
  or away from, whatever happens to be frontmost. That drives the same
  IsHostFocused branch deterministically, and works on a CI runner with no
  editor installed.
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'hooks-lib.ps1')

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace G -Name W -MemberDefinition @'
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);
  [DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint pid);
'@
[G.W]::SetProcessDpiAwarenessContext([IntPtr] -4) | Out-Null

$state = Join-Path $env:LOCALAPPDATA 'claude-glow'
$sess  = Join-Path $state 'sessions'
$fails = 0
function Assert { param([string] $N, [bool] $C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; $script:fails++ } }

function Get-ForegroundName {
    $h = [G.W]::GetForegroundWindow()
    if ($h -eq [IntPtr]::Zero) { return '' }
    $fpid = 0
    [G.W]::GetWindowThreadProcessId($h, [ref] $fpid) | Out-Null
    $p = Get-Process -Id $fpid -ErrorAction SilentlyContinue
    if ($p) { return $p.ProcessName }
    return ''
}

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

$fg = Get-ForegroundName
if (-not $fg) { Write-Host 'FAIL no foreground window to test against' -ForegroundColor Red; exit 1 }
Write-Host "foreground during this run: $fg"

function Start-Overlay {
    # 2s / 8s / 3s instead of 3s / 90s / 5s so the test finishes quickly.
    param([string] $Hosts)
    Get-Content (Join-Path $state 'pid') -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 600
    Get-ChildItem $sess -File -ErrorAction SilentlyContinue | Remove-Item -Force
    Remove-Item (Join-Path $state 'glow') -Force -ErrorAction SilentlyContinue
    $p = Start-Process $exe -PassThru -WindowStyle Hidden `
         -ArgumentList '-GraceMs', '2000', '-GraceFocusedMs', '8000', '-DoneTtlMs', '3000', '-Hosts', $Hosts
    Start-Sleep -Seconds 3
    return $p
}

Write-Host ''
Write-Host '=== A. a Claude window is frontmost: you are reading, so stay quiet ==='
$p = Start-Overlay -Hosts $fg          # frontmost counts as a Claude host
$base = Get-Warmth
New-Item -ItemType File -Path (Join-Path $sess 'sess-reading') -Force | Out-Null   # blocked marker
Start-Sleep -Seconds 4
Assert 'quiet while you read (4s < 8s focused grace)' (((Get-Warmth) - $base) -lt 8)
Start-Sleep -Seconds 7
Assert 'but it arrives if you keep ignoring it (11s > 8s)' (((Get-Warmth) - $base) -gt 8)
Stop-Process -Id $p.Id -Force

Write-Host ''
Write-Host '=== B. some other app is frontmost: light up quickly ==='
$p = Start-Overlay -Hosts 'no-such-process-exists'   # frontmost is NOT a host
$base = Get-Warmth
New-Item -ItemType File -Path (Join-Path $sess 'sess-away') -Force | Out-Null
Start-Sleep -Seconds 4
Assert 'lights up quickly (4s > 2s unfocused grace)' (((Get-Warmth) - $base) -gt 8)
Get-ChildItem $sess -File | Remove-Item -Force
Start-Sleep -Seconds 2
Assert 'and clears once that session is answered' ([Math]::Abs((Get-Warmth) - $base) -lt 6)
Stop-Process -Id $p.Id -Force

Write-Host ''
Write-Host '=== D. finished turn expires; a block does not ==='
$p = Start-Overlay -Hosts 'no-such-process-exists'   # 2s grace, 3s done ttl
$base = Get-Warmth
New-Item -ItemType File -Path (Join-Path $sess 'sess-x.done') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'answer-ready glows'                 (((Get-Warmth) - $base) -gt 8)
Start-Sleep -Seconds 5
Assert 'and expires on its own'             (((Get-Warmth) - $base) -lt 8)
Assert 'the spent marker is cleaned up'     (-not (Test-Path (Join-Path $sess 'sess-x.done')))

New-Item -ItemType File -Path (Join-Path $sess 'sess-y') -Force | Out-Null
Start-Sleep -Seconds 3
Assert 'a block glows'                      (((Get-Warmth) - $base) -gt 8)
Start-Sleep -Seconds 6
Assert 'and does NOT expire'                (((Get-Warmth) - $base) -gt 8)
Assert 'its marker survives'                (Test-Path (Join-Path $sess 'sess-y'))
Get-ChildItem $sess -File | Remove-Item -Force
Start-Sleep -Seconds 2
Assert 'clears once dealt with'             ([Math]::Abs((Get-Warmth) - $base) -lt 6)
Stop-Process -Id $p.Id -Force

Write-Host ''
Write-Host '=== E. a finished turn stays silent while you are looking at Claude ==='
$p = Start-Overlay -Hosts $fg          # frontmost counts as a Claude host
$base = Get-Warmth
New-Item -ItemType File -Path (Join-Path $sess 'sess-read.done') -Force | Out-Null
Start-Sleep -Seconds 4
Assert 'no glow at all while focused'   (((Get-Warmth) - $base) -lt 8)
Start-Sleep -Seconds 7
Assert 'still none once it is spent'    (((Get-Warmth) - $base) -lt 8)
Assert 'and it does not linger'         (-not (Test-Path (Join-Path $sess 'sess-read.done')))
Stop-Process -Id $p.Id -Force

Write-Host ''
Write-Host '=== C. four tabs: #1 waits while you work in the same editor ==='
$p = Start-Overlay -Hosts $fg
$base = Get-Warmth
New-Item -ItemType File -Path (Join-Path $sess 'chat-one') -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $sess 'chat-four') -Force | Out-Null
Start-Sleep -Seconds 3
Remove-Item (Join-Path $sess 'chat-four') -Force       # you answered #4
Start-Sleep -Seconds 8
Assert 'answering #4 does not clear #1'      (Test-Path (Join-Path $sess 'chat-one'))
Assert '#1 still reaches you, editor focused' (((Get-Warmth) - $base) -gt 8)
Get-ChildItem $sess -File | Remove-Item -Force
Start-Sleep -Seconds 2
Assert 'dark once #1 is answered too' ([Math]::Abs((Get-Warmth) - $base) -lt 6)
Stop-Process -Id $p.Id -Force

Start-Sleep -Milliseconds 400
Remove-Item $exe -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fails -eq 0) { Write-Host 'all grace-rule checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red
exit 1
