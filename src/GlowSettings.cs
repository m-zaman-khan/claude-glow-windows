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

internal static partial class GlowSettings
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

    // ------------------------------------------------------------ colour maths
    // WCAG relative luminance; below 0.06 a glow is hard to see on a dark screen.
    static bool TooDark(Color c) { return .2126 * Lin(c.R) + .7152 * Lin(c.G) + .0722 * Lin(c.B) < 0.06; }
    static double Lin(int v) { double x = v / 255.0; return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4); }

    // "#rrggbb" or "rrggbb"; anything else, 3-digit shorthand included, is not a colour.
    static bool TryHex(string s, out Color c)
    {
        c = Color.Empty;
        string t = (s ?? "").Trim();
        if (t.StartsWith("#", StringComparison.Ordinal)) t = t.Substring(1);
        int v;
        if (t.Length != 6 || !int.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v)) return false;
        c = Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255);
        return true;
    }

    // Hue in degrees, saturation and value 0..1.
    static void ToHsv(Color c, out float h, out float s, out float v)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
        float max = Math.Max(r, Math.Max(g, b)), d = max - Math.Min(r, Math.Min(g, b));
        v = max;
        s = max <= 0 ? 0 : d / max;
        h = 0;
        if (d <= 0) return;
        if (max == r) h = 60 * ((g - b) / d);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    static Color FromHsv(float h, float s, float v)
    {
        h = (h % 360 + 360) % 360;
        float c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c, r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromArgb(255, Byte8(r + m), Byte8(g + m), Byte8(b + m));
    }

    static int Byte8(float f) { return Math.Max(0, Math.Min(255, (int)Math.Round(f * 255))); }
    static float Clamp01(float f) { return Math.Max(0f, Math.Min(1f, f)); }

    enum St { None, Stopped, Starting, Running, Paused }
}
