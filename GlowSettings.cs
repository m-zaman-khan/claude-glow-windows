//  GlowSettings.cs - the settings window, opened by Glow.exe --settings.
//
//  One fixed-size WinForms window, custom-painted on Windows 11 Acrylic glass,
//  with solid colours where glass is unavailable and system colours in High
//  Contrast. Every state change goes through GlowShared: settings.ini, the
//  preview / paused / stopped markers, and the overlay's mutex and pid. Nothing
//  stays resident: closing the window ends the process.
//
//  Painting: each control renders the window's backdrop under itself, then its
//  own visuals, into a 32bpp premultiplied buffer, and copies that to the screen
//  with SourceCopy so the alpha reaches DWM. Text is GDI+ greyscale-antialiased
//  on glass, because ClearType cannot render onto a transparent surface.
//
//  Every type lives inside GlowSettings so nothing can collide with Glow.cs.
//  C# 5 only: this is compiled by the csc.exe that ships with Windows.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class GlowSettings
{
    const string StartupLink = "Claude Code Glow.lnk";
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    internal static int Run(string stateDir)
    {
        SetDpiAwareness();
        bool created;
        using (Mutex one = new Mutex(true, GlowPaths.SettingsMutexName(stateDir), out created)) {
            if (!created) { BringToFront(stateDir); return 0; }
            Application.EnableVisualStyles();
            try { Application.SetCompatibleTextRenderingDefault(false); } catch (InvalidOperationException) { }
            Application.Run(new Window(stateDir));
            one.ReleaseMutex();
        }
        return 0;
    }

    // Per-monitor v2 before any window exists. If the process already chose
    // (Glow.cs may have), make this thread per-monitor anyway.
    static void SetDpiAwareness()
    {
        try {
            if (!N.SetProcessDpiAwarenessContext((IntPtr)(-4))) N.SetThreadDpiAwarenessContext((IntPtr)(-4));
            return;
        } catch (EntryPointNotFoundException) { }
        try { N.SetProcessDpiAwareness(2); } catch (Exception) { }     // Windows 8.1 / early 10
    }

    // The running window tags itself with a window property named after its
    // mutex, so a second launch finds the right one even when test windows on
    // other state dirs share the title.
    static void BringToFront(string sd)
    {
        string prop = GlowPaths.SettingsMutexName(sd);
        for (int i = 0; i < 30; i++) {          // the first one may still be opening
            IntPtr found = IntPtr.Zero;
            N.EnumWindows(delegate (IntPtr h, IntPtr l) {
                if (N.GetProp(h, prop) == IntPtr.Zero) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) {
                if (N.IsIconic(found)) N.ShowWindow(found, 9 /* SW_RESTORE */);
                N.SetForegroundWindow(found);
                return;
            }
            Thread.Sleep(100);
        }
    }

    // ------------------------------------------------------ start with Windows
    // On = our shortcut is in the Startup folder, points at this exe, and is not
    // switched off in StartupApproved (Task Manager's toggle: odd first byte).
    // The folder and key are parameters so the test can use scratch ones.
    internal static bool StartWithWindows(string exe, string startupDir, string approvedKey)
    {
        string lnk = Path.Combine(startupDir, StartupLink);
        if (!File.Exists(lnk)) return false;
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        try {
            object sc = Com(shell, "CreateShortcut", lnk);
            string target = Convert.ToString(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null));
            Marshal.FinalReleaseComObject(sc);
            if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase)) return false;
        } catch (Exception) {
            return false;
        } finally { Marshal.FinalReleaseComObject(shell); }
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(approvedKey)) {
            byte[] v = k == null ? null : k.GetValue(StartupLink) as byte[];
            return v == null || v.Length == 0 || (v[0] & 1) == 0;
        }
    }

    internal static void SetStartWithWindows(bool on, string exe, string sd, string startupDir, string approvedKey)
    {
        string lnk = Path.Combine(startupDir, StartupLink);
        if (!on) { File.Delete(lnk); return; }
        Directory.CreateDirectory(startupDir);
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        try {
            object sc = Com(shell, "CreateShortcut", lnk);
            ComSet(sc, "TargetPath", exe);
            ComSet(sc, "Arguments", GlowPaths.IsDefault(sd) ? "" : "-StateDir \"" + sd.TrimEnd('\\') + "\"");
            ComSet(sc, "WorkingDirectory", Path.GetDirectoryName(exe));
            ComSet(sc, "Description", "Screen-edge glow when Claude Code needs you");
            ComSet(sc, "IconLocation", exe + ",0");
            Com(sc, "Save");
            Marshal.FinalReleaseComObject(sc);
        } finally { Marshal.FinalReleaseComObject(shell); }
        // Enabled. 03 here is exactly what switched the glow off in October.
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(approvedKey))
            k.SetValue(StartupLink, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
    }

    static object Com(object o, string method, params object[] args)
    {
        return o.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, o, args);
    }

    static void ComSet(object o, string prop, object value)
    {
        o.GetType().InvokeMember(prop, BindingFlags.SetProperty, null, o, new object[] { value });
    }

    // ------------------------------------------------------------- drawing kit
    static int Px(float v) { return (int)Math.Floor(v + 0.5f); }

    static Color Rgb(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }
    static Color Rgba(int rgb, double a) { return Color.FromArgb((int)Math.Round(a * 255), Rgb(rgb)); }

    static Color Fade(Color c, float k)
    {
        k = Math.Max(0f, Math.Min(1f, k));
        return Color.FromArgb((int)Math.Round(c.A * k), c);
    }

    static Color Mix(Color a, Color b, float t)
    {
        if (t <= 0) return a;
        if (t >= 1) return b;
        return Color.FromArgb(Lerp(a.A, b.A, t), Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t));
    }

    static int Lerp(int x, int y, float t) { return (int)Math.Round(x + (y - x) * t); }

    static GraphicsPath Round(RectangleF r, float rad)
    {
        GraphicsPath p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d < 1) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Fill(Graphics g, Color c, Rectangle r)
    {
        if (c.A == 0 || r.Width <= 0 || r.Height <= 0) return;
        using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, r);
    }

    static void FillRound(Graphics g, Color c, RectangleF r, float rad)
    {
        if (c.A == 0 || r.Width <= 0 || r.Height <= 0) return;
        using (GraphicsPath p = Round(r, rad))
        using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
    }

    // A stroke that stays inside r, like CSS's inset 0 0 0 Npx.
    static void StrokeRound(Graphics g, Color c, RectangleF r, float rad, float w)
    {
        if (c.A == 0) return;
        RectangleF i = RectangleF.Inflate(r, -w / 2, -w / 2);
        using (GraphicsPath p = Round(i, Math.Max(0, rad - w / 2)))
        using (Pen pen = new Pen(c, w)) g.DrawPath(pen, p);
    }

    // CSS inset 0 1px 0: a highlight band along the top inside edge.
    static void TopEdge(Graphics g, Color c, RectangleF r, float rad, float px)
    {
        if (c.A == 0) return;
        using (GraphicsPath outer = Round(r, rad))
        using (GraphicsPath lower = Round(new RectangleF(r.X, r.Y + px, r.Width, r.Height), rad))
        using (Region band = new Region(outer))
        using (SolidBrush b = new SolidBrush(c)) {
            band.Exclude(lower);
            g.FillRegion(b, band);
        }
    }

    static void Dot(Graphics g, Color c, float cx, float cy, float r)
    {
        if (c.A == 0) return;
        using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, cx - r, cy - r, 2 * r, 2 * r);
    }

    static void Circle(Graphics g, Color c, float cx, float cy, float r, float w)
    {
        if (c.A == 0) return;
        using (Pen p = new Pen(c, w)) g.DrawEllipse(p, cx - r, cy - r, 2 * r, 2 * r);
    }

    static void DrawText(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v)
    {
        if (string.IsNullOrEmpty(s) || c.A == 0) return;
        using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone())
        using (SolidBrush b = new SolidBrush(c)) {
            sf.Alignment = h;
            sf.LineAlignment = v;
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            g.DrawString(s, f, b, r, sf);
        }
    }

    static string Hm(DateTime utc) { return utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture); }

    static int ColorRef(Color c) { return (c.B << 16) | (c.G << 8) | c.R; }

    static string Age(TimeSpan a)
    {
        int s = Math.Max(0, (int)a.TotalSeconds);
        if (s < 60) return s + "s";
        if (s < 3600) return (s / 60) + "m " + (s % 60) + "s";
        return (s / 3600) + "h " + (s / 60 % 60) + "m";
    }

    enum St { None, Stopped, Starting, Running, Paused }

    // ------------------------------------------------------------------ colours
    // Spec 13: zinc neutrals, one accent, two text tones per theme. The glow
    // colours are data and never come from here.
    sealed class Palette
    {
        internal bool Dark, Glass, HC;
        internal Color Base, Pane, Line, Text, Muted, Dim, Fill, FillOn, SelText, Hi, Track, Off, Knob, KnobOn,
                       Hover, Error, Screen, Accent, OnAccent, Focus, FocusGap, ChipOn, ChipEdge, ChipText;

        internal static Palette Make(bool dark, bool glass, bool hc)
        {
            Palette p = new Palette();
            p.Dark = dark; p.Glass = glass; p.HC = hc;
            p.Accent = Rgb(0xE0782F); p.OnAccent = Rgb(0x1A0D04); p.Focus = p.Accent;
            p.KnobOn = Rgb(0xFFF8F2); p.Screen = Rgb(0x141417);
            p.ChipOn = Rgba(0xE0782F, .22); p.ChipEdge = Rgba(0xE0782F, .55);
            if (hc) {
                Color win = SystemColors.Window, txt = SystemColors.WindowText;
                p.Base = p.Pane = p.Fill = p.Off = p.FocusGap = win;
                p.Text = p.Muted = p.Error = p.Line = p.Knob = p.Focus = txt;
                p.Dim = p.Track = SystemColors.GrayText;
                p.FillOn = p.Accent = p.ChipOn = p.ChipEdge = SystemColors.Highlight;
                p.SelText = p.OnAccent = p.KnobOn = p.ChipText = SystemColors.HighlightText;
                p.Hi = Color.Transparent;
                p.Hover = Fade(SystemColors.Highlight, .35f);
                return p;
            }
            // Text tones: labels near-white / near-black, hints a bright grey, so
            // labels lead and hints support. Both still clear 4.5:1 over the worst backdrop (D4D4D8 ~6.4:1).
            if (dark) {
                p.Text = Rgb(0xFAFAFA); p.Muted = Rgb(0xD4D4D8); p.Dim = Rgb(0x8E8E97);
                p.Base = glass ? Rgba(0x18181C, .80) : Rgb(0x0B0B0D);
                p.Pane = glass ? Rgba(0xFFFFFF, .035) : Rgb(0x111114);
                p.Line = Rgba(0xFFFFFF, .09); p.Hi = Rgba(0xFFFFFF, .10);
                p.Fill = Rgba(0xFFFFFF, .06); p.FillOn = Rgba(0xFFFFFF, .13); p.Track = Rgba(0xFFFFFF, .16);
                p.Off = Rgba(0xFFFFFF, .20); p.Knob = Rgb(0xFAFAFA); p.Hover = Rgba(0xFFFFFF, .07);
                p.Error = Rgb(0xFFA3A3); p.FocusGap = Rgba(0x141418, .9);
            } else {
                p.Text = Rgb(0x18181B); p.Muted = Rgb(0x3F3F46); p.Dim = Rgb(0x8A8A93);
                p.Base = glass ? Rgba(0xF6F6F8, .78) : Rgb(0xFAFAFA);
                p.Pane = glass ? Rgba(0xFFFFFF, .40) : Rgb(0xF2F2F4);
                p.Line = Rgba(0x000000, .09); p.Hi = Rgba(0xFFFFFF, .70);
                p.Fill = Rgba(0xFFFFFF, .55); p.FillOn = Rgba(0xFFFFFF, .95); p.Track = Rgba(0x000000, .12);
                p.Off = Rgba(0x000000, .16); p.Knob = Rgb(0xFFFFFF); p.Hover = Rgba(0x000000, .05);
                p.Error = Rgb(0x8F1D12); p.Screen = Rgb(0x1C1C20); p.FocusGap = Rgba(0xFFFFFF, .9);
            }
            p.SelText = p.ChipText = p.Text;
            return p;
        }
    }

    // ----------------------------------------------------------------- fonts
    // Windows 11 fonts first, Windows 10 ones after. Sizes are CSS px, scaled.
    // The type scale: section titles 15 semibold display,
    // labels 14 semibold, hints 13 regular, numbers 12.5 mono. Buttons keep a
    // 13 semibold; the rest are icons.
    sealed class Fonts : IDisposable
    {
        internal readonly Font Title, Label, Button, Hint, HintLink, Mono, Ic9, Ic10, Ic12, Ic13;

        internal Fonts(float s)
        {
            string[] display = { "Segoe UI Variable Display Semib", "Segoe UI Semibold" };
            string[] text    = { "Segoe UI Variable Text", "Segoe UI" };
            string[] strong  = { "Segoe UI Variable Text Semibold", "Segoe UI Semibold" };
            string[] mono    = { "Cascadia Mono", "Consolas" };
            string[] icons   = { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
            Title = Make(display, 15 * s);
            Label = Make(strong, 14 * s); Button = Make(strong, 13 * s);
            Hint = Make(text, 13 * s); HintLink = new Font(Hint, FontStyle.Underline);
            Mono = Make(mono, 12.5f * s);
            Ic9 = Make(icons, 9 * s); Ic10 = Make(icons, 10 * s); Ic12 = Make(icons, 12 * s); Ic13 = Make(icons, 13 * s);
        }

        // A missing family silently becomes Microsoft Sans Serif, so check the name.
        static Font Make(string[] names, float px)
        {
            foreach (string n in names) {
                Font f = new Font(n, px, FontStyle.Regular, GraphicsUnit.Pixel);
                if (string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)) return f;
                f.Dispose();
            }
            return new Font(FontFamily.GenericSansSerif, px, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        public void Dispose()
        {
            foreach (Font f in new Font[] { Title, Label, Button, Hint, HintLink, Mono, Ic9, Ic10, Ic12, Ic13 }) f.Dispose();
        }
    }

    // ------------------------------------------------------------------ window
    sealed class Window : Form
    {
        internal readonly string Sd;
        internal GlowConfig Cfg;
        internal Palette Pal;
        internal Fonts F;
        internal float S = 1;
        internal bool Motion = true;
        internal WaitKind PreviewKind = WaitKind.Blocked;
        internal readonly ToolTip Tips = new ToolTip();

        // One animation timer, running only while something moves.
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
        readonly List<GlassControl> animating = new List<GlassControl>();
        static readonly Stopwatch Clock = Stopwatch.StartNew();
        internal static double Now() { return Clock.Elapsed.TotalMilliseconds; }
        double lastTick;

        readonly GlassButton showBtn, act1, act2, logLink, resetLink;
        readonly PreviewScreen preview;
        readonly Segmented seg;
        readonly StatusLine status;
        readonly ErrorLine error, toastNote;
        readonly ErrorLine[] warn = new ErrorLine[2];   // per kind: blocked, done
        readonly HealthLine health;
        readonly SwatchRow swBlocked, swDone;
        readonly Slider intensity, thickness;
        readonly ToggleRow pulse, startup;
        readonly List<AlertChip> chips = new List<AlertChip>();
        readonly List<SessionRow> rows = new List<SessionRow>();

        // Logical client size 760 x Hgt, split into two columns at Split. The
        // right column's content runs from CX, CW wide. Hgt fits a 1080p screen
        // at 150% (672 px work area) with the title bar.
        internal const float Hgt = 620, Split = 340, CX = 364, CW = 372, FooterY = 562, RowH = 54;
        static readonly string[] KindLabel = { "Claude is blocked", "Answer is ready" };
        static readonly string[] KindHint = { "A permission or a question", "It finished its turn" };
        static readonly string[] KindWarn = { "You won't be told when Claude is blocked.",
                                              "Answers will arrive silently. Turn one on if you want to know." };
        const string AlertsHelp = "How you're told when a session needs you.";

        St st = St.None;
        DateTime startingSince = DateTime.MinValue;     // UTC; MinValue = not starting
        DateTime? pausedUntil;
        string errorText;
        int waitingCount = -1;
        string emptyLine;
        float ruleY2 = 402, waitY = 418, rowsTop = 444;  // logical; the error line moves them
        float helpY = 376, chipsX = 508;                // logical; the toast note moves the kinds
        readonly float[] kindY = { 398, 456 };
        readonly bool[] warnOn = new bool[2];
        bool noteOn;
        string toastIssue;          // why Windows won't show our toasts, or null
        DateTime toastReadAt;
        bool wantDark, wantGlass, wantHC, themed;
        Graphics meter;
        List<string> wrapped;
        string wrappedFor;
        Font wrappedFont;

        internal Window(string sd)
        {
            Sd = sd;
            Cfg = GlowConfig.Load(GlowPaths.Settings(sd));
            Text = "Claude Code Glow";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            // Tab order follows the layout: left column top to bottom, the
            // session rows (50+), then the right column.
            int tab = 0;
            showBtn = Add(new GlassButton(this, GlassButton.Kind.Text, "\uE7F4", "Show on screen", ShowOnScreen), ref tab);
            preview = Add(new PreviewScreen(this), ref tab);
            seg     = Add(new Segmented(this, delegate (WaitKind k) { PreviewKind = k; preview.Sync(); }), ref tab);
            status  = Add(new StatusLine(this), ref tab);
            act1    = Add(new GlassButton(this, GlassButton.Kind.Primary, "\uE768", "Start", DoStart), ref tab);
            act2    = Add(new GlassButton(this, GlassButton.Kind.Secondary, "\uE769", "Pause for 1 hour", DoPause), ref tab);
            error   = Add(new ErrorLine(this, "\uE783", "Open log", OpenLog), ref tab);
            health  = Add(new HealthLine(this), ref tab);
            tab = 100;
            swBlocked = Add(new SwatchRow(this, WaitKind.Blocked, "Claude is blocked"), ref tab);
            swDone    = Add(new SwatchRow(this, WaitKind.Done, "Answer is ready"), ref tab);
            intensity = Add(new Slider(this, "Intensity", 0, 100, 1, 10, Cfg.Intensity * 100,
                delegate (double v) { return v.ToString("0", CultureInfo.InvariantCulture) + "%"; },
                delegate (double v) { Cfg.Intensity = v / 100; Changed(PreviewKind); }), ref tab);
            // 8-120 px puts the default 42 a third of the way along the track.
            thickness = Add(new Slider(this, "Thickness", 8, 120, 1, 10, Cfg.Thickness,
                delegate (double v) { return v.ToString("0", CultureInfo.InvariantCulture) + " px"; },
                delegate (double v) { Cfg.Thickness = (int)v; Changed(PreviewKind); }), ref tab);
            pulse = Add(new ToggleRow(this, "Slow pulse while blocked", PulseHint(), false, Cfg.Pulse,
                delegate (bool on) { Cfg.Pulse = on; Changed(WaitKind.Blocked); preview.Sync(); }), ref tab);
            toastNote = Add(new ErrorLine(this, "\uE7BA", "Open notification settings", OpenNotificationSettings), ref tab);
            toastNote.Set("Windows notifications are off for Claude Code Glow.");
            for (int k = 0; k < 2; k++) {
                WaitKind kind = k == 0 ? WaitKind.Blocked : WaitKind.Done;
                for (int ch = 0; ch < 3; ch++) chips.Add(Add(new AlertChip(this, kind, ch), ref tab));
                warn[k] = Add(new ErrorLine(this, "\uE7BA", null, null), ref tab);
                warn[k].Set(KindWarn[k]);
            }
            startup = Add(new ToggleRow(this, "Start with Windows", null, true, ReadStartup(), SetStartup), ref tab);
            logLink   = Add(new GlassButton(this, GlassButton.Kind.Link, null, "Open log", OpenLog), ref tab);
            resetLink = Add(new GlassButton(this, GlassButton.Kind.Link, null, "Reset to defaults", ResetDefaults), ref tab);

            anim.Tick += AnimTick;
            refresh.Tick += delegate { RefreshState(); };
        }

        T Add<T>(T c, ref int tab) where T : Control
        {
            c.TabIndex = tab++;
            Controls.Add(c);
            return c;
        }

        string PulseHint()
        {
            return "Breathes on a " + (Cfg.PulseMs / 1000.0).ToString("0.#", CultureInfo.CurrentCulture) + " s cycle";
        }

        // ----------------------------------------------------------- lifecycle
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            N.SetProp(Handle, GlowPaths.SettingsMutexName(Sd), (IntPtr)1);
            themed = false;
            ReadSystem();
            SetScale(DpiOf());
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(wa.X + Math.Max(0, (wa.Width - Width) / 2), wa.Y + Math.Max(0, (wa.Height - Height) / 2));
            if (Math.Abs(DpiOf() / 96f - S) > 0.001f) SetScale(DpiOf());
            preview.Sync();     // breathe from the start when pulse is on
            RefreshState();
            refresh.Start();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            N.RemoveProp(Handle, GlowPaths.SettingsMutexName(Sd));
            base.OnHandleDestroyed(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            refresh.Stop();
            anim.Stop();
            base.OnFormClosed(e);
            if (buffer != null) { buffer.Dispose(); buffer = null; }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (IsHandleCreated) RefreshState();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // The animation timer stops while minimised; pick up where it left off.
            if (WindowState != FormWindowState.Minimized && animating.Count > 0 && !anim.Enabled) {
                lastTick = Now();
                anim.Interval = 15;
                anim.Start();
            }
        }

        float DpiOf()
        {
            try { uint d = N.GetDpiForWindow(Handle); if (d > 0) return d; } catch (EntryPointNotFoundException) { }
            using (Graphics g = CreateGraphics()) return g.DpiX;
        }

        void SetScale(float dpi)
        {
            S = dpi / 96f;
            if (F != null) F.Dispose();
            F = new Fonts(S);
            DoLayout();
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg) {
                case 0x02E0: {  // WM_DPICHANGED: take the suggested rect, then re-lay out at the new scale
                    N.RECT r = (N.RECT)Marshal.PtrToStructure(m.LParam, typeof(N.RECT));
                    Bounds = new Rectangle(r.L, r.T, r.R - r.L, r.B - r.T);
                    SetScale(m.WParam.ToInt64() & 0xFFFF);
                    m.Result = IntPtr.Zero;
                    return;
                }
                case 0x001A:    // WM_SETTINGCHANGE: theme, transparency, high contrast, animation
                case 0x0015:    // WM_SYSCOLORCHANGE
                case 0x031A:    // WM_THEMECHANGED
                case 0x031E:    // WM_DWMCOMPOSITIONCHANGED
                    base.WndProc(ref m);
                    if (IsHandleCreated) ReadSystem();
                    return;
            }
            base.WndProc(ref m);
        }

        // --------------------------------------------------------------- theme
        static int RegInt(string key, string name, int dflt)
        {
            try { object v = Registry.GetValue(key, name, dflt); return v is int ? (int)v : dflt; } catch (Exception) { return dflt; }
        }

        static int OsBuild()
        {
            int b;
            try {
                object v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
                return int.TryParse(Convert.ToString(v), NumberStyles.Integer, CultureInfo.InvariantCulture, out b) ? b : 0;
            } catch (Exception) { return 0; }
        }

        // CLAUDE_GLOW_THEME=light|dark and CLAUDE_GLOW_GLASS=0 force a look, for
        // screenshots; they never change a system setting.
        void ReadSystem()
        {
            bool hc = SystemInformation.HighContrast;
            string th = Environment.GetEnvironmentVariable("CLAUDE_GLOW_THEME");
            bool dark = th == "dark" || (th != "light" && RegInt(Personalize, "AppsUseLightTheme", 1) == 0);
            bool glass = !hc && Environment.GetEnvironmentVariable("CLAUDE_GLOW_GLASS") != "0"
                         && RegInt(Personalize, "EnableTransparency", 1) != 0 && OsBuild() >= 22621;
            int a = 1;
            N.SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref a, 0);
            if ((a != 0) != Motion) {
                Motion = a != 0;
                if (!Motion) foreach (GlassControl c in animating.ToArray()) { c.Step(1e6, Now()); c.Invalidate(); }
                status.Sync();
                preview.Sync();
            }
            if (themed && dark == wantDark && glass == wantGlass && hc == wantHC) return;
            themed = true; wantDark = dark; wantGlass = glass; wantHC = hc;
            ApplyMaterial(dark, glass, hc);
        }

        void ApplyMaterial(bool dark, bool glass, bool hc)
        {
            IntPtr h = Handle;
            int v = dark && !hc ? 1 : 0;
            if (N.DwmSetWindowAttribute(h, 20, ref v, 4) != 0) N.DwmSetWindowAttribute(h, 19, ref v, 4);
            bool ok = false;
            if (glass) {
                N.MARGINS all = new N.MARGINS(-1);
                int acrylic = 3;    // DWMSBT_TRANSIENTWINDOW
                ok = N.DwmExtendFrameIntoClientArea(h, ref all) == 0 && N.DwmSetWindowAttribute(h, 38, ref acrylic, 4) == 0;
            }
            if (!ok) {
                N.MARGINS none = new N.MARGINS(0);
                N.DwmExtendFrameIntoClientArea(h, ref none);
                int off = 1;        // DWMSBT_NONE
                N.DwmSetWindowAttribute(h, 38, ref off, 4);
            }
            Pal = Palette.Make(dark, ok, hc);
            // The caption is non-client, so the tint can't reach it: give it the
            // colour the tinted glass averages to (or the solid base), so title bar
            // and body read as one surface, with the title in the muted tone.
            Color capColor = !ok ? Pal.Base : dark ? Rgb(0x1D1D21) : Rgb(0xF4F4F6);
            int cap = hc ? -1 : ColorRef(capColor), txt = hc ? -1 : ColorRef(Pal.Muted);
            N.DwmSetWindowAttribute(h, 35 /* DWMWA_CAPTION_COLOR */, ref cap, 4);
            N.DwmSetWindowAttribute(h, 36 /* DWMWA_TEXT_COLOR */, ref txt, 4);
            Invalidate(true);
        }

        internal TextRenderingHint TextHint {
            get { return Pal != null && !Pal.Glass ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit; }
        }

        // -------------------------------------------------------------- layout
        internal Rectangle R(float x, float y, float w, float h)
        {
            return Rectangle.FromLTRB(Px(x * S), Px(y * S), Px((x + w) * S), Px((y + h) * S));
        }

        internal int Hair { get { return Math.Max(1, (int)S); } }

        void Place(Control c, float x, float y, float w, float h, float margin)
        {
            c.Bounds = R(x - margin, y - margin, w + 2 * margin, h + 2 * margin);
        }

        // Positions in CSS px (760 x Hgt body), 24 px outer padding. Controls get
        // a 3 px margin wherever their focus ring is drawn outside the visual.
        void DoLayout()
        {
            if (F == null || !IsHandleCreated) return;
            // Size the frame from the real client rect: WinForms' ClientSize setter
            // measures the frame at the system DPI, which is wrong on other monitors.
            Size want = new Size(Px(760 * S), Px(Hgt * S));
            N.RECT cr;
            N.GetClientRect(Handle, out cr);
            if (cr.R != want.Width || cr.B != want.Height) Size = new Size(Width + want.Width - cr.R, Height + want.Height - cr.B);
            // Left column: preview, status and health, then the waiting list.
            float w;
            w = showBtn.Natural(); Place(showBtn, 316 - w, 19, w, 24, 3);
            Place(preview, 24, 52, 292, 176, 0);
            Place(seg, 24, 240, 292, 30, 3);
            Place(status, 16, 298, 308, 26, 0);
            Place(health, 24, 324, 292, 20, 0);
            w = act1.Natural(); Place(act1, 24, 354, w, 32, 3);
            if (Live) Place(act2, 24 + w + 8, 354, act2.Natural(), 32, 3);
            float y = 386;
            error.Visible = errorText != null;
            if (errorText != null) {
                float h = error.HeightFor(292);
                Place(error, 24, y + 12, 292, h, 3);
                y += 12 + h;
            }
            ruleY2 = y + 16; waitY = ruleY2 + 16; rowsTop = waitY + 26;
            for (int i = 0; i < rows.Count; i++) Place(rows[i], 14, rowsTop + i * RowH, 312, RowH, 0);

            // Right column: Colours, Glow, Alerts, and the footer.
            Place(swBlocked, CX - 8, 46, CW + 16, 36, 0);
            Place(swDone, CX - 8, 82, CW + 16, 36, 0);
            Place(intensity, CX - 12, 175, CW + 24, 48, 0);
            Place(thickness, CX - 12, 223, CW + 24, 48, 0);
            Place(pulse, CX - 3, 271, CW + 6, RowH, 0);
            // The note stands in for the help line; a warning for its kind's hint.
            toastNote.Visible = noteOn;
            y = helpY + 18;
            if (noteOn) {
                float h = toastNote.HeightFor(CW);
                Place(toastNote, CX, helpY - 0.5f, CW, h, 3);
                y = Math.Max(y, helpY - 0.5f + h);
            }
            y += 4;
            float right = CX + CW;
            for (int k = 0; k < 2; k++) {
                kindY[k] = y;
                float x = right;
                for (int ch = 2; ch >= 0; ch--) {
                    AlertChip c = chips[k * 3 + ch];
                    float cw = c.Natural();
                    x -= cw;
                    Place(c, x, y + 5, cw, 30, 3);
                    if (ch > 0) x -= 6;
                }
                chipsX = x;
                float sub = 18;
                warn[k].Visible = warnOn[k];
                if (warnOn[k]) {
                    float h = warn[k].HeightFor(CW);
                    Place(warn[k], CX, y + 32.5f, CW, h, 3);
                    sub = Math.Max(sub, h - 0.5f);
                }
                y += Math.Max(RowH, 33 + sub + 5);
            }
            Place(startup, CX - 3, FooterY, startup.Natural(), RowH, 0);
            float rw = resetLink.Natural(), lw = logLink.Natural(), ly = FooterY + (RowH - 22) / 2;
            Place(resetLink, right + 4 - rw, ly, rw, 22, 3);        // its text ends at the column edge
            Place(logLink, right + 4 - rw - 6 - lw, ly, lw, 22, 3);  // 14 px between the two texts
            Invalidate(true);
        }

        int RowsThatFit() { return Math.Max(0, (int)((Hgt - 8 - rowsTop) / RowH)); }

        // ------------------------------------------------------------ painting
        internal float Measure(string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            if (meter == null) {
                meter = Graphics.FromImage(new Bitmap(1, 1));
                meter.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            }
            using (StringFormat sf = (StringFormat)StringFormat.GenericTypographic.Clone()) {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                return meter.MeasureString(s, f, PointF.Empty, sf).Width;
            }
        }

        internal List<string> Wrap(string text, Font f, float width)
        {
            List<string> lines = new List<string>();
            string line = "";
            foreach (string word in text.Split(' ')) {
                string t = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && Measure(t, f) > width * S) { lines.Add(line); line = word; } else line = t;
            }
            if (line.Length > 0) lines.Add(line);
            return lines;
        }

        // The window's own pixels for one clip rect, drawn into a premultiplied
        // buffer that keeps its alpha all the way to DWM. Children pass their
        // offset and draw themselves over the backdrop that lies under them.
        // One window-sized buffer serves every paint.
        Surface buffer;

        internal void Buffered(PaintEventArgs e, Point origin, Action<Graphics> local)
        {
            Rectangle r = e.ClipRectangle;
            if (r.Width <= 0 || r.Height <= 0 || Pal == null || F == null) return;
            Size need = new Size(Math.Max(r.Width, ClientSize.Width), Math.Max(r.Height, ClientSize.Height));
            if (buffer == null || buffer.Width < need.Width || buffer.Height < need.Height) {
                if (buffer != null) buffer.Dispose();
                buffer = new Surface(need.Width, need.Height);
            }
            using (Graphics g = Graphics.FromImage(buffer.View)) {
                g.SetClip(new Rectangle(0, 0, r.Width, r.Height));
                g.CompositingMode = CompositingMode.SourceCopy;
                g.FillRectangle(Brushes.Transparent, 0, 0, r.Width, r.Height);
                g.CompositingMode = CompositingMode.SourceOver;
                g.TextRenderingHint = TextHint;
                g.TranslateTransform(-r.X - origin.X, -r.Y - origin.Y);
                PaintBackdrop(g, new Rectangle(r.X + origin.X, r.Y + origin.Y, r.Width, r.Height));
                if (local != null) {
                    g.ResetTransform();
                    g.TranslateTransform(-r.X, -r.Y);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    local(g);
                }
            }
            buffer.BlitTo(e.Graphics, r);
        }

        protected override void OnPaint(PaintEventArgs e) { Buffered(e, Point.Empty, null); }

        // Tint, the lifted left pane, hairlines between sections (never cards),
        // and the static text. Clip is in window pixels.
        internal void PaintBackdrop(Graphics g, Rectangle clip)
        {
            Palette p = Pal;
            int h = Hair;
            Fill(g, p.Base, clip);
            Fill(g, p.Pane, R(0, 0, Split, Hgt));
            Fill(g, p.Line, new Rectangle(Px((Split - 1) * S), 0, h, Px(Hgt * S)));
            Fill(g, p.Line, new Rectangle(0, 0, Px(760 * S), h));
            HLine(g, 0, Split - 1, 286); HLine(g, 0, Split - 1, ruleY2);
            float right = CX + CW;
            HLine(g, CX, right, 130); HLine(g, CX, right, 336); HLine(g, CX, right, FooterY);    // sections
            HLine(g, CX, right, 271); HLine(g, CX, right, kindY[1]);                            // rows

            Label(g, clip, "Preview", F.Title, p.Text, 24, 20, 200, 22, StringAlignment.Near);
            Label(g, clip, "Waiting now", F.Title, p.Text, 24, waitY, 200, 22, StringAlignment.Near);
            if (waitingCount >= 0)
                Label(g, clip, waitingCount.ToString(CultureInfo.InvariantCulture), F.Mono, p.Muted, 24, waitY, 292, 22, StringAlignment.Far);
            if (waitingCount == 0 && emptyLine != null) {
                Label(g, clip, "Nothing is waiting.", F.Label, p.Text, 24, rowsTop + 2, 292, 20, StringAlignment.Near);
                // Every child repaints the backdrop under it, so wrap once, not per paint.
                if (wrappedFor != emptyLine || wrappedFont != F.Hint) {
                    wrapped = Wrap(emptyLine, F.Hint, 280);
                    wrappedFor = emptyLine;
                    wrappedFont = F.Hint;
                }
                for (int i = 0; i < wrapped.Count; i++)
                    Label(g, clip, wrapped[i], F.Hint, p.Muted, 24, rowsTop + 25 + i * 19.5f, 292, 19.5f, StringAlignment.Near);
            }
            Label(g, clip, "Colours", F.Title, p.Text, CX, 20, CW, 22, StringAlignment.Near);
            Label(g, clip, "Glow", F.Title, p.Text, CX, 146, CW, 22, StringAlignment.Near);
            Label(g, clip, "Alerts", F.Title, p.Text, CX, 352, CW, 22, StringAlignment.Near);
            if (!noteOn) Label(g, clip, AlertsHelp, F.Hint, p.Muted, CX, helpY, CW, 18, StringAlignment.Near);
            for (int k = 0; k < 2; k++) {
                float y = kindY[k];
                if (!R(CX, y, CW, RowH).IntersectsWith(clip)) continue;
                SmoothingMode sm = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Dot(g, k == 0 ? Cfg.BlockedColor : Cfg.DoneColor, (CX + 4) * S, (y + 20) * S, 4 * S);
                g.SmoothingMode = sm;
                Label(g, clip, KindLabel[k], F.Label, p.Text, CX + 16, y + 5, chipsX - 12 - CX - 16, 30, StringAlignment.Near);
                if (!warnOn[k]) Label(g, clip, KindHint[k], F.Hint, p.Muted, CX, y + 33, CW, 18, StringAlignment.Near);
            }
        }

        void HLine(Graphics g, float x0, float x1, float y)
        {
            Fill(g, Pal.Line, new Rectangle(Px(x0 * S), Px(y * S), Px(x1 * S) - Px(x0 * S), Hair));
        }

        void Label(Graphics g, Rectangle clip, string s, Font f, Color c, float x, float y, float w, float h, StringAlignment a)
        {
            Rectangle r = R(x, y, w, h);
            if (r.IntersectsWith(clip)) DrawText(g, s, f, c, r, a, StringAlignment.Center);
        }

        // 2 px accent ring, 1 px clear of the visual.
        internal void Ring(Graphics g, RectangleF visual, float radius)
        {
            RectangleF r = RectangleF.Inflate(visual, 2 * S, 2 * S);
            using (GraphicsPath p = Round(r, radius + 2 * S))
            using (Pen pen = new Pen(Pal.Focus, 2 * S)) g.DrawPath(pen, p);
        }

        // ----------------------------------------------------------- animation
        internal void Kick(GlassControl c)
        {
            if (!Motion) { c.Step(1e6, Now()); c.Invalidate(); return; }
            if (!animating.Contains(c)) animating.Add(c);
            c.Invalidate();
            if (!anim.Enabled && WindowState != FormWindowState.Minimized) {
                lastTick = Now();
                anim.Interval = 15;
                anim.Start();
            }
        }

        void AnimTick(object sender, EventArgs e)
        {
            double now = Now(), dt = now - lastTick;
            lastTick = now;
            int need = 0;
            for (int i = animating.Count - 1; i >= 0; i--) {
                GlassControl c = animating[i];
                int r = c.IsDisposed ? 0 : c.Step(dt, now);
                if (!c.IsDisposed) c.InvalidateFrame(r);
                if (r == 0) animating.RemoveAt(i); else need = Math.Max(need, r);
            }
            if (need == 0 || WindowState == FormWindowState.Minimized) { anim.Stop(); return; }
            // Transitions at ~60 fps; the slow breathing needs far less.
            anim.Interval = need == 2 ? 15 : 50;
        }

        // About 160 ms to settle, easing out. Returns true while still moving.
        internal bool Approach(ref float v, float target, double dt)
        {
            if (!Motion || dt >= 1e5) { v = target; return false; }
            if (v == target) return false;
            v += (target - v) * (float)(1 - Math.Exp(-dt / 40.0));
            if (Math.Abs(target - v) < 0.01f) { v = target; return false; }
            return true;
        }

        internal SessionRow RowNear(SessionRow r, int delta)
        {
            int i = rows.IndexOf(r) + delta;
            return i >= 0 && i < rows.Count && rows.IndexOf(r) >= 0 ? rows[i] : null;
        }

        // --------------------------------------------------------------- state
        void RefreshState()
        {
            DateTime now = DateTime.UtcNow;
            bool running = GlowState.IsOverlayRunning(Sd);
            St s;
            string head, meta = "";
            pausedUntil = null;
            if (running) {
                startingSince = DateTime.MinValue;
                pausedUntil = GlowState.PausedUntil(Sd, now);
                if (pausedUntil.HasValue) {
                    s = St.Paused;
                    head = "Paused until " + Hm(pausedUntil.Value);
                    meta = Math.Max(1, (int)Math.Ceiling((pausedUntil.Value - now).TotalMinutes)) + " min left";
                } else {
                    s = St.Running;
                    head = "Running";
                    meta = RunningMeta();
                }
            } else if (startingSince != DateTime.MinValue && (now - startingSince).TotalSeconds < 5) {
                s = St.Starting;
                head = "Starting\u2026";
            } else {
                if (startingSince != DateTime.MinValue) {
                    startingSince = DateTime.MinValue;
                    ShowError("Couldn't start: Glow.exe closed straight after launch.");
                }
                s = St.Stopped;
                head = "Stopped";
                try { if (GlowState.IsStopped(Sd)) meta = "since " + Hm(File.GetLastWriteTimeUtc(GlowPaths.Stopped(Sd))); } catch (Exception) { }
            }
            status.Set(s, head, meta);
            if (s != st) {
                if (s == St.Running || s == St.Paused) ClearError(null);
                st = s;
                ApplyState();
            }
            refresh.Interval = s == St.Starting ? 250 : 1000;
            RefreshWaiting(now);
            RefreshHealth(now);
            RefreshToasts(now);
        }

        // Can Windows show our toasts? Asked only while a Toast chip is on (the
        // note is moot otherwise), at open and every 10 s. A failed sample toast
        // sets the reason itself and holds it until the next check.
        void RefreshToasts(DateTime now)
        {
            if ((Cfg.ToastBlocked || Cfg.ToastDone) && (toastReadAt == DateTime.MinValue || (now - toastReadAt).TotalSeconds >= 10 || now < toastReadAt)) {
                toastReadAt = now;
                toastIssue = GlowToast.Unavailable();
            }
            SyncAlerts();
        }

        // Chips follow the config; a kind with every channel off says so in
        // place of its hint; the toast note stands in for the help line.
        void SyncAlerts()
        {
            foreach (AlertChip c in chips) c.Sync();
            bool note = (Cfg.ToastBlocked || Cfg.ToastDone) && toastIssue != null;
            bool wb = !Cfg.GlowBlocked && !Cfg.SoundBlocked && !Cfg.ToastBlocked;
            bool wd = !Cfg.GlowDone && !Cfg.SoundDone && !Cfg.ToastDone;
            if (note && toastNote.AccessibleDescription != toastIssue) {
                toastNote.AccessibleDescription = toastIssue;
                Tips.SetToolTip(toastNote, toastIssue);
            }
            if (note == noteOn && wb == warnOn[0] && wd == warnOn[1]) return;
            noteOn = note; warnOn[0] = wb; warnOn[1] = wd;
            DoLayout();
        }

        internal bool Channel(WaitKind k, int ch)
        {
            bool b = k == WaitKind.Blocked;
            if (ch == 0) return b ? Cfg.GlowBlocked : Cfg.GlowDone;
            if (ch == 1) return b ? Cfg.SoundBlocked : Cfg.SoundDone;
            return b ? Cfg.ToastBlocked : Cfg.ToastDone;
        }

        // Saved at once, like every setting. A channel turned on shows itself:
        // the glow lights the edges, the sound plays, a sample toast appears.
        internal void SetChannel(WaitKind k, int ch, bool on)
        {
            bool b = k == WaitKind.Blocked;
            if (ch == 0) { if (b) Cfg.GlowBlocked = on; else Cfg.GlowDone = on; }
            else if (ch == 1) { if (b) Cfg.SoundBlocked = on; else Cfg.SoundDone = on; }
            else { if (b) Cfg.ToastBlocked = on; else Cfg.ToastDone = on; }
            Changed(ch == 0 && on ? k : WaitKind.None);
            if (on && ch == 1) Chime();
            if (on && ch == 2) {
                string err;
                toastIssue = GlowToast.ShowSample(Path.Combine(Sd, "glow.png"), out err) ? GlowToast.Unavailable()
                           : err ?? "the sample toast could not be shown";
                toastReadAt = DateTime.UtcNow;
            }
            SyncAlerts();
        }

        void OpenNotificationSettings()
        {
            Try("open notification settings", delegate {
                ProcessStartInfo psi = new ProcessStartInfo("ms-settings:notifications");
                psi.UseShellExecute = true;
                Process.Start(psi);
            });
        }

        // Are the hooks wired, and when did one last fire? The heartbeat is one
        // stat a second; the settings files rarely change, so read them every 10 s.
        List<string> healthDirs;
        List<bool> healthWired;
        DateTime healthReadAt;

        void RefreshHealth(DateTime now)
        {
            if (healthDirs == null || (now - healthReadAt).TotalSeconds >= 10 || now < healthReadAt) {
                healthReadAt = now;
                healthDirs = GlowHealth.ConfigDirs();
                healthWired = healthDirs.ConvertAll<bool>(GlowHealth.IsWired);
            }
            List<string> unwired = new List<string>();
            string detail = "";
            for (int i = 0; i < healthDirs.Count; i++) {
                if (!healthWired[i]) unwired.Add(Path.GetFileName(healthDirs[i]));
                detail += (i > 0 ? "\r\n" : "") + healthDirs[i] + (healthWired[i] ? " \u2014 wired" : " \u2014 not wired");
            }
            if (unwired.Count > 0) {
                health.Set(false, new string[] { "Not wired: " + string.Join(", ", unwired.ToArray()) + " \u2014 run install.ps1 again" }, detail);
                return;
            }
            // Even entries are text, odd ones numbers (set in Cascadia Mono).
            List<string> parts = new List<string>();
            parts.Add("Hooks wired in ");
            parts.Add(healthDirs.Count.ToString(CultureInfo.InvariantCulture));
            string tail = (healthDirs.Count == 1 ? " folder" : " folders") + " \u00B7 last signal ";
            DateTime? last = GlowHealth.LastSignal(Sd);
            double ago = last.HasValue ? (now - last.Value).TotalSeconds : 0;
            if (!last.HasValue) parts.Add(tail + "no signal yet");
            else if (ago < 60) parts.Add(tail + "just now");
            else {
                long n; string unit;
                if (ago < 3600) { n = (long)(ago / 60); unit = " min ago"; }
                else if (ago < 86400) { n = (long)(ago / 3600); unit = " h ago"; }
                else { n = (long)(ago / 86400); unit = " d ago"; }
                parts.Add(tail);
                parts.Add(n.ToString(CultureInfo.InvariantCulture));
                parts.Add(unit);
            }
            health.Set(true, parts.ToArray(), detail);
        }

        string RunningMeta()
        {
            // Straight from the kernel: System.Diagnostics.Process enumerates every
            // process on the machine for these two numbers (~5 ms, every second).
            int pid = GlowState.ReadPid(Sd);
            IntPtr h = pid > 0 ? N.OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid) : IntPtr.Zero;
            if (h == IntPtr.Zero) return "";
            try {
                long created, exited, kernel, user;
                N.PROCESS_MEMORY_COUNTERS mc = new N.PROCESS_MEMORY_COUNTERS();
                mc.cb = (uint)Marshal.SizeOf(typeof(N.PROCESS_MEMORY_COUNTERS));
                if (!N.GetProcessTimes(h, out created, out exited, out kernel, out user) || !N.K32GetProcessMemoryInfo(h, ref mc, mc.cb)) return "";
                return "since " + Hm(DateTime.FromFileTimeUtc(created)) + " \u00B7 "
                     + (mc.WorkingSetSize.ToInt64() / 1048576.0).ToString("0.0", CultureInfo.CurrentCulture) + " MB";
            } catch (Exception) {
                return "";
            } finally { N.CloseHandle(h); }
        }

        void ApplyState()
        {
            switch (st) {
                case St.Running:
                    act1.Set(GlassButton.Kind.Secondary, "\uE71A", "Stop", DoStop);
                    act2.Set(GlassButton.Kind.Secondary, "\uE769", "Pause for 1 hour", DoPause);
                    break;
                case St.Paused:
                    act1.Set(GlassButton.Kind.Primary, "\uE768", "Resume", DoResume);
                    act2.Set(GlassButton.Kind.Secondary, "\uE71A", "Stop", DoStop);
                    break;
                default:
                    act1.Set(GlassButton.Kind.Primary, "\uE768", "Start", DoStart);
                    break;
            }
            act2.Visible = Live;
            act1.Enabled = st != St.Starting;
            showBtn.Enabled = Live;     // nothing to show it on while stopped
            DoLayout();
        }

        // The overlay is up (running or paused). Not Control.Visible, which reads
        // false until the form itself is shown.
        bool Live { get { return st == St.Running || st == St.Paused; } }

        // Only what is visibly waiting (past the grace), as the glow itself does.
        void RefreshWaiting(DateTime now)
        {
            List<WaitingSession> vis = GlowState.ListSessions(Sd, Cfg, now).FindAll(delegate (WaitingSession x) { return x.Visible; });
            // ponytail: rows beyond what fits stay hidden (the count still says
            // how many); dismissing one brings the next up. Scroll if it matters.
            int n = Math.Min(vis.Count, RowsThatFit());
            bool same = rows.Count == n;
            for (int i = 0; same && i < n; i++) same = rows[i].Key == vis[i].Key;
            if (same) {
                for (int i = 0; i < n; i++) rows[i].Update(vis[i]);
            } else {
                int focused = rows.FindIndex(delegate (SessionRow r) { return r.Focused; });
                foreach (SessionRow r in rows) { Tips.SetToolTip(r, null); Controls.Remove(r); r.Dispose(); }
                rows.Clear();
                for (int i = 0; i < n; i++) {
                    SessionRow r = new SessionRow(this, vis[i]);
                    r.TabIndex = 50 + i;
                    Controls.Add(r);
                    rows.Add(r);
                }
                DoLayout();
                if (focused >= 0) {
                    if (rows.Count > 0) rows[Math.Min(focused, rows.Count - 1)].Focus();
                    else swBlocked.Focus();
                }
            }
            string empty = vis.Count > 0 ? null
                : st == St.Paused && pausedUntil.HasValue ? "Sessions that need you are listed here. Glow and sound come back at " + Hm(pausedUntil.Value) + "."
                : st == St.Running ? "Sessions that need you are listed here."
                : "Start the glow so sessions that need you light up your screen edges.";
            if (vis.Count != waitingCount || empty != emptyLine) {
                waitingCount = vis.Count;
                emptyLine = empty;
                Invalidate(R(0, waitY, Split - 1, Hgt - waitY));
            }
        }

        void ShowError(string text)
        {
            if (text == errorText) return;
            errorText = text;
            error.Set(text);
            DoLayout();
            RefreshWaiting(DateTime.UtcNow);
        }

        // Clears the error, or only one starting with the given prefix.
        void ClearError(string prefix)
        {
            if (errorText == null || (prefix != null && !errorText.StartsWith(prefix, StringComparison.Ordinal))) return;
            errorText = null;
            DoLayout();
            RefreshWaiting(DateTime.UtcNow);
        }

        void SoonRefresh()
        {
            refresh.Stop();
            refresh.Interval = 300;
            refresh.Start();
        }

        // ------------------------------------------------------------- actions
        void DoStart()
        {
            ClearError(null);
            GlowState.ClearStopped(Sd);
            if (GlowState.StartOverlay(Application.ExecutablePath, Sd)) startingSince = DateTime.UtcNow;
            else ShowError("Couldn't start: Glow.exe could not be launched.");
            RefreshState();
        }

        void DoStop()
        {
            GlowState.MarkStopped(Sd);
            if (!GlowState.RequestOverlayExit(Sd)) ShowError("Couldn't stop: the running glow didn't answer.");
            SoonRefresh();
        }

        void DoPause()
        {
            Try("pause", delegate { GlowState.PauseFor(Sd, TimeSpan.FromHours(1)); });
            RefreshState();
        }

        void DoResume()
        {
            GlowState.Resume(Sd);
            RefreshState();
        }

        void ShowOnScreen() { Try("show the glow", delegate { GlowState.TouchPreview(Sd, PreviewKind); }); }

        void Try(string what, Action a)
        {
            try { a(); } catch (Exception ex) { ShowError("Couldn't " + what + ": " + ex.Message); }
        }

        // Every change is saved at once, and lights the real edges in the colour
        // being edited for a moment (the overlay ignores a stale preview).
        void Changed(WaitKind kind)
        {
            try {
                Cfg.Save(GlowPaths.Settings(Sd));
                if (kind != WaitKind.None) GlowState.TouchPreview(Sd, kind);
                ClearError("Couldn't save");
            } catch (Exception ex) { ShowError("Couldn't save settings: " + ex.Message); }
            preview.Invalidate();
        }

        static void Chime() { N.PlaySound("Notification.Default", IntPtr.Zero, 0x00010000 | 0x0001 /* SND_ALIAS | SND_ASYNC */); }

        internal void PickColor(WaitKind kind)
        {
            using (ColorDialog d = new ColorDialog()) {
                d.FullOpen = true;
                d.AnyColor = true;
                d.Color = kind == WaitKind.Done ? Cfg.DoneColor : Cfg.BlockedColor;
                d.CustomColors = new int[] { 0x0073FF, 0xFF9B3D };     // the defaults, as BGR
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (kind == WaitKind.Done) Cfg.DoneColor = Color.FromArgb(255, d.Color);
                else Cfg.BlockedColor = Color.FromArgb(255, d.Color);
            }
            seg.SelectKind(kind);       // the in-window preview follows the colour you just edited
            Changed(kind);
            SyncAll();
        }

        internal void Dismiss(string key)
        {
            GlowState.Dismiss(Sd, key);
            RefreshWaiting(DateTime.UtcNow);
        }

        // Brings that session's own window forward. False when it can't be
        // found - a session without a live process, or a window we can't tell.
        internal bool Jump(string key)
        {
            string reason;
            return GlowJump.Jump(key, out reason);
        }

        internal void OpenLog()
        {
            Try("open the log", delegate {
                string log = GlowPaths.Log(Sd);
                if (!File.Exists(log)) { Directory.CreateDirectory(Sd); File.AppendAllText(log, ""); }
                Process.Start("notepad.exe", "\"" + log + "\"");
            });
        }

        void ResetDefaults()
        {
            Try("reset", delegate { File.Delete(GlowPaths.Settings(Sd)); });
            Cfg = GlowConfig.Load(GlowPaths.Settings(Sd));
            Try("show the glow", delegate { GlowState.TouchPreview(Sd, PreviewKind); });
            SyncAll();
        }

        void SyncAll()
        {
            intensity.SetValue(Cfg.Intensity * 100, false);
            thickness.SetValue(Cfg.Thickness, false);
            pulse.SetOn(Cfg.Pulse);
            pulse.Sub = PulseHint();
            SyncAlerts();
            Invalidate(R(CX, kindY[0], CW, kindY[1] + RowH - kindY[0]));     // the kind dots
            swBlocked.Sync(); swDone.Sync();
            seg.Invalidate();
            preview.Sync();
            foreach (SessionRow r in rows) r.Invalidate();
        }

        static string StartupDir() { return Environment.GetFolderPath(Environment.SpecialFolder.Startup); }

        bool ReadStartup()
        {
            try { return StartWithWindows(Application.ExecutablePath, StartupDir(), ApprovedKey); } catch (Exception) { return false; }
        }

        void SetStartup(bool on)
        {
            Try("change Start with Windows", delegate { SetStartWithWindows(on, Application.ExecutablePath, Sd, StartupDir(), ApprovedKey); });
            startup.SetOn(ReadStartup());
        }
    }

    // ---------------------------------------------------------- base control
    // Owner-drawn, focusable, keyboard-operable, and visible to accessibility.
    abstract class GlassControl : Control
    {
        protected readonly Window W;
        internal float HoverT, PressT;          // eased 0..1
        protected bool Hot, Down;
        internal string AccValue, AccAction;
        internal bool Checkable, AccChecked;

        protected GlassControl(Window w, bool focusable)
        {
            W = w;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, focusable);
            SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
            TabStop = focusable;
        }

        protected float S { get { return W.S; } }
        protected Palette P { get { return W.Pal; } }
        protected Fonts F { get { return W.F; } }
        protected float LW { get { return Width / S; } }
        protected float LH { get { return Height / S; } }
        protected float Hair { get { return W.Hair; } }
        protected RectangleF L(float x, float y, float w, float h) { return new RectangleF(x * S, y * S, w * S, h * S); }

        protected override AccessibleObject CreateAccessibilityInstance() { return new GlassAccessible(this); }

        // The area being repainted, so a control can skip what lies outside it.
        protected Rectangle Clip;

        protected override void OnPaint(PaintEventArgs e)
        {
            Clip = e.ClipRectangle;
            W.Buffered(e, Location, delegate (Graphics g) {
                Draw(g);
                if (Focused && ShowFocusCues) DrawFocus(g);
            });
        }

        // One animation frame. need: 1 = only the perpetual motion, 2 = a transition.
        internal virtual void InvalidateFrame(int need) { Invalidate(); }

        protected abstract void Draw(Graphics g);
        protected virtual void DrawFocus(Graphics g) { }
        internal virtual void Activate() { }
        protected virtual bool Hits(Point p) { return true; }
        protected virtual void Press(Point p) { }
        protected virtual void Drag(Point p) { }

        internal virtual int Step(double dt, double now)
        {
            bool a = W.Approach(ref HoverT, Hot && Enabled ? 1 : 0, dt);
            a |= W.Approach(ref PressT, Down ? 1 : 0, dt);
            return a ? 2 : 0;
        }

        protected void Notify(AccessibleEvents e) { if (IsHandleCreated) AccessibilityNotifyClients(e, -1); }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); if (Down) { Down = false; W.Kick(this); } Invalidate(); }
        protected override void OnChangeUICues(UICuesEventArgs e) { base.OnChangeUICues(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hot = true; W.Kick(this); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hot = false; W.Kick(this); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !Enabled) return;
            Down = true;
            Capture = true;
            Press(e.Location);
            W.Kick(this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Down) Drag(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!Down || e.Button != MouseButtons.Left) return;
            Down = false;
            Capture = false;
            W.Kick(this);
            if (ClientRectangle.Contains(e.Location) && Hits(e.Location)) Activate();
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Enter || k == Keys.Space || base.IsInputKey(k);
        }

        // Space and Enter press on key-down and act on key-up, so holding the key
        // doesn't repeat the action.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if ((e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) && Enabled && !Down) {
                Down = true;
                W.Kick(this);
                e.Handled = true;
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if ((e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) && Down) {
                Down = false;
                W.Kick(this);
                e.Handled = true;
                Activate();
            }
        }
    }

    sealed class GlassAccessible : Control.ControlAccessibleObject
    {
        readonly GlassControl c;
        internal GlassAccessible(GlassControl c) : base(c) { this.c = c; }
        public override string Value { get { return c.AccValue ?? base.Value; } set { } }
        public override string DefaultAction { get { return c.AccAction ?? base.DefaultAction; } }
        public override void DoDefaultAction() { if (c.Enabled) c.Activate(); }
        public override AccessibleStates State {
            get {
                AccessibleStates s = base.State;
                if (c.Checkable && c.AccChecked) s |= AccessibleStates.Checked;
                return s;
            }
        }
    }

    // ---------------------------------------------------------------- button
    sealed class GlassButton : GlassControl
    {
        internal enum Kind { Primary, Secondary, Text, Link }
        Kind kind;
        string glyph, label;
        Action click;

        internal GlassButton(Window w, Kind k, string glyph, string label, Action click) : base(w, true)
        {
            AccessibleRole = AccessibleRole.PushButton;
            AccAction = "Press";
            Set(k, glyph, label, click);
        }

        internal void Set(Kind k, string g, string l, Action c)
        {
            kind = k; glyph = g; label = l; click = c;
            AccessibleName = l;
            Invalidate();
        }

        internal override void Activate() { if (click != null && Enabled) click(); }

        bool Solid { get { return kind == Kind.Primary || kind == Kind.Secondary; } }
        Font TextFont { get { return Solid ? F.Button : F.Hint; } }
        Font IconFont { get { return kind == Kind.Text ? F.Ic13 : F.Ic12; } }
        float PadX { get { return kind == Kind.Link ? 4 : kind == Kind.Text ? 8 : 14; } }
        float Gap { get { return kind == Kind.Text ? 6 : 8; } }

        // Logical width of the visual (without the focus margin).
        internal float Natural()
        {
            float w = W.Measure(label, TextFont) / S + 2 * PadX;
            if (glyph != null) w += W.Measure(glyph, IconFont) / S + Gap;
            return (float)Math.Ceiling(w);
        }

        RectangleF Visual { get { return L(3, 3, LW - 6, LH - 6); } }
        float Radius { get { return (Solid ? 6 : 5) * S; } }

        protected override void Draw(Graphics g)
        {
            RectangleF v = Visual;
            bool on = Enabled;
            if (Solid && Down && on) v.Offset(0, Hair);     // pressed: 1 px down
            float r = Radius;
            Color fg;
            if (kind == Kind.Primary) {
                Color bg = on ? Mix(P.Accent, Color.White, .10f * HoverT) : Fade(P.Accent, .45f);
                FillRound(g, Mix(bg, Color.Black, .14f * PressT), v, r);
                if (on) TopEdge(g, Color.FromArgb(71, 255, 255, 255), v, r, Hair);
                fg = on ? P.OnAccent : Fade(P.OnAccent, .6f);
            } else if (kind == Kind.Secondary) {
                FillRound(g, P.Fill, v, r);
                FillRound(g, Fade(P.Hover, HoverT), v, r);
                FillRound(g, Color.FromArgb((int)(30 * PressT), 0, 0, 0), v, r);
                StrokeRound(g, P.Line, v, r, Hair);
                TopEdge(g, P.Hi, v, r, Hair);
                fg = on ? P.Text : P.Dim;
            } else {
                FillRound(g, Fade(P.Hover, Math.Max(HoverT, PressT)), v, r);
                fg = !on ? P.Dim : kind == Kind.Link ? Mix(P.Muted, P.Text, HoverT) : P.Text;
            }
            float tw = W.Measure(label, TextFont);
            float iw = glyph == null ? 0 : W.Measure(glyph, IconFont);
            float gap = glyph == null ? 0 : Gap * S;
            float x = v.X + (v.Width - (iw + gap + tw)) / 2;
            if (glyph != null) {
                Color ic = kind == Kind.Text ? (on ? P.Muted : P.Dim) : fg;
                DrawText(g, glyph, IconFont, ic, new RectangleF(x, v.Y, iw + 1, v.Height), StringAlignment.Near, StringAlignment.Center);
            }
            DrawText(g, label, TextFont, fg, new RectangleF(x + iw + gap, v.Y, tw + 1, v.Height), StringAlignment.Near, StringAlignment.Center);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Visual, Radius); }
    }

    // ---------------------------------------------------------------- toggle
    // A labelled row; the pill sits at the end, or at the start for the footer.
    sealed class ToggleRow : GlassControl
    {
        internal bool On;
        internal string Sub;
        float t;
        readonly string label;
        readonly bool leading;
        readonly Action<bool> changed;

        internal ToggleRow(Window w, string label, string sub, bool leading, bool on, Action<bool> changed) : base(w, true)
        {
            this.label = label; Sub = sub; this.leading = leading; this.changed = changed;
            On = on; t = on ? 1 : 0;
            AccessibleRole = AccessibleRole.CheckButton;
            AccessibleName = label;
            Checkable = true;
            AccChecked = on;
            AccAction = "Toggle";
        }

        internal void SetOn(bool on)
        {
            if (On == on) return;
            On = on;
            AccChecked = on;
            Notify(AccessibleEvents.StateChange);
            W.Kick(this);
        }

        internal override void Activate()
        {
            SetOn(!On);
            if (changed != null) changed(On);
        }

        internal override int Step(double dt, double now)
        {
            int b = base.Step(dt, now);
            return W.Approach(ref t, On ? 1 : 0, dt) ? 2 : b;
        }

        internal float Natural() { return (float)Math.Ceiling(3 + 36 + 12 + W.Measure(label, F.Label) / S + 3); }

        RectangleF Pill { get { return L(leading ? 3 : LW - 39, (LH - 20) / 2, 36, 20); } }

        protected override void Draw(Graphics g)
        {
            RectangleF p = Pill;
            float r = 10 * S;
            FillRound(g, Mix(P.Off, P.Accent, t), p, r);
            if (t < 1) {
                FillRound(g, Fade(P.Hover, HoverT * (1 - t)), p, r);
                StrokeRound(g, Fade(P.Line, 1 - t), p, r, Hair);
            }
            if (t > 0) TopEdge(g, Color.FromArgb((int)(64 * t), 255, 255, 255), p, r, Hair);
            float k = 7 * S, kx = p.X + (3 + 7 + 16 * t) * S, ky = p.Y + 10 * S;
            Dot(g, Color.FromArgb(50, 0, 0, 0), kx, ky + S, k + 0.5f * S);
            Dot(g, Mix(P.Knob, P.KnobOn, t), kx, ky, k);

            float tx = leading ? 51 : 3, tw = leading ? LW - 54 : LW - 58;
            if (Sub == null) {
                DrawText(g, label, F.Label, P.Text, L(tx, 0, tw, LH), StringAlignment.Near, StringAlignment.Center);
            } else {    // label over hint, the pair centred in the row
                float top = (LH - 39) / 2;
                DrawText(g, label, F.Label, P.Text, L(tx, top, tw, 20), StringAlignment.Near, StringAlignment.Center);
                DrawText(g, Sub, F.Hint, P.Muted, L(tx, top + 21, tw, 18), StringAlignment.Near, StringAlignment.Center);
            }
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Pill, 10 * S); }
    }

    // ------------------------------------------------------------ alert chip
    // One channel (Glow, Sound, Toast) for one kind of wait: an icon and a
    // label, accent-tinted when on. A check button to accessibility.
    sealed class AlertChip : GlassControl
    {
        static readonly string[] Glyphs = { "\uE706", "\uE767", "\uE7E7" };
        static readonly string[] Names = { "Glow", "Sound", "Toast" };
        readonly WaitKind kind;
        readonly int ch;
        bool on;
        float t;

        internal AlertChip(Window w, WaitKind kind, int ch) : base(w, true)
        {
            this.kind = kind; this.ch = ch;
            AccessibleRole = AccessibleRole.CheckButton;
            AccessibleName = Names[ch] + (kind == WaitKind.Blocked ? " when Claude is blocked" : " when an answer is ready");
            AccAction = "Toggle";
            Checkable = true;
            on = AccChecked = w.Channel(kind, ch);
            t = on ? 1 : 0;
        }

        internal void Sync()
        {
            bool v = W.Channel(kind, ch);
            if (v == on) return;
            on = AccChecked = v;
            Notify(AccessibleEvents.StateChange);
            W.Kick(this);
        }

        internal override void Activate() { W.SetChannel(kind, ch, !on); }

        internal override int Step(double dt, double now)
        {
            int b = base.Step(dt, now);
            return W.Approach(ref t, on ? 1 : 0, dt) ? 2 : b;
        }

        // Logical width of the visual: 10 px padding, icon, 6 px, label, 10 px.
        internal float Natural()
        {
            return (float)Math.Ceiling(20 + 6 + (W.Measure(Glyphs[ch], F.Ic13) + W.Measure(Names[ch], F.Hint)) / S);
        }

        RectangleF Visual { get { return L(3, 3, LW - 6, LH - 6); } }

        protected override void Draw(Graphics g)
        {
            RectangleF v = Visual;
            if (Down && Enabled) v.Offset(0, Hair);     // pressed: 1 px down
            float r = 7 * S;
            FillRound(g, Mix(P.Fill, P.ChipOn, t), v, r);
            FillRound(g, Fade(P.Hover, HoverT), v, r);
            FillRound(g, Color.FromArgb((int)(30 * PressT), 0, 0, 0), v, r);
            StrokeRound(g, Mix(P.Line, P.ChipEdge, t), v, r, Hair);
            TopEdge(g, Fade(P.Hi, t), v, r, Hair);
            Color fg = Mix(P.Muted, P.ChipText, t);
            float iw = W.Measure(Glyphs[ch], F.Ic13), tw = W.Measure(Names[ch], F.Hint), gap = 6 * S;
            float x = v.X + (v.Width - (iw + gap + tw)) / 2;
            DrawText(g, Glyphs[ch], F.Ic13, fg, new RectangleF(x, v.Y, iw + 1, v.Height), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, Names[ch], F.Hint, fg, new RectangleF(x + iw + gap, v.Y, tw + 1, v.Height), StringAlignment.Near, StringAlignment.Center);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Visual, 7 * S); }
    }

    // ---------------------------------------------------------------- slider
    // Label and mono value above a track; the thumb overhangs the track ends,
    // so the control is 12 px wider on each side.
    sealed class Slider : GlassControl
    {
        readonly string label;
        readonly double min, max, step, big;
        double val;
        readonly Func<double, string> fmt;
        readonly Action<double> changed;
        const float X0 = 12;

        internal Slider(Window w, string label, double min, double max, double step, double big, double v,
                        Func<double, string> fmt, Action<double> changed) : base(w, true)
        {
            this.label = label; this.min = min; this.max = max; this.step = step; this.big = big;
            this.fmt = fmt; this.changed = changed;
            val = Snap(v);
            AccessibleRole = AccessibleRole.Slider;
            AccessibleName = label;
            AccValue = fmt(val);
        }

        double Snap(double v) { return Math.Max(min, Math.Min(max, min + Math.Round((v - min) / step) * step)); }

        internal void SetValue(double v, bool raise)
        {
            v = Snap(v);
            if (v == val) return;
            val = v;
            AccValue = fmt(v);
            Notify(AccessibleEvents.ValueChange);
            Invalidate();
            if (raise && changed != null) changed(v);
        }

        float TrackW { get { return LW - 2 * X0; } }
        float Frac { get { return (float)((val - min) / (max - min)); } }

        protected override void Press(Point p) { Drag(p); }
        protected override void Drag(Point p) { SetValue(min + (p.X / S - X0) / TrackW * (max - min), true); }

        protected override bool IsInputKey(Keys k)
        {
            switch (k) {
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                case Keys.Home: case Keys.End: case Keys.PageUp: case Keys.PageDown: return true;
            }
            return base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            switch (e.KeyCode) {
                case Keys.Left: case Keys.Down: SetValue(val - step, true); break;
                case Keys.Right: case Keys.Up: SetValue(val + step, true); break;
                case Keys.PageDown: SetValue(val - big, true); break;
                case Keys.PageUp: SetValue(val + big, true); break;
                case Keys.Home: SetValue(min, true); break;
                case Keys.End: SetValue(max, true); break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
        }

        PointF Thumb { get { return new PointF((X0 + Frac * TrackW) * S, 35 * S); } }

        protected override void Draw(Graphics g)
        {
            DrawText(g, label, F.Label, P.Text, L(X0, 0, TrackW, 20), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, fmt(val), F.Mono, P.Muted, L(X0, 0, TrackW, 20), StringAlignment.Far, StringAlignment.Center);
            FillRound(g, P.Track, L(X0, 33, TrackW, 4), 2 * S);
            FillRound(g, P.Accent, L(X0, 33, Frac * TrackW, 4), 2 * S);
            PointF c = Thumb;
            Dot(g, Color.FromArgb(60, 0, 0, 0), c.X, c.Y + S, 9 * S);              // 0 1px 3px shadow
            Dot(g, Color.FromArgb(64, 0, 0, 0), c.X, c.Y, 9 * S);                  // 0 0 0 1px ring
            Dot(g, P.Knob, c.X, c.Y, 8 * S);
            if (Down || HoverT > 0) Dot(g, Fade(P.Accent, Math.Max(HoverT, PressT) * .9f), c.X, c.Y, (3 + PressT) * S);
        }

        protected override void DrawFocus(Graphics g)
        {
            PointF c = Thumb;
            Circle(g, P.FocusGap, c.X, c.Y, 9 * S, 2 * S);
            Circle(g, P.Focus, c.X, c.Y, 11 * S, 2 * S);
        }
    }

    // ---------------------------------------------------------------- swatch
    sealed class SwatchRow : GlassControl
    {
        readonly WaitKind kind;
        readonly string label;

        internal SwatchRow(Window w, WaitKind kind, string label) : base(w, true)
        {
            this.kind = kind; this.label = label;
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleName = label + " colour";
            AccAction = "Choose colour";
            AccValue = GlowConfig.Hex(Value);
        }

        Color Value { get { return kind == WaitKind.Done ? W.Cfg.DoneColor : W.Cfg.BlockedColor; } }

        internal void Sync()
        {
            AccValue = GlowConfig.Hex(Value);
            Notify(AccessibleEvents.ValueChange);
            Invalidate();
        }

        internal override void Activate() { W.PickColor(kind); }

        protected override void Draw(Graphics g)
        {
            FillRound(g, Fade(P.Hover, Math.Max(HoverT, PressT)), L(0, 0, LW, LH), 6 * S);
            RectangleF sw = L(8, 5, 26, 26);
            FillRound(g, Value, sw, 6 * S);
            StrokeRound(g, Color.FromArgb(51, 255, 255, 255), sw, 6 * S, Hair);
            TopEdge(g, Color.FromArgb(64, 255, 255, 255), sw, 6 * S, Hair);
            DrawText(g, label, F.Label, P.Text, L(46, 0, LW - 46 - 110, LH), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, "\uE76C", F.Ic10, P.Muted, L(LW - 20, 0, 12, LH), StringAlignment.Center, StringAlignment.Center);
            DrawText(g, GlowConfig.Hex(Value), F.Mono, P.Muted, L(LW - 132, 0, 100, LH), StringAlignment.Far, StringAlignment.Center);
        }

        protected override void DrawFocus(Graphics g) { StrokeRound(g, P.Focus, L(0, 0, LW, LH), 6 * S, 2 * S); }
    }

    // ------------------------------------------------------ segmented control
    // Which colour the in-window preview (and Show on screen) uses.
    sealed class Segmented : GlassControl
    {
        int sel;
        float t;
        readonly Action<WaitKind> changed;
        static readonly string[] Names = { "Blocked", "Answer ready" };

        internal Segmented(Window w, Action<WaitKind> changed) : base(w, true)
        {
            this.changed = changed;
            AccessibleRole = AccessibleRole.PageTabList;
            AccessibleName = "Preview colour";
            AccValue = Names[0];
        }

        internal void SelectKind(WaitKind k) { Choose(k == WaitKind.Done ? 1 : 0); }

        void Choose(int i)
        {
            if (i == sel) return;
            sel = i;
            AccValue = Names[i];
            Notify(AccessibleEvents.ValueChange);
            W.Kick(this);
            if (changed != null) changed(i == 1 ? WaitKind.Done : WaitKind.Blocked);
        }

        internal override void Activate() { Choose(1 - sel); }
        protected override bool Hits(Point p) { return false; }    // the press already chose
        protected override void Press(Point p) { Choose(p.X < Width / 2 ? 0 : 1); }

        internal override int Step(double dt, double now)
        {
            int b = base.Step(dt, now);
            return W.Approach(ref t, sel, dt) ? 2 : b;
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Home || k == Keys.End || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Home) { Choose(0); e.Handled = true; return; }
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.End) { Choose(1); e.Handled = true; return; }
            base.OnKeyDown(e);
        }

        RectangleF Visual { get { return L(3, 3, LW - 6, LH - 6); } }

        protected override void Draw(Graphics g)
        {
            RectangleF v = Visual;
            FillRound(g, P.Fill, v, 7 * S);
            StrokeRound(g, P.Line, v, 7 * S, Hair);
            float segW = (v.Width - 4 * S) / 2;
            RectangleF pill = new RectangleF(v.X + 2 * S + t * segW, v.Y + 2 * S, segW, v.Height - 4 * S);
            FillRound(g, Color.FromArgb(40, 0, 0, 0), new RectangleF(pill.X, pill.Y + S, pill.Width, pill.Height), 5 * S);
            FillRound(g, P.FillOn, pill, 5 * S);
            TopEdge(g, P.Hi, pill, 5 * S, Hair);
            for (int i = 0; i < 2; i++) {
                RectangleF cell = new RectangleF(v.X + 2 * S + i * segW, v.Y, segW, v.Height);
                float tw = W.Measure(Names[i], F.Hint), cw = 13 * S + tw;
                float x = cell.X + (cell.Width - cw) / 2;
                Dot(g, i == 0 ? W.Cfg.BlockedColor : W.Cfg.DoneColor, x + 3.5f * S, cell.Y + cell.Height / 2, 3.5f * S);
                Color fg = Mix(P.Muted, P.SelText, 1 - Math.Min(1, Math.Abs(t - i)));
                DrawText(g, Names[i], F.Hint, fg, new RectangleF(x + 13 * S, cell.Y, tw + 1, cell.Height), StringAlignment.Near, StringAlignment.Center);
            }
            if (HoverT > 0) FillRound(g, Fade(P.Hover, HoverT * .6f), v, 7 * S);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Visual, 7 * S); }
    }

    // --------------------------------------------------------------- preview
    // A miniature screen with the glow at its edges: current colour, intensity
    // and thickness, breathing like the real one when pulse is on.
    //
    // The still picture and the glow at full strength are rendered once per
    // change, as premultiplied pixels; a breathing frame only re-blends the glow
    // pixels at the current alpha, so breathing costs next to nothing.
    sealed class PreviewScreen : GlassControl
    {
        int[] still, glow, frame, lit;
        Surface shown;
        Palette keyPal;
        Color keyColor;
        double keyIntensity;
        int keyThickness;
        Size keySize;

        internal PreviewScreen(Window w) : base(w, false)
        {
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "Preview of the glow";
        }

        bool Breathing { get { return W.Motion && W.Cfg.Pulse && W.PreviewKind == WaitKind.Blocked; } }
        Color GlowColor { get { return W.PreviewKind == WaitKind.Done ? W.Cfg.DoneColor : W.Cfg.BlockedColor; } }

        internal void Sync() { if (Breathing) W.Kick(this); else Invalidate(); }

        internal override int Step(double dt, double now) { return Breathing ? 1 : 0; }

        protected override void Draw(Graphics g) { }     // painted from the cache below

        protected override void OnPaint(PaintEventArgs e)
        {
            if (P == null || F == null || Width <= 0 || Height <= 0) return;
            Color c = GlowColor;
            if (still == null || keyPal != P || keyColor != c || keyIntensity != W.Cfg.Intensity
                || keyThickness != W.Cfg.Thickness || keySize != Size) Render(c);

            // Same curve as the overlay: 0.75 + 0.25 cos, so 50-100% of intensity.
            double breath = Breathing ? 0.75 + 0.25 * Math.Cos(2 * Math.PI * Window.Now() / W.Cfg.PulseMs) : 1;
            int k = (int)Math.Round(breath * 256);
            Array.Copy(still, frame, still.Length);
            foreach (int i in lit) {
                int gp = glow[i], bp = frame[i];
                int ga = (int)((uint)gp >> 24) * k >> 8, gr = ((gp >> 16) & 255) * k >> 8;
                int gg = ((gp >> 8) & 255) * k >> 8, gb = (gp & 255) * k >> 8, inv = 255 - ga;
                frame[i] = ((ga + ((int)((uint)bp >> 24) * inv + 127) / 255) << 24)
                         | ((gr + (((bp >> 16) & 255) * inv + 127) / 255) << 16)
                         | ((gg + (((bp >> 8) & 255) * inv + 127) / 255) << 8)
                         | (gb + ((bp & 255) * inv + 127) / 255);
            }
            N.GdiFlush();       // no blit from the last frame may still be reading these bits
            Marshal.Copy(frame, 0, shown.Bits, frame.Length);
            Rectangle r = e.ClipRectangle;
            shown.BlitTo(e.Graphics, r, r.X, r.Y);
        }

        void Render(Color c)
        {
            keyPal = P; keyColor = c; keyIntensity = W.Cfg.Intensity; keyThickness = W.Cfg.Thickness; keySize = Size;
            if (shown != null) shown.Dispose();
            shown = new Surface(Width, Height);
            using (Graphics g = Graphics.FromImage(shown.View)) {
                g.TranslateTransform(-Left, -Top);
                W.PaintBackdrop(g, Bounds);
                g.ResetTransform();
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                DrawStill(g);
            }
            still = Pixels(shown.View);
            using (Graphics g = Graphics.FromImage(shown.View)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                DrawGlow(g, c);
            }
            glow = Pixels(shown.View);
            frame = new int[still.Length];
            List<int> on = new List<int>();
            for (int i = 0; i < glow.Length; i++) if (glow[i] != 0) on.Add(i);
            lit = on.ToArray();
        }

        static int[] Pixels(Bitmap b)
        {
            BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            int[] px = new int[b.Width * b.Height];
            Marshal.Copy(d.Scan0, px, 0, px.Length);
            b.UnlockBits(d);
            return px;
        }

        RectangleF Screen { get { return L(0, 0, LW, 164); } }

        // Content goes into a layer that then fills the rounded outline, so the
        // corners are antialiased (a clip is not).
        void FillScreen(Graphics g, RectangleF r, float rad, Action<Graphics, Rectangle> content)
        {
            Rectangle lr = Rectangle.Ceiling(r);
            using (Bitmap layer = new Bitmap(Math.Max(1, lr.Width), Math.Max(1, lr.Height), PixelFormat.Format32bppPArgb)) {
                using (Graphics lg = Graphics.FromImage(layer)) {
                    lg.SmoothingMode = SmoothingMode.AntiAlias;
                    lg.PixelOffsetMode = PixelOffsetMode.Half;
                    content(lg, new Rectangle(0, 0, lr.Width, lr.Height));
                }
                using (TextureBrush tb = new TextureBrush(layer))
                using (GraphicsPath path = Round(r, rad)) {
                    tb.TranslateTransform(lr.X, lr.Y);
                    g.FillPath(tb, path);
                }
            }
        }

        void DrawStill(Graphics g)
        {
            RectangleF scr = Screen;
            float rad = 10 * S;
            FillScreen(g, scr, rad, delegate (Graphics lg, Rectangle lr) {
                lg.Clear(P.Screen);
                AppWindow(lg, L(26, 24, 150, 90), .025);
                AppWindow(lg, L(126, 54, 150, 80), .035);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(13, 255, 255, 255))) lg.FillRectangle(b, L(0, 151, LW, 13));
                using (SolidBrush b = new SolidBrush(Color.FromArgb(18, 255, 255, 255))) lg.FillRectangle(b, 0, Px(151 * S), lr.Width, Hair);
            });
            StrokeRound(g, Color.FromArgb(26, 255, 255, 255), scr, rad, Hair);
            TopEdge(g, Color.FromArgb(15, 255, 255, 255), RectangleF.Inflate(scr, -Hair, -Hair), rad, Hair);
            float cx = LW / 2;      // the stand and its base
            using (SolidBrush b = new SolidBrush(P.Line)) {
                g.FillPolygon(b, new PointF[] {
                    new PointF((cx - 12.9f) * S, 164 * S), new PointF((cx + 12.9f) * S, 164 * S),
                    new PointF((cx + 23) * S, 173 * S), new PointF((cx - 23) * S, 173 * S) });
            }
            FillRound(g, P.Line, L(cx - 46, 173, 92, 3), 2 * S);
        }

        void AppWindow(Graphics g, RectangleF r, double fill)
        {
            FillRound(g, Color.FromArgb((int)(fill * 255), 255, 255, 255), r, 6 * S);
            StrokeRound(g, Color.FromArgb(18, 255, 255, 255), r, 6 * S, Hair);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(18, 255, 255, 255)))
                g.FillRectangle(b, r.X + Hair, r.Y + Px(14 * S), r.Width - 2 * Hair, Hair);
        }

        // Inside the screen's border. Each edge: full alpha at the edge, 30% at
        // 45% in, nothing at the end; the four overlap at the corners, as the
        // real strips do.
        void DrawGlow(Graphics g, Color c)
        {
            RectangleF inner = RectangleF.Inflate(Screen, -Hair, -Hair);
            float a = (float)W.Cfg.Intensity;
            // ponytail: thickness is scaled by eye (42 px -> 11 px, so the band
            // reads on a 290 px screen) with a 3 px floor, not by the real screen's proportions.
            float t = Math.Max(3, W.Cfg.Thickness * 11f / 42f) * S;
            FillScreen(g, inner, 10 * S - Hair, delegate (Graphics lg, Rectangle r) {
                Edge(lg, c, a, new RectangleF(r.X, r.Y, r.Width, t), LinearGradientMode.Vertical, false);
                Edge(lg, c, a, new RectangleF(r.X, r.Bottom - t, r.Width, t), LinearGradientMode.Vertical, true);
                Edge(lg, c, a, new RectangleF(r.X, r.Y, t, r.Height), LinearGradientMode.Horizontal, false);
                Edge(lg, c, a, new RectangleF(r.Right - t, r.Y, t, r.Height), LinearGradientMode.Horizontal, true);
            });
        }

        static void Edge(Graphics g, Color c, float a, RectangleF r, LinearGradientMode mode, bool reverse)
        {
            if (a <= 0 || r.Width <= 0 || r.Height <= 0) return;
            using (LinearGradientBrush b = new LinearGradientBrush(r, Color.Black, Color.Black, mode)) {
                ColorBlend cb = new ColorBlend(3);
                Color full = Fade(c, a), mid = Fade(c, a * .3f), none = Color.FromArgb(0, c);
                cb.Colors = reverse ? new Color[] { none, mid, full } : new Color[] { full, mid, none };
                cb.Positions = reverse ? new float[] { 0, .55f, 1 } : new float[] { 0, .45f, 1 };
                b.InterpolationColors = cb;
                b.WrapMode = WrapMode.TileFlipXY;
                g.FillRectangle(b, r);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && shown != null) shown.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- status
    sealed class StatusLine : GlassControl
    {
        St st = St.None;
        string head = "", meta = "";

        internal StatusLine(Window w) : base(w, false) { AccessibleRole = AccessibleRole.StaticText; }

        bool Live { get { return W.Motion && (st == St.Running || st == St.Starting); } }

        internal void Set(St s, string head, string meta)
        {
            if (s == st && head == this.head && meta == this.meta) return;
            st = s; this.head = head; this.meta = meta;
            AccessibleName = meta.Length > 0 ? head + ", " + meta : head;
            Notify(AccessibleEvents.NameChange);
            Sync();
        }

        internal void Sync() { if (Live) W.Kick(this); else Invalidate(); }

        internal override int Step(double dt, double now) { return Live ? 1 : 0; }

        // Only the dot moves; leave the text alone.
        Rectangle DotArea { get { return Rectangle.Ceiling(L(0, 0, 25, LH)); } }
        internal override void InvalidateFrame(int need) { Invalidate(DotArea); }

        protected override void Draw(Graphics g)
        {
            float cx = 12 * S, cy = LH / 2 * S, r = 4 * S;
            double now = Window.Now();
            switch (st) {
                case St.Running:
                    if (Live) {     // a ring that swells and fades every 2.4 s
                        double p = now % 2400 / 2400, e = 1 - Math.Pow(2, -10 * p);
                        Dot(g, Fade(P.Accent, (float)(.55 * (1 - e))), cx, cy, r * (float)(1 + 1.8 * e));
                    }
                    Dot(g, P.Accent, cx, cy, r);
                    break;
                case St.Starting:
                    Dot(g, Fade(P.Accent, Live ? (float)(.4 + .3 * (1 + Math.Cos(2 * Math.PI * now / 1200))) : 1), cx, cy, r);
                    break;
                case St.Paused:
                    Circle(g, P.Muted, cx, cy, r - .75f * S, 1.5f * S);
                    break;
                default:
                    Dot(g, P.Off, cx, cy, r);
                    break;
            }
            if (DotArea.Contains(Clip)) return;
            DrawText(g, head, F.Label, P.Text, L(26, 0, 200, LH), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, meta, F.Mono, P.Muted, L(26, 0, LW - 34, LH), StringAlignment.Far, StringAlignment.Center);
        }
    }

    // ---------------------------------------------------------------- health
    // One quiet line: hooks wired and the last signal, or which folder isn't
    // wired. The folder paths are in the tooltip and the accessible description.
    sealed class HealthLine : GlassControl
    {
        bool ok = true;
        string[] parts = new string[0];     // even: text, odd: a number (mono)

        internal HealthLine(Window w) : base(w, false) { AccessibleRole = AccessibleRole.StaticText; }

        internal void Set(bool ok, string[] parts, string detail)
        {
            string name = string.Concat(parts);
            if (ok == this.ok && name == AccessibleName && detail == AccessibleDescription) return;
            this.ok = ok;
            this.parts = parts;
            AccessibleName = name;
            AccessibleDescription = detail;
            W.Tips.SetToolTip(this, detail);
            Notify(AccessibleEvents.NameChange);
            Invalidate();
        }

        // Not disposed: Font.FontFamily hands back the font's own family object.
        static float Metric(Font f, bool ascent)
        {
            FontFamily ff = f.FontFamily;
            return f.Size * (ascent ? ff.GetCellAscent(f.Style) : ff.GetCellDescent(f.Style)) / ff.GetEmHeight(f.Style);
        }

        protected override void Draw(Graphics g)
        {
            Color c = ok ? P.Muted : P.Error;
            DrawText(g, ok ? "\uE73E" : "\uE7BA", F.Ic12, c, L(0, 0, 18, LH), StringAlignment.Near, StringAlignment.Center);
            // Text and numbers in two fonts share one baseline, centred on the text.
            float baseline = (LH * S + Metric(F.Hint, true) - Metric(F.Hint, false)) / 2;
            float x = 18 * S, right = LW * S;
            for (int i = 0; i < parts.Length && x < right; i++) {
                Font f = i % 2 == 1 ? F.Mono : F.Hint;
                float w = i == parts.Length - 1 ? right - x : W.Measure(parts[i], f);
                float top = baseline - Metric(f, true);
                DrawText(g, parts[i], f, c, new RectangleF(x, top, Math.Max(1, w + 1), LH * S), StringAlignment.Near, StringAlignment.Near);
                x += w;
            }
        }
    }

    // ----------------------------------------------------------------- error
    // A line in the error colour, wrapped, with an optional link at its end:
    // the error under the status (Open log), the toast note (Open notification
    // settings), and a kind's "all channels off" warning (no link, static text).
    sealed class ErrorLine : GlassControl
    {
        string msg = "";
        readonly string glyph, link;
        readonly Action act;
        const float LineH = 19;     // 13 px at ~1.45

        internal ErrorLine(Window w, string glyph, string link, Action act) : base(w, link != null)
        {
            this.glyph = glyph; this.link = link; this.act = act;
            AccessibleRole = link != null ? AccessibleRole.Link : AccessibleRole.StaticText;
            AccAction = link;
        }

        internal void Set(string m)
        {
            msg = m ?? "";
            AccessibleName = link != null ? msg + " " + link : msg;
            Invalidate();
        }

        internal override void Activate() { if (act != null) act(); }

        List<List<string>> Lines(float width)
        {
            List<string> tokens = new List<string>(msg.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (link != null) tokens.Add(link);
            List<List<string>> lines = new List<List<string>>();
            List<string> cur = new List<string>();
            float x = 0, space = W.Measure(" ", F.Hint) / S;
            for (int i = 0; i < tokens.Count; i++) {
                float tw = W.Measure(tokens[i], IsLink(i, tokens.Count) ? F.HintLink : F.Hint) / S;
                if (cur.Count > 0 && x + space + tw > width) { lines.Add(cur); cur = new List<string>(); x = 0; }
                if (cur.Count > 0) x += space;
                cur.Add(tokens[i]);
                x += tw;
            }
            lines.Add(cur);
            return lines;
        }

        // The link is always the last token, kept whole.
        bool IsLink(int i, int count) { return link != null && i == count - 1; }

        internal float HeightFor(float width) { return Lines(width - 21).Count * LineH; }

        protected override void Draw(Graphics g)
        {
            DrawText(g, glyph, F.Ic13, P.Error, L(3, 3.5f, 20, LineH), StringAlignment.Near, StringAlignment.Center);
            List<List<string>> lines = Lines(LW - 6 - 21);
            float space = W.Measure(" ", F.Hint);
            for (int li = 0; li < lines.Count; li++) {
                float x = 24 * S;
                for (int ti = 0; ti < lines[li].Count; ti++) {
                    bool isLink = link != null && li == lines.Count - 1 && ti == lines[li].Count - 1;
                    Font f = isLink ? F.HintLink : F.Hint;
                    float tw = W.Measure(lines[li][ti], f);
                    DrawText(g, lines[li][ti], f, isLink ? Mix(P.Error, P.Text, HoverT * .5f) : P.Error,
                         new RectangleF(x, (3 + li * LineH) * S, tw + 1, LineH * S), StringAlignment.Near, StringAlignment.Center);
                    x += tw + space;
                }
            }
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, L(3, 3, LW - 6, LH - 6), 4 * S); }
    }

    // ----------------------------------------------------------- session row
    sealed class SessionRow : GlassControl
    {
        internal string Key;
        WaitingSession s;
        string meta;

        internal SessionRow(Window w, WaitingSession s) : base(w, true)
        {
            AccessibleRole = AccessibleRole.PushButton;
            AccAction = "Go to session";
            Cursor = Cursors.Hand;
            Update(s);
            W.Tips.SetToolTip(this, (string.IsNullOrEmpty(s.Project) ? s.Name : s.Project)
                + "\nClick to go to this session. The x, or Delete, dismisses it.");
        }

        // Name is Claude's own session name when it has one; the tooltip keeps
        // the project path.
        internal void Update(WaitingSession ns)
        {
            bool renamed = s != null && s.Name != ns.Name;
            s = ns;
            Key = ns.Key;
            // A failed jump says so in place of the age, for 3 s.
            string m = noted && unchecked(Environment.TickCount - noteUntil) < 0 ? "couldn't find its window"
                : (ns.Kind == WaitKind.Blocked ? "blocked" : "answer ready") + " \u00B7 " + Age(ns.Age);
            AccessibleName = "Go to " + ns.Name;
            if (renamed) Invalidate();
            if (m == meta) return;
            meta = m;
            AccValue = m;
            Invalidate();
        }

        RectangleF X { get { return L(LW - 34, (LH - 24) / 2, 24, 24); } }
        // The whole row goes to the session; its x dismisses it. Where the press
        // landed decides, so a keyboard activation (no press) always jumps.
        Point pressAt = new Point(-1, -1);
        bool noted;          // TickCount goes negative after ~25 days up, so not just a time
        int noteUntil;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            pressAt = e.Location;
            base.OnMouseDown(e);
        }

        internal override void Activate()
        {
            bool onX = X.Contains(pressAt);
            pressAt = new Point(-1, -1);
            if (onX) { W.Dismiss(Key); return; }
            if (W.Jump(Key)) return;
            noted = true;
            noteUntil = unchecked(Environment.TickCount + 3000);
            meta = null;
            Update(s);
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Delete || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) { e.Handled = true; W.Dismiss(Key); return; }
            base.OnKeyDown(e);
        }

        internal override int Step(double dt, double now)
        {
            int r = base.Step(dt, now);
            SessionRow next = W.RowNear(this, 1);     // it hides the hairline between us
            if (next != null) next.Invalidate();
            return r;
        }

        protected override void Draw(Graphics g)
        {
            SessionRow prev = W.RowNear(this, -1);
            if (prev != null) {
                float hide = Math.Max(HoverT, prev.HoverT);
                using (SolidBrush b = new SolidBrush(Fade(P.Line, 1 - hide))) g.FillRectangle(b, 0, 0, Width, Hair);
            }
            FillRound(g, Fade(P.Hover, HoverT), L(0, 0, LW, LH), 6 * S);
            Dot(g, s.Kind == WaitKind.Blocked ? W.Cfg.BlockedColor : W.Cfg.DoneColor, 14 * S, 18 * S, 4 * S);
            DrawText(g, s.Name, F.Label, P.Text, L(30, 8, LW - 76, 20), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, meta, F.Mono, P.Muted, L(30, 29, LW - 76, 17), StringAlignment.Near, StringAlignment.Center);
            RectangleF x = X;
            FillRound(g, Mix(Fade(P.FillOn, HoverT), Color.FromArgb(40, 0, 0, 0), PressT * .5f), x, 5 * S);
            DrawText(g, "\uE711", F.Ic9, Mix(P.Muted, P.Text, HoverT), x, StringAlignment.Center, StringAlignment.Center);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, X, 5 * S); }
    }

    // A 32bpp top-down DIB section that GDI+ draws into directly. BitBlt from it
    // is a raw copy, premultiplied alpha included, and many times cheaper than
    // GDI+ DrawImage onto a window DC (milliseconds per frame, measured).
    sealed class Surface : IDisposable
    {
        internal readonly int Width, Height;
        internal readonly IntPtr Bits;
        internal readonly Bitmap View;
        readonly IntPtr dc, dib, old;

        internal Surface(int w, int h)
        {
            Width = w; Height = h;
            N.BITMAPINFOHEADER bi = new N.BITMAPINFOHEADER();
            bi.biSize = 40; bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            dc = N.CreateCompatibleDC(IntPtr.Zero);
            IntPtr bits;
            dib = N.CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) { N.DeleteDC(dc); throw new OutOfMemoryException("CreateDIBSection"); }
            Bits = bits;
            old = N.SelectObject(dc, dib);
            View = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
        }

        internal void BlitTo(Graphics target, Rectangle dst, int srcX, int srcY)
        {
            IntPtr hdc = target.GetHdc();
            try { N.BitBlt(hdc, dst.X, dst.Y, dst.Width, dst.Height, dc, srcX, srcY, 0x00CC0020 /* SRCCOPY */); }
            finally { target.ReleaseHdc(hdc); }
        }

        internal void BlitTo(Graphics target, Rectangle dst) { BlitTo(target, dst, 0, 0); }

        public void Dispose()
        {
            View.Dispose();
            N.SelectObject(dc, old);
            N.DeleteObject(dib);
            N.DeleteDC(dc);
        }
    }

    // ------------------------------------------------------------------ native
    static class N
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER {
            internal uint biSize; internal int biWidth, biHeight; internal ushort biPlanes, biBitCount;
            internal uint biCompression, biSizeImage; internal int biXPelsPerMeter, biYPelsPerMeter; internal uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_MEMORY_COUNTERS {
            internal uint cb, PageFaultCount;
            internal IntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("kernel32.dll")] internal static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll")] internal static extern bool K32GetProcessMemoryInfo(IntPtr h, ref PROCESS_MEMORY_COUNTERS c, uint size);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] internal static extern bool GdiFlush();

        internal delegate bool EnumProc(IntPtr h, IntPtr l);

        [StructLayout(LayoutKind.Sequential)]
        internal struct MARGINS { internal int L, R, T, B; internal MARGINS(int v) { L = v; R = v; T = v; B = v; } }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { internal int L, T, R, B; }

        [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr v);
        [DllImport("shcore.dll")] internal static extern int SetProcessDpiAwareness(int v);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetProp(IntPtr h, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool SetProp(IntPtr h, string name, IntPtr v);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr RemoveProp(IntPtr h, string name);
        [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint ini);
        [DllImport("dwmapi.dll")] internal static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
        [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] internal static extern bool PlaySound(string sound, IntPtr module, uint flags);
    }
}
