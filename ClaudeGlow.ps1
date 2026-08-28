<#
.SYNOPSIS
  Ambient screen-border glow that tells you when Claude Code is waiting on you.

.DESCRIPTION
  Runs resident. Watches a flag file that Claude Code hooks create and delete, and
  fades a soft gradient band around the edge of every monitor while the flag exists.
  The glow also clears when you switch focus to a terminal app, so you can
  acknowledge the signal without typing anything.

  Drawing goes through Win32 UpdateLayeredWindow rather than WPF: WPF's render
  stack and per-window backbuffers cost ~150MB for what is, in the end, four
  gradient rectangles that change about twice a minute.

  Right-click the tray icon to test, pause, read the log, or quit.
  Edit the defaults below, or pass them on the command line, to customise.
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    # Glow colour. '#RRGGBB', or any .NET colour name like 'DeepSkyBlue'.
    [string] $Color = '#FF7300',

    # Peak opacity of the band, 0.0 to 1.0.
    [double] $Intensity = 0.55,

    # Width of the band at 100% scaling; scaled up on high-DPI monitors.
    [int] $Thickness = 42,

    # Fade duration when the glow turns on or off.
    [int] $FadeMs = 180,

    # How often to check the flag file and the foreground window.
    [int] $PollMs = 150,

    # Focusing any of these clears the glow. Process names, no .exe.
    #
    # Deliberately no 'conhost' or 'OpenConsole'. Those host consoles for every
    # background CLI tool on the machine, not just terminals you sit in, so they
    # are a spurious-clear risk. On Windows 11 a cmd window is owned by
    # WindowsTerminal anyway. Add 'conhost' back if you have set the legacy
    # Windows Console Host as your default terminal.
    [string[]] $TerminalProcesses = @(
        # Terminals
        'WindowsTerminal', 'powershell', 'pwsh', 'cmd',
        'mintty', 'alacritty', 'wezterm-gui', 'kitty', 'Hyper', 'Tabby', 'WarpTerminal',
        # Editors that host Claude Code, either as the extension panel or an
        # integrated terminal
        'Code', 'Code - Insiders', 'Cursor', 'windsurf', 'Kiro',
        # JetBrains IDEs, which run the Claude Code plugin
        'idea64', 'pycharm64', 'webstorm64', 'phpstorm64', 'rider64',
        'goland64', 'clion64', 'rubymine64', 'studio64',
        # The Claude desktop app
        'Claude'
    )
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

# --- Native drawing --------------------------------------------------------
# A Form subclass only for its window plumbing: WinForms never paints it. The
# whole surface is pushed as one premultiplied ARGB bitmap through
# UpdateLayeredWindow, and fading just re-pushes with a different constant alpha,
# so no repaint happens after startup.
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public class GlowWindow : Form
{
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE  { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int    ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] static extern uint   GetDpiForWindow(IntPtr hWnd);
    [DllImport("gdi32.dll")]  static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")]  static extern bool   DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]  static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")]  static extern bool   DeleteObject(IntPtr ho);

    const int WS_EX_TRANSPARENT = 0x00000020;   // click-through
    const int WS_EX_TOOLWINDOW  = 0x00000080;   // keep out of Alt-Tab
    const int WS_EX_TOPMOST     = 0x00000008;
    const int WS_EX_LAYERED     = 0x00080000;
    const int WS_EX_NOACTIVATE  = 0x08000000;   // never steal focus
    const int ULW_ALPHA         = 0x00000002;
    const byte AC_SRC_OVER      = 0x00;
    const byte AC_SRC_ALPHA     = 0x01;

    readonly Rectangle _bounds;
    readonly Color _color;
    readonly int _thickness;
    readonly double _intensity;
    IntPtr _memDC = IntPtr.Zero, _hBmp = IntPtr.Zero, _hOld = IntPtr.Zero;
    byte _alpha;

    // The styles must be in place at creation time, not bolted on afterwards, or
    // the window flashes opaque for a frame before the first layered push.
    protected override CreateParams CreateParams {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW
                        | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    public GlowWindow(int x, int y, int w, int h, Color color, int thickness, double intensity) {
        _bounds = new Rectangle(x, y, w, h);
        _color = color; _thickness = thickness; _intensity = intensity;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        SetBounds(x, y, w, h);
    }

    /// Build the surface and push it. Call once, after the handle exists.
    public void Render() {
        // Bounds are physical pixels, so the band has to be scaled by this
        // monitor's DPI or it looks thinner on a high-DPI panel than on a
        // low-DPI one sitting next to it.
        double scale = 1.0;
        try { uint dpi = GetDpiForWindow(Handle); if (dpi > 0) scale = dpi / 96.0; } catch { }
        int t = (int)Math.Round(_thickness * scale);
        if (t < 1) t = 1;
        if (t > _bounds.Width / 2)  t = Math.Max(1, _bounds.Width / 2);
        if (t > _bounds.Height / 2) t = Math.Max(1, _bounds.Height / 2);

        byte peak  = (byte)Math.Round(255 * Math.Max(0.0, Math.Min(1.0, _intensity)));
        Color edge = Color.FromArgb(peak, _color);
        Color mid  = Color.FromArgb((int)(peak * 0.30), _color);
        Color zero = Color.FromArgb(0, _color);

        using (Bitmap bmp = new Bitmap(_bounds.Width, _bounds.Height, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.CompositingMode = CompositingMode.SourceOver;
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                // Corners are where two bands overlap and blend brighter, which is
                // what a real edge glow does.
                Band(g, new Rectangle(0, 0, _bounds.Width, t),                    edge, mid, zero,  90f);
                Band(g, new Rectangle(0, _bounds.Height - t, _bounds.Width, t),   edge, mid, zero, 270f);
                Band(g, new Rectangle(0, 0, t, _bounds.Height),                   edge, mid, zero,   0f);
                Band(g, new Rectangle(_bounds.Width - t, 0, t, _bounds.Height),   edge, mid, zero, 180f);
            }
            IntPtr screen = GetDC(IntPtr.Zero);
            _memDC = CreateCompatibleDC(screen);
            // GetHbitmap with a zero-alpha background yields the premultiplied
            // ARGB DIB that UpdateLayeredWindow requires.
            _hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            _hOld = SelectObject(_memDC, _hBmp);
            ReleaseDC(IntPtr.Zero, screen);
        }
        Push();
    }

    static void Band(Graphics g, Rectangle r, Color a, Color m, Color z, float angle) {
        if (r.Width <= 0 || r.Height <= 0) return;
        // GDI+ mis-samples the last row/column of a gradient whose brush rectangle
        // exactly matches the filled rectangle, leaving a hairline of the wrong
        // colour. Oversizing the brush by a pixel is the usual dodge.
        Rectangle br = r; br.Inflate(1, 1);
        using (LinearGradientBrush b = new LinearGradientBrush(br, a, z, angle)) {
            ColorBlend blend = new ColorBlend(3);
            blend.Colors    = new Color[] { a, m, z };
            blend.Positions = new float[] { 0f, 0.45f, 1f };
            b.InterpolationColors = blend;
            g.FillRectangle(b, r);
        }
    }

    /// 0 = invisible, 255 = full. Re-blends the cached surface; never repaints it.
    public void SetAlpha(byte a) { _alpha = a; Push(); }

    void Push() {
        if (_memDC == IntPtr.Zero || !IsHandleCreated) return;
        IntPtr screen = GetDC(IntPtr.Zero);
        POINT dst = new POINT(); dst.X = _bounds.X; dst.Y = _bounds.Y;
        POINT src = new POINT(); src.X = 0; src.Y = 0;
        SIZE size = new SIZE(); size.cx = _bounds.Width; size.cy = _bounds.Height;
        BLENDFUNCTION bf = new BLENDFUNCTION();
        bf.Op = AC_SRC_OVER; bf.Flags = 0; bf.Alpha = _alpha; bf.Format = AC_SRC_ALPHA;
        UpdateLayeredWindow(Handle, screen, ref dst, ref size, _memDC, ref src, 0, ref bf, ULW_ALPHA);
        ReleaseDC(IntPtr.Zero, screen);
    }

    // GDI handles are not garbage collected. A monitor hotplug rebuilds every
    // window, so leaking here would bleed the desktop heap over a long session.
    protected override void Dispose(bool disposing) {
        if (_memDC != IntPtr.Zero) {
            SelectObject(_memDC, _hOld);
            DeleteObject(_hBmp);
            DeleteDC(_memDC);
            _memDC = IntPtr.Zero;
        }
        base.Dispose(disposing);
    }
}

public static class GlowNative
{
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint   GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool   SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] public static extern bool   ShowWindow(IntPtr hWnd, int nCmdShow);
}
'@

# Per-monitor DPI awareness has to be set before the first window exists, or the
# overlay lands in the wrong place on mixed-DPI setups. Win10 1703+; older builds
# fall back to system DPI.
try { [GlowNative]::SetProcessDpiAwarenessContext([IntPtr] -4) | Out-Null } catch { }

# --- Single instance -------------------------------------------------------
$createdNew = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\ClaudeCodeGlow', [ref] $createdNew)
if (-not $createdNew) {
    Write-Host 'claude-glow is already running.'
    exit 0
}

$StateDir    = Join-Path $env:LOCALAPPDATA 'claude-glow'
# One file per waiting project, so one session finishing a tool call cannot
# clear a glow another session raised. See Write-GlowLauncher in hooks-lib.ps1.
$SessionDir  = Join-Path $StateDir 'sessions'
# The single-file form, kept for manual testing and for hooks installed by an
# older version that has not been re-installed yet.
$FlagPath    = Join-Path $StateDir 'glow'
$LogPath     = Join-Path $StateDir 'claude-glow.log'
New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
New-Item -ItemType Directory -Path $SessionDir -Force | Out-Null
Set-Content -Path (Join-Path $StateDir 'pid') -Value $PID -Encoding ascii

# --- Logging ---------------------------------------------------------------
# This process runs unattended for weeks with no console, so a failure that is
# only thrown is a failure nobody can report. Everything interesting goes here.
$script:LastError   = ''
$script:ErrorRepeat = 0

function Write-GlowLog {
    param([string] $Message)
    # Logging must never be the thing that takes the overlay down.
    try {
        [System.IO.File]::AppendAllText(
            $LogPath, ('{0:yyyy-MM-dd HH:mm:ss}  {1}{2}' -f (Get-Date), $Message, [Environment]::NewLine))
    } catch { }
}

function Write-GlowError {
    param([string] $Message)
    # A broken tick repeats about seven times a second. Collapse repeats or the
    # log becomes the bug.
    if ($Message -eq $script:LastError) { $script:ErrorRepeat++; return }
    if ($script:ErrorRepeat -gt 0) {
        Write-GlowLog ('        ...previous error repeated {0} more times' -f $script:ErrorRepeat)
    }
    Write-GlowLog ('ERROR   {0}' -f $Message)
    $script:LastError   = $Message
    $script:ErrorRepeat = 0
}

try {
    if ([System.IO.File]::Exists($LogPath) -and ((Get-Item -LiteralPath $LogPath).Length -gt 1MB)) {
        [System.IO.File]::WriteAllText($LogPath, '')
    }
} catch { }

Write-GlowLog ('start   pid {0}  color {1}  intensity {2}  thickness {3}  poll {4}ms' -f
    $PID, $Color, $Intensity, $Thickness, $PollMs)
Write-GlowLog ('        terminals: {0}' -f ($TerminalProcesses -join ', '))

# Hide the console when launched by hand; the Startup shortcut never shows one.
$consoleWnd = [GlowNative]::GetConsoleWindow()
if ($consoleWnd -ne [IntPtr]::Zero) { [GlowNative]::ShowWindow($consoleWnd, 0) | Out-Null }

# --- State -----------------------------------------------------------------
$glowColor = [System.Drawing.ColorTranslator]::FromHtml($Color)

$script:Windows     = @()
$script:ScreenSig   = ''
$script:GlowOn      = $false
$script:Paused      = $false
$script:Alpha       = 0
$script:TargetAlpha = 0
$script:LastHwnd    = [IntPtr]::Zero
$script:LastWasTerm = $false
$script:Tick        = 0

$termSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach ($t in $TerminalProcesses) { $termSet.Add($t) | Out-Null }

function Get-WaitingSession {
    # Names of the projects currently waiting on you. Enumerated rather than
    # counted so the log can say which ones.
    try   { return @([System.IO.Directory]::GetFiles($SessionDir) | ForEach-Object { Split-Path -Leaf $_ }) }
    catch { return @() }
}

function Test-GlowWanted {
    if ([System.IO.File]::Exists($FlagPath)) { return $true }
    # Early-exit on the first entry; this runs about seven times a second.
    try {
        $e = [System.IO.Directory]::EnumerateFiles($SessionDir).GetEnumerator()
        try { return $e.MoveNext() } finally { $e.Dispose() }
    } catch { return $false }
}

function Clear-GlowFlag {
    # Acknowledging clears every waiting session, not just one: you looked at a
    # terminal, so you have seen the signal. This also sweeps up files left
    # behind by a session that died before its SessionEnd hook could run.
    try { [System.IO.File]::Delete($FlagPath) } catch { }
    try {
        foreach ($f in [System.IO.Directory]::GetFiles($SessionDir)) {
            try { [System.IO.File]::Delete($f) } catch { }
        }
    } catch { }
}

function Get-ScreenSignature {
    ([System.Windows.Forms.Screen]::AllScreens | ForEach-Object {
        '{0},{1},{2},{3}' -f $_.Bounds.X, $_.Bounds.Y, $_.Bounds.Width, $_.Bounds.Height
    }) -join ';'
}

function Sync-Window {
    $sig = Get-ScreenSignature
    if ($sig -eq $script:ScreenSig) { return }
    $script:ScreenSig = $sig
    foreach ($w in $script:Windows) { $w.Dispose() }
    $script:Windows = @(
        [System.Windows.Forms.Screen]::AllScreens | ForEach-Object {
            $b = $_.Bounds
            $w = New-Object GlowWindow($b.X, $b.Y, $b.Width, $b.Height, $glowColor, $Thickness, $Intensity)
            $w.Show()
            $w.Render()
            $w.SetAlpha([byte] $script:Alpha)
            $w
        }
    )
    Write-GlowLog ('screens {0} window(s) for {1}' -f $script:Windows.Count, $sig)
}

function Set-GlowAlpha {
    param([int] $A)
    $script:Alpha = [Math]::Max(0, [Math]::Min(255, $A))
    foreach ($w in $script:Windows) { $w.SetAlpha([byte] $script:Alpha) }
}

function Set-Glow {
    param([bool] $On)
    if ($script:GlowOn -eq $On) { return }
    $script:GlowOn = $On
    if ($On) {
        $waiting = Get-WaitingSession
        Write-GlowLog ('glow    ON   waiting: {0}' -f $(
            if ($waiting.Count) { $waiting -join ', ' } else { '(manual flag)' }))
    } else {
        Write-GlowLog 'glow    off'
    }
    $script:TargetAlpha = if ($On) { 255 } else { 0 }
    $fadeTimer.Start()
}

function Test-FocusMovedToTerminal {
    # Only a *transition* into a terminal clears the glow. If a terminal was
    # already frontmost when Claude stopped, the glow stays up: you may well be
    # looking somewhere else. Matches the macOS version's semantics.
    $hwnd = [GlowNative]::GetForegroundWindow()
    if ($hwnd -eq $script:LastHwnd) { return $false }
    $script:LastHwnd = $hwnd

    $isTerm = $false
    if ($hwnd -ne [IntPtr]::Zero) {
        $procId = 0
        [GlowNative]::GetWindowThreadProcessId($hwnd, [ref] $procId) | Out-Null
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

# --- Fade ------------------------------------------------------------------
# Runs only while a fade is in flight, then stops. Each step is a re-blend of the
# cached surface, not a redraw.
$fadeTimer = New-Object System.Windows.Forms.Timer
$fadeTimer.Interval = 16
$fadeStep = [Math]::Max(1, [int](255 / [Math]::Max(1, $FadeMs / 16)))
$fadeTimer.Add_Tick({
    try {
        if ($script:Alpha -eq $script:TargetAlpha) { $fadeTimer.Stop(); return }
        $next = if ($script:TargetAlpha -gt $script:Alpha) {
            [Math]::Min($script:TargetAlpha, $script:Alpha + $fadeStep)
        } else {
            [Math]::Max($script:TargetAlpha, $script:Alpha - $fadeStep)
        }
        Set-GlowAlpha $next
        if ($script:Alpha -eq $script:TargetAlpha) { $fadeTimer.Stop() }
    } catch {
        $fadeTimer.Stop()
        Write-GlowError $_.Exception.Message
    }
})

# --- Poll ------------------------------------------------------------------
Sync-Window

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = $PollMs
$timer.Add_Tick({
    # ponytail: polling, not FileSystemWatcher + SetWinEventHook. One tick covers
    # the flag file, focus changes and monitor hotplug with no event marshalling
    # and no dropped notifications. Everything on this path is a raw .NET or
    # Win32 call rather than a cmdlet: at ~7 ticks a second, cmdlet dispatch and
    # parameter binding cost more than the work itself.
    try {
        # Monitors are hotplugged about once a day, not seven times a second.
        if (($script:Tick++ % 13) -eq 0) { Sync-Window }

        $want = (-not $script:Paused) -and (Test-GlowWanted)
        if ($want -and (Test-FocusMovedToTerminal)) {
            Write-GlowLog 'clear   focus moved to a terminal'
            Clear-GlowFlag
            $want = $false
        } elseif (-not $want) {
            [void] (Test-FocusMovedToTerminal)   # keep focus history warm while idle
        }
        Set-Glow $want

        # Close out a burst of errors, so the log says when it stopped rather
        # than leaving the last count dangling forever.
        if ($script:ErrorRepeat -gt 0) {
            Write-GlowLog ('        ...repeated {0} more times, recovered' -f $script:ErrorRepeat)
            $script:ErrorRepeat = 0
            $script:LastError   = ''
        }
    } catch {
        # A transient failure (monitor mid-hotplug, file mid-write) must not take
        # the resident process down, but it must not vanish silently either.
        Write-GlowError $_.Exception.Message
    }
})
$timer.Start()

# --- Tray ------------------------------------------------------------------
# Without this the only way to stop the overlay is Task Manager.
$trayBmp = New-Object System.Drawing.Bitmap 16, 16
$trayGfx = [System.Drawing.Graphics]::FromImage($trayBmp)
$trayGfx.SmoothingMode = 'AntiAlias'
$trayGfx.Clear([System.Drawing.Color]::Transparent)
$trayBrush = New-Object System.Drawing.SolidBrush $glowColor
$trayGfx.FillEllipse($trayBrush, 1, 1, 14, 14)
$trayGfx.Dispose(); $trayBrush.Dispose()

$menu = New-Object System.Windows.Forms.ContextMenuStrip
$miTest = $menu.Items.Add('Test glow')
$miTest.Add_Click({ try { [System.IO.File]::WriteAllText($FlagPath, '') } catch { } })

$miPause = $menu.Items.Add('Pause')
$miPause.Add_Click({
    $script:Paused = -not $script:Paused
    $miPause.Text = if ($script:Paused) { 'Resume' } else { 'Pause' }
    Write-GlowLog ('tray    {0}' -f $(if ($script:Paused) { 'paused' } else { 'resumed' }))
})

$miLog = $menu.Items.Add('Open log')
$miLog.Add_Click({ if (Test-Path -LiteralPath $LogPath) { Start-Process notepad.exe -ArgumentList "`"$LogPath`"" } })

$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator)) | Out-Null

$miExit = $menu.Items.Add('Exit')
$miExit.Add_Click({
    Write-GlowLog 'exit    from tray menu'
    $timer.Stop(); $fadeTimer.Stop()
    $tray.Visible = $false
    [System.Windows.Forms.Application]::Exit()
})

$tray = New-Object System.Windows.Forms.NotifyIcon
$tray.Icon = [System.Drawing.Icon]::FromHandle($trayBmp.GetHicon())
$tray.Text = 'claude-glow'
$tray.ContextMenuStrip = $menu
$tray.Visible = $true

try {
    [System.Windows.Forms.Application]::Run()
} finally {
    $tray.Visible = $false
    $tray.Dispose()
    foreach ($w in $script:Windows) { $w.Dispose() }
    Write-GlowLog 'stop'
}
