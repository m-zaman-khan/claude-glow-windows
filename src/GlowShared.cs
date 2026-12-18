//  GlowShared.cs - what the overlay and the settings window share: settings,
//  the state dir's files, Claude Code's session index, and how one process finds
//  the other. Plain files and named kernel objects: either may be running or not.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The release version. Bump it together with CHANGELOG.md; the tag is "v" + Text.
public static class GlowVersion
{
    public const string Text = "1.0.1";
}

public static class GlowArgs
{
    static bool IsSwitch(string a) { return !string.IsNullOrEmpty(a) && (a[0] == '-' || a[0] == '/'); }
    static string Name(string a) { return a.TrimStart('-', '/').ToLowerInvariant(); }

    // True if the flag is present as -flag, --flag or /flag, case-insensitive.
    public static bool Has(string[] args, string flag) { return IndexOf(args, flag) >= 0; }

    public static int IndexOf(string[] args, string flag)
    {
        if (args == null) return -1;
        string f = flag.ToLowerInvariant();
        for (int i = 0; i < args.Length; i++) if (IsSwitch(args[i]) && Name(args[i]) == f) return i;
        return -1;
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
    public bool GlowBlocked   = true;
    public bool GlowDone      = true;
    public bool ToastBlocked  = false;
    public bool ToastDone     = false;
    public int GraceMs        = 3000;
    public int DoneTtlMs      = 5000;
    public int FadeMs         = 180;
    public int PollMs         = 150;
    public int PulseMs        = 4000;

    // Switches that take no value. ApplyArgs must not swallow the token after them.
    static readonly string[] Flags = { "settings", "ensure", "revived" };

    // A bad value keeps the default, silently: a typo in a hand-edited file must
    // not stop the overlay starting.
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
                    // NaN parses, and Math.Max/Min pass it straight through.
                    double d = double.Parse(v, NumberStyles.Float, ic);
                    if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                    Intensity = Math.Max(0.0, Math.Min(1.0, d));
                    return true;
                }
                case "thickness":    Thickness = Math.Max(1, Math.Min(400, int.Parse(v, ic))); return true;
                case "pulse":        Pulse = ParseBool(v); return true;
                case "soundblocked": SoundBlocked = ParseBool(v); return true;
                case "sounddone":    SoundDone = ParseBool(v); return true;
                case "glowblocked":  GlowBlocked = ParseBool(v); return true;
                case "glowdone":     GlowDone = ParseBool(v); return true;
                case "toastblocked": ToastBlocked = ParseBool(v); return true;
                case "toastdone":    ToastDone = ParseBool(v); return true;
                case "gracems":      GraceMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "donettlms":    DoneTtlMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "fadems":       FadeMs = Math.Max(0, int.Parse(v, ic)); return true;
                case "pollms":       PollMs = Math.Max(30, int.Parse(v, ic)); return true;
                case "pulsems":      PulseMs = Math.Max(1000, int.Parse(v, ic)); return true;
            }
        } catch { }
        return false;
    }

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

    // Written beside the target and swapped in, so a reader never sees half of it.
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
        sb.Append("glowBlocked=").Append(GlowBlocked ? "true" : "false").Append("\r\n");
        sb.Append("glowDone=").Append(GlowDone ? "true" : "false").Append("\r\n");
        sb.Append("toastBlocked=").Append(ToastBlocked ? "true" : "false").Append("\r\n");
        sb.Append("toastDone=").Append(ToastDone ? "true" : "false").Append("\r\n");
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
                // The overlay may be reading it.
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

    // The default dir however spelled (hooks pass "%root%."), so the login overlay
    // and a revived one are the same instance. So are an invalid path (a quote
    // would inject arguments into the processes started with it) and a network
    // path (touching it hands the host this account's NTLM hash).
    public static string Resolve(string arg)
    {
        if (string.IsNullOrEmpty(arg) || arg.Trim().Length == 0) return DefaultStateDir;
        string f;
        try { f = Path.GetFullPath(arg.Trim().Trim('"')).TrimEnd('\\', '/'); } catch { return DefaultStateDir; }
        return f.StartsWith(@"\\", StringComparison.Ordinal) || IsDefault(f) ? DefaultStateDir : f;
    }

    public static bool IsDefault(string stateDir)
    {
        return string.Equals(Full(stateDir), Full(DefaultStateDir), StringComparison.OrdinalIgnoreCase);
    }

    public static string Sessions(string sd) { return Path.Combine(sd, "sessions"); }
    public static string Settings(string sd) { return Path.Combine(sd, "settings.ini"); }
    public static string Stopped(string sd)  { return Path.Combine(sd, "stopped"); }
    // The install.ps1 that set this state dir up; Fix it re-runs its hook wiring.
    public static string Installer(string sd) { return Path.Combine(sd, "installer"); }
    // The uninstaller the installer keeps beside Glow.exe.
    public static string Uninstaller(string sd) { return Path.Combine(sd, "uninstall.ps1"); }
    public static string Paused(string sd)   { return Path.Combine(sd, "paused"); }
    public static string Preview(string sd)  { return Path.Combine(sd, "preview"); }
    public static string Flag(string sd)     { return Path.Combine(sd, "glow"); }
    public static string Pid(string sd)      { return Path.Combine(sd, "pid"); }
    public static string Log(string sd)      { return Path.Combine(sd, "claude-glow.log"); }

    public static string OverlayMutexName(string sd)  { return "Local\\ClaudeCodeGlow" + Suffix(sd); }
    public static string SettingsMutexName(string sd) { return "Local\\ClaudeCodeGlowSettings" + Suffix(sd); }

    // FNV-1a, not string.GetHashCode, which .NET Core randomises per process.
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
    public string Name;       // Claude's session name, else the project's folder name, else the key's first 8 chars
    public TimeSpan Age;
    public bool Visible;      // waited out the grace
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
    // Every blocked marker, and every finished one still inside grace + TTL:
    // blocked first, then longest waiting. Loads Claude Code's session index for
    // the names only when something is waiting.
    public static List<WaitingSession> ListSessions(string sd, GlowConfig cfg, DateTime utcNow)
    {
        return ListSessions(sd, cfg, utcNow, null);
    }

    // Naming sessions from an index the caller already holds.
    public static List<WaitingSession> ListSessions(string sd, GlowConfig cfg, DateTime utcNow, Dictionary<string, ClaudeSessionInfo> claude)
    {
        int spent;
        return ListSessions(sd, cfg, utcNow, claude, out spent);
    }

    // spent: how many finished turns past grace + TTL it skipped, for SweepSpent.
    public static List<WaitingSession> ListSessions(string sd, GlowConfig cfg, DateTime utcNow, Dictionary<string, ClaudeSessionInfo> claude, out int spent)
    {
        return ListSessions(sd, cfg, utcNow, claude, out spent, DateTime.MaxValue);
    }

    // presentUtc: when someone was last at the screen. A finished turn that lit
    // after that was seen by nobody, so it stays listed and visible past its TTL.
    public static List<WaitingSession> ListSessions(string sd, GlowConfig cfg, DateTime utcNow, Dictionary<string, ClaudeSessionInfo> claude, out int spent, DateTime presentUtc)
    {
        List<WaitingSession> list = new List<WaitingSession>();
        spent = 0;
        FileInfo[] files;
        try { files = new DirectoryInfo(GlowPaths.Sessions(sd)).GetFiles(); } catch { return list; }
        lock (ProjectsLock) {
            Dictionary<string, Marker> seen = new Dictionary<string, Marker>(StringComparer.OrdinalIgnoreCase);
            foreach (FileInfo fi in files) {
                // The time from the listing itself: a separate stat of a marker
                // deleted meanwhile reads 1601, a block waiting for centuries.
                string f = fi.FullName;
                TimeSpan age = utcNow - fi.LastWriteTimeUtc;
                if (age < TimeSpan.Zero) age = TimeSpan.Zero;
                bool done = f.EndsWith(".done", StringComparison.OrdinalIgnoreCase);
                if (done && Spent(age, cfg) && Seen(fi.LastWriteTimeUtc, cfg, presentUtc)) { spent++; continue; }

                WaitingSession s = new WaitingSession();
                s.File = f;
                s.Key = done ? Path.GetFileNameWithoutExtension(f) : fi.Name;
                s.Kind = done ? WaitKind.Done : WaitKind.Blocked;
                s.Project = ProjectOf(fi, seen);
                s.Name = NameFor(s.Project, s.Key);
                s.Age = age;
                s.Visible = age.TotalMilliseconds >= cfg.GraceMs;
                list.Add(s);
            }
            _projects = seen;
        }
        if (list.Count > 0) {
            if (claude == null) claude = ClaudeSessions.Load();
            foreach (WaitingSession s in list) {
                ClaudeSessionInfo info;
                if (claude.TryGetValue(s.Key, out info) && !string.IsNullOrEmpty(info.Name)) s.Name = info.Name;
            }
        }
        list.Sort(delegate (WaitingSession a, WaitingSession b) {
            int k = b.Kind.CompareTo(a.Kind);
            return k != 0 ? k : b.Age.CompareTo(a.Age);
        });
        return list;
    }

    // Deletes spent finished turns; returns how many.
    public static int SweepSpent(string sd, GlowConfig cfg, DateTime utcNow)
    {
        return SweepSpent(sd, cfg, utcNow, DateTime.MaxValue);
    }

    // Keeps the ones nobody was there to see (see ListSessions).
    public static int SweepSpent(string sd, GlowConfig cfg, DateTime utcNow, DateTime presentUtc)
    {
        int n = 0;
        try {
            foreach (string f in Directory.GetFiles(GlowPaths.Sessions(sd), "*.done")) {
                try {
                    DateTime at = System.IO.File.GetLastWriteTimeUtc(f);
                    if (Spent(utcNow - at, cfg) && Seen(at, cfg, presentUtc)) {
                        System.IO.File.Delete(f);
                        n++;
                    }
                } catch { }
            }
        } catch { }
        return n;
    }

    // Back from away: re-dates each spent finished turn to now minus the grace,
    // so it glows for one more TTL and then expires as normal. Returns how many.
    public static int ReshowSpent(string sd, GlowConfig cfg, DateTime utcNow)
    {
        int n = 0;
        try {
            foreach (string f in Directory.GetFiles(GlowPaths.Sessions(sd), "*.done")) {
                try {
                    if (Spent(utcNow - System.IO.File.GetLastWriteTimeUtc(f), cfg)) {
                        System.IO.File.SetLastWriteTimeUtc(f, utcNow.AddMilliseconds(-cfg.GraceMs));
                        n++;
                    }
                } catch { }
            }
        } catch { }
        return n;
    }

    // Deletes blocks whose session was killed outright, so no SessionEnd ran.
    // Only known-dead ones: a session with no session file (WSL, the desktop app)
    // is kept. Finished turns expire by themselves: with claude -p the process
    // ends the instant the turn does, and that answer must still show.
    public static List<WaitingSession> SweepDead(List<WaitingSession> list, Dictionary<string, ClaudeSessionInfo> claude)
    {
        List<WaitingSession> swept = new List<WaitingSession>();
        if (claude == null) return swept;
        foreach (WaitingSession s in list) {
            ClaudeSessionInfo info;
            if (s.Kind != WaitKind.Blocked || !claude.TryGetValue(s.Key, out info)) continue;
            if (ClaudeSessions.IsAlive(info) != false) continue;
            TryDelete(s.File);
            swept.Add(s);
        }
        return swept;
    }

    // A finished turn past grace + TTL. In double: two large ints overflow.
    static bool Spent(TimeSpan age, GlowConfig cfg) { return age.TotalMilliseconds >= (double)cfg.GraceMs + cfg.DoneTtlMs; }

    // Someone was at the screen once a finished turn written at writtenUtc lit up.
    static bool Seen(DateTime writtenUtc, GlowConfig cfg, DateTime presentUtc)
    {
        return presentUtc == DateTime.MaxValue || writtenUtc.AddMilliseconds(cfg.GraceMs) <= presentUtc;
    }

    public static void Dismiss(string sd, string key)
    {
        TryDelete(Path.Combine(GlowPaths.Sessions(sd), key));
        TryDelete(Path.Combine(GlowPaths.Sessions(sd), key + ".done"));
    }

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

    // Each marker's first line, re-read only when its timestamp or size moves:
    // the overlay lists every tick, and a marker's project never changes.
    sealed class Marker { public DateTime Written; public long Length; public string Project; }
    static readonly object ProjectsLock = new object();
    static Dictionary<string, Marker> _projects = new Dictionary<string, Marker>(StringComparer.OrdinalIgnoreCase);

    static string ProjectOf(FileInfo fi, Dictionary<string, Marker> seen)
    {
        Marker m;
        if (!_projects.TryGetValue(fi.FullName, out m) || m.Written != fi.LastWriteTimeUtc || m.Length != fi.Length) {
            m = new Marker();
            m.Written = fi.LastWriteTimeUtc;
            m.Length = fi.Length;
            m.Project = ReadFirstLine(fi.FullName);
        }
        seen[fi.FullName] = m;
        return m.Project;
    }

    // glow.sh writes UTF-8; glow.cmd's echo writes the console's OEM code page.
    static string ReadFirstLine(string path)
    {
        try {
            byte[] buf = ReadShared(path, 4096);
            string text;
            try { text = new UTF8Encoding(false, true).GetString(buf); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage).GetString(buf); }
            int nl = text.IndexOfAny(new char[] { '\r', '\n' });
            return (nl >= 0 ? text.Substring(0, nl) : text).Trim().TrimStart('\uFEFF');
        } catch { return ""; }
    }

    // Shares everything, so a writer (a hook, Claude Code replacing its session
    // file) is never refused because we were mid-read.
    internal static byte[] ReadShared(string path, int max)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            byte[] buf = new byte[(int)Math.Min(max, fs.Length)];
            int read = 0;
            while (read < buf.Length) { int r = fs.Read(buf, read, buf.Length - read); if (r <= 0) break; read += r; }
            if (read < buf.Length) Array.Resize(ref buf, read);
            return buf;
        }
    }

    // ---------------------------------------------------------------- sound
    // 5 is QUNS_ACCEPTS_NOTIFICATIONS; anything else (presentation mode, a
    // full-screen app, quiet hours, a locked screen) holds the sound. A failed
    // call reads as accepting: a broken shell must not mute a sound you asked for.
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    public static bool DoNotDisturb()
    {
        int state;
        try { return SHQueryUserNotificationState(out state) == 0 && DoNotDisturb(state); } catch { return false; }
    }

    public static bool DoNotDisturb(int state) { return state != 5; }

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
    // Stopped on purpose: hooks must not revive it until a normal start.
    public static bool IsStopped(string sd)  { return System.IO.File.Exists(GlowPaths.Stopped(sd)); }
    public static void MarkStopped(string sd) { try { System.IO.File.WriteAllText(GlowPaths.Stopped(sd), ""); } catch { } }
    public static void ClearStopped(string sd) { TryDelete(GlowPaths.Stopped(sd)); }

    // ------------------------------------------------------ preview and flag
    // Honoured only while fresh, so a crashed settings window can't leave the
    // screen lit.
    public static void TouchPreview(string sd, WaitKind kind)
    {
        System.IO.File.WriteAllText(GlowPaths.Preview(sd), kind == WaitKind.Done ? "done" : "blocked");
    }

    public static WaitKind ReadPreview(string sd, DateTime utcNow)
    {
        try {
            FileInfo p = new FileInfo(GlowPaths.Preview(sd));
            if (!p.Exists || (utcNow - p.LastWriteTimeUtc).TotalMilliseconds > PreviewMs) return WaitKind.None;
            return KindOf(System.IO.File.ReadAllText(p.FullName));
        } catch { return WaitKind.None; }
    }

    // The manual test flag. Empty means blocked.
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

    // By this state dir's pid: test overlays share the class and title.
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

    // The same command as the tray's Exit, so the overlay logs it.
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
            // Through the shell, so the overlay inherits no handles: a pipe held
            // by the starter (a hook's) would stay open for the overlay's life.
            psi.UseShellExecute = true;
            psi.WorkingDirectory = Path.GetDirectoryName(exePath);
            Process.Start(psi);
            return true;
        } catch { return false; }
    }

    static void TryDelete(string path) { try { System.IO.File.Delete(path); } catch { } }
}

// One record of <configdir>\sessions\<pid>.json. The format is undocumented, so
// only the fields needed are read, and anything unreadable counts as unknown.
public sealed class ClaudeSessionInfo
{
    public string SessionId;
    public int Pid;           // 0 when unusable here, e.g. a WSL pid
    public long ProcStart;    // the process's creation time as a UTC FILETIME; 0 if unknown
    public string Name;       // Claude's name for the session, may be ""
    public string Cwd;        // the session's working folder, may be ""
    public string Entrypoint; // where it runs: "cli", "claude-vscode", ... may be ""
}

public static class ClaudeSessions
{
    const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, ERROR_INVALID_PARAMETER = 87, STILL_ACTIVE = 259;
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out int code);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    static readonly Regex SessionIdRx = new Regex("\"sessionId\"\\s*:\\s*\"([^\"\\\\]+)\"");
    static readonly Regex PidRx       = new Regex("\"pid\"\\s*:\\s*(\\d+)");
    static readonly Regex ProcStartRx = new Regex("\"procStart\"\\s*:\\s*\"?(\\d+)");
    static readonly Regex PidDomainRx = new Regex("\"pidDomain\"\\s*:\\s*\"([^\"]*)\"");
    static readonly Regex NameRx      = new Regex("\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
    static readonly Regex CwdRx       = new Regex("\"cwd\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
    static readonly Regex EntryRx     = new Regex("\"entrypoint\"\\s*:\\s*\"([^\"]*)\"");

    // Every session in every config dir, by session id (the markers' key).
    public static Dictionary<string, ClaudeSessionInfo> Load() { return Load(GlowHealth.ConfigDirs()); }

    public static Dictionary<string, ClaudeSessionInfo> Load(IEnumerable<string> configDirs)
    {
        Dictionary<string, ClaudeSessionInfo> index = new Dictionary<string, ClaudeSessionInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in configDirs) {
            string[] files;
            try { files = Directory.GetFiles(Path.Combine(dir, "sessions"), "*.json"); } catch { continue; }
            foreach (string f in files) {
                ClaudeSessionInfo s;
                try { s = Parse(Encoding.UTF8.GetString(GlowState.ReadShared(f, 65536))); } catch { continue; }
                if (s == null) continue;
                // A resumed session can leave its old process's record behind;
                // the newest process is the one that counts.
                ClaudeSessionInfo had;
                if (index.TryGetValue(s.SessionId, out had) && had.ProcStart > s.ProcStart) continue;
                index[s.SessionId] = s;
            }
        }
        return index;
    }

    // Null for anything without a session id - peer-token files, a half-written record.
    public static ClaudeSessionInfo Parse(string json)
    {
        Match id = SessionIdRx.Match(json ?? "");
        if (!id.Success) return null;
        ClaudeSessionInfo s = new ClaudeSessionInfo();
        s.SessionId = id.Groups[1].Value;
        s.Name = "";
        s.Cwd = "";
        s.Entrypoint = "";
        Match m = PidRx.Match(json);
        int pid;
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out pid)) s.Pid = pid;
        // Only a Windows pid means anything to OpenProcess here.
        m = PidDomainRx.Match(json);
        if (m.Success && !m.Groups[1].Value.StartsWith("win32:", StringComparison.OrdinalIgnoreCase)) s.Pid = 0;
        // Verified against live sessions: procStart is the process's creation time
        // as a UTC FILETIME, to the tick. Anything outside 1970..now is some other
        // encoding, so the reuse check is skipped rather than guessed at.
        m = ProcStartRx.Match(json);
        long ps;
        if (m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ps)
            && ps > 116444736000000000L && ps < DateTime.UtcNow.AddDays(1).ToFileTimeUtc()) s.ProcStart = ps;
        m = NameRx.Match(json);
        if (m.Success) { try { s.Name = Regex.Unescape(m.Groups[1].Value).Trim(); } catch { s.Name = m.Groups[1].Value; } }
        m = CwdRx.Match(json);
        if (m.Success) { try { s.Cwd = Regex.Unescape(m.Groups[1].Value); } catch { s.Cwd = m.Groups[1].Value; } }
        m = EntryRx.Match(json);
        if (m.Success) s.Entrypoint = m.Groups[1].Value;
        return s;
    }

    // False if the session's process is gone, or its pid now belongs to a
    // process started at another time. True if it is running. Null if this
    // cannot tell, which callers must treat as alive.
    public static bool? IsAlive(ClaudeSessionInfo s)
    {
        if (s == null || s.Pid <= 0) return null;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, s.Pid);
        // Invalid parameter is "no such process"; access denied means it exists.
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error() == ERROR_INVALID_PARAMETER ? (bool?)false : null;
        try {
            int code;
            if (GetExitCodeProcess(h, out code) && code != STILL_ACTIVE) return false;
            long created, exited, kernel, user;
            if (s.ProcStart == 0 || !GetProcessTimes(h, out created, out exited, out kernel, out user)) return true;
            return Math.Abs(created - s.ProcStart) < 10000000L;   // within a second
        } finally { CloseHandle(h); }
    }
}

// For the settings window's health line.
public static class GlowHealth
{
    // The folders the installer wires (Get-GlowSettingsPath): .claude,
    // CLAUDE_CONFIG_DIR, and each .claude-* holding a settings.json.
    public static List<string> ConfigDirs()
    {
        return ConfigDirs(Environment.GetEnvironmentVariable("USERPROFILE"), Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"));
    }

    public static List<string> ConfigDirs(string userProfile, string claudeConfigDir)
    {
        List<string> dirs = new List<string>();
        if (!string.IsNullOrEmpty(userProfile)) Add(dirs, Path.Combine(userProfile, ".claude"));
        if (!string.IsNullOrEmpty(claudeConfigDir) && claudeConfigDir.Trim().Length > 0) Add(dirs, claudeConfigDir.Trim());
        if (!string.IsNullOrEmpty(userProfile)) {
            try {
                foreach (string d in Directory.GetDirectories(userProfile, ".claude-*"))
                    if (File.Exists(Path.Combine(d, "settings.json"))) Add(dirs, d);
            } catch { }
        }
        return dirs;
    }

    static void Add(List<string> dirs, string dir)
    {
        string d = dir.TrimEnd('\\', '/');
        foreach (string have in dirs) if (string.Equals(have, d, StringComparison.OrdinalIgnoreCase)) return;
        dirs.Add(d);
    }

    // Wired when its settings.json names something in a claude-glow folder, the
    // rule Test-GlowHook uses; a bare "claude-glow" would match claude-glow-windows.
    public static bool IsWired(string configDir)
    {
        try {
            string p = Path.Combine(configDir, "settings.json");
            if (!File.Exists(p)) return false;
            string s = Encoding.UTF8.GetString(GlowState.ReadShared(p, 1 << 22));
            return s.IndexOf("\\claude-glow\\", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("/claude-glow/", StringComparison.OrdinalIgnoreCase) >= 0;
        } catch { return false; }
    }

    // Every hook action touches "heartbeat".
    public static DateTime? LastSignal(string sd)
    {
        try {
            string p = Path.Combine(sd, "heartbeat");
            return File.Exists(p) ? (DateTime?)File.GetLastWriteTimeUtc(p) : null;
        } catch { return null; }
    }
}
