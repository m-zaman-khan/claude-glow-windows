#Requires -Version 5.1
<#
  test-shared.ps1 - the contract in GlowShared.cs that the overlay, the settings
  window and the hooks all depend on. No windows and no overlay: just the rules
  for settings, paths, markers, pause, preview and instance identity.
#>
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$refs = if ($PSVersionTable.PSEdition -eq 'Core') {
    @('System.Drawing.Primitives', 'System.Drawing.Common', 'System.Collections', 'System.Threading',
      'System.Diagnostics.Process', 'System.Runtime.InteropServices', 'System.ComponentModel.Primitives',
      'System.Text.Encoding.CodePages', 'System.Console')
} else { @('System.Drawing') }
Add-Type -Path (Join-Path $here 'GlowShared.cs') -ReferencedAssemblies $refs

$script:fail = 0
function Check([string] $name, [bool] $ok) {
    if ($ok) { Write-Host "  ok    $name" } else { Write-Host "  FAIL  $name" -ForegroundColor Red; $script:fail++ }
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
    $r.Save($ini)
    $b = [GlowConfig]::Load($ini)
    Check 'save/load round-trips every field' (
        [GlowConfig]::Hex($b.BlockedColor) -eq '#010203' -and [GlowConfig]::Hex($b.DoneColor) -eq '#040506' -and
        $b.Intensity -eq 0.3 -and $b.Thickness -eq 77 -and -not $b.Pulse -and $b.SoundBlocked -and $b.SoundDone -and
        $b.GraceMs -eq 1111 -and $b.DoneTtlMs -eq 2222 -and $b.FadeMs -eq 333 -and $b.PollMs -eq 444 -and $b.PulseMs -eq 5555)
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
} finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

if ($script:fail) { Write-Host "FAIL: $($script:fail) check(s)" -ForegroundColor Red; exit 1 }
Write-Host 'PASS'
exit 0
