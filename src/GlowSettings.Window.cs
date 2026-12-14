// The settings window: fields, lifecycle, theme and layout.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

internal static partial class GlowSettings
{
    sealed partial class Window : Form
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

        readonly GlassButton showBtn, act1, act2, moreBtn, cancelBtn, confirmBtn;
        readonly PreviewScreen preview;
        readonly StatusLine status;
        readonly ErrorLine error, toastNote;
        readonly ErrorLine[] warn = new ErrorLine[2];   // per kind: needs you, finished
        readonly HealthLine health;
        readonly ColourButton[] colour = new ColourButton[2];
        readonly ToggleRow[] edges = new ToggleRow[2], sound = new ToggleRow[2], notify = new ToggleRow[2];
        readonly ToggleRow pulse, startup;
        readonly FoldRow fold;
        readonly Slider intensity, thickness;
        readonly List<SessionRow> rows = new List<SessionRow>();

        // Logical client size Wid x Hgt, split into two columns at Split. The
        // right column's content runs from CX, CW wide. Hgt fits a 1080p screen
        // at 150% (672 px work area) with the title bar.
        internal const float Wid = 860, Hgt = 620, Split = 340, CX = 364, CW = 472, FooterY = 562, RowH = 54;
        const float HeadH = 52, OptH = 36;
        static readonly string[] KindTitle = { "When Claude needs you", "When Claude has finished" };
        static readonly string[] KindCaption = { "It asks a question or wants your permission", "Its answer is ready for you to read" };
        static readonly string[] KindWarn = { "You won't be told when Claude needs you.", "You won't be told when Claude has finished." };
        static readonly string[] KindFor = { " when Claude needs you", " when Claude has finished" };

        St st = St.None;
        DateTime startingSince = DateTime.MinValue;     // UTC; MinValue = not starting
        DateTime? pausedUntil;
        string errorText;
        int waitingCount = -1;
        string emptyLine;
        string statusText = "";                         // the sentence under the status
        List<string> statusLines = new List<string>();
        float statusY = 56, captionY, waitY, rowsTop;   // logical
        readonly float[] groupY = new float[2], groupH = new float[2];
        float foldY, foldBottom;
        readonly bool[] warnOn = new bool[2];
        bool noteOn, appearanceOpen, fixing, act2On;
        string confirmQuestion;     // the footer asks this before a reset or an uninstall
        Action confirmAct;
        string toastIssue;          // why Windows won't show our toasts, or null
        DateTime toastReadAt;
        bool wantDark, wantGlass, wantHC, themed;

        // The colour picker: a glass popover under the clicked colour row.
        // PickKind is the row whose popover is drawn (through its closing
        // fade); PickActive is true while it takes input.
        internal WaitKind PickKind = WaitKind.None;
        internal bool PickActive, CustomOpen;      // the custom section stays as you left it
        internal float PickH, PickS, PickV;        // the custom section's handles
        internal Color PickCur;                    // the chosen colour (the last good one)
        Color pickOrig, pickSaved, pickHoverColor;
        bool pickHover, saveDirty, noPanel;
        RectangleF panelR;                         // logical, without the caret
        float pickCapY, pickHexY, pickFootY;
        bool stacked;
        readonly PickerPanel pickPanel;
        readonly PaletteSwatch[] pal = new PaletteSwatch[12];
        readonly HexField hexField;
        readonly GlassButton customBtn, resetBtn;
        readonly SvSquare svSquare;
        readonly HueStrip hueStrip;
        readonly ErrorLine hexErr, darkWarn;
        readonly List<GlassControl> pickParts = new List<GlassControl>();
        readonly System.Windows.Forms.Timer saveTimer = new System.Windows.Forms.Timer();
        // Its fade: two snapshots of the panel's area, without and with it.
        internal float PopT;
        internal bool PopAnimating;
        float popTarget;
        Surface popUnder, popOver;
        GlassControl popFocus;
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
            status  = Add(new StatusLine(this), ref tab);
            health  = Add(new HealthLine(this), ref tab);
            act1    = Add(new GlassButton(this, GlassButton.Kind.Primary, "\uE7E8", "Turn on", DoStart), ref tab);
            act2    = Add(new GlassButton(this, GlassButton.Kind.Secondary, "\uE769", "Pause for 1 hour", DoPause), ref tab);
            error   = Add(new ErrorLine(this, "\uE783", "Open log", OpenLog), ref tab);
            preview = Add(new PreviewScreen(this), ref tab);
            showBtn = Add(new GlassButton(this, GlassButton.Kind.Text, "\uE7F4", "Show on screen", ShowOnScreen), ref tab);
            tab = 100;
            for (int k = 0; k < 2; k++) {
                WaitKind kind = k == 0 ? WaitKind.Blocked : WaitKind.Done;
                colour[k] = Add(new ColourButton(this, kind, "Colour for" + KindFor[k]), ref tab);
                warn[k] = Add(new ErrorLine(this, "\uE7BA", null, null), ref tab);
                warn[k].Advice = true;
                warn[k].Set(KindWarn[k]);
                edges[k] = Add(Option(kind, 0, "\uE706", "Light up screen edges", k == 1 ? DoneFor() : null, KindFor[k]), ref tab);
                if (k == 0)
                    pulse = Add(new ToggleRow(this, kind, null, "Pulse slowly", "so it catches your eye", 48, "Pulse slowly", Cfg.Pulse,
                        delegate (bool on) { Cfg.Pulse = on; Changed(WaitKind.Blocked); preview.Sync(); }), ref tab);
                sound[k]  = Add(Option(kind, 1, "\uE767", "Play a sound", null, KindFor[k]), ref tab);
                notify[k] = Add(Option(kind, 2, "\uEA8F", "Show a notification", "click it to go to that session", KindFor[k]), ref tab);
            }
            toastNote = Add(new ErrorLine(this, "\uE7BA", "Open notification settings", OpenNotificationSettings), ref tab);
            toastNote.Set("Windows notifications are off for Claude Code Glow.");
            fold = Add(new FoldRow(this, "\uE790", "Glow appearance", ToggleAppearance), ref tab);
            intensity = Add(new Slider(this, "Brightness", 0, 100, 1, 10, Cfg.Intensity * 100,
                delegate (double v) { return v.ToString("0", CultureInfo.InvariantCulture) + "%"; },
                delegate (double v) { Cfg.Intensity = v / 100; Changed(PreviewKind); SyncFold(); }), ref tab);
            // 8-120 px puts the default 42 a third of the way along the track.
            thickness = Add(new Slider(this, "Width", 8, 120, 1, 10, Cfg.Thickness, WidthWord,
                delegate (double v) { Cfg.Thickness = (int)v; Changed(PreviewKind); SyncFold(); }), ref tab);
            startup    = Add(new ToggleRow(this, "Start with Windows", null, true, ReadStartup(), SetStartup), ref tab);
            moreBtn    = Add(new GlassButton(this, GlassButton.Kind.Secondary, "\uE712", "More", ShowMore), ref tab);
            cancelBtn  = Add(new GlassButton(this, GlassButton.Kind.Secondary, null, "Cancel", CancelConfirm), ref tab);
            confirmBtn = Add(new GlassButton(this, GlassButton.Kind.Primary, null, "Reset", DoConfirm), ref tab);
            SyncFold();

            tab = 300;
            pickPanel = new PickerPanel(this);
            Controls.Add(pickPanel);
            for (int i = 0; i < 12; i++) pal[i] = Part(new PaletteSwatch(this, i), ref tab);
            hexField = Part(new HexField(this), ref tab);
            hexErr = Part(new ErrorLine(this, "\uE783", null, null), ref tab);
            hexErr.Set("Use six hex digits, like #FF7300. Keeping the last good colour meanwhile.");
            darkWarn = Part(new ErrorLine(this, "\uE7BA", null, null), ref tab);
            darkWarn.Advice = true;
            darkWarn.Set("This is dark enough that the glow may be hard to see on a dark screen.");
            customBtn = Part(new GlassButton(this, GlassButton.Kind.Text, "\uE76C", "Custom colour", ToggleCustom), ref tab);
            customBtn.Expandable = true;
            customBtn.Strong = true;
            resetBtn = Part(new GlassButton(this, GlassButton.Kind.Link, null, "Reset", ResetColour), ref tab);
            svSquare = Part(new SvSquare(this), ref tab);
            hueStrip = Part(new HueStrip(this), ref tab);
            pickPanel.Visible = false;
            foreach (GlassControl c in pickParts) c.Visible = false;
            saveTimer.Interval = 100;
            saveTimer.Tick += SaveTick;

            anim.Tick += AnimTick;
            refresh.Tick += delegate { RefreshState(); };
        }

        T Add<T>(T c, ref int tab) where T : Control
        {
            c.TabIndex = tab++;
            Controls.Add(c);
            return c;
        }

        T Part<T>(T c, ref int tab) where T : GlassControl
        {
            pickParts.Add(c);
            return Add(c, ref tab);
        }

        ToggleRow Option(WaitKind kind, int ch, string glyph, string label, string caption, string forKind)
        {
            return new ToggleRow(this, kind, glyph, label, caption, 0, label + forKind, Channel(kind, ch),
                                 delegate (bool on) { SetChannel(kind, ch, on); });
        }

        string DoneFor()
        {
            double sec = Cfg.DoneTtlMs / 1000.0;
            return "for " + sec.ToString("0.#", CultureInfo.CurrentCulture) + (sec == 1 ? " second" : " seconds");
        }

        static string WidthWord(double px) { return px < 30 ? "Thin" : px < 64 ? "Medium" : "Wide"; }

        void SyncFold()
        {
            fold.Summary = "Brightness " + (Cfg.Intensity * 100).ToString("0", CultureInfo.InvariantCulture) + "% \u00B7 Width "
                         + WidthWord(Cfg.Thickness).ToLowerInvariant();
            fold.Invalidate();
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
            // A hovered swatch is already in settings.ini, and a throttled
            // save may be pending: closing keeps the chosen colour, like an
            // outside click.
            ClosePicker(true);
            refresh.Stop();
            anim.Stop();
            saveTimer.Stop();
            DisposePop();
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
            // High Contrast colours can change without hc changing (one contrast
            // theme to another), and the palette and the preview cache hold them.
            if (themed && !hc && dark == wantDark && glass == wantGlass && hc == wantHC) return;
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
            // colour the tinted glass averages to (or the solid base).
            Color capColor = !ok ? Pal.Base : dark ? Rgb(0x1D1D21) : Rgb(0xF4F4F6);
            int cap = hc ? -1 : ColorRef(capColor), txt = hc ? -1 : ColorRef(Pal.Muted);
            N.DwmSetWindowAttribute(h, 35 /* DWMWA_CAPTION_COLOR */, ref cap, 4);
            N.DwmSetWindowAttribute(h, 36 /* DWMWA_TEXT_COLOR */, ref txt, 4);
            Invalidate(true);
        }

        // ClearType can't render onto a transparent surface, so glass gets greyscale.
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

        // Positions in logical px, 24 px outer padding. Controls get a 3 px margin
        // wherever their focus ring is drawn outside the visual.
        void DoLayout()
        {
            if (F == null || !IsHandleCreated) return;
            // Size the frame from the real client rect: WinForms' ClientSize setter
            // measures the frame at the system DPI, which is wrong on other monitors.
            Size want = new Size(Px(Wid * S), Px(Hgt * S));
            N.RECT cr;
            N.GetClientRect(Handle, out cr);
            if (cr.R != want.Width || cr.B != want.Height) Size = new Size(Width + want.Width - cr.R, Height + want.Height - cr.B);

            // Left: status, its sentence, health, actions; the preview; who's waiting.
            Place(status, 16, 20, 300, 32, 0);
            statusLines = statusText.Length > 0 ? Wrap(statusText, F.Hint, 292) : new List<string>();
            float y = statusY + statusLines.Count * 20 + 6;
            float hh = health.HeightFor(292);
            Place(health, 24, y, 292, hh, 0);
            y += hh + (health.Ok ? 14 : 12);
            float w = act1.Natural();
            Place(act1, 24, y, w, 32, 3);
            if (act2On) Place(act2, 24 + w + 8, y, act2.Natural(), 32, 3);
            y += 32;
            error.Visible = errorText != null;
            if (errorText != null) {
                float h = error.HeightFor(292);
                Place(error, 24, y + 10, 292, h, 3);
                y += 10 + h;
            }
            y += 20;
            Place(preview, 24, y, 292, 176, 0);
            y += 182;
            captionY = y;
            w = showBtn.Natural(); Place(showBtn, 316 - w, y, w, 24, 3);
            waitY = y + 42; rowsTop = waitY + 28;
            for (int i = 0; i < rows.Count; i++) Place(rows[i], 14, rowsTop + i * RowH, 312, RowH, 0);

            // Right: a group per moment, the appearance fold, the footer.
            float gy = 20, right = CX + CW;
            for (int k = 0; k < 2; k++) {
                groupY[k] = gy;
                float bw = colour[k].Natural();
                Place(colour[k], right - 12 - bw, gy + 8, bw, 36, 3);
                warn[k].Visible = warnOn[k];
                if (warnOn[k]) Place(warn[k], CX + 30, gy + 26, CW - 42 - bw - 12, 20, 0);
                float ry = gy + HeadH;
                pulse.Visible = Cfg.GlowBlocked;
                foreach (ToggleRow r in new ToggleRow[] { edges[k], k == 0 ? pulse : null, sound[k], notify[k] }) {
                    if (r == null || (r == pulse && !Cfg.GlowBlocked)) continue;
                    Place(r, CX, ry, CW, OptH, 0);
                    ry += OptH;
                }
                groupH[k] = ry - gy;
                gy = ry + 12;
            }
            toastNote.Visible = noteOn;
            if (noteOn) {
                float h = toastNote.HeightFor(CW);
                Place(toastNote, CX, gy - 4, CW, h, 3);
                gy += h + 6;
            }
            // The rare case of everything open at once: the sliders give way first.
            bool open = appearanceOpen && gy + 44 + 108 <= FooterY - 6;
            foldY = gy;
            Place(fold, CX, gy, CW, 44, 0);
            fold.SetOpen(open);
            gy += 44;
            intensity.Visible = thickness.Visible = open;
            if (open) {
                Place(intensity, CX + 4, gy + 4, CW - 8, 48, 0);
                Place(thickness, CX + 4, gy + 54, CW - 8, 48, 0);
                gy += 108;
            }
            foldBottom = gy;

            bool confirming = confirmQuestion != null;
            startup.Visible = moreBtn.Visible = !confirming;
            cancelBtn.Visible = confirmBtn.Visible = confirming;
            float by = FooterY + (RowH - 32) / 2;
            if (confirming) {
                float cw = confirmBtn.Natural(), nw = cancelBtn.Natural();
                Place(confirmBtn, right - cw, by, cw, 32, 3);
                Place(cancelBtn, right - cw - 8 - nw, by, nw, 32, 3);
            } else {
                Place(startup, CX - 3, FooterY, startup.Natural(), RowH, 0);
                float mw = moreBtn.Natural();
                Place(moreBtn, right - mw, by, mw, 32, 3);
            }
            LayoutPicker();
            Invalidate(true);
        }

        // Under the open group's colour button, across the right column. When it
        // can't fit below, it rises to fit inside the window and loses its caret.
        float caretX;
        bool caret;

        void LayoutPicker()
        {
            if (PickKind == WaitKind.None) return;
            ColourButton b = colour[PickKind == WaitKind.Done ? 1 : 0];
            caretX = b.Left / S + 3 + b.SwatchCentre;
            float under = groupY[PickKind == WaitKind.Done ? 1 : 0] + 8 + 36 + 8;
            float py = under;
            float bottom = LayPicker(py, 120);
            float sq = 120;
            if (CustomOpen && bottom - under > Hgt - 14) sq = Math.Max(64, 120 - (bottom - under - (Hgt - 14)));
            bottom = LayPicker(py, sq);
            caret = bottom <= Hgt - 6;
            if (!caret) { py = Math.Max(8, Hgt - 6 - (bottom - under)); LayPicker(py, sq); }
            if (!PopAnimating) foreach (GlassControl c in pickParts) c.Visible = PartLive(c);
        }

        // Places the picker's parts from py down; returns its bottom.
        float LayPicker(float py, float sq)
        {
            float px = CX - 10, pw = CW + 20, x0 = CX + 8, cw = CW - 16;   // 18 px padding
            float y = py + 14;
            pickCapY = y;
            y += 30;
            float sw = Math.Min(48, (cw - 50) / 6);
            for (int i = 0; i < 12; i++) Place(pal[i], x0 + (i % 6) * (sw + 10), y + (i / 6) * (sw + 10), sw, sw, 4);
            y += 2 * sw + 10 + 12;
            pickHexY = y;
            y += 22;
            Place(hexField, x0, y, cw, 36, 3);
            y += 36;
            if (hexField.Bad) { float h = hexErr.HeightFor(cw); Place(hexErr, x0, y + 8, cw, h, 3); y += 8 + h; }
            if (TooDark(PickCur)) { float h = darkWarn.HeightFor(cw); Place(darkWarn, x0, y + 8, cw, h, 3); y += 8 + h; }
            y += 14;
            pickFootY = y;
            y += 12;
            customBtn.Set(GlassButton.Kind.Text, CustomOpen ? "\uE70D" : "\uE76C", "Custom colour", ToggleCustom);
            customBtn.AccExpanded = CustomOpen;
            Place(customBtn, x0 - 8, y - 4, customBtn.Natural(), 28, 3);
            float rw = resetBtn.Natural();
            Place(resetBtn, x0 + cw + 4 - rw, y - 4, rw, 28, 3);
            y += 20;
            if (CustomOpen) {
                Place(svSquare, x0, y + 16, cw, sq, 8);     // its handle overhangs the edges
                y += 16 + sq;
                Place(hueStrip, x0 - 12, y + 6, cw + 24, 24, 0);     // a 12 px strip; the handle overhangs
                y += 24;
            }
            y += 14;
            panelR = new RectangleF(px, py, pw, y - py);
            pickPanel.Bounds = R(px, py - 8, pw, y - py + 8);       // the caret's tip touches the button
            return y;
        }

        bool PartLive(GlassControl c)
        {
            if (c == hexErr) return hexField.Bad;
            if (c == darkWarn) return TooDark(PickCur);
            if (c == svSquare || c == hueStrip) return CustomOpen;
            return true;
        }

        // The panel's shadow reaches a little past it.
        Rectangle PopOuter()
        {
            return Rectangle.Intersect(R(panelR.X - 14, panelR.Y - 8, panelR.Width + 28, panelR.Height + 8 + 26), R(0, 0, Wid, Hgt));
        }

        int RowsThatFit() { return Math.Max(0, (int)((Hgt - 30 - rowsTop) / RowH)); }

    }
}
