//  Glow.cs - the overlay: four layered strips per monitor edge, the tray icon,
//  and the poll of the state dir. Plain Win32: overlay mode must never load
//  System.Windows.Forms, which only --settings pays for.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

// Task Manager's Startup list and Start show these; without them the exe reads
// as junk and gets switched off.
[assembly: AssemblyTitle("Claude Code Glow")]
[assembly: AssemblyProduct("Claude Code Glow")]
[assembly: AssemblyDescription("Screen-edge glow when Claude Code needs you")]
[assembly: AssemblyCompany("claude-glow")]
[assembly: AssemblyVersion(GlowVersion.Text + ".0")]
[assembly: AssemblyFileVersion(GlowVersion.Text + ".0")]
[assembly: AssemblyInformationalVersion(GlowVersion.Text)]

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

    [StructLayout(LayoutKind.Sequential)]
    struct MENUITEMINFO {
        public uint cbSize, fMask, fType, fState, wID;
        public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData, dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data);
    delegate int SetPreferredAppModeFn(int mode);
    delegate void FlushMenuThemesFn();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    // Unicode, to match RegisterClassEx: the ANSI DefWindowProc read the title
    // in WM_NCCREATE as one byte, "c", and nothing could find the window by name.
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint a, uint b, uint remove);
    [DllImport("user32.dll")] static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint ms, uint wake, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindFirstChangeNotification(string path, bool subtree, uint filter);
    [DllImport("kernel32.dll")] static extern bool FindNextChangeNotification(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool FindCloseChangeNotification(IntPtr h);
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
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr menu);
    [DllImport("user32.dll")] static extern bool SetMenuItemInfo(IntPtr menu, uint item, bool byPosition, ref MENUITEMINFO mi);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int i, uint dpi);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32.dll")] static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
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
    const uint MF_STRING = 0, MF_GRAYED = 0x1, MF_SEPARATOR = 0x800, MIIM_BITMAP = 0x80;
    const int SM_CXSMICON = 49;
    const uint TPM_RIGHTBUTTON = 0x0002;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04;
    const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    const uint SND_ASYNC = 0x0001, SND_ALIAS = 0x10000;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr ID_POLL = (IntPtr)1, ID_FADE = (IntPtr)2, ID_PULSE = (IntPtr)3;
    static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
    const uint FILE_NOTIFY_CHANGE_FILE_NAME = 0x1, FILE_NOTIFY_CHANGE_SIZE = 0x8, FILE_NOTIFY_CHANGE_LAST_WRITE = 0x10;
    const uint QS_ALLINPUT = 0x04FF, MWMO_INPUTAVAILABLE = 0x4, PM_REMOVE = 0x1, INFINITE = 0xFFFFFFFF, WAIT_FAILED = 0xFFFFFFFF, WM_QUIT = 0x0012;
    // The settings window's Stop posts CMD_EXIT too.
    const uint CMD_TEST = 100, CMD_PAUSE = 101, CMD_LOG = 102, CMD_EXIT = GlowState.CmdExit,
               CMD_DISMISS = 104, CMD_SETTINGS = 105, CMD_ROW = 1000;

    // ------------------------------------------------------------- state
    static GlowConfig _cfg;
    static string[] _argv;
    static DateTime _settingsStamp;
    static string _sd, _logPath;
    static readonly List<Strip> _strips = new List<Strip>();
    static WndProc _wndProc;                       // must outlive the window
    static IntPtr _owner;
    // _shownKind is the strips' paint, which outlives _want so a fade-out keeps
    // its colour.
    static WaitKind _want = WaitKind.None, _shownKind = WaitKind.Blocked;
    static bool _paused;
    static int _alpha, _targetAlpha, _fadeStep = 24;
    static bool _pulsing;
    static int _pulseStart;
    static List<string> _heard;                    // visible waits already announced; null until the first tick
    static int _soundAt = Environment.TickCount - 60000;
    // Toasts shown and not yet taken back, by WaitId.
    static readonly Dictionary<string, ShownToast> _toasts = new Dictionary<string, ShownToast>();
    static bool _toastFailing;
    static int _tipCount = -1;
    static readonly List<string> _menuKeys = new List<string>();
    static readonly List<string> _menuLogNames = new List<string>();   // project folders, for the log
    static string _screenSig = "";
    static string _lastError = "";
    static int _errorRepeat;
    static Mutex _mutex;                           // must outlive Main; a local is collectable
    // When someone was last at the screen: their last key or mouse input, or an
    // unlock; nothing while locked. -AwayTestMs n counts anyone idle under n ms as
    // still there, so tests without input see the plain TTL.
    static uint _awayMs;
    static bool _locked;
    static DateTime _presentUtc = DateTime.MinValue, _presentBefore = DateTime.MinValue;
    static int _held;
    static Dictionary<string, ClaudeSessionInfo> _claude = new Dictionary<string, ClaudeSessionInfo>();
    static int _claudeAt;
    static bool _claudeStale = true;
    // Quiet: no marker, pause, flag or fresh preview, so only a write to the
    // state dir (which wakes the loop) can change anything. The slow poll is
    // left watching the monitors.
    static bool _watching, _quiet;
    const int IdlePollMs = 2000;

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
            // The taskbar is topmost too, and among topmost windows the last
            // raised wins. NOACTIVATE strips are never raised by activation, so
            // without this the taskbar swallows the bottom band.
            SetWindowPos(Hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        public void Dispose()
        {
            if (MemDC != IntPtr.Zero) {
                SelectObject(MemDC, OldBitmap);
                DeleteObject(HBmp);
                DeleteDC(MemDC);
                MemDC = IntPtr.Zero;
            }
            if (Hwnd != IntPtr.Zero) { DestroyWindow(Hwnd); Hwnd = IntPtr.Zero; }
        }
    }

    sealed class ShownToast { public WaitKind Kind; public string Key, Folder; public DateTime At; }

    // -------------------------------------------------------------- main
    [STAThread]
    static int Main(string[] argv)
    {
        // Any web page can open a claude-glow: link, which runs Glow.exe --uri "%1",
        // and not every caller escapes the quotes in %1: whatever follows the link
        // may be the link's own. So --uri wins, and only what precedes it counts.
        int u = GlowArgs.IndexOf(argv, "uri");
        string uri = u >= 0 && u + 1 < argv.Length ? argv[u + 1] : null;
        if (u >= 0) Array.Resize(ref argv, u);
        _sd = GlowPaths.Resolve(GlowArgs.Value(argv, "statedir"));
        _logPath = GlowPaths.Log(_sd);
        if (u >= 0) return OpenUri(uri);
        if (GlowArgs.Has(argv, "settings")) return RunSettings(_sd);
        if (GlowArgs.Has(argv, "ensure")) return Ensure(_sd);
        if (GlowArgs.Has(argv, "jump")) return GlowJump.Run(GlowArgs.Value(argv, "jump"));
        // Tests only: toasts go to a throwaway app id.
        string toastAppId = GlowArgs.Value(argv, "toastappid");
        if (!string.IsNullOrEmpty(toastAppId)) GlowToast.AppId = toastAppId;

        // A hook's revival must not undo a deliberate stop; any other start does.
        bool revived = GlowArgs.Has(argv, "revived");
        if (revived && GlowState.IsStopped(_sd)) return 0;

        bool createdNew;
        // Named per state dir, so a test copy runs beside the real overlay.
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
        Log(string.Format(CultureInfo.InvariantCulture, "start   v{0}  pid {1}  {2}  (native{3})",
            GlowVersion.Text, Process.GetCurrentProcess().Id, Describe(_cfg), revived ? ", revived" : ""));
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

        // Lock and unlock, as WM_WTSSESSION_CHANGE. Without it a lock counts as
        // away only once the idle time passes.
        bool wts = WTSRegisterSessionNotification(_owner, 0);   // NOTIFY_FOR_THIS_SESSION

        SyncStrips(true);
        AllowDarkMenus();
        AddTrayIcon();

        // FILE_NAME: markers and flags coming and going, settings.ini swapped
        // in. SIZE and LAST_WRITE: a file rewritten in place.
        IntPtr watch = FindFirstChangeNotification(_sd, true,
            FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE);
        _watching = watch != INVALID_HANDLE_VALUE;
        PollTick();
        ArmPoll();

        IntPtr[] waits = { watch };
        MSG msg;
        for (bool quit = false; !quit; ) {
            uint r = MsgWaitForMultipleObjectsEx(_watching ? 1u : 0u, waits, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            if (_watching && r == 0) {
                // Back to the normal poll, not a tick now: this wakes as a file is
                // created, before its writer has written it or let go of it.
                FindNextChangeNotification(watch);
                if (_quiet) { _quiet = false; ArmPoll(); }
            } else if (r == WAIT_FAILED) {
                _watching = _quiet = false;
                ArmPoll();
            }
            while (PeekMessage(out msg, IntPtr.Zero, 0, 0, PM_REMOVE)) {
                if (msg.message == WM_QUIT) { quit = true; break; }
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        if (watch != INVALID_HANDLE_VALUE) FindCloseChangeNotification(watch);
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

    // A clicked toast or any other claude-glow: link. To the session's window if
    // it can, else (session gone, or claude-glow:settings) the settings window.
    static int OpenUri(string uri)
    {
        string key, reason;
        if (GlowToast.ParseUri(uri, out key) == "jump") {
            if (GlowJump.Jump(key, out reason)) { Log("toast   click: jumped (" + reason + ")"); return 0; }
            Log("toast   click: " + reason + "; opening the window instead");
        }
        // Windows let this process take the foreground for the click; pass that
        // on, or the window opens behind whatever you were doing.
        AllowSetForegroundWindow(-1);   // ASFW_ANY
        OpenSettings();
        return 0;
    }

    static void OpenSettings()
    {
        try {
            string args = "--settings";
            if (!GlowPaths.IsDefault(_sd)) args += " -StateDir \"" + _sd + "\"";
            ProcessStartInfo psi = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, args);
            psi.UseShellExecute = true;          // inherits none of our handles
            Process.Start(psi);
        } catch (Exception ex) { LogError("settings: " + ex.Message); }
    }

    // The hooks' self-heal, run on every on/done event: cheap when the overlay is
    // up, and never undoing a deliberate stop. Created through WMI so the overlay
    // is no descendant of the hook, which Claude Code may clean up with its children.
    static int Ensure(string sd)
    {
        if (GlowState.IsOverlayRunning(sd) || GlowState.IsStopped(sd)) return 0;
        string exe = Assembly.GetExecutingAssembly().Location;
        string args = "--revived";
        if (!GlowPaths.IsDefault(sd)) args += " -StateDir \"" + sd + "\"";
        try {
            if (CreateViaWmi(exe, args)) return 0;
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

    // Its own method so that JIT-compiling Ensure doesn't load System.Management
    // when, as nearly always, the overlay is already running.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool CreateViaWmi(string exe, string args)
    {
        using (ManagementClass mc = new ManagementClass("Win32_Process"))
        using (ManagementBaseObject inp = mc.GetMethodParameters("Create")) {
            inp["CommandLine"] = "\"" + exe + "\" " + args;
            inp["CurrentDirectory"] = Path.GetDirectoryName(exe);
            using (ManagementBaseObject outp = mc.InvokeMethod("Create", inp, null)) {
                uint rc = Convert.ToUInt32(outp["ReturnValue"], CultureInfo.InvariantCulture);
                if (rc != 0) Log("ERROR   ensure: Win32_Process.Create returned " + rc.ToString(CultureInfo.InvariantCulture));
                return rc == 0;
            }
        }
    }

    static GlowConfig LoadConfig()
    {
        // The stamp is taken first: a write that lands mid-read moves it again,
        // and the next tick re-reads.
        _settingsStamp = SettingsStamp();
        GlowConfig c = GlowConfig.Load(GlowPaths.Settings(_sd));
        c.ApplyArgs(_argv);
        _fadeStep = FadeStep(c);
        return c;
    }

    static void ArmPoll()
    {
        SetTimer(_owner, ID_POLL, (uint)(_quiet ? Math.Max(_cfg.PollMs, IdlePollMs) : _cfg.PollMs), IntPtr.Zero);
    }

    static DateTime SettingsStamp()
    {
        try { return File.GetLastWriteTimeUtc(GlowPaths.Settings(_sd)); } catch { return DateTime.MinValue; }
    }

    // Alpha per frame. 16 is the ID_FADE period in ms: change one, change both.
    static int FadeStep(GlowConfig c) { return Math.Max(1, (int)(255.0 / Math.Max(1.0, c.FadeMs / 16.0))); }

    static string Describe(GlowConfig c)
    {
        // glow, sound and toast as blocked/answer ready
        return string.Format(CultureInfo.InvariantCulture,
            "blocked {0}  done {1}  intensity {2}  thickness {3}  pulse {4}  glow {5}  sound {6}  toast {7}  poll {8}ms",
            GlowConfig.Hex(c.BlockedColor), GlowConfig.Hex(c.DoneColor), c.Intensity, c.Thickness, OnOff(c.Pulse),
            OnOff(c.GlowBlocked) + "/" + OnOff(c.GlowDone), OnOff(c.SoundBlocked) + "/" + OnOff(c.SoundDone),
            OnOff(c.ToastBlocked) + "/" + OnOff(c.ToastDone), c.PollMs);
    }

    static string OnOff(bool b) { return b ? "on" : "off"; }

    static void ReloadIfChanged()
    {
        if (SettingsStamp() == _settingsStamp) return;
        int poll = _cfg.PollMs;
        _cfg = LoadConfig();
        Log("config  " + Describe(_cfg));
        if (_cfg.PollMs != poll) ArmPoll();
        // At once, not on the monitor cadence: you watch the edges while you drag.
        SyncStrips(true);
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

                double scale = 1.0;
                try { uint dx, dy; if (GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx > 0) scale = dx / 96.0; } catch { }
                int t = Math.Max(1, (int)Math.Round(_cfg.Thickness * scale));
                t = Math.Min(t, Math.Max(1, Math.Min(w, h) / 2));

                // The corners, where two strips overlap, blend brighter, as a real
                // edge glow does.
                _strips.Add(MakeStrip(inst, r.L,     r.T,     w, t, 0, color));
                _strips.Add(MakeStrip(inst, r.L,     r.B - t, w, t, 1, color));
                _strips.Add(MakeStrip(inst, r.L,     r.T,     t, h, 2, color));
                _strips.Add(MakeStrip(inst, r.R - t, r.T,     t, h, 3, color));
                return true;
            }, IntPtr.Zero);

        byte a = (byte)DisplayAlpha();
        foreach (Strip s in _strips) { s.Push(a); s.Raise(); }
        foreach (Strip s in old) s.Dispose();
        // Settings rebuild too, many times a second during a drag: log layouts only.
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

    // Announced: glows, sounds or toasts at all.
    static bool GlowOn(WaitKind k) { return k == WaitKind.Done ? _cfg.GlowDone : _cfg.GlowBlocked; }
    static bool Announced(WaitKind k)
    {
        return k == WaitKind.Done ? _cfg.GlowDone || _cfg.SoundDone || _cfg.ToastDone
                                  : _cfg.GlowBlocked || _cfg.SoundBlocked || _cfg.ToastBlocked;
    }

    // Precedence: the settings window's preview (even over a pause), a pause,
    // the manual flag, then the sessions whose kind glows, blocked first.
    static WaitKind Wanted(List<WaitingSession> list, bool paused, DateTime now, out int source)
    {
        source = FromPreview;
        WaitKind k = GlowState.ReadPreview(_sd, now);
        if (k != WaitKind.None) return k;
        source = FromSessions;
        if (paused) return WaitKind.None;
        k = GlowState.ReadFlag(_sd);
        if (k != WaitKind.None) { source = FromFlag; return k; }
        foreach (WaitingSession s in list) if (s.Visible && GlowOn(s.Kind) && s.Kind > k) k = s.Kind;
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

    // The log goes into bug reports and session names come from your prompts,
    // so it names the project folder (or the key's first 8 chars), never the
    // session; the name shows only in the window and the tray.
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
            if (!s.Visible || !GlowOn(s.Kind)) continue;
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
    // Blocked breathes; answer ready, which lasts seconds, holds steady. The
    // ~30 fps timer runs only while breathing.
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
    static bool CheckPause(DateTime now, out bool present)
    {
        FileInfo p = new FileInfo(GlowPaths.Paused(_sd));
        present = p.Exists;
        DateTime? until = present ? GlowState.PausedUntil(_sd, now) : null;
        bool paused = until != null, ended = false;
        // Older than a second: an expired pause, not one being written this
        // instant and read back empty.
        if (present && !paused && (now - p.LastWriteTimeUtc).TotalMilliseconds > 1000) {
            GlowState.Resume(_sd);
            ended = true;
        }
        if (ended) Log("resumed (pause ended)");
        else if (paused != _paused)
            Log(paused ? "paused  until " + until.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "resumed");
        _paused = paused;
        return paused;
    }

    // ------------------------------------------------------------ alerts
    // Sound and toasts: once per wait, as it crosses the grace, whether or not
    // that kind glows. Waiting again is a new wait. Never for the flag or the
    // preview, nor while paused.
    static string WaitId(WaitingSession s) { return s.Kind == WaitKind.Done ? s.Key + ".done" : s.Key; }

    static void Alerts(List<WaitingSession> list, bool paused, DateTime now)
    {
        List<string> visible = new List<string>();
        List<WaitingSession> fresh = new List<WaitingSession>();
        foreach (WaitingSession s in list) {
            if (!s.Visible) continue;
            visible.Add(WaitId(s));
            if (_heard != null && !_heard.Contains(WaitId(s))) fresh.Add(s);
        }
        // The first tick only learns what was already waiting: restarting the
        // overlay must not announce old news.
        bool first = _heard == null;
        _heard = visible;
        // Taking a toast back is tidying, not an alert, so a pause doesn't hold it.
        ClearToasts(list, fresh, now);
        if (first) {
            // A block that was waiting before this start may carry the last
            // run's toast. Track it, so it still goes once the block does.
            if (_cfg.ToastBlocked) foreach (WaitingSession s in list) if (s.Visible && s.Kind == WaitKind.Blocked) Track(s, LogName(s), now);
            return;
        }
        if (paused || fresh.Count == 0) return;
        Sound(fresh);
        foreach (WaitingSession s in fresh) Toast(s, now);
    }

    // Several waits crossing the grace together make one sound.
    static void Sound(List<WaitingSession> fresh)
    {
        WaitKind loud = WaitKind.None;
        foreach (WaitingSession s in fresh)
            if ((s.Kind == WaitKind.Done ? _cfg.SoundDone : _cfg.SoundBlocked) && s.Kind > loud) loud = s.Kind;
        if (loud == WaitKind.None) return;
        int t = Environment.TickCount;
        if (unchecked(t - _soundAt) < 2000) return;
        _soundAt = t;
        // Presentation mode, a full-screen app, quiet hours: no sound.
        if (GlowState.DoNotDisturb()) { Log("sound   skipped (do not disturb)"); return; }
        PlaySound("Notification.Default", IntPtr.Zero, SND_ALIAS | SND_ASYNC);
        Log("sound   " + KindName(loud));
    }

    // Named by project folder, never the session: toasts show on the lock
    // screen. Windows applies Do Not Disturb to toasts itself.
    static void Toast(WaitingSession s, DateTime now)
    {
        if (!(s.Kind == WaitKind.Done ? _cfg.ToastDone : _cfg.ToastBlocked)) return;
        // An answer re-shown because you were away: its toast is still waiting.
        if (_toasts.ContainsKey(WaitId(s))) return;
        string folder = LogName(s), err;
        if (!GlowToast.Show(s.Kind, folder, s.Key, Path.Combine(_sd, "glow.png"), out err)) {
            // Once, not on every wait, until a toast gets through again.
            if (!_toastFailing) Log("toast   unavailable: " + err);
            _toastFailing = true;
            return;
        }
        _toastFailing = false;
        Track(s, folder, now);
        Log("toast   " + KindName(s.Kind) + " " + folder);
    }

    static void Track(WaitingSession s, string folder, DateTime now)
    {
        ShownToast t = new ShownToast();
        t.Kind = s.Kind; t.Key = s.Key; t.Folder = folder; t.At = now;
        _toasts[WaitId(s)] = t;
    }

    // A blocked toast goes with its block. An answer's toast outlives its
    // few-second marker, to be found in the notification centre, and goes when
    // that session waits again, or after the 12 h Windows keeps it anyway.
    static void ClearToasts(List<WaitingSession> list, List<WaitingSession> fresh, DateTime now)
    {
        if (_toasts.Count == 0) return;
        List<string> gone = new List<string>();
        foreach (KeyValuePair<string, ShownToast> e in _toasts) {
            ShownToast t = e.Value;
            if (t.Kind == WaitKind.Done && (now - t.At).TotalHours >= 12) { gone.Add(e.Key); continue; }
            if (StillApplies(t, list, fresh)) continue;
            GlowToast.Remove(t.Kind, t.Key);
            Log("toast   cleared " + t.Folder);
            gone.Add(e.Key);
        }
        foreach (string id in gone) _toasts.Remove(id);
    }

    static bool StillApplies(ShownToast t, List<WaitingSession> list, List<WaitingSession> fresh)
    {
        if (t.Kind == WaitKind.Blocked) {
            foreach (WaitingSession s in list) if (s.Kind == WaitKind.Blocked && s.Key == t.Key) return true;
            return false;
        }
        // Waiting again: a new marker for that session, still inside its grace.
        // A re-shown answer is dated past the grace, so it doesn't count. With
        // no grace configured, a block crossing it is the only sign.
        foreach (WaitingSession s in list) if (s.Key == t.Key && !s.Visible) return false;
        foreach (WaitingSession s in fresh) if (s.Key == t.Key && s.Kind == WaitKind.Blocked) return false;
        return true;
    }

    // ---------------------------------------------------------- presence
    // A finished turn that lit while nobody was there stays lit (GlowState holds
    // it); once someone is back it is re-dated to glow for one more TTL. Blocks
    // never expire, so need nothing.
    static void Presence(DateTime now)
    {
        if (!_locked) {
            LASTINPUTINFO li = new LASTINPUTINFO();
            li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (GetLastInputInfo(ref li)) {
                uint idle = unchecked((uint)Environment.TickCount - li.dwTime);
                DateTime at = idle < _awayMs ? now : now.AddMilliseconds(-(double)idle);
                if (at > _presentUtc) _presentUtc = at;
            }
        }
        if (_held > 0 && _presentUtc > _presentBefore) {
            int n = GlowState.ReshowSpent(_sd, _cfg, now);
            _presentUtc = now;      // the re-dated turns lit just now, and someone is here
            if (n > 0) Log(string.Format(CultureInfo.InvariantCulture, "back    re-showing {0} finished turn(s)", n));
        }
        _presentBefore = _presentUtc;
    }

    // ---------------------------------------------------------- sessions
    // While anything waits: re-reads Claude Code's session index every ~5 s (at
    // once when waiting starts) and drops blocks whose session was killed without
    // SessionEnd. True when it re-read, so the caller lists again for the names.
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
            // Monitors: every 13th tick (~2 s), every tick while quiet.
            if (_quiet || (_tick % 13) == 0) SyncStrips(false);
            // Anything raised topmost since (the taskbar reappearing, another
            // overlay) would cover the bands until the next on/off.
            if (_want != WaitKind.None && (_tick % 13) == 6) { foreach (Strip st in _strips) st.Raise(); }
            _tick++;

            // Focus never clears a wait: four chat tabs are one editor process, so
            // only the session's next prompt, or a dismiss, does.
            DateTime now = DateTime.UtcNow;
            Presence(now);
            int spent;
            List<WaitingSession> list = GlowState.ListSessions(_sd, _cfg, now, _claude, out spent, _presentUtc);
            if (spent > 0) GlowState.SweepSpent(_sd, _cfg, now, _presentUtc);
            if (CheckSessions(list)) list = GlowState.ListSessions(_sd, _cfg, now, _claude, out spent, _presentUtc);
            _held = 0;
            foreach (WaitingSession s in list)
                if (s.Kind == WaitKind.Done && s.Age.TotalMilliseconds >= (double)_cfg.GraceMs + _cfg.DoneTtlMs) _held++;
            bool pauseFile;
            bool paused = CheckPause(now, out pauseFile);
            Alerts(list, paused, now);
            UpdateTray(list, paused);
            UpdateTip(list.Count);
            int source;
            WaitKind want = Wanted(list, paused, now, out source);
            SetGlow(want, source, list);
            UpdatePulse();

            bool quiet = _watching && list.Count == 0 && spent == 0 && !pauseFile && want == WaitKind.None;
            if (quiet != _quiet) { _quiet = quiet; ArmPoll(); }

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
    // Broadcast when Explorer (re)creates the taskbar. Icons do not survive an
    // Explorer restart, and at login the overlay can start before the tray exists.
    static readonly uint WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");
    // What the icon shows, so it is redrawn only when that changes. Emptied to
    // force a redraw, e.g. after a display change that may have moved the DPI.
    static string _trayState = "";
    static FlushMenuThemesFn _flushMenuThemes;
    // The ring is the brand, so it ignores the colours you pick for the glow.
    static readonly Color Brand = Color.FromArgb(0xFF, 0x73, 0x00), Grey = Color.FromArgb(0x8E, 0x8E, 0x97);

    static void AddTrayIcon()
    {
        _nid = new NOTIFYICONDATA();
        _nid.cbSize = (uint)Marshal.SizeOf(typeof(NOTIFYICONDATA));
        _nid.hWnd = _owner;
        _nid.uID = 1;
        _nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        _nid.uCallbackMessage = WM_TRAY;
        _nid.hIcon = RingIcon(Brand, Color.Empty);
        _trayState = "running";
        _tipCount = 0;
        _nid.szTip = Tip(0);
        _trayAdded = Shell_NotifyIcon(NIM_ADD, ref _nid);
    }

    // The most urgent kind waiting visibly, among the kinds you are told about
    // at all - a kind with glow, sound and toast all off doesn't mark the tray.
    static WaitKind Urgent(List<WaitingSession> list)
    {
        WaitKind k = WaitKind.None;
        foreach (WaitingSession s in list) if (s.Visible && Announced(s.Kind) && s.Kind > k) k = s.Kind;
        return k;
    }

    // Ring: orange while running, grey while paused; a dot of the waiting kind.
    static void UpdateTray(List<WaitingSession> list, bool paused)
    {
        if (!_trayAdded) return;
        WaitKind k = paused ? WaitKind.None : Urgent(list);
        string state = paused ? "paused" : k == WaitKind.None ? "running" : GlowConfig.Hex(ColorFor(k));
        if (state == _trayState) return;
        _trayState = state;
        IntPtr old = _nid.hIcon;
        _nid.hIcon = RingIcon(paused ? Grey : Brand, k == WaitKind.None ? Color.Empty : ColorFor(k));
        Shell_NotifyIcon(NIM_MODIFY, ref _nid);
        DestroyIcon(old);
    }

    static IntPtr RingIcon(Color ring, Color dot)
    {
        using (Bitmap b = Ring(IconSize(), ring, dot)) return b.GetHicon();
    }

    // Drawn at the size shown, not scaled: ring 1/6 of the width thick, dot 1/3.
    static Bitmap Ring(int px, Color ring, Color dot)
    {
        Bitmap b = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(b)) {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float w = Math.Max(1.5f, px / 6f), inset = 0.5f + w / 2;
            using (Pen p = new Pen(ring, w)) g.DrawEllipse(p, inset, inset, px - 2 * inset, px - 2 * inset);
            if (!dot.IsEmpty) {
                float d = px / 3f, o = (px - d) / 2;
                using (SolidBrush br = new SolidBrush(dot)) g.FillEllipse(br, o, o, d, d);
            }
        }
        return b;
    }

    // The small-icon size at the taskbar's own DPI: the tray's icon, and the
    // menu's icons, which open on the same monitor. The per-DPI calls are
    // Windows 10 1607 and later.
    static int IconSize()
    {
        try {
            uint dpi = 0;
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero) dpi = GetDpiForWindow(tray);
            if (dpi == 0) dpi = GetDpiForSystem();
            int n = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
            if (n > 0) return n;
        } catch { }
        return Math.Max(16, GetSystemMetrics(SM_CXSMICON));
    }

    static string Tip(int n) { return "Claude Code Glow \u00B7 " + n.ToString(CultureInfo.InvariantCulture) + " waiting"; }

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
        DestroyIcon(_nid.hIcon);
        _trayAdded = false;
    }

    static string Ago(TimeSpan t)
    {
        int s = (int)t.TotalSeconds;
        if (s < 60) return s.ToString(CultureInfo.InvariantCulture) + "s";
        if (s < 3600) return string.Format(CultureInfo.InvariantCulture, "{0}m {1}s", s / 60, s % 60);
        return string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", s / 3600, s / 60 % 60);
    }

    // ---------------------------------------------------------------- menu
    // Native menus are light unless the app opts in to dark ones, through two
    // uxtheme exports known only by ordinal: 135 SetPreferredAppMode, where
    // AllowDark (1) follows the Windows app theme, and 136 FlushMenuThemes. They
    // first appear in Windows 10 1809 (build 17763); before it the ordinals may
    // be other functions, so nothing is called there and the menu stays light.
    static void AllowDarkMenus()
    {
        try {
            object build = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
            int b;
            if (!int.TryParse(build as string, NumberStyles.None, CultureInfo.InvariantCulture, out b) || b < 17763) return;
            IntPtr ux = LoadLibrary("uxtheme.dll");
            if (ux == IntPtr.Zero) return;
            IntPtr mode = GetProcAddress(ux, (IntPtr)135), flush = GetProcAddress(ux, (IntPtr)136);
            if (mode == IntPtr.Zero || flush == IntPtr.Zero) return;
            ((SetPreferredAppModeFn)Marshal.GetDelegateForFunctionPointer(mode, typeof(SetPreferredAppModeFn)))(1);
            _flushMenuThemes = (FlushMenuThemesFn)Marshal.GetDelegateForFunctionPointer(flush, typeof(FlushMenuThemesFn));
        } catch { }
    }

    static bool AppsDark()
    {
        try {
            object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            return v is int && (int)v == 0;
        } catch { return false; }
    }

    static void ShowMenu()
    {
        DateTime now = DateTime.UtcNow;
        CultureInfo ic = CultureInfo.InvariantCulture;
        List<WaitingSession> list = GlowState.ListSessions(_sd, _cfg, now, _claude);
        DateTime? until = GlowState.PausedUntil(_sd, now);
        WaitKind urgent = until != null ? WaitKind.None : Urgent(list);
        int px = IconSize();
        // Icons in the menu text's own tone: light on the dark menu, dark on the light one.
        Color ink = AppsDark() ? Color.FromArgb(0xE4, 0xE4, 0xE7) : Color.FromArgb(0x3F, 0x3F, 0x46);
        // A theme switch since the last menu is picked up here.
        if (_flushMenuThemes != null) { try { _flushMenuThemes(); } catch { } }

        List<IntPtr> bitmaps = new List<IntPtr>();
        IntPtr menu = CreatePopupMenu();
        Font icons = IconFont(px);
        try {
            string status = until != null ? "Paused until " + until.Value.ToLocalTime().ToString("HH:mm", ic) : "Running";
            using (Bitmap ring = Ring(px, until != null ? Grey : Brand, urgent == WaitKind.None ? Color.Empty : ColorFor(urgent)))
                // Enabled (it opens Settings): disabled, Windows greys the ring too.
                Item(menu, CMD_SETTINGS, MF_STRING, "Claude Code Glow \u00B7 " + status + " \u00B7 " + list.Count.ToString(ic) + " waiting",
                     ring.GetHbitmap(Color.FromArgb(0)), bitmaps);
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            // The tab right-aligns the age.
            _menuKeys.Clear();
            _menuLogNames.Clear();
            if (list.Count > 0) {
                AppendMenu(menu, MF_GRAYED, 0, "Waiting now");
                foreach (WaitingSession s in list) {
                    Item(menu, CMD_ROW + (uint)_menuKeys.Count, MF_STRING, s.Name.Replace("&", "&&") + "\t" + Ago(s.Age),
                         Dot(px, ColorFor(s.Kind)), bitmaps);
                    _menuKeys.Add(s.Key);
                    _menuLogNames.Add(LogName(s));
                }
                AppendMenu(menu, MF_SEPARATOR, 0, null);
            }
            Item(menu, CMD_SETTINGS, MF_STRING, "Settings", Glyph(icons, px, '\uE713', ink), bitmaps);
            Item(menu, CMD_TEST, MF_STRING, "Show on screen", Glyph(icons, px, '\uE7F4', ink), bitmaps);
            if (until != null) Item(menu, CMD_PAUSE, MF_STRING, "Resume", Glyph(icons, px, '\uE768', ink), bitmaps);
            else Item(menu, CMD_PAUSE, MF_STRING, "Pause for 1 hour", Glyph(icons, px, '\uE769', ink), bitmaps);
            Item(menu, CMD_DISMISS, MF_STRING, "Dismiss all", Glyph(icons, px, '\uE894', ink), bitmaps);
            Item(menu, CMD_LOG, MF_STRING, "Open log", Glyph(icons, px, '\uE8A5', ink), bitmaps);
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            Item(menu, CMD_EXIT, MF_STRING, "Exit", Glyph(icons, px, '\uE7E8', ink), bitmaps);

            POINT p;
            GetCursorPos(out p);
            // Without these two the menu will not dismiss when you click elsewhere -
            // a documented Shell_NotifyIcon quirk.
            SetForegroundWindow(_owner);
            TrackPopupMenu(menu, TPM_RIGHTBUTTON, p.X, p.Y, 0, _owner, IntPtr.Zero);
            PostMessage(_owner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        } finally {
            DestroyMenu(menu);
            // The menu never owns its items' bitmaps.
            foreach (IntPtr b in bitmaps) DeleteObject(b);
            if (icons != null) icons.Dispose();
        }
    }

    // A menu item with a picture: a 32-bit premultiplied bitmap, which the
    // themed menu draws with its alpha.
    static void Item(IntPtr menu, uint id, uint flags, string text, IntPtr bmp, List<IntPtr> owned)
    {
        AppendMenu(menu, flags, id, text);
        if (bmp == IntPtr.Zero) return;
        owned.Add(bmp);
        MENUITEMINFO mi = new MENUITEMINFO();
        mi.cbSize = (uint)Marshal.SizeOf(typeof(MENUITEMINFO));
        mi.fMask = MIIM_BITMAP;
        mi.hbmpItem = bmp;
        SetMenuItemInfo(menu, (uint)(GetMenuItemCount(menu) - 1), true, ref mi);
    }

    // Windows 11's icon font, else Windows 10's; null leaves the items bare.
    // Its glyphs fill the em square, so 7/8 of the slot leaves them a margin.
    static Font IconFont(int px)
    {
        foreach (string name in new string[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }) {
            try {
                Font f = new Font(name, px * 7 / 8f, GraphicsUnit.Pixel);
                if (f.Name == name) return f;   // GDI+ substitutes a missing font rather than failing
                f.Dispose();
            } catch (ArgumentException) { }
        }
        return null;
    }

    static IntPtr Glyph(Font font, int px, char glyph, Color ink)
    {
        if (font == null) return IntPtr.Zero;
        using (Bitmap b = new Bitmap(px, px, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(b))
            using (SolidBrush br = new SolidBrush(ink)) {
                g.Clear(Color.Transparent);
                // Greyscale, not ClearType: there is no background to fringe against.
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                // Typographic, at a point: the em square lands exactly there. Laid
                // out in a rectangle instead, the glyph is dropped as not fitting.
                float o = (px - font.Size) / 2;
                g.DrawString(glyph.ToString(), font, br, o, o, StringFormat.GenericTypographic);
            }
            // A zero-alpha background yields a premultiplied ARGB DIB, as for the strips.
            return b.GetHbitmap(Color.FromArgb(0));
        }
    }

    static IntPtr Dot(int px, Color c)
    {
        using (Bitmap b = new Bitmap(px, px, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(b))
            using (SolidBrush br = new SolidBrush(c)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float d = px / 2f, o = (px - d) / 2;
                g.FillEllipse(br, o, o, d, d);
            }
            return b.GetHbitmap(Color.FromArgb(0));
        }
    }

    static void OnCommand(uint id)
    {
        switch (id) {
            case CMD_SETTINGS:
                OpenSettings();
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
                // Tray Exit or the window's Stop: on purpose, so hooks must not revive it.
                GlowState.MarkStopped(_sd);
                Log("exit    stopped on purpose (tray Exit or Stop)");
                PostQuitMessage(0);
                break;
            default:
                if (id >= CMD_ROW && id - CMD_ROW < _menuKeys.Count) {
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
        if (msg == WM_TASKBARCREATED && msg != 0 && h == _owner) {
            if (Shell_NotifyIcon(NIM_ADD, ref _nid)) _trayAdded = true;
            return IntPtr.Zero;
        }
        switch (msg) {
            case WM_TIMER:
                if (w == ID_POLL) { PollTick(); return IntPtr.Zero; }
                if (w == ID_FADE) { FadeTick(); return IntPtr.Zero; }
                if (w == ID_PULSE) { byte a = (byte)DisplayAlpha(); foreach (Strip s in _strips) s.Breathe(a); return IntPtr.Zero; }
                break;
            case WM_TRAY:
                uint ev = (uint)l.ToInt64();
                // Left-click: "seen it all". Right-click: the menu.
                if (ev == WM_LBUTTONUP) { Log("tray    dismissed by click"); GlowState.DismissAll(_sd); return IntPtr.Zero; }
                if (ev == WM_RBUTTONUP) { ShowMenu(); return IntPtr.Zero; }
                break;
            case WM_COMMAND:
                OnCommand((uint)(w.ToInt64() & 0xFFFF));
                return IntPtr.Zero;
            case WM_WTSSESSION_CHANGE:
                int change = (int)w.ToInt64();
                if (change == WTS_SESSION_LOCK) _locked = true;
                else if (change == WTS_SESSION_UNLOCK) { _locked = false; _presentUtc = DateTime.UtcNow; }
                return IntPtr.Zero;
            case WM_DISPLAYCHANGE:
                _screenSig = "";                 // rebuild on the next sync tick, once the layout settles
                _trayState = "";                 // and redraw the tray ring, in case the DPI moved
                return IntPtr.Zero;
            case WM_DESTROY:
                // Only the owner's: every monitor change destroys and rebuilds the strips.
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
        // A broken tick repeats several times a second: collapse the repeats.
        if (message == _lastError) { _errorRepeat++; return; }
        if (_errorRepeat > 0)
            Log(string.Format(CultureInfo.InvariantCulture, "        ...previous error repeated {0} more times", _errorRepeat));
        Log("ERROR   " + message);
        _lastError = message;
        _errorRepeat = 0;
    }
}
