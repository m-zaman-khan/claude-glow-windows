//  Glow.cs - the claude-glow overlay.
//
//  Compiled at install time by the csc.exe that ships with the .NET Framework,
//  so there is no build step for you and no binary for anyone to download. The
//  same compiler already backs Add-Type, so it is present wherever the
//  PowerShell version ran. GlowShared.cs (state files, settings, process
//  control) and GlowSettings.cs (the --settings window) build into the same exe.
//
//  Two decisions account for most of the memory:
//
//    * Pure Win32, not WinForms or WPF. A blank WPF window costs ~90MB before
//      it draws anything. Overlay mode never touches a WinForms type, so the
//      assembly never loads; only --settings pays for it.
//    * Four thin edge strips per monitor instead of one full-screen surface.
//      On a 2256x1504 panel that is 1.2MB of ARGB instead of 12.9MB; the middle
//      of a full-screen overlay is transparent and never used.
//
//  Measured: 30MB working set, 20MB private, ~0.3% idle CPU, 7 threads, from a
//  20KB exe - against 130MB / 93MB / 14 threads for the PowerShell build this
//  replaces.
//
//  There are two kinds of waiting, and conflating them is what made earlier
//  versions glow constantly: a finished turn is an FYI that expires by itself,
//  while a session blocked on a permission prompt holds the screen until it is
//  dealt with. They glow in different colours, and blocked wins. See Wanted.
//
//  Which window is focused is deliberately not consulted. Four chat tabs are one
//  editor process and a terminal in another window is a Claude host too, so
//  "a Claude window is frontmost" says nothing about whether you can see the
//  session that is asking. Earlier versions used it and swallowed signals.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// The version resource. Task Manager's Startup list and Start read the name and
// publisher from here; without them the exe reads as junk and gets switched off.
[assembly: AssemblyTitle("Claude Code Glow")]
[assembly: AssemblyProduct("Claude Code Glow")]
[assembly: AssemblyDescription("Screen-edge glow when Claude Code needs you")]
[assembly: AssemblyCompany("claude-glow")]

static class Glow
{
    // ---------------------------------------------------------------- interop
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }

    [StructLayout(LayoutKind.Sequential)]
    struct WNDCLASSEX {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags; public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
    }

    delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    // Unicode, to match RegisterClassEx: the ANSI DefWindowProc read the title
    // in WM_NCCREATE as one byte, "c", and nothing could find the window by name.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pd, ref SIZE ps, IntPtr src, ref POINT psrc, int key, ref BLENDFUNCTION bf, int flags);
    // The same call with no source: only the constant alpha changes, nothing is copied.
    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")] static extern bool UpdateLayeredAlpha(IntPtr h, IntPtr dst, IntPtr pd, IntPtr ps, IntPtr src, IntPtr psrc, int key, ref BLENDFUNCTION bf, int flags);
    [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr h, int c);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr h, IntPtr id);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string item);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern bool TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, ref bool value, uint ini);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA d);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dx, out uint dy);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string n);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern bool PlaySound(string sound, IntPtr mod, uint flags);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr h, int flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(IntPtr h);

    const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
              WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
    const int WS_POPUP = unchecked((int)0x80000000);
    // WS_VISIBLE at creation, not a later ShowWindow: UpdateLayeredWindow on a
    // hidden window succeeds and draws nothing at all, silently.
    const int WS_VISIBLE = 0x10000000;
    const int ULW_ALPHA = 2;
    const uint WM_DESTROY = 0x0002, WM_TIMER = 0x0113, WM_COMMAND = 0x0111,
               WM_DISPLAYCHANGE = 0x007E, WM_RBUTTONUP = 0x0205, WM_LBUTTONUP = 0x0202,
               WM_TRAY = 0x8000, WM_NULL = 0x0000, WM_WTSSESSION_CHANGE = 0x02B1;
    const int WTS_SESSION_LOCK = 7, WTS_SESSION_UNLOCK = 8;
    const uint MF_STRING = 0, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 0x0002;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04;
    const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    const uint SND_ASYNC = 0x0001, SND_ALIAS = 0x10000;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr ID_POLL = (IntPtr)1, ID_FADE = (IntPtr)2, ID_PULSE = (IntPtr)3;
    // CMD_EXIT is GlowState.CmdExit: the settings window's Stop posts it too.
    const uint CMD_TEST = 100, CMD_PAUSE = 101, CMD_LOG = 102, CMD_EXIT = GlowState.CmdExit,
               CMD_DISMISS = 104, CMD_SETTINGS = 105, CMD_ROW = 1000;

    // ------------------------------------------------------------- state
    // Defaults, then settings.ini, then the command line, re-read whenever the
    // file's timestamp moves. Grace, TTL and the rest live in here too.
    static GlowConfig _cfg;
    static string[] _argv;
    static DateTime _settingsStamp;
    // Where the hooks leave their markers. Overridable with -StateDir so the
    // tests can run against a throwaway directory: pointing them at the live one
    // meant an interrupted run could leave a blocked marker behind, and blocked
    // markers never expire - so the screen stays lit until someone works out why.
    static string _sd, _logPath;
    static readonly List<Strip> _strips = new List<Strip>();
    static WndProc _wndProc;                       // must outlive the window
    static IntPtr _owner;
    // What is lit (None while dark) and which colour the strips are painted in.
    // The paint outlives the glow so a fade-out keeps its colour.
    static WaitKind _want = WaitKind.None, _shownKind = WaitKind.Blocked;
    static bool _paused;
    static int _alpha, _targetAlpha, _fadeStep = 24;
    static bool _pulsing;
    static int _pulseStart;
    static List<string> _heard;                    // visible waits already announced; null until the first tick
    static int _soundAt = Environment.TickCount - 60000;
    static int _tipCount = -1;
    static readonly List<string> _menuKeys = new List<string>();
    static readonly List<string> _menuLogNames = new List<string>();   // project folders, for the log
    static string _screenSig = "";
    static string _lastError = "";
    static int _errorRepeat;
    static Mutex _mutex;                           // must outlive Main; a local is collectable
    // Away: the workstation is locked, or there has been no input for this long.
    // -AwayTestMs overrides it, for the tests only.
    static uint _awayMs = 120000;
    static bool _locked, _away;
    // Claude Code's own session index: names for the waiting list, and which
    // sessions have died. Re-read every few seconds while anything is waiting.
    static Dictionary<string, ClaudeSessionInfo> _claude = new Dictionary<string, ClaudeSessionInfo>();
    static int _claudeAt;
    static bool _claudeStale = true;

    // ------------------------------------------------------------- strip
    sealed class Strip
    {
        public IntPtr Hwnd, MemDC, HBmp, OldBitmap;
        public int X, Y, W, H, Edge;

        public void Push(byte alpha)
        {
            if (MemDC == IntPtr.Zero) return;
            IntPtr screen = GetDC(IntPtr.Zero);
            POINT dst = new POINT(); dst.X = X; dst.Y = Y;
            POINT src = new POINT();
            SIZE size = new SIZE(); size.cx = W; size.cy = H;
            BLENDFUNCTION bf = new BLENDFUNCTION();
            bf.Op = 0; bf.Flags = 0; bf.Alpha = alpha; bf.Format = 1;   // AC_SRC_ALPHA
            UpdateLayeredWindow(Hwnd, screen, ref dst, ref size, MemDC, ref src, 0, ref bf, ULW_ALPHA);
            ReleaseDC(IntPtr.Zero, screen);
        }

        // A breath frame: the bitmap already on screen, at a new alpha.
        public void Breathe(byte alpha)
        {
            if (MemDC == IntPtr.Zero) return;
            BLENDFUNCTION bf = new BLENDFUNCTION();
            bf.Op = 0; bf.Flags = 0; bf.Alpha = alpha; bf.Format = 1;   // AC_SRC_ALPHA
            UpdateLayeredAlpha(Hwnd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref bf, ULW_ALPHA);
        }

        // Swaps in a freshly drawn bitmap. One per strip at a time, so a colour
        // change costs no memory.
        public void SetBitmap(IntPtr hbmp)
        {
            if (MemDC == IntPtr.Zero) {
                IntPtr screen = GetDC(IntPtr.Zero);
                MemDC = CreateCompatibleDC(screen);
                ReleaseDC(IntPtr.Zero, screen);
                OldBitmap = SelectObject(MemDC, hbmp);
            } else {
                SelectObject(MemDC, hbmp);
                DeleteObject(HBmp);
            }
            HBmp = hbmp;
        }

        public void Raise()
        {
            // The taskbar is WS_EX_TOPMOST too, and among topmost windows the
            // order is by who was raised last. These strips are NOACTIVATE and
            // never activate, so the taskbar sits above them and swallows the
            // bottom band entirely. Re-asserting topmost puts us back on top.
            SetWindowPos(Hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        public void Dispose()
        {
            // GDI handles are not garbage collected, and a monitor hotplug
            // rebuilds every strip.
            if (MemDC != IntPtr.Zero) {
                SelectObject(MemDC, OldBitmap);
                DeleteObject(HBmp);
                DeleteDC(MemDC);
                MemDC = IntPtr.Zero;
            }
            if (Hwnd != IntPtr.Zero) { DestroyWindow(Hwnd); Hwnd = IntPtr.Zero; }
        }
    }

    // -------------------------------------------------------------- main
    [STAThread]
    static int Main(string[] argv)
    {
        _sd = GlowPaths.Resolve(GlowArgs.Value(argv, "statedir"));
        _logPath = GlowPaths.Log(_sd);
        if (GlowArgs.Has(argv, "settings")) return RunSettings(_sd);
        if (GlowArgs.Has(argv, "ensure")) return Ensure(_sd);
        if (GlowArgs.Has(argv, "jump")) return GlowJump.Run(GlowArgs.Value(argv, "jump"));

        // A hook's revival must not undo a deliberate stop. Every other start -
        // login, the Start menu, the installer - is you asking for it, and does.
        bool revived = GlowArgs.Has(argv, "revived");
        if (revived && GlowState.IsStopped(_sd)) return 0;

        bool createdNew;
        // Namespaced by state directory: a test copy on its own directory must
        // not be turned away because the real overlay already holds the mutex.
        _mutex = new Mutex(true, GlowPaths.OverlayMutexName(_sd), out createdNew);
        if (!createdNew) return 0;
        if (!revived) GlowState.ClearStopped(_sd);

        _argv = argv;
        _cfg = LoadConfig();
        uint awayMs;
        if (uint.TryParse(GlowArgs.Value(argv, "awaytestms"), NumberStyles.None, CultureInfo.InvariantCulture, out awayMs)) _awayMs = awayMs;
        Directory.CreateDirectory(GlowPaths.Sessions(_sd));
        try { File.WriteAllText(GlowPaths.Pid(_sd), Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)); } catch { }

        try {
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 1024 * 1024) File.WriteAllText(_logPath, "");
        } catch { }
        Log(string.Format(CultureInfo.InvariantCulture, "start   pid {0}  {1}  (native{2})",
            Process.GetCurrentProcess().Id, Describe(_cfg), revived ? ", revived" : ""));
        Log(string.Format(CultureInfo.InvariantCulture,
            "        grace {0}ms; a finished turn shows for {1}ms, a block stays until dealt with",
            _cfg.GraceMs, _cfg.DoneTtlMs));

        // Per-monitor DPI must be set before any window exists, or strips land in
        // the wrong place on mixed-DPI setups.
        try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }

        _wndProc = new WndProc(Proc);
        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc);
        wc.hInstance = GetModuleHandle(null);
        wc.hCursor = LoadCursor(IntPtr.Zero, 32512);
        wc.lpszClassName = GlowState.OwnerClass;
        RegisterClassEx(ref wc);

        // The settings window finds this one by class, title and pid to post Exit.
        _owner = CreateWindowEx(0, GlowState.OwnerClass, GlowState.OwnerTitle, 0, 0, 0, 0, 0,
                                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        // Lock and unlock arrive as WM_WTSSESSION_CHANGE. Without them a lock
        // still counts as away, once the idle time passes.
        bool wts = WTSRegisterSessionNotification(_owner, 0);   // NOTIFY_FOR_THIS_SESSION

        SyncStrips(true);
        AddTrayIcon();
        SetTimer(_owner, ID_POLL, (uint)_cfg.PollMs, IntPtr.Zero);

        MSG msg;
        while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (wts) WTSUnRegisterSessionNotification(_owner);
        RemoveTrayIcon();
        foreach (Strip s in _strips) s.Dispose();
        Log("stop");
        return 0;
    }

    // Kept out of Main so JIT-compiling Main never resolves a WinForms type:
    // overlay mode must not load System.Windows.Forms at all.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int RunSettings(string sd) { return GlowSettings.Run(sd); }

    // The hooks' self-heal: glow.cmd runs this on every on/done event. It must be
    // cheap when the overlay is up, and it must not resurrect a deliberate stop.
    // The new overlay is created through WMI so it is not a descendant of the
    // hook, which Claude Code may clean up along with its children. Only this
    // path loads System.Management.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Ensure(string sd)
    {
        if (GlowState.IsOverlayRunning(sd) || GlowState.IsStopped(sd)) return 0;
        string exe = Assembly.GetExecutingAssembly().Location;
        string args = "--revived";
        if (!GlowPaths.IsDefault(sd)) args += " -StateDir \"" + sd + "\"";
        try {
            using (ManagementClass mc = new ManagementClass("Win32_Process"))
            using (ManagementBaseObject inp = mc.GetMethodParameters("Create")) {
                inp["CommandLine"] = "\"" + exe + "\" " + args;
                inp["CurrentDirectory"] = Path.GetDirectoryName(exe);
                using (ManagementBaseObject outp = mc.InvokeMethod("Create", inp, null)) {
                    uint rc = Convert.ToUInt32(outp["ReturnValue"], CultureInfo.InvariantCulture);
                    if (rc == 0) return 0;
                    Log("ERROR   ensure: Win32_Process.Create returned " + rc.ToString(CultureInfo.InvariantCulture));
                }
            }
        } catch (Exception ex) {
            Log("ERROR   ensure: " + ex.Message);
        }
        // Through the shell, never UseShellExecute=false: that inherits every
        // handle, and this process holds Claude Code's hook pipes (cmd's start
        // passes them on), so the hook would wait for the overlay to exit.
        // ponytail: the shell route leaves it a child of this process; fine unless
        // Claude Code reaps its hook's descendants.
        try {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = true;
            // Not the hook's directory - your project - which the overlay would
            // otherwise hold open against rename or delete for its whole life.
            psi.WorkingDirectory = Path.GetDirectoryName(exe);
            Process.Start(psi);
        } catch (Exception ex) { Log("ERROR   ensure fallback: " + ex.Message); }
        return 0;
    }

    static GlowConfig LoadConfig()
    {
        // The stamp is taken first: a write that lands mid-read moves it again,
        // and the next tick re-reads.
        _settingsStamp = SettingsStamp();
        GlowConfig c = GlowConfig.Load(GlowPaths.Settings(_sd));
        c.ApplyArgs(_argv);
        // "NaN" parses as a double and survives GlowConfig's clamp. A bad value
        // keeps the default, as every other key does.
        if (double.IsNaN(c.Intensity)) c.Intensity = new GlowConfig().Intensity;
        _fadeStep = FadeStep(c);
        return c;
    }

    static DateTime SettingsStamp()
    {
        try { return File.GetLastWriteTimeUtc(GlowPaths.Settings(_sd)); } catch { return DateTime.MinValue; }
    }

    // Alpha per frame, where 16 is the ID_FADE timer period - the two are one
    // number in two places, and only this line knows it. Change the timer alone
    // and the fade silently stops taking FadeMs.
    static int FadeStep(GlowConfig c) { return Math.Max(1, (int)(255.0 / Math.Max(1.0, c.FadeMs / 16.0))); }

    static string Describe(GlowConfig c)
    {
        return string.Format(CultureInfo.InvariantCulture,
            "blocked {0}  done {1}  intensity {2}  thickness {3}  pulse {4}  sound {5}/{6}  poll {7}ms",
            GlowConfig.Hex(c.BlockedColor), GlowConfig.Hex(c.DoneColor), c.Intensity, c.Thickness,
            c.Pulse ? "on" : "off", c.SoundBlocked ? "on" : "off", c.SoundDone ? "on" : "off", c.PollMs);
    }

    static void ReloadIfChanged()
    {
        if (SettingsStamp() == _settingsStamp) return;
        int poll = _cfg.PollMs;
        _cfg = LoadConfig();
        Log("config  " + Describe(_cfg));
        if (_cfg.PollMs != poll) SetTimer(_owner, ID_POLL, (uint)_cfg.PollMs, IntPtr.Zero);
        // Straight away, not on the every-13th-tick path: you are watching the
        // edges while you drag the slider.
        SyncStrips(true);
        SetTrayIcon();
    }

    // ------------------------------------------------------------ windows
    static string ScreenSignature()
    {
        StringBuilder sb = new StringBuilder();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            delegate (IntPtr hm, IntPtr hdc, ref RECT r, IntPtr d) {
                sb.Append(r.L).Append(',').Append(r.T).Append(',')
                  .Append(r.R - r.L).Append(',').Append(r.B - r.T).Append(';');
                return true;
            }, IntPtr.Zero);
        return sb.ToString();
    }

    static void SyncStrips(bool force)
    {
        string sig = ScreenSignature();
        bool moved = sig != _screenSig;
        if (!force && !moved) return;
        _screenSig = sig;

        // Build the new set before dropping the old, so a lit screen never
        // blinks dark for a frame.
        List<Strip> old = new List<Strip>(_strips);
        _strips.Clear();

        IntPtr inst = GetModuleHandle(null);
        Color color = ColorFor(_shownKind);
        int monitors = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            delegate (IntPtr hm, IntPtr hdc, ref RECT r, IntPtr d) {
                monitors++;
                int w = r.R - r.L, h = r.B - r.T;

                // Scale the band by this monitor's own DPI, so it looks the same
                // size on a high-DPI laptop panel as on the external beside it.
                double scale = 1.0;
                try { uint dx, dy; if (GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx > 0) scale = dx / 96.0; } catch { }
                int t = Math.Max(1, (int)Math.Round(_cfg.Thickness * scale));
                t = Math.Min(t, Math.Max(1, Math.Min(w, h) / 2));

                // Four thin strips, not one full-screen surface. Corners are where
                // two strips overlap and blend brighter, which is what a real edge
                // glow does.
                _strips.Add(MakeStrip(inst, r.L,     r.T,     w, t, 0, color));
                _strips.Add(MakeStrip(inst, r.L,     r.B - t, w, t, 1, color));
                _strips.Add(MakeStrip(inst, r.L,     r.T,     t, h, 2, color));
                _strips.Add(MakeStrip(inst, r.R - t, r.T,     t, h, 3, color));
                return true;
            }, IntPtr.Zero);

        byte a = (byte)DisplayAlpha();
        foreach (Strip s in _strips) { s.Push(a); s.Raise(); }
        foreach (Strip s in old) s.Dispose();
        // A settings change rebuilds too, many times a second while a slider is
        // dragged; only a real layout change is worth a line.
        if (moved) Log(string.Format(CultureInfo.InvariantCulture,
            "screens {0} monitor(s), {1} strips for {2}", monitors, _strips.Count, sig));
    }

    // edge: 0 top, 1 bottom, 2 left, 3 right
    static Strip MakeStrip(IntPtr inst, int x, int y, int w, int h, int edge, Color color)
    {
        Strip s = new Strip();
        s.X = x; s.Y = y; s.W = w; s.H = h; s.Edge = edge;
        s.Hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            GlowState.OwnerClass, "", WS_POPUP | WS_VISIBLE, x, y, w, h, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        Paint(s, color);
        return s;
    }

    static void Paint(Strip s, Color color)
    {
        byte peak = (byte)Math.Round(255 * Math.Max(0.0, Math.Min(1.0, _cfg.Intensity)));
        Color edgeC = Color.FromArgb(peak, color);
        Color midC  = Color.FromArgb((int)(peak * 0.30), color);
        Color zero  = Color.FromArgb(0, color);

        using (Bitmap bmp = new Bitmap(s.W, s.H, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.CompositingMode = CompositingMode.SourceOver;
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                float angle = 0f;
                if (s.Edge == 0) angle = 90f;
                else if (s.Edge == 1) angle = 270f;
                else if (s.Edge == 2) angle = 0f;
                else angle = 180f;
                Band(g, new Rectangle(0, 0, s.W, s.H), edgeC, midC, zero, angle);
            }
            // A zero-alpha background yields the premultiplied ARGB DIB that
            // UpdateLayeredWindow requires; get this wrong and it draws nothing.
            s.SetBitmap(bmp.GetHbitmap(Color.FromArgb(0)));
        }
    }

    static void Band(Graphics g, Rectangle r, Color a, Color m, Color z, float angle)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        // GDI+ mis-samples the last row of a gradient whose brush rectangle
        // exactly matches the filled one, leaving a hairline of the wrong colour.
        Rectangle br = r; br.Inflate(1, 1);
        using (LinearGradientBrush b = new LinearGradientBrush(br, a, z, angle)) {
            ColorBlend cb = new ColorBlend(3);
            cb.Colors    = new Color[] { a, m, z };
            cb.Positions = new float[] { 0f, 0.45f, 1f };
            b.InterpolationColors = cb;
            g.FillRectangle(b, r);
        }
    }

    // --------------------------------------------------------------- glow
    static Color ColorFor(WaitKind k) { return k == WaitKind.Done ? _cfg.DoneColor : _cfg.BlockedColor; }
    static string KindName(WaitKind k) { return k == WaitKind.Done ? "answer ready" : "blocked"; }

    const int FromSessions = 0, FromFlag = 1, FromPreview = 2;

    // The preview (the settings window, while you adjust) beats everything, even
    // a pause: you need to see what you are choosing. Then a pause, then the
    // manual flag, then the sessions themselves, where blocked beats answer ready.
    static WaitKind Wanted(List<WaitingSession> list, bool paused, DateTime now, out int source)
    {
        source = FromPreview;
        WaitKind k = GlowState.ReadPreview(_sd, now);
        if (k != WaitKind.None) return k;
        source = FromSessions;
        if (paused) return WaitKind.None;
        k = GlowState.ReadFlag(_sd);
        if (k != WaitKind.None) { source = FromFlag; return k; }
        foreach (WaitingSession s in list) if (s.Visible && s.Kind > k) k = s.Kind;
        return k;
    }

    static void SetGlow(WaitKind want, int source, List<WaitingSession> list)
    {
        if (want == _want) return;
        WaitKind was = _want;
        _want = want;
        StopPulse();
        if (want == WaitKind.None) {
            Log("glow    off");
            _targetAlpha = 0;
        } else {
            if (want != _shownKind) {
                // Instant: repaint in place at the current alpha, no fade through dark.
                _shownKind = want;
                Color c = ColorFor(want);
                foreach (Strip s in _strips) Paint(s, c);
                PushAll();
            }
            Log((was == WaitKind.None ? "glow    ON   " : "glow    now  ") + KindName(want) + "  " + Who(source, list));
            if (was == WaitKind.None) { foreach (Strip st in _strips) st.Raise(); }
            _targetAlpha = 255;
        }
        SetTimer(_owner, ID_FADE, 16, IntPtr.Zero);
    }

    // The log is meant to be attached to bug reports, and Claude's session names
    // are often written from your prompts. So the log names the project folder
    // (or the key's first 8 characters) and never the session name; the name
    // itself shows only in the window and the tray, which only you see.
    static string LogName(WaitingSession s)
    {
        string p = (s.Project ?? "").TrimEnd('\\', '/');
        int i = p.LastIndexOfAny(new char[] { '\\', '/' });
        string n = i >= 0 ? p.Substring(i + 1) : p;
        return n.Length > 0 ? n : (s.Key.Length > 8 ? s.Key.Substring(0, 8) : s.Key);
    }

    static string Who(int source, List<WaitingSession> list)
    {
        if (source == FromPreview) return "(preview)";
        if (source == FromFlag) return "(manual flag)";
        StringBuilder sb = new StringBuilder("waiting: ");
        bool any = false;
        foreach (WaitingSession s in list) {
            if (!s.Visible) continue;
            if (any) sb.Append(", ");
            sb.Append(LogName(s)).Append(" (").Append(KindName(s.Kind)).Append(')');
            any = true;
        }
        return sb.ToString();
    }

    // What the strips show right now: the fade level, times the breath.
    static int DisplayAlpha()
    {
        if (!_pulsing) return _alpha;
        double t = unchecked(Environment.TickCount - _pulseStart) / (double)_cfg.PulseMs;
        return (int)Math.Round(_alpha * (0.75 + 0.25 * Math.Cos(2 * Math.PI * t)));
    }

    static void PushAll()
    {
        byte a = (byte)DisplayAlpha();
        foreach (Strip s in _strips) s.Push(a);
    }

    static void FadeTick()
    {
        if (_alpha != _targetAlpha) {
            _alpha = _targetAlpha > _alpha
                ? Math.Min(_targetAlpha, _alpha + _fadeStep)
                : Math.Max(_targetAlpha, _alpha - _fadeStep);
            PushAll();
        }
        if (_alpha == _targetAlpha) KillTimer(_owner, ID_FADE);
    }

    // ------------------------------------------------------------- pulse
    // A slow breath while blocked, so "needs you" reads by motion as well as
    // colour. Answer ready stays steady: it only shows for a few seconds. The
    // ~30fps timer exists only while breathing; idle cost is unchanged.
    static void UpdatePulse()
    {
        bool want = _want == WaitKind.Blocked && _cfg.Pulse && _targetAlpha == 255
                    && (_pulsing || _alpha == 255)          // starts once the fade-in lands
                    && AnimationsOn();
        if (want == _pulsing) return;
        if (!want) { StopPulse(); return; }
        _pulsing = true;
        _pulseStart = Environment.TickCount;
        SetTimer(_owner, ID_PULSE, 33, IntPtr.Zero);
    }

    // Folds the breath into the fade level, so whatever comes next - fade out,
    // a colour change, pulse switched off - eases on from where it was.
    static void StopPulse()
    {
        if (!_pulsing) return;
        _alpha = DisplayAlpha();
        _pulsing = false;
        KillTimer(_owner, ID_PULSE);
        SetTimer(_owner, ID_FADE, 16, IntPtr.Zero);
    }

    // Settings > Accessibility > Animation effects. Off means hold still.
    static bool AnimationsOn()
    {
        bool on = true;
        try { if (!SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, ref on, 0)) on = true; } catch { }
        return on;
    }

    // ------------------------------------------------------------- pause
    // A file holding the UTC time it ends, shared with the settings window.
    static bool CheckPause(DateTime now)
    {
        DateTime? until = GlowState.PausedUntil(_sd, now);
        bool paused = until != null, ended = false;
        if (!paused) {
            string p = GlowPaths.Paused(_sd);
            try {
                // Older than a second: an expired pause, not one being written
                // this instant and read back empty.
                if (File.Exists(p) && (now - File.GetLastWriteTimeUtc(p)).TotalMilliseconds > 1000) {
                    GlowState.Resume(_sd);
                    ended = true;
                }
            } catch { }
        }
        if (ended) Log("resumed (pause ended)");
        else if (paused != _paused)
            Log(paused ? "paused  until " + until.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "resumed");
        _paused = paused;
        return paused;
    }

    // ------------------------------------------------------------- sound
    // Once per wait, when it crosses the grace. Several crossing together make
    // one sound. A session that stops waiting and starts again is a new wait.
    // Nothing for the flag or the preview, and nothing while paused.
    static void Sound(List<WaitingSession> list, bool paused)
    {
        List<string> visible = new List<string>();
        WaitKind fresh = WaitKind.None;
        foreach (WaitingSession s in list) {
            if (!s.Visible) continue;
            string id = s.Kind == WaitKind.Done ? s.Key + ".done" : s.Key;
            visible.Add(id);
            if (_heard == null || _heard.Contains(id)) continue;
            bool on = s.Kind == WaitKind.Done ? _cfg.SoundDone : _cfg.SoundBlocked;
            if (on && s.Kind > fresh) fresh = s.Kind;
        }
        // The first tick only learns what was already waiting: restarting the
        // overlay must not announce old news.
        bool first = _heard == null;
        _heard = visible;
        if (first || paused || fresh == WaitKind.None) return;
        int t = Environment.TickCount;
        if (unchecked(t - _soundAt) < 2000) return;
        _soundAt = t;
        // Presentation mode, a full-screen app, quiet hours: the glow still
        // shows, the sound holds.
        if (GlowState.DoNotDisturb()) { Log("sound   skipped (do not disturb)"); return; }
        PlaySound("Notification.Default", IntPtr.Zero, SND_ALIAS | SND_ASYNC);
        Log("sound   " + KindName(fresh));
    }

    // ---------------------------------------------------------- presence
    // A finished turn glows for a few seconds, and if you are not there to see
    // it, it is gone. So while you are away its marker is kept, and when you come
    // back every one kept is re-dated to glow once more. Blocks never expire.
    static void Presence(DateTime now)
    {
        LASTINPUTINFO li = new LASTINPUTINFO();
        li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
        bool idle = GetLastInputInfo(ref li) && unchecked((uint)Environment.TickCount - li.dwTime) >= _awayMs;
        bool away = _locked || idle;
        if (_away && !away) {
            int n = GlowState.ReshowSpent(_sd, _cfg, now);
            if (n > 0) Log(string.Format(CultureInfo.InvariantCulture, "back    re-showing {0} finished turn(s)", n));
        }
        _away = away;
        if (!away) GlowState.SweepSpent(_sd, _cfg, now);
    }

    // ---------------------------------------------------------- sessions
    // While anything waits, re-reads Claude Code's session index every ~5 s -
    // at once when something starts waiting - and drops blocks whose session was
    // killed outright, so never ran SessionEnd. Not every tick: it reads a few
    // small files and opens a process handle per block. True when it re-read,
    // so the caller lists again with the fresh names.
    static bool CheckSessions(List<WaitingSession> list)
    {
        if (list.Count == 0) { _claudeStale = true; return false; }
        if (!_claudeStale && unchecked(Environment.TickCount - _claudeAt) < 5000) return false;
        _claude = ClaudeSessions.Load();
        _claudeAt = Environment.TickCount;
        _claudeStale = false;
        foreach (WaitingSession s in GlowState.SweepDead(list, _claude)) {
            Log("swept   " + LogName(s) + " (session ended without SessionEnd)");
        }
        return true;
    }

    // -------------------------------------------------------------- tick
    static int _tick;

    static void PollTick()
    {
        try {
            ReloadIfChanged();
            // Monitors are hotplugged about once a day, not seven times a second.
            if ((_tick % 13) == 0) SyncStrips(false);
            // Anything that raises itself topmost later - the taskbar
            // reappearing, another overlay - would otherwise cover the bands
            // until the next on/off cycle.
            if (_want != WaitKind.None && (_tick % 13) == 6) { foreach (Strip st in _strips) st.Raise(); }
            _tick++;

            // Nothing here clears a session. Which app is frontmost says nothing
            // about which session you looked at - four Claude tabs in one editor
            // are one process - so a glow can only be cleared by that session
            // getting a prompt, or by you dismissing it.
            DateTime now = DateTime.UtcNow;
            Presence(now);
            List<WaitingSession> list = GlowState.ListSessions(_sd, _cfg, now, _claude);
            if (CheckSessions(list)) list = GlowState.ListSessions(_sd, _cfg, now, _claude);
            bool paused = CheckPause(now);
            Sound(list, paused);
            UpdateTip(list.Count);
            int source;
            WaitKind want = Wanted(list, paused, now, out source);
            SetGlow(want, source, list);
            UpdatePulse();

            if (_errorRepeat > 0) {
                Log(string.Format(CultureInfo.InvariantCulture,
                    "        ...repeated {0} more times, recovered", _errorRepeat));
                _errorRepeat = 0; _lastError = "";
            }
        } catch (Exception ex) {
            LogError(ex.Message);
        }
    }

    // ---------------------------------------------------------------- tray
    static NOTIFYICONDATA _nid;
    static bool _trayAdded;

    static void AddTrayIcon()
    {
        _nid = new NOTIFYICONDATA();
        _nid.cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATA));
        _nid.hWnd = _owner;
        _nid.uID = 1;
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _nid.uCallbackMessage = WM_TRAY;
        _nid.hIcon = DrawDot(_cfg.BlockedColor);
        _tipCount = 0;
        _nid.szTip = Tip(0);
        _trayAdded = Shell_NotifyIcon(NIM_ADD, ref _nid);
    }

    static IntPtr DrawDot(Color c)
    {
        using (Bitmap bmp = new Bitmap(16, 16))
        using (Graphics g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 14, 14);
            return bmp.GetHicon();
        }
    }

    // The dot is the blocked colour, so it follows the settings.
    static void SetTrayIcon()
    {
        if (!_trayAdded) return;
        IntPtr old = _nid.hIcon;
        _nid.hIcon = DrawDot(_cfg.BlockedColor);
        Shell_NotifyIcon(NIM_MODIFY, ref _nid);
        DestroyIcon(old);
    }

    static string Tip(int n) { return "Claude Code Glow · " + n.ToString(CultureInfo.InvariantCulture) + " waiting"; }

    static void UpdateTip(int n)
    {
        if (n == _tipCount || !_trayAdded) return;
        _tipCount = n;
        _nid.szTip = Tip(n);
        Shell_NotifyIcon(NIM_MODIFY, ref _nid);
    }

    static void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        Shell_NotifyIcon(NIM_DELETE, ref _nid);
        _trayAdded = false;
    }

    static string Ago(TimeSpan t)
    {
        int s = (int)t.TotalSeconds;
        if (s < 60) return s.ToString(CultureInfo.InvariantCulture) + "s";
        if (s < 3600) return string.Format(CultureInfo.InvariantCulture, "{0}m {1}s", s / 60, s % 60);
        return string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", s / 3600, s / 60 % 60);
    }

    static void ShowMenu()
    {
        DateTime now = DateTime.UtcNow;
        IntPtr menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, CMD_SETTINGS, "Settings…");
        // One row per waiting session; clicking one dismisses just that one.
        _menuKeys.Clear();
        _menuLogNames.Clear();
        foreach (WaitingSession s in GlowState.ListSessions(_sd, _cfg, now, _claude)) {
            AppendMenu(menu, MF_STRING, CMD_ROW + (uint)_menuKeys.Count,
                s.Name.Replace("&", "&&") + " · " + KindName(s.Kind) + " " + Ago(s.Age));
            _menuKeys.Add(s.Key);
            _menuLogNames.Add(LogName(s));
        }
        AppendMenu(menu, MF_STRING, CMD_DISMISS, "Dismiss all");
        AppendMenu(menu, MF_STRING, CMD_TEST, "Show on screen");
        AppendMenu(menu, MF_STRING, CMD_PAUSE, GlowState.PausedUntil(_sd, now) != null ? "Resume" : "Pause for 1 hour");
        AppendMenu(menu, MF_STRING, CMD_LOG, "Open log");
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        AppendMenu(menu, MF_STRING, CMD_EXIT, "Exit");

        POINT p;
        GetCursorPos(out p);
        // Without these two the menu will not dismiss when you click elsewhere -
        // a documented Shell_NotifyIcon quirk.
        SetForegroundWindow(_owner);
        TrackPopupMenu(menu, TPM_RIGHTBUTTON, p.X, p.Y, 0, _owner, IntPtr.Zero);
        PostMessage(_owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
    }

    static void OnCommand(uint id)
    {
        switch (id) {
            case CMD_SETTINGS:
                try {
                    string args = "--settings";
                    if (!GlowPaths.IsDefault(_sd)) args += " -StateDir \"" + _sd + "\"";
                    ProcessStartInfo psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, args);
                    psi.UseShellExecute = true;          // inherits none of our handles
                    Process.Start(psi);
                } catch (Exception ex) { LogError("settings: " + ex.Message); }
                break;
            case CMD_DISMISS:
                Log("tray    dismissed by hand");
                GlowState.DismissAll(_sd);
                break;
            case CMD_TEST:
                // A preview, as the settings window's Show on screen: it shows
                // even while paused, and expires by itself after ~3 s.
                try { GlowState.TouchPreview(_sd, WaitKind.Blocked); } catch { }
                break;
            case CMD_PAUSE:
                // The next tick sees the file and logs the change.
                try {
                    if (GlowState.PausedUntil(_sd, DateTime.UtcNow) != null) GlowState.Resume(_sd);
                    else GlowState.PauseFor(_sd, TimeSpan.FromHours(1));
                } catch (Exception ex) { LogError("pause: " + ex.Message); }
                break;
            case CMD_LOG:
                try { if (File.Exists(_logPath)) Process.Start("notepad.exe", "\"" + _logPath + "\""); } catch { }
                break;
            case CMD_EXIT:
                // Tray Exit and the window's Stop both land here. Either is you
                // turning it off on purpose, so the hooks must not revive it.
                GlowState.MarkStopped(_sd);
                Log("exit    stopped on purpose (tray Exit or Stop)");
                PostQuitMessage(0);
                break;
            default:
                if (id >= CMD_ROW && id - CMD_ROW < _menuKeys.Count) {
                    // A row is a way back to that session: its window comes to the
                    // front. Dismissing one at a time lives in the settings window.
                    int row = (int)(id - CMD_ROW);
                    string reason;
                    if (GlowJump.Jump(_menuKeys[row], out reason)) Log("jump    " + _menuLogNames[row] + " (" + reason + ")");
                    else Log("jump    " + _menuLogNames[row] + ": " + reason);
                }
                break;
        }
    }

    // ------------------------------------------------------------ wndproc
    static IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg) {
            case WM_TIMER:
                if (w == ID_POLL) { PollTick(); return IntPtr.Zero; }
                if (w == ID_FADE) { FadeTick(); return IntPtr.Zero; }
                if (w == ID_PULSE) { byte a = (byte)DisplayAlpha(); foreach (Strip s in _strips) s.Breathe(a); return IntPtr.Zero; }
                break;
            case WM_TRAY:
                uint ev = (uint)l.ToInt64();
                // Left-click is the quick "yes, I have seen all of it" gesture;
                // right-click opens the menu.
                if (ev == WM_LBUTTONUP) { Log("tray    dismissed by click"); GlowState.DismissAll(_sd); return IntPtr.Zero; }
                if (ev == WM_RBUTTONUP) { ShowMenu(); return IntPtr.Zero; }
                break;
            case WM_COMMAND:
                OnCommand((uint)(w.ToInt64() & 0xFFFF));
                return IntPtr.Zero;
            case WM_WTSSESSION_CHANGE:
                int change = (int)w.ToInt64();
                if (change == WTS_SESSION_LOCK) _locked = true;
                else if (change == WTS_SESSION_UNLOCK) _locked = false;
                return IntPtr.Zero;
            case WM_DISPLAYCHANGE:
                _screenSig = "";                 // rebuild on the next sync tick, once the layout settles
                return IntPtr.Zero;
            case WM_DESTROY:
                // Only the owner window ending means the app is ending. Every
                // strip is destroyed and rebuilt on each monitor layout change,
                // and quitting on those took the overlay down silently every
                // time a display was plugged, unplugged or slept.
                if (h == _owner) PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(h, msg, w, l);
    }

    // ---------------------------------------------------------------- log
    static void Log(string message)
    {
        // Logging must never be the thing that takes the overlay down.
        try {
            File.AppendAllText(_logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + "  " + message + Environment.NewLine);
        } catch { }
    }

    static void LogError(string message)
    {
        // A broken tick repeats several times a second. Collapse repeats or the
        // log becomes the bug.
        if (message == _lastError) { _errorRepeat++; return; }
        if (_errorRepeat > 0)
            Log(string.Format(CultureInfo.InvariantCulture, "        ...previous error repeated {0} more times", _errorRepeat));
        Log("ERROR   " + message);
        _lastError = message;
        _errorRepeat = 0;
    }
}
