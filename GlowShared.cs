//  GlowShared.cs - the contract between the overlay (Glow.cs) and the settings
//  window (GlowSettings.cs): where state lives, what each file in it means, and
//  how one process finds the other. All three sources compile into one Glow.exe.
//
//  Everything here is plain files and named kernel objects, because the two
//  sides are separate processes that may each be running or not.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class GlowArgs
{
    static bool IsSwitch(string a) { return !string.IsNullOrEmpty(a) && (a[0] == '-' || a[0] == '/'); }
    static string Name(string a) { return a.TrimStart('-', '/').ToLowerInvariant(); }

    // True if the flag is present as -flag, --flag or /flag, case-insensitive.
    public static bool Has(string[] args, string flag)
    {
        if (args == null) return false;
        string f = flag.ToLowerInvariant();
        foreach (string a in args) if (IsSwitch(a) && Name(a) == f) return true;
        return false;
    }

    // The token after -key, or null.
    public static string Value(string[] args, string key)
    {
        if (args == null) return null;
        string k = key.ToLowerInvariant();
        for (int i = 0; i < args.Length - 1; i++) if (IsSwitch(args[i]) && Name(args[i]) == k) return args[i + 1];
        return null;
    }
}

public sealed class GlowConfig
{
    public Color BlockedColor = Color.FromArgb(0xFF, 0x73, 0x00);
    public Color DoneColor    = Color.FromArgb(0x3D, 0x9B, 0xFF);
    public double Intensity   = 0.55;
    public int Thickness      = 42;
    public bool Pulse         = true;
    public bool SoundBlocked  = false;
    public bool SoundDone     = false;
    public int GraceMs        = 3000;
    public int DoneTtlMs      = 5000;
    public int FadeMs         = 180;
    public int PollMs         = 150;
    public int PulseMs        = 4000;

    // Switches that take no value. ApplyArgs must not swallow the token after them.
    static readonly string[] Flags = { "settings", "ensure", "revived" };

    // One key/value. A bad value keeps the default and says nothing: a typo in a
    // hand-edited file must not stop the overlay starting.
    public bool Apply(string key, string value)
    {
        if (key == null || value == null) return false;
        string v = value.Trim();
        CultureInfo ic = CultureInfo.InvariantCulture;
        try {
            switch (key.Trim().ToLowerInvariant()) {
                case "color":
                case "blockedcolor": BlockedColor = ParseColor(v); return true;
                case "donecolor":    DoneColor = ParseColor(v); return true;
                case "intensity": {
                    // "NaN" parses, and slips past a clamp: Max/Min pass it straight
                    // through, and an invisible glow is the worst failure there is.
                    double d = double.Parse(v, NumberStyles.Float, ic);
                    if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                    Intensity = Math.Max(0.0, Math.Min(1.0, d));
                    return true;
                }
                case "thickness":    Thickness = Math.Max(1, Math.Min(400, int.Parse(v, ic))); return true;
                case "pulse":        Pulse = ParseBool(v); return true;
                case "soundblocked": SoundBlocked = ParseBool(v); return true;
                case "sounddone":    SoundDone = ParseBool(v); return true;
                case "gracems":      GraceMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "donettlms":    DoneTtlMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "fadems":       FadeMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "pollms":       PollMs = Math.Max(30, int.Parse(v, ic)); return true;
                case "pulsems":      PulseMs = Math.Max(1000, int.Parse(v, ic)); return true;
            }
        } catch { }
        return false;
    }

    // "-Key value" pairs from the command line, on top of whatever is loaded.
    public void ApplyArgs(string[] args)
    {
        if (args == null) return;
        for (int i = 0; i < args.Length; i++) {
            string a = args[i];
            if (string.IsNullOrEmpty(a) || (a[0] != '-' && a[0] != '/')) continue;
            string k = a.TrimStart('-', '/').ToLowerInvariant();
            if (Array.IndexOf(Flags, k) >= 0 || i + 1 >= args.Length) continue;
            if (Apply(k, args[i + 1]) || k == "statedir") i++;
        }
    }

    // Defaults, then the file if there is one.
    public static GlowConfig Load(string path)
    {
        GlowConfig c = new GlowConfig();
        try {
            if (path == null || !File.Exists(path)) return c;
            foreach (string line in File.ReadAllLines(path)) {
                string t = line.Trim();
                if (t.Length == 0 || t[0] == '#' || t[0] == ';') continue;
                int eq = t.IndexOf('=');
                if (eq > 0) c.Apply(t.Substring(0, eq), t.Substring(eq + 1));
            }
        } catch { }
        return c;
    }

    // Written beside the target and swapped in, so the overlay - which re-reads the
    // file whenever its timestamp moves - never sees half of it.
    public void Save(string path)
    {
        CultureInfo ic = CultureInfo.InvariantCulture;
        StringBuilder sb = new StringBuilder();
        sb.Append("# claude-glow settings. Written by the settings window; safe to edit by hand.\r\n");
        sb.Append("blockedColor=").Append(Hex(BlockedColor)).Append("\r\n");
        sb.Append("doneColor=").Append(Hex(DoneColor)).Append("\r\n");
        sb.Append("intensity=").Append(Intensity.ToString("0.###", ic)).Append("\r\n");
        sb.Append("thickness=").Append(Thickness.ToString(ic)).Append("\r\n");
        sb.Append("pulse=").Append(Pulse ? "true" : "false").Append("\r\n");
        sb.Append("soundBlocked=").Append(SoundBlocked ? "true" : "false").Append("\r\n");
        sb.Append("soundDone=").Append(SoundDone ? "true" : "false").Append("\r\n");
        sb.Append("graceMs=").Append(GraceMs.ToString(ic)).Append("\r\n");
        sb.Append("doneTtlMs=").Append(DoneTtlMs.ToString(ic)).Append("\r\n");
        sb.Append("fadeMs=").Append(FadeMs.ToString(ic)).Append("\r\n");
        sb.Append("pollMs=").Append(PollMs.ToString(ic)).Append("\r\n");
        sb.Append("pulseMs=").Append(PulseMs.ToString(ic)).Append("\r\n");

        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
        for (int attempt = 0; ; attempt++) {
            try {
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                return;
            } catch (IOException) {
                // The overlay may be reading it this very millisecond.
                if (attempt >= 5) throw;
                Thread.Sleep(20);
            }
        }
    }

    public static string Hex(Color c)
    {
        return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
    }

    static Color ParseColor(string v)
    {
        Color c = ColorTranslator.FromHtml(v);
        if (c.IsEmpty) throw new FormatException("empty colour");
        return Color.FromArgb(255, c);
    }

    static bool ParseBool(string v)
    {
        switch (v.ToLowerInvariant()) {
            case "true": case "1": case "on": case "yes": return true;
            case "false": case "0": case "off": case "no": return false;
        }
        throw new FormatException("not a boolean: " + v);
    }
}

public static class GlowPaths
{
    public static string DefaultStateDir {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-glow"); }
    }

    static string Full(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\', '/'); } catch { return p.TrimEnd('\\', '/'); }
    }

    // A -StateDir that names the default directory IS the default - however it is
    // spelled - so the overlay started at login and the one a hook revives with
    // -StateDir "%root%." are the same instance.
    public static string Resolve(string arg)
    {
        if (string.IsNullOrEmpty(arg) || arg.Trim().Length == 0) return DefaultStateDir;
        string f = Full(arg.Trim().Trim('"'));
        return IsDefault(f) ? DefaultStateDir : f;
    }

    public static bool IsDefault(string stateDir)
    {
        return string.Equals(Full(stateDir), Full(DefaultStateDir), StringComparison.OrdinalIgnoreCase);
    }

    public static string Sessions(string sd) { return Path.Combine(sd, "sessions"); }
    public static string Settings(string sd) { return Path.Combine(sd, "settings.ini"); }
    public static string Stopped(string sd)  { return Path.Combine(sd, "stopped"); }
    public static string Paused(string sd)   { return Path.Combine(sd, "paused"); }
    public static string Preview(string sd)  { return Path.Combine(sd, "preview"); }
    public static string Flag(string sd)     { return Path.Combine(sd, "glow"); }
    public static string Pid(string sd)      { return Path.Combine(sd, "pid"); }
    public static string Log(string sd)      { return Path.Combine(sd, "claude-glow.log"); }

    public static string OverlayMutexName(string sd)  { return "Local\\ClaudeCodeGlow" + Suffix(sd); }
    public static string SettingsMutexName(string sd) { return "Local\\ClaudeCodeGlowSettings" + Suffix(sd); }

    // Non-default directories (the tests') get their own instance. FNV-1a, not
    // string.GetHashCode, which .NET Core randomises per process.
    static string Suffix(string sd)
    {
        if (IsDefault(sd)) return "";
        uint h = 2166136261;
        foreach (char ch in Full(sd).ToLowerInvariant()) { h ^= ch; h *= 16777619; }
        return "-" + h.ToString("x8", CultureInfo.InvariantCulture);
    }
}

public enum WaitKind { None = 0, Done = 1, Blocked = 2 }

public sealed class WaitingSession
{
    public string File;       // the marker's full path
    public string Key;        // session key: the file name, minus ".done"
    public WaitKind Kind;
    public string Project;    // first line of the marker (CLAUDE_PROJECT_DIR), may be ""
    public string Name;       // the project's folder name, or the key's first 8 chars
    public TimeSpan Age;      // how long it has been waiting
    public bool Visible;      // waited out the grace, so it is worth lighting the screen
}

public static class GlowState
{
    public const uint CmdExit = 103;
    public const string OwnerClass = "ClaudeGlowWnd";
    public const string OwnerTitle = "claude-glow";
    public const int PreviewMs = 3000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    // ------------------------------------------------------------ sessions
    // Every blocked marker, and every finished one still inside grace + TTL.
    // Blocked first, then longest waiting first.
    public static List<WaitingSession> ListSessions(string sd, GlowConfig cfg, DateTime utcNow)
    {
        List<WaitingSession> list = new List<WaitingSession>();
        string[] files;
        try { files = Directory.GetFiles(GlowPaths.Sessions(sd)); } catch { return list; }
        foreach (string f in files) {
            DateTime written;
            try { written = System.IO.File.GetLastWriteTimeUtc(f); } catch { continue; }
            TimeSpan age = utcNow - written;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            bool done = f.EndsWith(".done", StringComparison.OrdinalIgnoreCase);
            if (done && age.TotalMilliseconds >= cfg.GraceMs + cfg.DoneTtlMs) continue;

            WaitingSession s = new WaitingSession();
            s.File = f;
            s.Key = done ? Path.GetFileNameWithoutExtension(f) : Path.GetFileName(f);
            s.Kind = done ? WaitKind.Done : WaitKind.Blocked;
            s.Project = ReadFirstLine(f);
            s.Name = NameFor(s.Project, s.Key);
            s.Age = age;
            s.Visible = age.TotalMilliseconds >= cfg.GraceMs;
            list.Add(s);
        }
        list.Sort(delegate (WaitingSession a, WaitingSession b) {
            int k = b.Kind.CompareTo(a.Kind);
            return k != 0 ? k : b.Age.CompareTo(a.Age);
        });
        return list;
    }

    // Finished turns nobody came back for. Without this an idle tab keeps the
    // directory non-empty forever. Returns how many were deleted.
    public static int SweepSpent(string sd, GlowConfig cfg, DateTime utcNow)
    {
        int n = 0;
        try {
            foreach (string f in Directory.GetFiles(GlowPaths.Sessions(sd), "*.done")) {
                try {
                    if ((utcNow - System.IO.File.GetLastWriteTimeUtc(f)).TotalMilliseconds >= cfg.GraceMs + cfg.DoneTtlMs) {
                        System.IO.File.Delete(f);
                        n++;
                    }
                } catch { }
            }
        } catch { }
        return n;
    }

    public static void Dismiss(string sd, string key)
    {
        TryDelete(Path.Combine(GlowPaths.Sessions(sd), key));
        TryDelete(Path.Combine(GlowPaths.Sessions(sd), key + ".done"));
    }

    // Everything at once, including markers left by sessions that died before
    // their SessionEnd hook could run.
    public static void DismissAll(string sd)
    {
        TryDelete(GlowPaths.Flag(sd));
        try { foreach (string f in Directory.GetFiles(GlowPaths.Sessions(sd))) TryDelete(f); } catch { }
    }

    static string NameFor(string project, string key)
    {
        if (!string.IsNullOrEmpty(project)) {
            string p = project.TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new char[] { '\\', '/' });
            string n = i >= 0 ? p.Substring(i + 1) : p;
            if (n.Length > 0) return n;
        }
        return key.Length > 8 ? key.Substring(0, 8) : key;
    }

    // glow.sh writes UTF-8; glow.cmd's echo writes the console's OEM code page.
    // Try strict UTF-8 first and fall back. Display only, so best effort.
    static string ReadFirstLine(string path)
    {
        try {
            byte[] buf;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                buf = new byte[Math.Min(4096, (int)fs.Length)];
                int read = 0;
                while (read < buf.Length) { int r = fs.Read(buf, read, buf.Length - read); if (r <= 0) break; read += r; }
            }
            string text;
            try { text = new UTF8Encoding(false, true).GetString(buf); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage).GetString(buf); }
            int nl = text.IndexOfAny(new char[] { '\r', '\n' });
            return (nl >= 0 ? text.Substring(0, nl) : text).Trim().TrimStart('\uFEFF');
        } catch { return ""; }
    }

    // ---------------------------------------------------------------- pause
    // When the pause ends, or null if not paused. Unreadable counts as not paused.
    public static DateTime? PausedUntil(string sd, DateTime utcNow)
    {
        try {
            string p = GlowPaths.Paused(sd);
            if (!System.IO.File.Exists(p)) return null;
            DateTime t = DateTime.Parse(System.IO.File.ReadAllText(p).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            if (t.Kind != DateTimeKind.Utc) t = t.ToUniversalTime();
            return t > utcNow ? (DateTime?)t : null;
        } catch { return null; }
    }

    public static void PauseFor(string sd, TimeSpan span)
    {
        System.IO.File.WriteAllText(GlowPaths.Paused(sd), DateTime.UtcNow.Add(span).ToString("o", CultureInfo.InvariantCulture));
    }

    public static void Resume(string sd) { TryDelete(GlowPaths.Paused(sd)); }

    // -------------------------------------------------------------- stopped
    // "You turned it off on purpose": hooks must not revive it until something
    // starts it normally again.
    public static bool IsStopped(string sd)  { return System.IO.File.Exists(GlowPaths.Stopped(sd)); }
    public static void MarkStopped(string sd) { try { System.IO.File.WriteAllText(GlowPaths.Stopped(sd), ""); } catch { } }
    public static void ClearStopped(string sd) { TryDelete(GlowPaths.Stopped(sd)); }

    // ------------------------------------------------------ preview and flag
    // The settings window touches the preview on every change. It is honoured
    // only while fresh, so a crashed window cannot leave the screen lit.
    public static void TouchPreview(string sd, WaitKind kind)
    {
        System.IO.File.WriteAllText(GlowPaths.Preview(sd), kind == WaitKind.Done ? "done" : "blocked");
    }

    public static WaitKind ReadPreview(string sd, DateTime utcNow)
    {
        try {
            string p = GlowPaths.Preview(sd);
            if (!System.IO.File.Exists(p)) return WaitKind.None;
            if ((utcNow - System.IO.File.GetLastWriteTimeUtc(p)).TotalMilliseconds > PreviewMs) return WaitKind.None;
            return KindOf(System.IO.File.ReadAllText(p));
        } catch { return WaitKind.None; }
    }

    // The manual test flag. Empty (the original format) means blocked.
    public static WaitKind ReadFlag(string sd)
    {
        try {
            string p = GlowPaths.Flag(sd);
            return System.IO.File.Exists(p) ? KindOf(System.IO.File.ReadAllText(p)) : WaitKind.None;
        } catch { return WaitKind.None; }
    }

    static WaitKind KindOf(string text)
    {
        return string.Equals((text ?? "").Trim(), "done", StringComparison.OrdinalIgnoreCase) ? WaitKind.Done : WaitKind.Blocked;
    }

    // -------------------------------------------------------------- process
    public static bool IsOverlayRunning(string sd)
    {
        try {
            Mutex m;
            if (!Mutex.TryOpenExisting(GlowPaths.OverlayMutexName(sd), out m)) return false;
            m.Dispose();
            return true;
        } catch (UnauthorizedAccessException) { return true; }
        catch { return false; }
    }

    public static int ReadPid(string sd)
    {
        try {
            int pid;
            return int.TryParse(System.IO.File.ReadAllText(GlowPaths.Pid(sd)).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) ? pid : 0;
        } catch { return 0; }
    }

    // The overlay's hidden owner window - the one belonging to this state dir's
    // pid, since test overlays share the class and title.
    public static IntPtr FindOwnerWindow(string sd)
    {
        int pid = ReadPid(sd);
        if (pid == 0) return IntPtr.Zero;
        IntPtr h = IntPtr.Zero;
        while ((h = FindWindowEx(IntPtr.Zero, h, OwnerClass, OwnerTitle)) != IntPtr.Zero) {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p == (uint)pid) return h;
        }
        return IntPtr.Zero;
    }

    // Asks the overlay to exit the same way its tray Exit does, so it logs it.
    public static bool RequestOverlayExit(string sd)
    {
        IntPtr h = FindOwnerWindow(sd);
        return h != IntPtr.Zero && PostMessage(h, 0x0111 /* WM_COMMAND */, (IntPtr)CmdExit, IntPtr.Zero);
    }

    public static bool StartOverlay(string exePath, string sd)
    {
        try {
            ProcessStartInfo psi = new ProcessStartInfo(exePath);
            if (!GlowPaths.IsDefault(sd)) psi.Arguments = "-StateDir \"" + sd.TrimEnd('\\') + "\"";
            // Through the shell, so the overlay inherits no handles. Started from
            // anything that holds a pipe (a hook does), a long-lived child that
            // inherited it would keep that pipe open for its whole life.
            psi.UseShellExecute = true;
            psi.WorkingDirectory = Path.GetDirectoryName(exePath);
            Process.Start(psi);
            return true;
        } catch { return false; }
    }

    static void TryDelete(string path) { try { System.IO.File.Delete(path); } catch { } }
}
