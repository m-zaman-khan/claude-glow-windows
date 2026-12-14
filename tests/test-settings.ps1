#Requires -Version 5.1
# The settings window (Glow.exe --settings) on a throwaway state dir and profile:
# single instance, idle CPU, settings.ini, type scale, alert chips, colour picker,
# health line, Start with Windows. No overlay, no sound, no toast, no real install.
$ErrorActionPreference = 'Stop'

Add-Type -Namespace V -Name S -MemberDefinition @'
    [DllImport("user32.dll")] public static extern bool PrintWindow(System.IntPtr h, System.IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern System.IntPtr SetThreadDpiAwarenessContext(System.IntPtr v);
    [DllImport("oleacc.dll")] public static extern int AccessibleObjectFromWindow(System.IntPtr h, int id, ref System.Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object o);
    public delegate bool EnumProc(System.IntPtr h, System.IntPtr p);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr h, EnumProc cb, System.IntPtr p);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(System.IntPtr h);
    [DllImport("user32.dll")] public static extern bool PostMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
    public struct RECT { public int L, T, R, B; }
'@
# Real pixels, not DPI-virtualised ones, for the screenshot.
[V.S]::SetThreadDpiAwarenessContext([IntPtr]-4) | Out-Null
Add-Type -AssemblyName System.Drawing

$fails = 0
function Assert([string] $name, [bool] $ok) {
    if ($ok) { Write-Host "  ok    $name" } else { Write-Host "  FAIL  $name" -ForegroundColor Red; if ($env:GITHUB_ACTIONS) { Write-Host "::error title=test-settings.ps1::$name" }; $script:fails++ }
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) ('glow-settings-' + [Guid]::NewGuid().ToString('N'))
$sd  = Join-Path $tmp 'state'
New-Item -ItemType Directory -Path (Join-Path $sd 'sessions') -Force | Out-Null
$started = New-Object System.Collections.ArrayList

try {
    . (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\hooks-lib.ps1')
    $exe = Build-GlowExe -SourcePath (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Glow.cs') -OutputPath (Join-Path $tmp 'Glow.exe')
    $argLine = "--settings -StateDir `"$sd`""
    if (-not $exe) { Write-Host 'FAIL could not compile the settings window' -ForegroundColor Red; exit 1 }
    Write-Host "window under test: $exe $argLine"

    # The exe's own copy of the contract, so names match what it computes.
    $asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
    $GP  = $asm.GetType('GlowPaths')
    $GS  = $asm.GetType('GlowSettings')
    $np  = [Reflection.BindingFlags]'NonPublic, Static'

    Write-Host 'type scale'
    $ni = [Reflection.BindingFlags]'NonPublic, Instance'
    $FontsT = $GS.GetNestedType('Fonts', [Reflection.BindingFlags]'NonPublic')
    $fonts = [Activator]::CreateInstance($FontsT, $ni, $null, [object[]]@([single]1), $null)
    function Font-Of([string] $n) { $FontsT.GetField($n, $ni).GetValue($fonts) }
    $title = Font-Of 'Title'; $group = Font-Of 'Group'; $label = Font-Of 'Label'; $hint = Font-Of 'Hint'; $cap = Font-Of 'Caption'; $mono = Font-Of 'Mono'
    Assert ("the status: 20 px semibold display ({0} {1})" -f $title.Name, $title.Size)    ($title.Size -eq 20 -and $title.Name -match 'Display Semib|Semibold')
    Assert ("group titles: 16 px semibold display ({0} {1})" -f $group.Name, $group.Size)  ($group.Size -eq 16 -and $group.Name -match 'Display Semib|Semibold')
    Assert ("labels: 14 px semibold ({0} {1})" -f $label.Name, $label.Size)                ($label.Size -eq 14 -and $label.Name -match 'Semibold')
    Assert ("text: 14 px regular ({0} {1})" -f $hint.Name, $hint.Size)                     ($hint.Size -eq 14 -and $hint.Name -notmatch 'Semib')
    Assert ("captions: 12 px, the Small optical size ({0} {1})" -f $cap.Name, $cap.Size)   ($cap.Size -eq 12 -and $cap.Name -match 'Variable Small|^Segoe UI$')
    Assert ("numbers: Cascadia Mono 12.5 px ({0} {1})" -f $mono.Name, $mono.Size)          ($mono.Size -eq 12.5 -and $mono.Name -match 'Cascadia Mono|Consolas')
    $sizes = @($FontsT.GetFields($ni) | Where-Object { $_.FieldType -eq [Drawing.Font] -and $_.Name -notlike 'Ic*' } |
               ForEach-Object { $_.GetValue($fonts).Size } | Sort-Object -Unique)
    Assert ("no text outside the Windows 11 ramp (sizes: {0})" -f ($sizes -join ', ')) (@($sizes | Where-Object { $_ -notin 12, 12.5, 14, 16, 20 }).Count -eq 0)
    $fonts.Dispose()
    $PalT = $GS.GetNestedType('Palette', [Reflection.BindingFlags]'NonPublic')
    function Hex($pal, [string] $n) { $c = $PalT.GetField($n, $ni).GetValue($pal); '{0:X2}{1:X2}{2:X2}' -f $c.R, $c.G, $c.B }
    $dark  = $PalT.GetMethod('Make', $np).Invoke($null, [object[]]@($true, $true, $false))
    $light = $PalT.GetMethod('Make', $np).Invoke($null, [object[]]@($false, $true, $false))
    Assert 'dark: labels FAFAFA, hints D4D4D8'  ((Hex $dark 'Text') -eq 'FAFAFA' -and (Hex $dark 'Muted') -eq 'D4D4D8')
    Assert 'light: labels 18181B, hints 3F3F46' ((Hex $light 'Text') -eq '18181B' -and (Hex $light 'Muted') -eq '3F3F46')

    Write-Host 'text rendering'
    $TextT = $GS.GetNestedType('DWrite', [Reflection.BindingFlags]'NonPublic')
    Assert 'a DirectWrite text engine exists' ($null -ne $TextT)
    if ($TextT) {
        Assert 'and starts on this machine' ([bool]$TextT.GetProperty('Available', $np).GetValue($null))
        $SurfT  = $GS.GetNestedType('Surface', [Reflection.BindingFlags]'NonPublic')
        $fonts  = [Activator]::CreateInstance($FontsT, $ni, $null, [object[]]@([single]1), $null)
        $hint   = Font-Of 'Hint'
        $phrase = 'A permission or a question'
        # Summed brightness the text adds over the glass backdrop, and how many pixels it lights.
        function Render([bool] $direct) {
            $s = [Activator]::CreateInstance($SurfT, $ni, $null, [object[]]@(300, 30), $null)
            $view = $SurfT.GetField('View', $ni).GetValue($s)
            $g = [Drawing.Graphics]::FromImage($view)
            $g.Clear([Drawing.Color]::FromArgb(204, 0x18, 0x18, 0x1C))
            $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
            $bind = if ($direct) { $TextT.GetMethod('Bind', $np).Invoke($null, [object[]]@($s, $g, $false)) } else { $null }
            $GS.GetMethod('DrawText', $np).Invoke($null, [object[]]@($g, $phrase, $hint, [Drawing.Color]::FromArgb(0xD4, 0xD4, 0xD8),
                [Drawing.RectangleF]::new(4, 0, 290, 30), [Drawing.StringAlignment]::Near, [Drawing.StringAlignment]::Center))
            if ($bind) { $bind.Dispose() }
            $g.Dispose()
            $sum = 0.0; $lit = 0; $base = 0x18 * 0.8
            for ($y = 0; $y -lt 30; $y++) { for ($x = 0; $x -lt 300; $x++) {
                $p = $view.GetPixel($x, $y); $d = ($p.R + $p.G + $p.B) / 3.0 * $p.A / 255 - $base
                if ($d -gt 0) { $sum += $d; if ($d -gt 20) { $lit++ } }
            } }
            $s.Dispose()
            New-Object psobject -Property @{ Sum = $sum; Lit = $lit }
        }
        $gdi = Render $false; $dw = Render $true
        Assert ("GDI+ and DirectWrite both draw it ({0} / {1} px lit)" -f $gdi.Lit, $dw.Lit) ($gdi.Lit -gt 50 -and $dw.Lit -gt 50)
        Assert ("DirectWrite strokes are fuller: {0:N0} vs {1:N0} (want 1.1x)" -f $dw.Sum, $gdi.Sum) ($dw.Sum -ge 1.1 * $gdi.Sum)
        $margs = [object[]]@($phrase, $hint, [single]0)
        $measured = [bool]$TextT.GetMethod('TryMeasure', $np).Invoke($null, $margs)
        $mg = [Drawing.Graphics]::FromImage((New-Object Drawing.Bitmap(1, 1)))
        $sf = [Drawing.StringFormat]::GenericTypographic.Clone(); $sf.FormatFlags = $sf.FormatFlags -bor [Drawing.StringFormatFlags]::MeasureTrailingSpaces
        $gw = $mg.MeasureString($phrase, $hint, [Drawing.PointF]::Empty, $sf).Width
        Assert ("measured by DirectWrite within 2 px of GDI+ ({0:N1} vs {1:N1})" -f $margs[2], $gw) ($measured -and [Math]::Abs($margs[2] - $gw) -le 2)
        $fonts.Dispose()
    }

    # No pulse, so the window is fully idle for the CPU check. Toast starts on for
    # answers so the test can switch it off, never on.
    Set-Content -LiteralPath (Join-Path $sd 'settings.ini') -Value 'pulse=false', 'toastDone=true' -Encoding ASCII

    # A throwaway profile for the health line, through USERPROFILE and
    # CLAUDE_CONFIG_DIR; the real .claude folders are never read. .claude is wired,
    # .claude-work not yet.
    $prof = Join-Path $tmp 'profile'
    foreach ($d in '.claude', '.claude-work') { New-Item -ItemType Directory -Path (Join-Path $prof $d) -Force | Out-Null }
    Set-Content -LiteralPath (Join-Path $prof '.claude\settings.json') -Value '{"hooks":{"Notification":[{"command":"C:\\Users\\test\\AppData\\Local\\claude-glow\\glow.cmd on"}]}}' -Encoding ASCII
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

    Write-Host 'window'
    $p = Start-Window
    $hwnd = Find-Window $p 3000
    Assert 'a window titled "Claude Code Glow" appears within 3 s' ($hwnd -ne [IntPtr]::Zero)
    if ($hwnd -eq [IntPtr]::Zero) { throw 'no window; nothing else can be checked' }

    $p2 = Start-Window
    Assert 'a second launch exits within 3 s'  ($p2.WaitForExit(3000))
    $windows = @(Get-Process | Where-Object { $_.Path -eq $exe -and $_.MainWindowTitle -eq 'Claude Code Glow' })
    Assert 'leaving exactly one window'        ($windows.Count -eq 1 -and $windows[0].Id -eq $p.Id)

    $name = $GP::OverlayMutexName($sd)
    $m = $null
    Assert 'the window does not hold the overlay mutex' (-not [Threading.Mutex]::TryOpenExisting($name, [ref]$m))
    $created = $false
    $held = New-Object Threading.Mutex($true, $name, [ref]$created)
    Assert 'an overlay starting now would acquire it'  $created
    $held.ReleaseMutex(); $held.Dispose()

    Start-Sleep -Milliseconds 1000      # let the first paint and status read settle
    $p.Refresh(); $cpu0 = $p.TotalProcessorTime
    Start-Sleep -Seconds 5
    $p.Refresh(); $cpu = ($p.TotalProcessorTime - $cpu0).TotalMilliseconds
    Assert ("CPU over 5 s idle is under 100 ms ({0:N0} ms)" -f $cpu) ($cpu -lt 100)

    # Through the toggle's MSAA default action - what a screen reader does - which
    # also proves each control is exposed by name, role and value. (PowerShell's
    # managed UIA client doesn't bridge MSAA; Narrator's native UIA does.)
    # The child window whose accessible name matches: @{ H = hwnd; O = IAccessible }.
    function Find-Child([IntPtr] $parent, [string] $name) {
        $kids = New-Object System.Collections.ArrayList
        [V.S]::EnumChildWindows($parent, { param($h, $l) [void]$kids.Add($h); $true }, [IntPtr]::Zero) | Out-Null
        $iid = [Guid]'618736e0-3c3d-11cf-810c-00aa00389b71'      # IAccessible
        foreach ($h in $kids) {
            $o = $null
            if ([V.S]::AccessibleObjectFromWindow($h, -4, [ref]$iid, [ref]$o) -ne 0) { continue }   # OBJID_CLIENT
            if ((Acc $o 'accName') -like $name) { return @{ H = $h; O = $o } }
        }
        return $null
    }
    function Get-Accessible([IntPtr] $parent, [string] $name) {
        $c = Find-Child $parent $name
        # The comma: IAccessible is also enumerable, and PowerShell would unroll it.
        if ($c) { return ,$c.O } else { return $null }
    }
    function Acc($o, [string] $member, [string] $how = 'GetProperty') { [__ComObject].InvokeMember($member, $how, $null, $o, @(0)) }
    # A hidden control may have no window yet; either way it isn't shown.
    function Test-Shown([IntPtr] $parent, [string] $name) {
        $c = Find-Child $parent $name
        return [bool]($c -and [V.S]::IsWindowVisible($c.H))
    }
    # Logical (96 dpi) height of a control's window.
    function Get-LogicalHeight([IntPtr] $parent, [string] $name) {
        $c = Find-Child $parent $name
        if (-not $c) { return 0 }
        $rc = New-Object V.S+RECT
        [V.S]::GetWindowRect($c.H, [ref]$rc) | Out-Null
        return ($rc.B - $rc.T) * 96.0 / [V.S]::GetDpiForWindow($c.H)
    }
    function Get-Ini { Get-Content -LiteralPath (Join-Path $sd 'settings.ini') -Raw }
    # Every shown child whose accessible name matches.
    function Find-Shown([IntPtr] $parent, [string] $name) {
        $kids = New-Object System.Collections.ArrayList
        [V.S]::EnumChildWindows($parent, { param($h, $l) [void]$kids.Add($h); $true }, [IntPtr]::Zero) | Out-Null
        $iid = [Guid]'618736e0-3c3d-11cf-810c-00aa00389b71'
        foreach ($h in $kids) {
            $o = $null
            if (-not [V.S]::IsWindowVisible($h) -or [V.S]::AccessibleObjectFromWindow($h, -4, [ref]$iid, [ref]$o) -ne 0) { continue }
            if ((Acc $o 'accName') -like $name) { @{ H = $h; O = $o } }
        }
    }

    Write-Host 'status'
    # No overlay runs on the test's state dir, so it reads as off.
    Assert 'the status says Off, with Turn on'          ((Test-Shown $hwnd 'Off') -and (Test-Shown $hwnd 'Turn on'))
    Assert 'and nothing to pause'                       (-not (Test-Shown $hwnd 'Pause for 1 hour'))
    Assert 'and no separate preview colour switch'      ($null -eq (Find-Child $hwnd 'Preview colour'))
    Assert 'More holds the log and reset'               (Test-Shown $hwnd 'More')

    $pulse = Get-Accessible $hwnd 'Pulse slowly'
    Assert 'the pulse switch is exposed by name, as a check button' ($null -ne $pulse -and (Acc $pulse 'accRole') -eq 44)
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
    Write-Host 'glow appearance'
    $fold = Get-Accessible $hwnd 'Glow appearance'
    Assert 'Glow appearance starts collapsed'           ($null -ne $fold -and ((Acc $fold 'accState') -band 0x400) -ne 0)
    Assert 'with its sliders out of sight'              (-not (Test-Shown $hwnd 'Brightness'))
    if ($fold) {
        Acc $fold 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 300
        $slider = Get-Accessible $hwnd 'Brightness'
        Assert 'opening it shows Brightness at 55%'     ((Test-Shown $hwnd 'Brightness') -and (Acc $slider 'accValue') -eq '55%')
        $wid = Get-Accessible $hwnd 'Width'
        Assert 'and Width in words (Medium)'            ($null -ne $wid -and (Acc $wid 'accValue') -eq 'Medium')
        Acc $fold 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 300
        Assert 'and closing it hides them again'        (-not (Test-Shown $hwnd 'Brightness'))
    }

    $ph = Get-LogicalHeight $hwnd 'Pulse slowly'
    $sh = Get-LogicalHeight $hwnd 'Start with Windows'
    Assert ("switch rows are at least 36 px tall (pulse {0:N0}, start with Windows {1:N0})" -f $ph, $sh) ($ph -ge 36 -and $sh -ge 36)

    # The ini starts with the defaults plus toastDone=true.
    Write-Host 'alerts'
    $expect = [ordered]@{
        'Light up screen edges when Claude needs you' = $true;      'Play a sound when Claude needs you' = $false;      'Show a notification when Claude needs you' = $false
        'Light up screen edges when Claude has finished' = $true;   'Play a sound when Claude has finished' = $false;   'Show a notification when Claude has finished' = $true
    }
    $chip = @{}
    foreach ($n in $expect.Keys) { $chip[$n] = Get-Accessible $hwnd $n }
    Assert 'all six switches are exposed by name, as check buttons' (
        @($expect.Keys | Where-Object { $null -eq $chip[$_] -or (Acc $chip[$_] 'accRole') -ne 44 }).Count -eq 0)
    function Is-Checked([string] $n) { $chip[$n] -and ((Acc $chip[$n] 'accState') -band 0x10) -ne 0 }
    Assert 'each reads checked exactly when its channel is on' (
        @($expect.Keys | Where-Object { (Is-Checked $_) -ne $expect[$_] }).Count -eq 0)
    function Toggle([string] $n) { Acc $chip[$n] 'accDoDefaultAction' 'InvokeMethod' | Out-Null; Start-Sleep -Milliseconds 300 }

    $edges = 'Light up screen edges when Claude needs you'
    if ($chip[$edges]) {
        Toggle $edges
        Assert 'edges off for needs-you writes glowBlocked=false' ((Get-Ini) -match '(?m)^glowBlocked=false\s*$')
        Assert 'and the switch reads unchecked'                   (-not (Is-Checked $edges))
        Assert 'and Pulse slowly goes with it'                    (-not (Test-Shown $hwnd 'Pulse slowly'))
        Toggle $edges
        Assert 'edges back on writes glowBlocked=true'            ((Get-Ini) -match '(?m)^glowBlocked=true\s*$')
        Assert 'and brings Pulse slowly back'                     (Test-Shown $hwnd 'Pulse slowly')
        Remove-Item -LiteralPath (Join-Path $sd 'preview') -ErrorAction SilentlyContinue
    }

    $warnDone = "You won't be told when Claude has finished."
    $warnBlocked = "You won't be told when Claude needs you."
    Assert 'no warning while every kind has a channel on' (-not (Test-Shown $hwnd $warnDone) -and -not (Test-Shown $hwnd $warnBlocked))
    $doneEdges = 'Light up screen edges when Claude has finished'; $doneNote = 'Show a notification when Claude has finished'
    if ($chip[$doneEdges] -and $chip[$doneNote]) {
        Toggle $doneEdges
        Assert 'edges off for finished writes glowDone=false'   ((Get-Ini) -match '(?m)^glowDone=false\s*$')
        Assert 'no warning while the notification is still on' (-not (Test-Shown $hwnd $warnDone))
        Toggle $doneNote
        Assert 'notification off writes toastDone=false'        ((Get-Ini) -match '(?m)^toastDone=false\s*$')
        $w = Get-Accessible $hwnd $warnDone
        Assert 'all three off: the warning shows'               (Test-Shown $hwnd $warnDone)
        Assert 'as static text'                                 ($null -ne $w -and (Acc $w 'accRole') -eq 41)
        Assert 'only for that kind'                             (-not (Test-Shown $hwnd $warnBlocked))
        Toggle $doneEdges
        Assert 'turning one back on hides it'                   (-not (Test-Shown $hwnd $warnDone))
        Remove-Item -LiteralPath (Join-Path $sd 'preview') -ErrorAction SilentlyContinue
    }

    # Opened the way a screen reader would; Esc arrives as a key press, which
    # the window handles whichever of its controls it lands on.
    Write-Host 'colour picker'
    function Blocked-Colour { ([regex]::Match((Get-Ini), '(?m)^blockedColor=(#[0-9A-Fa-f]{6})\s*$')).Groups[1].Value }
    function Press-Esc([IntPtr] $h) { [V.S]::PostMessage($h, 0x100, [IntPtr]0x1B, [IntPtr]0) | Out-Null; [V.S]::PostMessage($h, 0x101, [IntPtr]0x1B, [IntPtr]0) | Out-Null; Start-Sleep -Milliseconds 500 }
    function Set-Value($o, [string] $v) { [__ComObject].InvokeMember('accValue', 'SetProperty', $null, $o, @(0, $v)) | Out-Null; Start-Sleep -Milliseconds 300 }
    $orig = Blocked-Colour
    $row = Get-Accessible $hwnd 'Colour for when Claude needs you'
    Assert ("the blocked colour starts at #FF7300 ({0})" -f $orig) ($orig -eq '#FF7300')
    if ($row) {
        Acc $row 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 600
        $dlg = Get-Accessible $hwnd 'Choose the colour for when Claude needs you'
        Assert 'opening the row shows its picker, as a dialog' ((Test-Shown $hwnd 'Choose the colour for when Claude needs you') -and (Acc $dlg 'accRole') -eq 18)
        Assert 'and the row reads expanded'                     (((Acc $row 'accState') -band 0x200) -ne 0)
        $sw = @(Find-Shown $hwnd '* #??????' | Where-Object { (Acc $_.O 'accRole') -eq 45 })
        Assert ("12 swatches, radio buttons named by colour and hex ({0})" -f $sw.Count) ($sw.Count -eq 12)
        $orange = Get-Accessible $hwnd 'Orange #FF7300'
        Assert 'the current colour reads checked'               ($orange -and ((Acc $orange 'accState') -band 0x10) -ne 0)
        $cyan = Find-Child $hwnd 'Cyan #22D3EE'
        if ($cyan) {
            Acc $cyan.O 'accDoDefaultAction' 'InvokeMethod' | Out-Null
            Start-Sleep -Milliseconds 300
            Assert 'picking cyan writes blockedColor=#22D3EE'   ((Blocked-Colour) -eq '#22D3EE')
            Assert 'and checks it'                              (((Acc $cyan.O 'accState') -band 0x10) -ne 0)
            Press-Esc $cyan.H
            Assert 'Esc puts the original back'                 ((Blocked-Colour) -eq $orig)
            Assert 'and closes the picker'                      (-not (Test-Shown $hwnd 'Cyan #22D3EE'))
        }

        Acc $row 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 600
        $hex = Find-Child $hwnd 'Hex'
        Assert 'the hex field is editable text holding the colour' ($hex -and (Acc $hex.O 'accRole') -eq 42 -and (Acc $hex.O 'accValue') -eq $orig)
        $bad = 'Use six hex digits*'
        if ($hex) {
            Set-Value $hex.O '#FF73G'
            Assert 'an invalid hex leaves the colour as it was' ((Blocked-Colour) -eq $orig)
            Assert 'and shows the error'                        (Test-Shown $hwnd $bad)
            Set-Value $hex.O '#101830'
            Assert 'a valid one applies at once'                ((Blocked-Colour) -eq '#101830')
            Assert 'and clears the error'                       (-not (Test-Shown $hwnd $bad))
            Assert 'one that dark shows the warning'            (Test-Shown $hwnd 'This is dark enough that the glow may be hard to see*')
        }
        $custom = Get-Accessible $hwnd 'Custom colour'
        if ($custom) {
            Assert 'Custom colour starts collapsed'             (((Acc $custom 'accState') -band 0x400) -ne 0)
            Acc $custom 'accDoDefaultAction' 'InvokeMethod' | Out-Null
            Start-Sleep -Milliseconds 300
            $sq = Find-Child $hwnd 'Saturation and brightness'; $hu = Find-Child $hwnd 'Hue'
            Assert 'and opens the square and the hue strip, as sliders' (
                (Test-Shown $hwnd 'Saturation and brightness') -and (Test-Shown $hwnd 'Hue') -and
                (Acc $sq.O 'accRole') -eq 51 -and (Acc $hu.O 'accRole') -eq 51 -and (Acc $sq.O 'accValue') -like 'Saturation * brightness *')
            $before = Blocked-Colour
            $l = [IntPtr](30 + (30 -shl 16))                                                          # near the white corner
            [V.S]::PostMessage($sq.H, 0x201, [IntPtr]1, $l) | Out-Null; [V.S]::PostMessage($sq.H, 0x202, [IntPtr]0, $l) | Out-Null
            Start-Sleep -Milliseconds 300
            $after = Blocked-Colour
            Assert ("a press on the square changes the colour live ({0} -> {1})" -f $before, $after) ($after -ne $before -and $after -match '^#[0-9A-F]{6}$' -and [Convert]::ToInt32($after.Substring(1, 2), 16) -ge 0xB0)
        }
        if ($hex) { Press-Esc $hex.H }
        Assert 'Esc again restores the original'                ((Blocked-Colour) -eq $orig)

        # The keyboard: focus lands on the chosen swatch, the arrows move it,
        # Enter keeps the colour and hands focus back to the row.
        function Is-Focused($o) { ((Acc $o 'accState') -band 0x4) -ne 0 }
        function Press-Key([IntPtr] $h, [int] $vk) { [V.S]::PostMessage($h, 0x100, [IntPtr]$vk, [IntPtr]0) | Out-Null; [V.S]::PostMessage($h, 0x101, [IntPtr]$vk, [IntPtr]0) | Out-Null; Start-Sleep -Milliseconds 400 }
        Acc $row 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 600
        $or = Find-Child $hwnd 'Orange #FF7300'; $am = Find-Child $hwnd 'Amber #FFB020'
        Assert 'opening puts focus on the chosen swatch'         (Is-Focused $or.O)
        Press-Key $or.H 0x27                                     # Right
        Assert 'Right moves it to the next one'                  (Is-Focused $am.O)
        Assert 'without choosing it'                             ((Blocked-Colour) -eq $orig)
        Press-Key $am.H 0x0D                                     # Enter
        Assert 'Enter keeps that colour (#FFB020)'               ((Blocked-Colour) -eq '#FFB020')
        Assert 'closes the picker and gives focus back to the row' (-not (Test-Shown $hwnd 'Amber #FFB020') -and (Is-Focused $row))
        Acc $row 'accDoDefaultAction' 'InvokeMethod' | Out-Null
        Start-Sleep -Milliseconds 600
        $reset = Get-Accessible $hwnd 'Reset to #FF7300'
        if ($reset) { Acc $reset 'accDoDefaultAction' 'InvokeMethod' | Out-Null; Start-Sleep -Milliseconds 300 }
        Acc $row 'accDoDefaultAction' 'InvokeMethod' | Out-Null     # the row again closes it, keeping
        Start-Sleep -Milliseconds 600
        Assert 'Reset, then the row again, keeps the default'    ((Blocked-Colour) -eq '#FF7300' -and -not (Test-Shown $hwnd 'Hex'))
        $p.Refresh(); $cpu0 = $p.TotalProcessorTime
        Start-Sleep -Seconds 3
        $p.Refresh(); $cpu = ($p.TotalProcessorTime - $cpu0).TotalMilliseconds
        Assert ("idle again once it's closed ({0:N0} ms over 3 s)" -f $cpu) ($cpu -lt 60)
        Remove-Item -LiteralPath (Join-Path $sd 'preview') -ErrorAction SilentlyContinue
    }

    Write-Host 'health line'
    $health = Get-Accessible $hwnd 'Not connected to Claude Code*'
    Assert 'an unwired folder reads "Not connected", as static text' ($null -ne $health -and (Acc $health 'accRole') -eq 41)
    Assert 'with Fix it in place of install.ps1'                    ((Test-Shown $hwnd 'Fix it') -and -not (Test-Shown $hwnd '*install.ps1*'))
    if ($health) {
        Assert 'naming the folder by its leaf name'  ((Acc $health 'accName') -like '*.claude-work*')
        $why = Acc $health 'accDescription'
        Assert 'the description lists each full path, wired or not' (
            $why -like ('*' + (Join-Path $prof '.claude') + ' * wired*') -and
            $why -like ('*' + (Join-Path $prof '.claude-work') + ' * not wired*'))
    }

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

    [void]$p.CloseMainWindow()
    Assert 'closing the window ends its process' ($p.WaitForExit(3000))

    # Wire the second folder and look again: the count, then the heartbeat's age.
    Set-Content -LiteralPath (Join-Path $prof '.claude-work\settings.json') -Value '{"hooks":{"Stop":[{"command":"C:\\Users\\test\\AppData\\Local\\claude-glow\\glow.cmd done"}]}}' -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $sd 'heartbeat') -Value '' -Encoding ASCII
    $p = Start-Window
    $hwnd = Find-Window $p 3000
    Start-Sleep -Milliseconds 300
    $health = Get-Accessible $hwnd 'Connected to Claude Code'
    Assert 'all wired: "Connected to Claude Code"'          ($null -ne $health -and -not (Test-Shown $hwnd 'Fix it'))
    Assert 'details: 2 folders, last signal just now'      ($null -ne $health -and (Acc $health 'accDescription') -like '*2 folders*last signal just now*')
    [IO.File]::SetLastWriteTimeUtc((Join-Path $sd 'heartbeat'), [DateTime]::UtcNow.AddMinutes(-3).AddSeconds(-5))
    Start-Sleep -Milliseconds 1500      # the ~1 s status refresh re-reads the heartbeat
    Assert 'one 3 minutes old reads "last signal 3 min ago"' ($null -ne $health -and (Acc $health 'accDescription') -like '*last signal 3 min ago*')
    [void]$p.CloseMainWindow()
    [void]$p.WaitForExit(3000)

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
