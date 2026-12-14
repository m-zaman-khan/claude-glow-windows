// Settings window state: refreshing from disk, saving, and user actions.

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
    sealed partial class Window
    {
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
}
