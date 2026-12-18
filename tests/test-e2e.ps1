# A real `claude -p` session firing its own hooks at the installed overlay, read
# back off the screen, and a self-healed overlay outliving that session. Needs the
# claude CLI signed in and spends a few tokens, so it is not run in CI.
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type -Namespace E -Name W -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(System.IntPtr v);'
[E.W]::SetProcessDpiAwarenessContext([IntPtr] -4) | Out-Null

$state  = Join-Path $env:LOCALAPPDATA 'claude-glow'
$testStart = Get-Date
$sess   = Join-Path $state 'sessions'
$fails  = 0
function Assert { param([string] $N, [bool] $C)
    if ($C) { Write-Host "  ok   $N" } else { Write-Host "  FAIL $N" -ForegroundColor Red; if ($env:GITHUB_ACTIONS) { Write-Host "::error title=test-e2e.ps1::$N" }; $script:fails++ } }

$claude = (Get-Command claude -ErrorAction SilentlyContinue).Source
if (-not $claude) { $claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe' }
if (-not (Test-Path -LiteralPath $claude)) {
    Write-Host 'skip claude CLI not found' -ForegroundColor Yellow; exit 0
}
$pidFile = Join-Path $state 'pid'
$running = $false
if (Test-Path -LiteralPath $pidFile) {
    $overlayPid = (Get-Content -LiteralPath $pidFile -Raw).Trim()
    if ($overlayPid) { $running = [bool] (Get-Process -Id $overlayPid -ErrorAction SilentlyContinue) }
}
if (-not $running) {
    Write-Host 'skip claude-glow is not running; install it first' -ForegroundColor Yellow; exit 0
}

# Average colour along the top edge. "Lit" is any clear shift from the baseline,
# whichever the colour.
function Get-EdgeColour {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $w = [Math]::Min(400, $b.Width); $h = 24
    $bm = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bm)
    $g.CopyFromScreen($b.X + [int](($b.Width - $w) / 2), $b.Y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose(); $r = 0.0; $gr = 0.0; $bl = 0.0; $n = 0
    for ($y = 0; $y -lt $h; $y += 2) {
        for ($x = 0; $x -lt $w; $x += 4) { $c = $bm.GetPixel($x, $y); $r += $c.R; $gr += $c.G; $bl += $c.B; $n++ }
    }
    $bm.Dispose(); return ,@(($r / $n), ($gr / $n), ($bl / $n))
}
function Get-Shift([double[]] $a, [double[]] $b) {
    [Math]::Sqrt([Math]::Pow($a[0] - $b[0], 2) + [Math]::Pow($a[1] - $b[1], 2) + [Math]::Pow($a[2] - $b[2], 2))
}

Get-ChildItem $sess -File -ErrorAction SilentlyContinue | Remove-Item -Force
Remove-Item (Join-Path $state 'glow') -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$base = Get-EdgeColour
Write-Host ("baseline edge colour {0:N0},{1:N0},{2:N0}" -f $base[0], $base[1], $base[2])
Write-Host 'running a real claude -p session...'

$job = Start-Job -ScriptBlock { param($exe) & $exe -p 'Reply with exactly: ok' 2>&1 | Out-String } -ArgumentList $claude

Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class E2EInput { [StructLayout(LayoutKind.Sequential)] struct L { public uint cbSize, dwTime; } [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref L p); [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra); public static double IdleSeconds() { L l = new L(); l.cbSize = 8; GetLastInputInfo(ref l); return unchecked((uint)Environment.TickCount - l.dwTime) / 1000.0; } }'
$t0 = Get-Date
$markerAt = $null; $litAt = $null
while (((Get-Date) - $t0).TotalSeconds -lt 90) {
    $el  = ((Get-Date) - $t0).TotalSeconds
    $any = @(Get-ChildItem $sess -File -ErrorAction SilentlyContinue)
    $lit = (Get-Shift (Get-EdgeColour) $base) -gt 12
    if (-not $markerAt -and $any.Count) { $markerAt = $el }
    if (-not $litAt    -and $lit)       { $litAt = $el }
    if ($litAt -and ($el - $litAt) -gt 8) { break }      # well past its 5 s, with nobody at the keys
    Start-Sleep -Milliseconds 300
}
Remove-Job $job -Force -ErrorAction SilentlyContinue
$heldLit = [bool]$litAt -and (Get-Shift (Get-EdgeColour) $base) -gt 12
$idle = [E2EInput]::IdleSeconds()

# Someone is back: a key press gives it one more TTL, then it goes.
[E2EInput]::keybd_event(0x10, 0, 0, [UIntPtr]::Zero); [E2EInput]::keybd_event(0x10, 0, 2, [UIntPtr]::Zero)
$back = Get-Date; $darkAfter = $null
while (((Get-Date) - $back).TotalSeconds -lt 15) {
    if ((Get-Shift (Get-EdgeColour) $base) -le 12) { $darkAfter = ((Get-Date) - $back).TotalSeconds; break }
    Start-Sleep -Milliseconds 300
}
Start-Sleep -Seconds 1.5
$markerGone = @(Get-ChildItem $sess -Filter *.done -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $testStart }).Count -eq 0

Write-Host ''
Write-Host ("  hook wrote a marker at  {0}" -f $(if ($markerAt)  { '{0:N1}s' -f $markerAt }  else { 'never' }))
Write-Host ("  screen lit at           {0}" -f $(if ($litAt)     { '{0:N1}s' -f $litAt }     else { 'never' }))
Write-Host ("  dark after a key press  {0}" -f $(if ($darkAfter) { '{0:N1}s' -f $darkAfter } else { 'never' }))
Write-Host ''

Assert 'a real session fires the Stop hook'   ($null -ne $markerAt)
Assert 'and the screen actually lights up'    ($null -ne $litAt)
if ($markerAt -and $litAt) {
    # 3s grace, plus slack for the 150ms poll and the fade.
    Assert 'after the grace, not instantly'   (($litAt - $markerAt) -gt 2.0)
    Assert 'and not much later than that'     (($litAt - $markerAt) -lt 7.0)
}
if ($idle -ge 8) {
    Assert 'with nobody at the keyboard, it stays lit past its 5 s' $heldLit
} else {
    Write-Host ("  skip the hold check: the keyboard or mouse was used {0:N0}s ago" -f $idle) -ForegroundColor Yellow
}
Assert 'a key press: it goes after one more 5 s'  ($null -ne $darkAfter -and $darkAfter -gt 2 -and $darkAfter -lt 10)
Assert 'and its marker is cleaned up'             $markerGone

# Kill the overlay as a crash would (no "stopped") and let a real session's hooks
# revive it. It must outlive the session, whose process tree may be cleaned up.
Write-Host ''
Write-Host 'self-heal: killing the overlay, then running a real session...'
$exe = Join-Path $state 'Glow.exe'
$old = [int] (Get-Content -LiteralPath $pidFile -Raw).Trim()
Stop-Process -Id $old -Force -ErrorAction SilentlyContinue
Wait-Process -Id $old -Timeout 5 -ErrorAction SilentlyContinue

$job = Start-Job -ScriptBlock { param($exe) & $exe -p 'Reply with exactly: ok' 2>&1 | Out-String } -ArgumentList $claude
# The job ends only at EOF on claude's output, so this also catches a revived
# overlay that inherited the hook's handles and holds the pipe open forever.
$ended = [bool] (Wait-Job $job -Timeout 120)
Remove-Job $job -Force -ErrorAction SilentlyContinue
# Give any clean-up of the session's process tree time to land.
Start-Sleep -Seconds 3
$newPid = 0
if (Test-Path -LiteralPath $pidFile) { $newPid = [int] (Get-Content -LiteralPath $pidFile -Raw).Trim() }
$revived = ($newPid -ne 0) -and ($newPid -ne $old) -and [bool] (Get-Process -Id $newPid -ErrorAction SilentlyContinue)
Assert 'the session ends: nothing it started holds its output open' $ended
Assert 'an overlay is running after the session has exited'          $revived
# Leave things as found.
if (-not $revived) { Start-Process -FilePath $exe }

# The revived session's finished turn is ours too; nobody needs to see it.
Get-ChildItem $sess -Filter *.done -File -ErrorAction SilentlyContinue |
    Where-Object { $_.LastWriteTime -ge $testStart } | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host ''
if ($fails -eq 0) { Write-Host 'end-to-end checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails failed" -ForegroundColor Red
exit 1
