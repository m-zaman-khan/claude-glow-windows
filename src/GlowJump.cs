//  GlowJump.cs - bring a waiting session's window to the front.
//
//  Claude Code keeps <configdir>\sessions\<pid>.json for every running session,
//  mapping the session id our markers are keyed on to its process. From that
//  process: a CLI session's console - the classic console window, or the
//  Windows Terminal window that owns its pseudo console. Anything else, by
//  walking up the parent processes to the first one with a window. An editor's
//  chat tab is then selected with the extension's documented open-session link.
//
//  Plain Win32, so the overlay can call it without loading WinForms.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public sealed class JumpTarget
{
    public IntPtr Window;   // the top-level window to bring forward
    public string Uri;      // an editor's open-session link, or null
    public string How;      // "console" or "parent <exe>", for the log
}

public static class GlowJump
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint to, bool on);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr ShellExecute(IntPtr h, string op, string file, string args, string dir, int show);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32 {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    const uint GA_ROOTOWNER = 3, GW_OWNER = 4, TH32CS_SNAPPROCESS = 2;
    const int SW_RESTORE = 9, SW_SHOWNORMAL = 1;
    static readonly object ConsoleLock = new object();

    // ------------------------------------------------------------------ find
    // Where the session lives, without touching it. Null, with the reason, when
    // it cannot be told.
    public static JumpTarget Find(string key, out string reason)
    {
        return Find(key, ClaudeSessions.Load(), out reason);
    }

    public static JumpTarget Find(string key, Dictionary<string, ClaudeSessionInfo> index, out string reason)
    {
        ClaudeSessionInfo info;
        if (key == null || index == null || !index.TryGetValue(key, out info) || info.Pid == 0) {
            reason = "no running Claude Code session has that id";
            return null;
        }
        if (ClaudeSessions.IsAlive(info) == false) { reason = "its process has ended"; return null; }
        return Find(info, out reason);
    }

    public static JumpTarget Find(ClaudeSessionInfo info, out string reason)
    {
        JumpTarget t = new JumpTarget();
        bool editor = IsEditor(info);
        if (!editor) {
            t.Window = ConsoleWindowOf((uint)info.Pid);
            if (t.Window != IntPtr.Zero) t.How = "console";
        }
        if (t.Window == IntPtr.Zero) {
            string exe;
            bool unambiguous;
            t.Window = AncestorWindow((uint)info.Pid, Leaf(info.Cwd), out exe, out unambiguous);
            if (t.Window != IntPtr.Zero) {
                t.How = "parent " + exe;
                // The link opens the session in whichever editor window gets it -
                // in the wrong one, a duplicate. Only use it when there is no doubt.
                if (editor && unambiguous) t.Uri = EditorUri(exe, info.SessionId);
            }
        }
        if (t.Window == IntPtr.Zero) { reason = "no window found for its process"; return null; }
        reason = null;
        return t;
    }

    // ------------------------------------------------------------------ jump
    public static bool Jump(string key, out string reason)
    {
        JumpTarget t = Find(key, out reason);
        if (t == null) return false;
        Raise(t.Window);
        if (t.Uri != null) ShellExecute(IntPtr.Zero, "open", t.Uri, null, null, SW_SHOWNORMAL);
        reason = t.How;
        return true;
    }

    // Glow.exe --jump <key>: exit 0 if it jumped, 1 if it could not.
    public static int Run(string key)
    {
        string reason;
        return Jump(key, out reason) ? 0 : 1;
    }

    public static bool IsEditor(ClaudeSessionInfo info)
    {
        return info.Entrypoint != null && info.Entrypoint.IndexOf("vscode", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // The Claude Code extension's open-session link, in the scheme of the editor
    // that hosts it; null for an editor we don't know the scheme of.
    public static string EditorUri(string exe, string sessionId)
    {
        string scheme;
        switch ((exe ?? "").ToLowerInvariant()) {
            case "cursor":          scheme = "cursor"; break;
            case "code":            scheme = "vscode"; break;
            case "code - insiders": scheme = "vscode-insiders"; break;
            case "windsurf":        scheme = "windsurf"; break;
            default:                return null;
        }
        return scheme + "://anthropic.claude-code/open?session=" + Uri.EscapeDataString(sessionId ?? "");
    }

    // --------------------------------------------------------------- console
    // A CLI session's console window. Under Windows Terminal, GetConsoleWindow
    // returns a hidden pseudo-console window owned by the terminal's own window,
    // hence the root owner. Attaching shares that console for a moment, so Ctrl+C
    // is ignored meanwhile - its default handler would end this process.
    static IntPtr ConsoleWindowOf(uint pid)
    {
        lock (ConsoleLock) {
            if (GetConsoleWindow() != IntPtr.Zero) return IntPtr.Zero;   // we have a console of our own
            SetConsoleCtrlHandler(IntPtr.Zero, true);
            try {
                if (!AttachConsole(pid)) return IntPtr.Zero;
                try {
                    IntPtr c = GetConsoleWindow();
                    if (c == IntPtr.Zero) return IntPtr.Zero;
                    IntPtr root = GetAncestor(c, GA_ROOTOWNER);
                    IntPtr h = root != IntPtr.Zero ? root : c;
                    return IsWindowVisible(h) ? h : IntPtr.Zero;
                } finally { FreeConsole(); }
            } finally { SetConsoleCtrlHandler(IntPtr.Zero, false); }
        }
    }

    // ----------------------------------------------------------- parent walk
    // Up the parent processes to the first with a window of its own. Among an
    // editor's windows, the one whose title names the project folder.
    // ponytail: parent pids are trusted as-is; a parent that died and had its pid
    // reused could misdirect the walk. Compare creation times if that ever bites.
    static IntPtr AncestorWindow(uint pid, string folder, out string exe, out bool unambiguous)
    {
        exe = null;
        unambiguous = false;
        Dictionary<uint, uint> parent;
        Dictionary<uint, string> name;
        Snapshot(out parent, out name);
        uint p = pid;
        for (int depth = 0; depth < 12 && p != 0; depth++) {
            List<IntPtr> wins = WindowsOf(p);
            if (wins.Count > 0) {
                string n;
                exe = name.TryGetValue(p, out n) ? Path.GetFileNameWithoutExtension(n) : "?";
                return Pick(wins, folder, out unambiguous);
            }
            uint pp;
            if (!parent.TryGetValue(p, out pp) || pp == p) break;
            p = pp;
        }
        return IntPtr.Zero;
    }

    static IntPtr Pick(List<IntPtr> wins, string folder, out bool unambiguous)
    {
        if (!string.IsNullOrEmpty(folder)) {
            List<IntPtr> named = new List<IntPtr>();
            foreach (IntPtr h in wins)
                if (Title(h).IndexOf(folder, StringComparison.OrdinalIgnoreCase) >= 0) named.Add(h);
            if (named.Count > 0) { unambiguous = named.Count == 1; return named[0]; }
        }
        unambiguous = wins.Count == 1;
        return wins[0];   // EnumWindows walks the z-order top down
    }

    // Visible, unowned, titled top-level windows of one process, topmost first.
    static List<IntPtr> WindowsOf(uint pid)
    {
        List<IntPtr> list = new List<IntPtr>();
        EnumWindows(delegate (IntPtr h, IntPtr l) {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h) && GetWindow(h, GW_OWNER) == IntPtr.Zero && GetWindowTextLength(h) > 0)
                list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    static void Snapshot(out Dictionary<uint, uint> parent, out Dictionary<uint, string> name)
    {
        parent = new Dictionary<uint, uint>();
        name = new Dictionary<uint, string>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return;
        try {
            PROCESSENTRY32 e = new PROCESSENTRY32();
            e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
            for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e)) {
                parent[e.th32ProcessID] = e.th32ParentProcessID;
                name[e.th32ProcessID] = e.szExeFile;
            }
        } finally { CloseHandle(snap); }
    }

    // ---------------------------------------------------------------- raise
    // Restores it if minimised and brings it forward. The click that asked for
    // this gives the clicked process the right to; from anywhere else (the
    // --jump flag) borrow the foreground thread's input state for the one call.
    public static void Raise(IntPtr h)
    {
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;
        uint ignored;
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out ignored);
        uint me = GetCurrentThreadId();
        if (fg == 0 || fg == me || !AttachThreadInput(me, fg, true)) return;
        try { BringWindowToTop(h); SetForegroundWindow(h); }
        finally { AttachThreadInput(me, fg, false); }
    }

    static string Title(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        StringBuilder sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string Leaf(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string p = path.TrimEnd('\\', '/');
        int i = p.LastIndexOfAny(new char[] { '\\', '/' });
        return i >= 0 ? p.Substring(i + 1) : p;
    }
}
