//  Glow.cs - the claude-glow overlay.
//
//  Compiled at install time by the csc.exe that ships with the .NET Framework,
//  so there is no build step for you and no binary for anyone to download. The
//  same compiler already backs Add-Type, so it is present wherever the
//  PowerShell version ran.
//
//  Two decisions account for most of the memory:
//
//    * Pure Win32, not WinForms or WPF. A blank WPF window costs ~90MB before
//      it draws anything.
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
//  dealt with. See GlowWanted.
//
//  Which window is focused is deliberately not consulted. Four chat tabs are one
//  editor process and a terminal in another window is a Claude host too, so
//  "a Claude window is frontmost" says nothing about whether you can see the
//  session that is asking. Earlier versions used it and swallowed signals.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static class Glow
{
    // ---------------------------------------------------------------- interop
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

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
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pd, ref SIZE ps, IntPtr src, ref POINT psrc, int key, ref BLENDFUNCTION bf, int flags);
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
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA d);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dx, out uint dy);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string n);

    const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
              WS_EX_NOACTIVATE = 0x8000000, WS_EX_TOPMOST = 0x8;
    const int WS_POPUP = unchecked((int)0x80000000);
    // WS_VISIBLE at creation, not a later ShowWindow: UpdateLayeredWindow on a
    // hidden window succeeds and draws nothing at all, silently.
    const int WS_VISIBLE = 0x10000000;
    const int ULW_ALPHA = 2;
    const uint WM_DESTROY = 0x0002, WM_TIMER = 0x0113, WM_COMMAND = 0x0111,
               WM_DISPLAYCHANGE = 0x007E, WM_RBUTTONUP = 0x0205, WM_LBUTTONUP = 0x0202,
               WM_TRAY = 0x8000, WM_NULL = 0x0000;
    const uint MF_STRING = 0, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 0x0002;
    const uint NIM_ADD = 0, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr ID_POLL = (IntPtr)1, ID_FADE = (IntPtr)2;
    const uint CMD_TEST = 100, CMD_PAUSE = 101, CMD_LOG = 102, CMD_EXIT = 103, CMD_DISMISS = 104;

    // ------------------------------------------------------------ config
    static Color _color     = ColorTranslator.FromHtml("#FF7300");
    static double _intensity = 0.55;
    static int _thickness   = 42;
    static int _fadeMs      = 180;
    static int _pollMs      = 150;
    // A session must wait this long before it is worth lighting the screen, so
    // that answering straight away never flashes at you.
    static int _graceMs = 3000;
    // How long a finished turn is worth showing. It is an FYI, not a demand:
    // once it has caught your eye it is spent, and an idle tab must not hold the
    // screen. Blocked sessions ignore this and stay until they are dealt with.
    static int _doneTtlMs      = 5000;
    // Where the hooks leave their markers. Overridable so the tests can run
    // against a throwaway directory: pointing them at the live one meant an
    // interrupted run could leave a blocked marker behind, and blocked markers
    // never expire - so the screen stays lit until someone works out why.
    static string _stateDirArg = null;
    // ------------------------------------------------------------- state
    static string _stateDir, _sessionDir, _flagPath, _logPath;
    static readonly List<Strip> _strips = new List<Strip>();
    static WndProc _wndProc;                       // must outlive the window
    static IntPtr _owner;
    static bool _glowOn, _paused;
    static int _alpha, _targetAlpha, _fadeStep = 24;
    static string _screenSig = "";
    static string _lastError = "";
    static int _errorRepeat;
    static Mutex _mutex;                           // must outlive Main; a local is collectable

    // ------------------------------------------------------------- strip
    sealed class Strip
    {
        public IntPtr Hwnd, MemDC, Bitmap, OldBitmap;
        public int X, Y, W, H;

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
                DeleteObject(Bitmap);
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
        ParseArgs(argv);

        bool createdNew;
        // Namespaced by state directory: a test copy on its own directory must
        // not be turned away because the real overlay already holds the mutex.
        string mutexName = "Local\\ClaudeCodeGlow";
        if (!string.IsNullOrEmpty(_stateDirArg)) {
            mutexName += "-" + Math.Abs(_stateDirArg.ToLowerInvariant().GetHashCode())
                                   .ToString(CultureInfo.InvariantCulture);
        }
        _mutex = new Mutex(true, mutexName, out createdNew);
        if (!createdNew) return 0;

        _stateDir   = string.IsNullOrEmpty(_stateDirArg)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-glow")
            : _stateDirArg;
        _sessionDir = Path.Combine(_stateDir, "sessions");
        _flagPath   = Path.Combine(_stateDir, "glow");
        _logPath    = Path.Combine(_stateDir, "claude-glow.log");
        Directory.CreateDirectory(_sessionDir);
        try { File.WriteAllText(Path.Combine(_stateDir, "pid"), System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)); } catch { }

        try {
            if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 1024 * 1024) File.WriteAllText(_logPath, "");
        } catch { }
        Log(string.Format(CultureInfo.InvariantCulture,
            "start   pid {0}  color #{1:X2}{2:X2}{3:X2}  intensity {4}  thickness {5}  poll {6}ms  (native)",
            System.Diagnostics.Process.GetCurrentProcess().Id, _color.R, _color.G, _color.B, _intensity, _thickness, _pollMs));
        Log(string.Format(CultureInfo.InvariantCulture,
            "        grace {0}ms; a finished turn shows for {1}ms, a block stays until dealt with",
            _graceMs, _doneTtlMs));

        // Per-monitor DPI must be set before any window exists, or strips land in
        // the wrong place on mixed-DPI setups.
        try { SetProcessDpiAwarenessContext((IntPtr)(-4)); } catch { }

        // Alpha per frame, where 16 is the ID_FADE timer period below - the two
        // are one number in two places, and only this line knows it. Change the
        // timer alone and the fade silently stops taking _fadeMs.
        _fadeStep = Math.Max(1, (int)(255.0 / Math.Max(1.0, _fadeMs / 16.0)));

        _wndProc = new WndProc(Proc);
        WNDCLASSEX wc = new WNDCLASSEX();
        wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
        wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc);
        wc.hInstance = GetModuleHandle(null);
        wc.hCursor = LoadCursor(IntPtr.Zero, 32512);
        wc.lpszClassName = "ClaudeGlowWnd";
        RegisterClassEx(ref wc);

        _owner = CreateWindowEx(0, "ClaudeGlowWnd", "claude-glow", 0, 0, 0, 0, 0,
                                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        SyncStrips();
        AddTrayIcon();
        SetTimer(_owner, ID_POLL, (uint)_pollMs, IntPtr.Zero);

        MSG msg;
        while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        RemoveTrayIcon();
        foreach (Strip s in _strips) s.Dispose();
        Log("stop");
        return 0;
    }

    static void ParseArgs(string[] a)
    {
        // Every failure here keeps the default and says nothing. A typo in the
        // installer's argument list must not stop the overlay from starting -
        // a slightly wrong colour is better than no glow and no window to
        // report it from. Length - 1 because a trailing flag has no value.
        for (int i = 0; i < a.Length - 1; i++) {
            string k = a[i].TrimStart('-', '/').ToLowerInvariant();
            string v = a[i + 1];
            try {
                switch (k) {
                    case "color":     _color = ColorTranslator.FromHtml(v); i++; break;
                    case "intensity": _intensity = double.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "thickness": _thickness = int.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "fadems":    _fadeMs = int.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "pollms":    _pollMs = Math.Max(30, int.Parse(v, CultureInfo.InvariantCulture)); i++; break;
                    case "gracems":        _graceMs = Math.Max(0, int.Parse(v, CultureInfo.InvariantCulture)); i++; break;
                    case "donettlms":      _doneTtlMs = Math.Max(0, int.Parse(v, CultureInfo.InvariantCulture)); i++; break;
                    case "statedir":       _stateDirArg = v; i++; break;
                }
            } catch { }
        }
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

    static void SyncStrips()
    {
        string sig = ScreenSignature();
        if (sig == _screenSig) return;
        _screenSig = sig;

        foreach (Strip s in _strips) s.Dispose();
        _strips.Clear();

        IntPtr inst = GetModuleHandle(null);
        int monitors = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            delegate (IntPtr hm, IntPtr hdc, ref RECT r, IntPtr d) {
                monitors++;
                int w = r.R - r.L, h = r.B - r.T;

                // Scale the band by this monitor's own DPI, so it looks the same
                // size on a high-DPI laptop panel as on the external beside it.
                double scale = 1.0;
                try { uint dx, dy; if (GetDpiForMonitor(hm, 0, out dx, out dy) == 0 && dx > 0) scale = dx / 96.0; } catch { }
                int t = Math.Max(1, (int)Math.Round(_thickness * scale));
                t = Math.Min(t, Math.Max(1, Math.Min(w, h) / 2));

                // Four thin strips, not one full-screen surface. Corners are where
                // two strips overlap and blend brighter, which is what a real edge
                // glow does.
                _strips.Add(MakeStrip(inst, r.L,         r.T,         w, t, t, 0));
                _strips.Add(MakeStrip(inst, r.L,         r.B - t,     w, t, t, 1));
                _strips.Add(MakeStrip(inst, r.L,         r.T,         t, h, t, 2));
                _strips.Add(MakeStrip(inst, r.R - t,     r.T,         t, h, t, 3));
                return true;
            }, IntPtr.Zero);

        byte a = (byte)_alpha;
        foreach (Strip s in _strips) { s.Push(a); s.Raise(); }
        Log(string.Format(CultureInfo.InvariantCulture,
            "screens {0} monitor(s), {1} strips for {2}", monitors, _strips.Count, sig));
    }

    // edge: 0 top, 1 bottom, 2 left, 3 right
    static Strip MakeStrip(IntPtr inst, int x, int y, int w, int h, int t, int edge)
    {
        Strip s = new Strip();
        s.X = x; s.Y = y; s.W = w; s.H = h;
        s.Hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            "ClaudeGlowWnd", "", WS_POPUP | WS_VISIBLE, x, y, w, h, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);

        byte peak = (byte)Math.Round(255 * Math.Max(0.0, Math.Min(1.0, _intensity)));
        Color edgeC = Color.FromArgb(peak, _color);
        Color midC  = Color.FromArgb((int)(peak * 0.30), _color);
        Color zero  = Color.FromArgb(0, _color);

        using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.CompositingMode = CompositingMode.SourceOver;
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                float angle = 0f;
                if (edge == 0) angle = 90f;
                else if (edge == 1) angle = 270f;
                else if (edge == 2) angle = 0f;
                else angle = 180f;
                Band(g, new Rectangle(0, 0, w, h), edgeC, midC, zero, angle);
            }
            IntPtr screen = GetDC(IntPtr.Zero);
            s.MemDC = CreateCompatibleDC(screen);
            // A zero-alpha background yields the premultiplied ARGB DIB that
            // UpdateLayeredWindow requires; get this wrong and it draws nothing.
            s.Bitmap = bmp.GetHbitmap(Color.FromArgb(0));
            s.OldBitmap = SelectObject(s.MemDC, s.Bitmap);
            ReleaseDC(IntPtr.Zero, screen);
        }
        return s;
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
    static bool GlowWanted()
    {
        if (_paused) return false;
        // The manual flag is a deliberate test, so it lights up at once.
        try { if (File.Exists(_flagPath)) return true; } catch { }

        DateTime now = DateTime.UtcNow;
        bool wanted = false;
        List<string> spent = null;

        try {
            foreach (string f in Directory.EnumerateFiles(_sessionDir)) {
                double age;
                // The launcher writes the file the moment the session starts
                // waiting, so its timestamp is how long it has been waiting.
                try { age = (now - File.GetLastWriteTimeUtc(f)).TotalMilliseconds; } catch { continue; }
                if (age < _graceMs) continue;

                if (!f.EndsWith(".done", StringComparison.OrdinalIgnoreCase)) {
                    wanted = true;              // blocked: holds the screen
                    continue;
                }
                if (age < _graceMs + _doneTtlMs) { wanted = true; continue; }

                // A finished turn you did not come back for. Drop it, or an idle
                // tab would keep the directory non-empty forever.
                if (spent == null) spent = new List<string>();
                spent.Add(f);
            }
        } catch { }

        if (spent != null) foreach (string f in spent) { try { File.Delete(f); } catch { } }
        return wanted;
    }

    static void ClearFlags()
    {
        // Only ever called because you asked for it from the tray. It clears
        // every waiting session at once, which also sweeps up files left by a
        // session that died before its SessionEnd hook could run.
        try { if (File.Exists(_flagPath)) File.Delete(_flagPath); } catch { }
        try { foreach (string f in Directory.GetFiles(_sessionDir)) { try { File.Delete(f); } catch { } } } catch { }
    }

    static void SetGlow(bool on)
    {
        if (_glowOn == on) return;
        _glowOn = on;
        if (on) {
            string who = "(manual flag)";
            try {
                string[] f = Directory.GetFiles(_sessionDir);
                if (f.Length > 0) {
                    string[] names = new string[f.Length];
                    for (int i = 0; i < f.Length; i++) {
                        string n = Path.GetFileName(f[i]);
                        names[i] = n.EndsWith(".done", StringComparison.OrdinalIgnoreCase)
                            ? Path.GetFileNameWithoutExtension(n) + " (answer ready)"
                            : n + " (blocked)";
                    }
                    who = string.Join(", ", names);
                }
            } catch { }
            Log("glow    ON   waiting: " + who);
        } else {
            Log("glow    off");
        }
        if (on) { foreach (Strip st in _strips) st.Raise(); }
        _targetAlpha = on ? 255 : 0;
        SetTimer(_owner, ID_FADE, 16, IntPtr.Zero);
    }

    static void FadeTick()
    {
        if (_alpha == _targetAlpha) { KillTimer(_owner, ID_FADE); return; }
        _alpha = _targetAlpha > _alpha
            ? Math.Min(_targetAlpha, _alpha + _fadeStep)
            : Math.Max(_targetAlpha, _alpha - _fadeStep);
        byte a = (byte)_alpha;
        foreach (Strip s in _strips) s.Push(a);
        if (_alpha == _targetAlpha) KillTimer(_owner, ID_FADE);
    }

    static int _tick;

    static void PollTick()
    {
        try {
            // Monitors are hotplugged about once a day, not seven times a second.
            if ((_tick % 13) == 0) SyncStrips();
            // Anything that raises itself topmost later - the taskbar
            // reappearing, another overlay - would otherwise cover the bands
            // until the next on/off cycle.
            if (_glowOn && (_tick % 13) == 6) { foreach (Strip st in _strips) st.Raise(); }
            _tick++;

            // Nothing here clears anything. Which app is frontmost says nothing
            // about which session you looked at - four Claude tabs in one editor
            // are one process - so a glow can only be cleared by that session
            // getting a prompt, or by you dismissing it from the tray.
            SetGlow(GlowWanted());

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
        using (Bitmap bmp = new Bitmap(16, 16))
        using (Graphics g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (SolidBrush b = new SolidBrush(_color)) g.FillEllipse(b, 1, 1, 14, 14);
            _nid.hIcon = bmp.GetHicon();
        }
        _nid.szTip = "claude-glow — left-click to dismiss";
        _trayAdded = Shell_NotifyIcon(NIM_ADD, ref _nid);
    }

    static void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        Shell_NotifyIcon(NIM_DELETE, ref _nid);
        _trayAdded = false;
    }

    static void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, CMD_DISMISS, "Dismiss all");
        AppendMenu(menu, MF_STRING, CMD_TEST, "Test glow");
        AppendMenu(menu, MF_STRING, CMD_PAUSE, _paused ? "Resume" : "Pause");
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
            case CMD_DISMISS:
                Log("tray    dismissed by hand");
                ClearFlags();
                break;
            case CMD_TEST:
                try { File.WriteAllText(_flagPath, ""); } catch { }
                break;
            case CMD_PAUSE:
                _paused = !_paused;
                Log("tray    " + (_paused ? "paused" : "resumed"));
                break;
            case CMD_LOG:
                try { if (File.Exists(_logPath)) System.Diagnostics.Process.Start("notepad.exe", "\"" + _logPath + "\""); } catch { }
                break;
            case CMD_EXIT:
                Log("exit    from tray menu");
                PostQuitMessage(0);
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
                break;
            case WM_TRAY:
                uint ev = (uint)l.ToInt64();
                // Left-click is the quick "yes, I have seen all of it" gesture;
                // right-click opens the menu.
                if (ev == WM_LBUTTONUP) { Log("tray    dismissed by click"); ClearFlags(); return IntPtr.Zero; }
                if (ev == WM_RBUTTONUP) { ShowMenu(); return IntPtr.Zero; }
                break;
            case WM_COMMAND:
                OnCommand((uint)(w.ToInt64() & 0xFFFF));
                return IntPtr.Zero;
            case WM_DISPLAYCHANGE:
                _screenSig = "";                 // force a rebuild on the next tick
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
