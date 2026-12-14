// Settings window state: refreshing from disk, saving, and user actions.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static partial class GlowSettings
{
    sealed partial class Window
    {
        // --------------------------------------------------------------- state
        void RefreshState()
        {
            DateTime now = DateTime.UtcNow;
            bool running = GlowState.IsOverlayRunning(Sd);
            St s;
            string head, text = "", detail = "";
            pausedUntil = null;
            if (running) {
                startingSince = DateTime.MinValue;
                pausedUntil = GlowState.PausedUntil(Sd, now);
                if (pausedUntil.HasValue) {
                    s = St.Paused;
                    head = "Paused until " + Hm(pausedUntil.Value);
                    text = "No glow, sound or notifications until then.";
                    detail = Math.Max(1, (int)Math.Ceiling((pausedUntil.Value - now).TotalMinutes)) + " min left";
                } else {
                    s = St.Running;
                    head = "On";
                    text = "Your screen glows when Claude needs you.";
                    string meta = RunningMeta();
                    detail = meta.Length > 0 ? "Running " + meta : "";
                }
            } else if (startingSince != DateTime.MinValue && (now - startingSince).TotalSeconds < 5) {
                s = St.Starting;
                head = "Starting\u2026";
            } else {
                if (startingSince != DateTime.MinValue) {
                    startingSince = DateTime.MinValue;
                    ShowError("Couldn't turn it on: Glow.exe closed straight after launch.");
                }
                s = St.Stopped;
                head = "Off";
                text = "Your screen won't glow.";
                try { if (GlowState.IsStopped(Sd)) detail = "Turned off at " + Hm(File.GetLastWriteTimeUtc(GlowPaths.Stopped(Sd))); } catch (Exception) { }
            }
            status.Set(s, head, detail);
            bool relayout = text != statusText;
            statusText = text;
            if (s != st) {
                if (s == St.Running || s == St.Paused) ClearError(null);
                st = s;
                ApplyState();
            } else if (relayout) DoLayout();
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

        // The switches follow the config; a group with every alert off says so
        // in place of its caption; Pulse slowly shows only with the glow on.
        bool pulseLaidOut = true;

        void SyncAlerts()
        {
            for (int k = 0; k < 2; k++) {
                WaitKind kind = k == 0 ? WaitKind.Blocked : WaitKind.Done;
                edges[k].SetOn(Channel(kind, 0));
                sound[k].SetOn(Channel(kind, 1));
                notify[k].SetOn(Channel(kind, 2));
            }
            pulse.SetOn(Cfg.Pulse);
            bool note = (Cfg.ToastBlocked || Cfg.ToastDone) && toastIssue != null;
            bool wb = !Cfg.GlowBlocked && !Cfg.SoundBlocked && !Cfg.ToastBlocked;
            bool wd = !Cfg.GlowDone && !Cfg.SoundDone && !Cfg.ToastDone;
            if (note && toastNote.AccessibleDescription != toastIssue) {
                toastNote.AccessibleDescription = toastIssue;
                Tips.SetToolTip(toastNote, toastIssue);
            }
            if (note == noteOn && wb == warnOn[0] && wd == warnOn[1] && Cfg.GlowBlocked == pulseLaidOut) return;
            noteOn = note; warnOn[0] = wb; warnOn[1] = wd; pulseLaidOut = Cfg.GlowBlocked;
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
            string paths = "";
            for (int i = 0; i < healthDirs.Count; i++) {
                if (!healthWired[i]) unwired.Add(Path.GetFileName(healthDirs[i]));
                paths += "\r\n" + healthDirs[i] + (healthWired[i] ? " \u2014 wired" : " \u2014 not wired");
            }
            DateTime? last = GlowHealth.LastSignal(Sd);
            string signal = "last signal " + Ago(last, now);
            bool ok = unwired.Count == 0;
            string body = ok ? "" : "Claude Code in " + string.Join(", ", unwired.ToArray())
                + (unwired.Count == 1 ? " isn't" : " aren't") + " set up, so those sessions won't light up.";
            string folders = healthDirs.Count + (healthDirs.Count == 1 ? " folder" : " folders");
            string summary = (ok ? "Connected in " + folders : "Set up in " + (healthDirs.Count - unwired.Count) + " of " + folders)
                + " \u00B7 " + signal;
            bool was = health.Ok;
            health.Set(ok, body, summary + paths);
            if (was != ok) ApplyState();
        }

        static string Ago(DateTime? last, DateTime now)
        {
            if (!last.HasValue) return "none yet";
            double ago = (now - last.Value).TotalSeconds;
            if (ago < 60) return "just now";
            if (ago < 3600) return (long)(ago / 60) + " min ago";
            if (ago < 86400) return (long)(ago / 3600) + " h ago";
            return (long)(ago / 86400) + " d ago";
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

        // The main action follows the state; a broken setup puts Fix it first.
        void ApplyState()
        {
            GlassButton.Kind k1, k2 = GlassButton.Kind.Secondary;
            string g1, l1, g2 = null, l2 = null;
            Action a1, a2 = null;
            switch (st) {
                case St.Running:
                    k1 = GlassButton.Kind.Secondary; g1 = "\uE769"; l1 = "Pause for 1 hour"; a1 = DoPause;
                    g2 = "\uE7E8"; l2 = "Turn off"; a2 = DoStop;
                    break;
                case St.Paused:
                    k1 = GlassButton.Kind.Primary; g1 = "\uE768"; l1 = "Resume now"; a1 = DoResume;
                    g2 = "\uE7E8"; l2 = "Turn off"; a2 = DoStop;
                    break;
                default:
                    k1 = GlassButton.Kind.Primary; g1 = "\uE7E8"; l1 = "Turn on"; a1 = DoStart;
                    break;
            }
            if (!health.Ok) {
                g2 = g1; l2 = l1; a2 = a1;
                k1 = GlassButton.Kind.Primary; g1 = "\uE90F"; l1 = fixing ? "Fixing\u2026" : "Fix it"; a1 = DoFix;
            }
            act1.Set(k1, g1, l1, a1);
            act2On = a2 != null;
            act2.Visible = act2On;
            if (act2On) act2.Set(k2, g2, l2, a2);
            act1.Enabled = health.Ok ? st != St.Starting : !fixing;
            showBtn.Enabled = Live;     // nothing to show it on while off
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
                    else colour[0].Focus();
                }
            }
            string empty = vis.Count > 0 ? null
                : st == St.Paused && pausedUntil.HasValue ? "No sessions are waiting. Alerts come back at " + Hm(pausedUntil.Value) + "."
                : Live ? "No sessions are waiting."
                : "Turn it on to see sessions that need you.";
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
            else ShowError("Couldn't turn it on: Glow.exe could not be launched.");
            RefreshState();
        }

        void DoStop()
        {
            GlowState.MarkStopped(Sd);
            if (!GlowState.RequestOverlayExit(Sd)) ShowError("Couldn't turn it off: the running glow didn't answer.");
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

        // Re-wires the hooks through the installer that set them up, hidden; the
        // window stays open and the health line updates when it's done.
        void DoFix()
        {
            string inst = null;
            try { string f = GlowPaths.Installer(Sd); if (File.Exists(f)) inst = File.ReadAllText(f).Trim(); } catch (Exception) { }
            if (string.IsNullOrEmpty(inst) || !File.Exists(inst)) { ShowError("Couldn't fix it from here: run the installer again."); return; }
            try {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + inst + "\" -HooksOnly");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process proc = Process.Start(psi);
                fixing = true;
                ApplyState();
                proc.EnableRaisingEvents = true;
                proc.Exited += delegate {
                    try { BeginInvoke((Action)delegate { fixing = false; healthReadAt = DateTime.MinValue; ApplyState(); RefreshState(); }); }
                    catch (InvalidOperationException) { }      // the window closed meanwhile
                };
            } catch (Exception ex) { ShowError("Couldn't fix it: " + ex.Message); }
        }

        void ToggleAppearance()
        {
            appearanceOpen = !appearanceOpen;
            DoLayout();
        }

        // Windows' own menu: the log and the reset, which asks first.
        void ShowMore()
        {
            IntPtr menu = N.CreatePopupMenu();
            if (menu == IntPtr.Zero) return;
            try {
                N.AppendMenu(menu, 0, (IntPtr)1, "Open the log file");
                N.AppendMenu(menu, 0, (IntPtr)2, "Reset to defaults\u2026");
                N.AppendMenu(menu, 0x0800 /* MF_SEPARATOR */, IntPtr.Zero, null);
                N.AppendMenu(menu, 0, (IntPtr)3, "Uninstall Claude Code Glow\u2026");
                N.AppendMenu(menu, 0x0800 /* MF_SEPARATOR */, IntPtr.Zero, null);
                N.AppendMenu(menu, 0x0001 /* MF_GRAYED */, (IntPtr)4, "Version " + GlowVersion.Text);
                N.DarkMenus();
                Point at = moreBtn.PointToScreen(new Point(moreBtn.Width - Px(3 * S), Px(3 * S)));
                int cmd = N.TrackPopupMenuEx(menu, 0x0100 | 0x0008 | 0x0020 /* RETURNCMD | RIGHTALIGN | BOTTOMALIGN */, at.X, at.Y, Handle, IntPtr.Zero);
                if (cmd == 1) OpenLog();
                else if (cmd == 2) Confirm("Reset colours, alerts and glow appearance?", "Reset", ResetDefaults);
                else if (cmd == 3) Confirm("Remove Claude Code Glow from this PC?", "Uninstall", DoUninstall);
            } finally { N.DestroyMenu(menu); }
        }

        void Confirm(string question, string action, Action act)
        {
            confirmQuestion = question;
            confirmAct = act;
            confirmBtn.Set(GlassButton.Kind.Primary, null, action, DoConfirm);
            DoLayout();
            cancelBtn.Focus();
        }

        internal void CancelConfirm()
        {
            if (confirmQuestion == null) return;
            confirmQuestion = null;
            confirmAct = null;
            DoLayout();
            moreBtn.Focus();
        }

        void DoConfirm()
        {
            Action act = confirmAct;
            CancelConfirm();
            if (act != null) act();
        }

        // Runs the uninstaller the installer kept beside Glow.exe, in a window that
        // shows each step. It closes this window along with the overlay.
        void DoUninstall()
        {
            string u = GlowPaths.Uninstaller(Sd);
            if (!File.Exists(u)) {      // installs from before it was kept: beside the installer
                try {
                    string inst = File.ReadAllText(GlowPaths.Installer(Sd)).Trim();
                    u = Path.Combine(Path.GetDirectoryName(inst), "uninstall.ps1");
                } catch (Exception) { }
            }
            if (!File.Exists(u)) { ShowError("Couldn't find the uninstaller: run uninstall.ps1 from where you installed it."); return; }
            Try("start the uninstaller", delegate {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -File \"" + u + "\" -Wait");
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetTempPath();
                Process.Start(psi);
                Close();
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
            SyncAlerts();
            SyncFold();
            colour[0].Sync(); colour[1].Sync();
            preview.Sync();
            foreach (SessionRow r in rows) r.Invalidate();
            Invalidate(true);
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
}
