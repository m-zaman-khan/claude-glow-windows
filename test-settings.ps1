#Requires -Version 5.1
<#
  test-settings.ps1 - the settings window (Glow.exe --settings): it opens, stays
  single-instance, never takes the overlay's mutex, idles at ~0% CPU, saves a
  change through settings.ini, and ends its process when closed. Saves a
  PrintWindow screenshot to $env:TEMP\glow-settings.png.

      powershell -ExecutionPolicy Bypass -File test-settings.ps1

  Uses a throwaway state dir. Never touches %LOCALAPPDATA%\claude-glow, the real
  Startup folder or StartupApproved, and starts no overlay (so nothing lights
  the screen edges).
#>
$ErrorActionPreference = 'Stop'

Add-Type -Namespace V -Name S -MemberDefinition @'
    [DllImport("user32.dll")] public static extern bool PrintWindow(System.IntPtr h, System.IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern System.IntPtr SetThreadDpiAwarenessContext(System.IntPtr v);
    [DllImport("oleacc.dll")] public static extern int AccessibleObjectFromWindow(System.IntPtr h, int id, ref System.Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object o);
    public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr h, EnumProc cb, System.IntPtr p);
    public struct RECT { public int L, T, R, B; }
'@
# Real pixels, not DPI-virtualised ones, for the screenshot.
[V.S]::SetThreadDpiAwarenessContext([IntPtr]-4) | Out-Null
Add-Type -AssemblyName System.Drawing

$fails = 0
function Assert([string] $name, [bool] $ok) {
    if ($ok) { Write-Host "  ok    $name" } else { Write-Host "  FAIL  $name" -ForegroundColor Red; $script:fails++ }
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ('glow-settings-' + [Guid]::NewGuid().ToString('N'))
$sd  = Join-Path $tmp 'state'
New-Item -ItemType Directory -Path (Join-Path $sd 'sessions') -Force | Out-Null
$started = New-Object System.Collections.ArrayList

try {
    # ---------------------------------------------------------------- build
    # Once Glow.cs routes --settings to GlowSettings.Run, test the exe that ships.
    # Until then, a throwaway Main that calls straight into the window.
    $glowCs = Join-Path $PSScriptRoot 'Glow.cs'
    if ((Get-Content -LiteralPath $glowCs -Raw) -match 'GlowSettings\.Run') {
        . (Join-Path $PSScriptRoot 'hooks-lib.ps1')
        $exe = Build-GlowExe -SourcePath $glowCs -OutputPath (Join-Path $tmp 'Glow.exe')
        $argLine = "--settings -StateDir `"$sd`""
    } else {
        $exe  = Join-Path $tmp 'Glow.exe'
        $main = Join-Path $tmp 'SettingsHarness.cs'
        Set-Content -LiteralPath $main -Encoding ASCII -Value @'
static class SettingsHarness {
    [System.STAThread]
    static int Main(string[] a) { return GlowSettings.Run(GlowPaths.Resolve(GlowArgs.Value(a, "StateDir"))); }
}
'@
        $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
        if (-not (Test-Path -LiteralPath $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
        $out = & $csc /nologo /target:winexe /optimize+ /out:"$exe" /r:System.dll /r:System.Drawing.dll `
                      /r:System.Windows.Forms.dll /r:System.Management.dll `
                      (Join-Path $PSScriptRoot 'GlowShared.cs') (Join-Path $PSScriptRoot 'GlowSettings.cs') $main 2>&1
        if (-not (Test-Path -LiteralPath $exe)) { $exe = $null; Write-Host ($out | Out-String) }
        $argLine = "-StateDir `"$sd`""
    }
    if (-not $exe) { Write-Host 'FAIL could not compile the settings window' -ForegroundColor Red; exit 1 }
    Write-Host "window under test: $exe $argLine"

    # The exe's own copy of the contract, so names match what it computes.
    $asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
    $GP  = $asm.GetType('GlowPaths')
    $GS  = $asm.GetType('GlowSettings')
    $np  = [Reflection.BindingFlags]'NonPublic, Static'

    # Nothing animates while the overlay is stopped and the preview isn't
    # breathing, so the window should be fully idle for the CPU check.
    Set-Content -LiteralPath (Join-Path $sd 'settings.ini') -Value 'pulse=false' -Encoding ASCII

    # A throwaway user profile for the health line: GlowHealth finds config dirs
    # through USERPROFILE and CLAUDE_CONFIG_DIR, so the window is launched with
    # those pointing here. The real .claude folders are never read or touched.
    # .claude is wired; .claude-work is not (yet).
    $prof = Join-Path $tmp 'profile'
    foreach ($d in '.claude', '.claude-work') { New-Item -ItemType Directory -Path (Join-Path $prof $d) -Force | Out-Null }
    Set-Content -LiteralPath (Join-Path $prof '.claude\settings.json') -Value '{"hooks":{"Notification":[{"command":"claude-glow\\glow.cmd on"}]}}' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $prof '.claude-work\settings.json') -Value '{}' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $sd 'heartbeat') -Value '' -Encoding ASCII     # a hook just fired

    function Start-Window {
        $keep = $env:USERPROFILE, $env:CLAUDE_CONFIG_DIR
        try {
            $env:USERPROFILE = $prof
            Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue
            $proc = Start-Process -FilePath $exe -ArgumentList $argLine -PassThru
        } finally { $env:USERPROFILE = $keep[0]; $env:CLAUDE_CONFIG_DIR = $keep[1] }
        [void]$started.Add($proc)
        return $proc
    }

    function Find-Window($proc, [int] $ms) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.ElapsedMilliseconds -lt $ms) {
            $proc.Refresh()
            if ($proc.HasExited) { return [IntPtr]::Zero }
            if ($proc.MainWindowHandle -ne [IntPtr]::Zero -and $proc.MainWindowTitle -eq 'Claude Code Glow') { return $proc.MainWindowHandle }
            Start-Sleep -Milliseconds 50
        }
        return [IntPtr]::Zero
    }

    # ---------------------------------------------------------------- opens
    Write-Host 'window'
    $p = Start-Window
    $hwnd = Find-Window $p 3000
    Assert 'a window titled "Claude Code Glow" appears within 3 s' ($hwnd -ne [IntPtr]::Zero)
    if ($hwnd -eq [IntPtr]::Zero) { throw 'no window; nothing else can be checked' }

    # ------------------------------------------------------- single instance
    $p2 = Start-Window
    Assert 'a second launch exits within 3 s'  ($p2.WaitForExit(3000))
    $windows = @(Get-Process | Where-Object { $_.Path -eq $exe -and $_.MainWindowTitle -eq 'Claude Code Glow' })
    Assert 'leaving exactly one window'        ($windows.Count -eq 1 -and $windows[0].Id -eq $p.Id)

    # --------------------------------------------------- overlay mutex is free
    $name = $GP::OverlayMutexName($sd)
    $m = $null
    Assert 'the window does not hold the overlay mutex' (-not [Threading.Mutex]::TryOpenExisting($name, [ref]$m))
    $created = $false
    $held = New-Object Threading.Mutex($true, $name, [ref]$created)
    Assert 'an overlay starting now would acquire it'  $created
    $held.ReleaseMutex(); $held.Dispose()

    # ------------------------------------------------------------------- idle
    Start-Sleep -Milliseconds 1000      # let the first paint and status read settle
    $p.Refresh(); $cpu0 = $p.TotalProcessorTime
    Start-Sleep -Seconds 5
    $p.Refresh(); $cpu = ($p.TotalProcessorTime - $cpu0).TotalMilliseconds
    Assert ("CPU over 5 s idle is under 100 ms ({0:N0} ms)" -f $cpu) ($cpu -lt 100)

    # ------------------------------------------- a change goes to settings.ini
    # Through the toggle's MSAA default action - what a screen reader does - which
    # also proves each control is exposed by name, role and value. (PowerShell's
    # managed UIA client doesn't bridge MSAA; Narrator's native UIA does.)
    function Get-Accessible([IntPtr] $parent, [string] $name) {
        $kids = New-Object System.Collections.ArrayList
        [V.S]::EnumChildWindows($parent, { param($h, $l) [void]$kids.Add($h); $true }, [IntPtr]::Zero) | Out-Null
        $iid = [Guid]'618736e0-3c3d-11cf-810c-00aa00389b71'      # IAccessible
        foreach ($h in $kids) {
            $o = $null
            if ([V.S]::AccessibleObjectFromWindow($h, -4, [ref]$iid, [ref]$o) -ne 0) { continue }   # OBJID_CLIENT
            # The comma: IAccessible is also enumerable, and PowerShell would unroll it.
            if ((Acc $o 'accName') -like $name) { return ,$o }
        }
        return $null
    }
    function Acc($o, [string] $member, [string] $how = 'GetProperty') { [__ComObject].InvokeMember($member, $how, $null, $o, @(0)) }

    $pulse = Get-Accessible $hwnd 'Slow pulse while blocked'
    Assert 'the pulse toggle is exposed by name, as a check button' ($null -ne $pulse -and (Acc $pulse 'accRole') -eq 44)
    if ($pulse) {
        Remove-Item -LiteralPath (Join-Path $sd 'preview') -ErrorAction SilentlyContinue
        Acc $pulse 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 300
        $ini = Get-Content -LiteralPath (Join-Path $sd 'settings.ini') -Raw
        Assert 'toggling it writes pulse=true to settings.ini' ($ini -match '(?m)^pulse=true\s*$')
        Assert 'and touches the preview marker'                (Test-Path -LiteralPath (Join-Path $sd 'preview'))
        Assert 'its state reads as checked'                    (((Acc $pulse 'accState') -band 0x10) -ne 0)
        Acc $pulse 'accDoDefaultAction' 'InvokeMethod' | Out-Null      # back off, so the screenshot is still
        Start-Sleep -Milliseconds 300
        Remove-Item -LiteralPath (Join-Path $sd 'preview') -ErrorAction SilentlyContinue
    }
    $slider = Get-Accessible $hwnd 'Intensity'
    Assert 'the intensity slider reports its value (55%)' ($null -ne $slider -and (Acc $slider 'accValue') -eq '55%')

    # ----------------------------------------------------------- health line
    Write-Host 'health line'
    $health = Get-Accessible $hwnd 'Not wired:*'
    Assert 'an unwired folder is named, as static text' ($null -ne $health -and (Acc $health 'accRole') -eq 41)
    if ($health) {
        Assert 'by its leaf name, with what to do'  ((Acc $health 'accName') -like 'Not wired: .claude-work * run install.ps1 again')
        $why = Acc $health 'accDescription'
        Assert 'the description lists each full path, wired or not' (
            $why -like ('*' + (Join-Path $prof '.claude') + ' * wired*') -and
            $why -like ('*' + (Join-Path $prof '.claude-work') + ' * not wired*'))
    }

    # -------------------------------------------------------------- screenshot
    $r = New-Object V.S+RECT
    [V.S]::GetWindowRect($hwnd, [ref]$r) | Out-Null
    $bmp = New-Object Drawing.Bitmap ([Math]::Max(1, $r.R - $r.L)), ([Math]::Max(1, $r.B - $r.T))
    $g = [Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $printed = [V.S]::PrintWindow($hwnd, $hdc, 2)      # PW_RENDERFULLCONTENT
    $g.ReleaseHdc($hdc); $g.Dispose()
    $png = Join-Path $env:TEMP 'glow-settings.png'
    $bmp.Save($png, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    Assert "PrintWindow screenshot saved to $png" ($printed -and (Test-Path -LiteralPath $png))

    # ------------------------------------------------------------------ close
    [void]$p.CloseMainWindow()
    Assert 'closing the window ends its process' ($p.WaitForExit(3000))

    # Wire the second folder and look again: the count, then the heartbeat's age.
    Set-Content -LiteralPath (Join-Path $prof '.claude-work\settings.json') -Value '{"hooks":{"Stop":[{"command":"claude-glow\\glow.cmd done"}]}}' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $sd 'heartbeat') -Value '' -Encoding ASCII
    $p = Start-Window
    $hwnd = Find-Window $p 3000
    Start-Sleep -Milliseconds 300
    $health = Get-Accessible $hwnd 'Hooks wired*'
    Assert 'all wired: "Hooks wired in 2 folders"'       ($null -ne $health -and (Acc $health 'accName') -like 'Hooks wired in 2 folders * last signal *')
    Assert 'a fresh heartbeat reads "last signal just now"' ($null -ne $health -and (Acc $health 'accName') -like '*last signal just now')
    [IO.File]::SetLastWriteTimeUtc((Join-Path $sd 'heartbeat'), [DateTime]::UtcNow.AddMinutes(-3).AddSeconds(-5))
    Start-Sleep -Milliseconds 1500      # the ~1 s status refresh re-reads the heartbeat
    Assert 'one 3 minutes old reads "last signal 3 min ago"' ($null -ne $health -and (Acc $health 'accName') -like '*last signal 3 min ago')
    [void]$p.CloseMainWindow()
    [void]$p.WaitForExit(3000)

    # ----------------------------------------------------- Start with Windows
    # The real helpers, pointed at a scratch folder and a scratch registry key.
    Write-Host 'start with windows'
    $dir = Join-Path $tmp 'Startup'
    $key = 'Software\claude-glow-test-' + [Guid]::NewGuid().ToString('N')
    $isOn  = $GS.GetMethod('StartWithWindows', $np)
    $setOn = $GS.GetMethod('SetStartWithWindows', $np)
    try {
        Assert 'off with no shortcut' (-not $isOn.Invoke($null, [object[]]@([string]$exe, [string]$dir, $key)))
        $setOn.Invoke($null, [object[]]@($true, [string]$exe, [string]$sd, [string]$dir, $key))
        $lnk = Join-Path $dir 'Claude Code Glow.lnk'
        $val = (Get-ItemProperty -LiteralPath "HKCU:\$key").'Claude Code Glow.lnk'
        Assert 'turning on creates the shortcut'          (Test-Path -LiteralPath $lnk)
        Assert 'and marks it enabled (02, 12 bytes)'      ($val.Length -eq 12 -and $val[0] -eq 2)
        Assert 'and reads back as on'                     ($isOn.Invoke($null, [object[]]@([string]$exe, [string]$dir, $key)))
        Assert 'a shortcut to another exe reads as off'   (-not $isOn.Invoke($null, [object[]]@("$exe.other", [string]$dir, $key)))
        Set-ItemProperty -LiteralPath "HKCU:\$key" -Name 'Claude Code Glow.lnk' -Value ([byte[]](3,0,0,0,0,0,0,0,0,0,0,0))
        Assert 'switched off in Task Manager (03) reads as off' (-not $isOn.Invoke($null, [object[]]@([string]$exe, [string]$dir, $key)))
        $setOn.Invoke($null, [object[]]@($false, [string]$exe, [string]$sd, [string]$dir, $key))
        Assert 'turning off deletes the shortcut'         (-not (Test-Path -LiteralPath $lnk))
    } finally {
        Remove-Item -LiteralPath "HKCU:\$key" -Recurse -Force -ErrorAction SilentlyContinue
    }
} finally {
    foreach ($proc in $started) { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } }
    Start-Sleep -Milliseconds 200
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

if ($fails) { Write-Host "FAIL ($fails)" -ForegroundColor Red; exit 1 }
Write-Host 'PASS' -ForegroundColor Green
exit 0
