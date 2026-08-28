<#
.SYNOPSIS
  Ambient screen-border glow that tells you when Claude Code is waiting on you.

.DESCRIPTION
  Runs resident. Watches a flag file that Claude Code hooks create and delete, and
  fades a soft gradient band around the edge of every monitor while the flag exists.
  The glow also clears when you switch focus to a terminal app, so you can
  acknowledge the signal without typing anything.

  Edit the defaults below, or pass them on the command line, to customise.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Glow colour. Any WPF colour string: '#FF7300', 'DeepSkyBlue', '#2080FF'.
    [string] $Color = '#FF7300',

    # Peak opacity of the band, 0.0 to 1.0.
    [double] $Intensity = 0.55,

    # Width of the band, in device-independent pixels (scales with monitor DPI).
    [int] $Thickness = 42,

    # Fade duration when the glow turns on or off.
    [int] $FadeMs = 180,

    # How often to check the flag file and the foreground window.
    [int] $PollMs = 150,

    # Focusing any of these clears the glow. Process names, no .exe.
    [string[]] $TerminalProcesses = @(
        'WindowsTerminal', 'OpenConsole', 'conhost', 'powershell', 'pwsh', 'cmd',
        'mintty', 'alacritty', 'wezterm-gui', 'kitty', 'Hyper', 'Tabby', 'WarpTerminal',
        'Code', 'Code - Insiders', 'Cursor', 'windsurf'
    )
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms

Add-Type -Namespace ClaudeGlow -Name Native -MemberDefinition @'
    [DllImport("user32.dll")]   public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]   public static extern uint   GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")]   public static extern int    GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]   public static extern int    SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")]   public static extern bool   SetWindowPos(IntPtr hWnd, IntPtr hWndAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]   public static extern bool   SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")]   public static extern bool   ShowWindow(IntPtr hWnd, int nCmdShow);
'@

# --- Win32 constants -------------------------------------------------------
$GWL_EXSTYLE        = -20
$WS_EX_TRANSPARENT  = 0x00000020   # click-through
$WS_EX_TOOLWINDOW   = 0x00000080   # keep out of Alt-Tab
$WS_EX_NOACTIVATE   = 0x08000000   # never steal focus
$HWND_TOPMOST       = [IntPtr] -1
$SWP_NOACTIVATE     = 0x0010
$SWP_SHOWWINDOW     = 0x0040
$DPI_PER_MONITOR_V2 = [IntPtr] -4

# Per-monitor DPI awareness has to be set before the first window exists, or the
# overlay lands in the wrong place on mixed-DPI setups. Win10 1703+; older builds
# just fall back to system DPI.
try { [ClaudeGlow.Native]::SetProcessDpiAwarenessContext($DPI_PER_MONITOR_V2) | Out-Null } catch { }

# --- Single instance -------------------------------------------------------
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\ClaudeCodeGlow', [ref] $createdNew)
if (-not $createdNew) {
    Write-Host 'claude-glow is already running.'
    exit 0
}

$StateDir = Join-Path $env:LOCALAPPDATA 'claude-glow'
$FlagPath = Join-Path $StateDir 'glow'
New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
Set-Content -Path (Join-Path $StateDir 'pid') -Value $PID -Encoding ascii

# Hide the console when launched by hand; the Startup shortcut never shows one.
$consoleWnd = [ClaudeGlow.Native]::GetConsoleWindow()
if ($consoleWnd -ne [IntPtr]::Zero) { [ClaudeGlow.Native]::ShowWindow($consoleWnd, 0) | Out-Null }

# --- Colour ----------------------------------------------------------------
$baseColor = [System.Windows.Media.ColorConverter]::ConvertFromString($Color)
$peakAlpha = [byte] [Math]::Round(255 * [Math]::Max(0.0, [Math]::Min(1.0, $Intensity)))
$edgeColor = [System.Windows.Media.Color]::FromArgb($peakAlpha, $baseColor.R, $baseColor.G, $baseColor.B)

function New-EdgeBrush {
    param([double] $sx, [double] $sy, [double] $ex, [double] $ey)

    # Three stops rather than two: a straight linear ramp reads as a hard band.
    # The weighted midpoint gives the soft falloff the Hammerspoon version gets
    # from stacking 24 strokes.
    $b = New-Object System.Windows.Media.LinearGradientBrush
    $b.StartPoint = New-Object System.Windows.Point($sx, $sy)
    $b.EndPoint   = New-Object System.Windows.Point($ex, $ey)
    $mid = [System.Windows.Media.Color]::FromArgb(
        [byte] ($edgeColor.A * 0.30), $edgeColor.R, $edgeColor.G, $edgeColor.B)
    # Fade to the same RGB at zero alpha, never to Transparent's black, or the
    # band greys out on the way down.
    $clear = [System.Windows.Media.Color]::FromArgb(0, $edgeColor.R, $edgeColor.G, $edgeColor.B)
    $b.GradientStops.Add((New-Object System.Windows.Media.GradientStop($edgeColor, 0.0)))
    $b.GradientStops.Add((New-Object System.Windows.Media.GradientStop($mid,       0.45)))
    $b.GradientStops.Add((New-Object System.Windows.Media.GradientStop($clear,     1.0)))
    $b.Freeze()
    return $b
}

function New-GlowWindow {
    param([System.Drawing.Rectangle] $Bounds)

    $w = New-Object System.Windows.Window
    $w.WindowStyle        = 'None'
    $w.AllowsTransparency = $true
    $w.Background         = [System.Windows.Media.Brushes]::Transparent
    $w.ShowInTaskbar      = $false
    $w.Topmost            = $true
    $w.ResizeMode         = 'NoResize'
    $w.IsHitTestVisible   = $false
    $w.ShowActivated      = $false
    $w.Opacity            = 0.0

    $grid = New-Object System.Windows.Controls.Grid
    $edges = @(
        @{ Align = 'Top';    Horizontal = $true;  Brush = (New-EdgeBrush 0 0 0 1) },
        @{ Align = 'Bottom'; Horizontal = $true;  Brush = (New-EdgeBrush 0 1 0 0) },
        @{ Align = 'Left';   Horizontal = $false; Brush = (New-EdgeBrush 0 0 1 0) },
        @{ Align = 'Right';  Horizontal = $false; Brush = (New-EdgeBrush 1 0 0 0) }
    )
    foreach ($e in $edges) {
        $r = New-Object System.Windows.Shapes.Rectangle
        $r.Fill = $e.Brush
        if ($e.Horizontal) {
            $r.Height              = $Thickness
            $r.HorizontalAlignment = 'Stretch'
            $r.VerticalAlignment   = $e.Align
        } else {
            $r.Width               = $Thickness
            $r.VerticalAlignment   = 'Stretch'
            $r.HorizontalAlignment = $e.Align
        }
        $grid.Children.Add($r) | Out-Null
    }
    $w.Content = $grid
    $w.Show()

    # Position in physical pixels via SetWindowPos rather than WPF's Left/Top,
    # which are DIPs relative to the primary monitor and drift on mixed DPI.
    $hwnd = (New-Object System.Windows.Interop.WindowInteropHelper $w).Handle
    $exStyle = [ClaudeGlow.Native]::GetWindowLong($hwnd, $GWL_EXSTYLE)
    [ClaudeGlow.Native]::SetWindowLong($hwnd, $GWL_EXSTYLE,
        $exStyle -bor $WS_EX_TRANSPARENT -bor $WS_EX_TOOLWINDOW -bor $WS_EX_NOACTIVATE) | Out-Null
    [ClaudeGlow.Native]::SetWindowPos($hwnd, $HWND_TOPMOST,
        $Bounds.X, $Bounds.Y, $Bounds.Width, $Bounds.Height,
        $SWP_NOACTIVATE -bor $SWP_SHOWWINDOW) | Out-Null

    return $w
}

# --- State -----------------------------------------------------------------
$script:Windows     = @()
$script:ScreenSig   = ''
$script:GlowOn      = $false
$script:LastHwnd    = [IntPtr]::Zero
$script:LastWasTerm = $false

$termSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach ($t in $TerminalProcesses) { $termSet.Add($t) | Out-Null }

function Get-ScreenSignature {
    ([System.Windows.Forms.Screen]::AllScreens | ForEach-Object {
        '{0},{1},{2},{3}' -f $_.Bounds.X, $_.Bounds.Y, $_.Bounds.Width, $_.Bounds.Height
    }) -join ';'
}

function Sync-Window {
    $sig = Get-ScreenSignature
    if ($sig -eq $script:ScreenSig) { return }
    $script:ScreenSig = $sig
    foreach ($w in $script:Windows) { $w.Close() }
    $script:Windows = @(
        [System.Windows.Forms.Screen]::AllScreens | ForEach-Object { New-GlowWindow $_.Bounds }
    )
    if ($script:GlowOn) { foreach ($w in $script:Windows) { $w.Opacity = 1.0 } }
}

function Set-Glow {
    param([bool] $On)
    if ($script:GlowOn -eq $On) { return }
    $script:GlowOn = $On
    $to = if ($On) { 1.0 } else { 0.0 }
    $anim = New-Object System.Windows.Media.Animation.DoubleAnimation(
        $to, (New-Object System.Windows.Duration ([TimeSpan]::FromMilliseconds($FadeMs))))
    foreach ($w in $script:Windows) {
        $w.BeginAnimation([System.Windows.UIElement]::OpacityProperty, $anim)
    }
}

function Test-FocusMovedToTerminal {
    # Only a *transition* into a terminal clears the glow. If a terminal was
    # already frontmost when Claude stopped, the glow stays up: you may well be
    # looking somewhere else. Matches the macOS version's semantics.
    $hwnd = [ClaudeGlow.Native]::GetForegroundWindow()
    if ($hwnd -eq $script:LastHwnd) { return $false }
    $script:LastHwnd = $hwnd

    $isTerm = $false
    if ($hwnd -ne [IntPtr]::Zero) {
        $procId = 0
        [ClaudeGlow.Native]::GetWindowThreadProcessId($hwnd, [ref] $procId) | Out-Null
        if ($procId -ne 0) {
            # Fails for elevated or already-exiting processes; not a terminal as
            # far as we are concerned.
            $p = Get-Process -Id $procId -ErrorAction SilentlyContinue
            if ($p) { $isTerm = $termSet.Contains($p.ProcessName) }
        }
    }

    $moved = $isTerm -and (-not $script:LastWasTerm)
    $script:LastWasTerm = $isTerm
    return $moved
}

# --- Main loop -------------------------------------------------------------
Sync-Window

$script:Tick = 0

$timer = New-Object System.Windows.Threading.DispatcherTimer
$timer.Interval = [TimeSpan]::FromMilliseconds($PollMs)
$timer.Add_Tick({
    # ponytail: polling, not FileSystemWatcher + SetWinEventHook. One tick covers
    # the flag file, focus changes and monitor hotplug with no event marshalling
    # and no dropped notifications. Everything on this path is a raw .NET or
    # Win32 call rather than a cmdlet: at ~7 ticks a second, cmdlet dispatch and
    # parameter binding cost more than the work itself.
    try {
        # Monitors are hotplugged about once a day, not seven times a second.
        if (($script:Tick++ % 13) -eq 0) { Sync-Window }

        $want = [System.IO.File]::Exists($FlagPath)
        if ($want -and (Test-FocusMovedToTerminal)) {
            try { [System.IO.File]::Delete($FlagPath) } catch { }
            $want = $false
        } elseif (-not $want) {
            [void] (Test-FocusMovedToTerminal)   # keep focus history warm while idle
        }
        Set-Glow $want
    } catch {
        # A transient failure (monitor mid-hotplug, file mid-write) must not take
        # the resident process down.
    }
})
$timer.Start()

$app = New-Object System.Windows.Application
$app.ShutdownMode = 'OnExplicitShutdown'
$app.Run() | Out-Null
