// The in-window colour picker: popover logic and its controls.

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
        // ------------------------------------------------------- colour picker
        // A colour row opens its picker; the same row again closes it, keeping
        // the colour.
        internal void PickColor(WaitKind kind)
        {
            bool same = PickActive && PickKind == kind;
            ClosePicker(true);
            if (same) return;
            if (PopAnimating) { PopT = popTarget; PopSettled(); }  // a closing fade ends at once
            if (!stacked) {
                // Stack the picker over everything, once. A hidden control gets its
                // window when first shown, and WinForms may slot that one under
                // the panel, so make every window now and order them explicitly.
                stacked = true;
                IntPtr made = pickPanel.Handle;
                pickPanel.BringToFront();
                foreach (GlassControl c in pickParts) { made = c.Handle; c.BringToFront(); }
            }
            PickKind = kind;
            PickActive = true;
            pickOrig = pickSaved = PickCur = KindColor(kind);
            pickHover = false;
            SyncHsv(PickCur);
            hexField.SetText(GlowConfig.Hex(PickCur), false);
            GlowConfig d = new GlowConfig();
            resetBtn.Set(GlassButton.Kind.Link, null, "Reset to " + GlowConfig.Hex(kind == WaitKind.Done ? d.DoneColor : d.BlockedColor), ResetColour);
            pickPanel.AccessibleName = "Choose the colour for " + KindLabel[kind == WaitKind.Done ? 1 : 0];
            seg.SelectKind(kind);       // the in-window preview shows the colour being edited
            SyncPicker(false);
            DoLayout();
            Row(kind).Opened(true);
            int sel = Array.FindIndex(pal, delegate (PaletteSwatch x) { return x.Value.ToArgb() == PickCur.ToArgb(); });
            popFocus = pal[Math.Max(0, sel)];
            StartPop(true);
        }

        // Enter, an outside click or the row keep the colour; Esc puts back the
        // one it opened with. Either way it's saved at once.
        internal void ClosePicker(bool keep)
        {
            if (!PickActive) return;
            WaitKind k = PickKind;
            bool focusInside = pickParts.Exists(delegate (GlassControl c) { return c.Focused; });
            PickActive = false;
            pickHover = false;
            Color fin = keep ? PickCur : pickOrig;
            SetKindColor(k, fin);
            saveTimer.Stop();
            if (saveDirty || fin.ToArgb() != pickSaved.ToArgb()) Changed(k);
            saveDirty = false;
            SyncAll();
            Row(k).Opened(false);
            if (focusInside) Row(k).Focus();
            StartPop(false);
        }

        internal void PickerDone() { ClosePicker(true); }

        SwatchRow Row(WaitKind k) { return k == WaitKind.Done ? swDone : swBlocked; }
        Color KindColor(WaitKind k) { return k == WaitKind.Done ? Cfg.DoneColor : Cfg.BlockedColor; }
        void SetKindColor(WaitKind k, Color c) { if (k == WaitKind.Done) Cfg.DoneColor = c; else Cfg.BlockedColor = c; }

        // A swatch chosen, a valid hex typed, a handle dragged, or Reset.
        internal void PickerSet(Color c, bool fromHsv, bool fromHex)
        {
            if (!PickActive) return;
            PickCur = Color.FromArgb(255, c);
            if (!fromHsv) SyncHsv(PickCur);
            if (!fromHex) hexField.SetText(GlowConfig.Hex(PickCur), false);
            SyncPicker(true);
            ShowCandidate();
        }

        internal void PickerHsv(float h, float s, float v)
        {
            PickH = h; PickS = s; PickV = v;
            PickerSet(FromHsv(h, s, v), true, false);
        }

        // Pointing at a swatch previews it; pointing away goes back.
        internal void PickerHover(Color? c)
        {
            if (!PickActive) return;
            pickHover = c.HasValue;
            if (c.HasValue) pickHoverColor = c.Value;
            ShowCandidate();
        }

        internal void PickerHexEdited(string text)
        {
            Color c;
            if (TryHex(text, out c)) PickerSet(c, false, true);
            else SyncPicker(true);      // the error shows; the colour stays
        }

        internal void FocusSwatch(int i) { pal[i].Focus(); }

        void ToggleCustom() { CustomOpen = !CustomOpen; DoLayout(); }

        void ResetColour()
        {
            GlowConfig d = new GlowConfig();
            PickerSet(PickKind == WaitKind.Done ? d.DoneColor : d.BlockedColor, false, false);
        }

        // Grey has no hue: keep the last one, so the strip doesn't jump.
        void SyncHsv(Color c)
        {
            float h, s, v;
            ToHsv(c, out h, out s, out v);
            if (s > 0) PickH = h;
            PickS = s; PickV = v;
        }

        // The parts follow the chosen colour; the error and the warning may
        // come or go, which moves what's below them.
        bool shownBad, shownDark;
        void SyncPicker(bool relayout)
        {
            foreach (PaletteSwatch x in pal) x.SetChecked(x.Value.ToArgb() == PickCur.ToArgb());
            svSquare.Sync();
            hueStrip.Sync();
            hexField.Invalidate();
            bool bad = hexField.Bad, dark = TooDark(PickCur);
            if (bad == shownBad && dark == shownDark) return;
            shownBad = bad; shownDark = dark;
            if (relayout) DoLayout();
        }

        // What the edges and the preview show: the swatch being pointed at,
        // else the chosen colour. The file follows at most every 100 ms.
        void ShowCandidate()
        {
            Color c = pickHover ? pickHoverColor : PickCur;
            if (c.ToArgb() == KindColor(PickKind).ToArgb()) return;
            SetKindColor(PickKind, c);
            SyncAll();
            if (saveTimer.Enabled) { saveDirty = true; return; }
            SavePick();
            saveTimer.Start();
        }

        void SavePick() { pickSaved = KindColor(PickKind); Changed(PickKind); }

        void SaveTick(object sender, EventArgs e)
        {
            if (saveDirty && PickActive) { saveDirty = false; SavePick(); }
            else saveTimer.Stop();
        }

        // Esc closes the picker and puts the colour back.
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (PickActive && keyData == Keys.Escape) { ClosePicker(false); return true; }
            return base.ProcessDialogKey(keyData);
        }

        // Tab stays inside the picker: the palette (as one stop), the hex
        // field, Custom colour, Reset, then the square and the strip.
        protected override bool ProcessTabKey(bool forward)
        {
            if (!PickActive) return base.ProcessTabKey(forward);
            List<GlassControl> ring = new List<GlassControl>();
            PaletteSwatch inPal = Array.Find(pal, delegate (PaletteSwatch x) { return x.Focused; });
            ring.Add(inPal ?? Array.Find(pal, delegate (PaletteSwatch x) { return x.AccChecked; }) ?? pal[0]);
            ring.Add(hexField); ring.Add(customBtn); ring.Add(resetBtn);
            if (CustomOpen) { ring.Add(svSquare); ring.Add(hueStrip); }
            int at = ring.FindIndex(delegate (GlassControl c) { return c.Focused; });
            ring[((at < 0 ? 0 : at + (forward ? 1 : -1)) + ring.Count) % ring.Count].Focus();
            return true;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            PointerDown(this);
        }

        // A press anywhere but the picker or its own row closes it, keeping
        // the colour, and then does whatever it does.
        internal void PointerDown(Control c)
        {
            if (!PickActive || c == pickPanel || c == Row(PickKind)) return;
            GlassControl gc = c as GlassControl;
            if (gc != null && pickParts.Contains(gc)) return;
            ClosePicker(true);
        }

        // ------------------------------------------------------------ its fade
        void StartPop(bool open)
        {
            DisposePop();
            popTarget = open ? 1 : 0;
            PopT = open ? 0 : 1;
            Rectangle r = pickPanel.Bounds;
            if (Motion && Visible && r.Width > 0 && r.Height > 0) {
                popUnder = Snapshot(r, false);
                popOver = Snapshot(r, true);
            }
            foreach (GlassControl c in pickParts) c.Visible = false;
            pickPanel.Visible = true;
            PopAnimating = true;
            if (popOver == null) { PopT = popTarget; PopSettled(); return; }
            Kick(pickPanel);
        }

        internal int PopStep(double dt)
        {
            if (!PopAnimating) return 0;
            bool moving = Approach(ref PopT, popTarget, dt);
            Invalidate(PopOuter(), true);       // the shadow fades with it
            if (!moving) PopSettled();
            return moving ? 2 : 0;
        }

        void PopSettled()
        {
            PopAnimating = false;
            DisposePop();
            if (popTarget > 0) {
                foreach (GlassControl c in pickParts) c.Visible = PartLive(c);
                if (PickActive && popFocus != null && popFocus.Visible) popFocus.Focus();
            } else {
                PickKind = WaitKind.None;
                pickPanel.Visible = false;
            }
            Invalidate(PopOuter(), true);
        }

        void DisposePop()
        {
            if (popUnder != null) { popUnder.Dispose(); popUnder = null; }
            if (popOver != null) { popOver.Dispose(); popOver = null; }
        }

        // While it fades the panel shows what lies under it, then the picker
        // over that at the fade's opacity, sliding the last 4 px down on open.
        internal bool PopCovers(Size s)
        {
            return PopAnimating && popUnder != null && popOver != null && popUnder.Width >= s.Width && popUnder.Height >= s.Height;
        }

        internal void DrawPop(Graphics g)
        {
            if (!PopAnimating || popUnder == null || popOver == null) return;
            g.PixelOffsetMode = PixelOffsetMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(popUnder, new Rectangle(0, 0, popUnder.Width, popUnder.Height));
            g.CompositingMode = CompositingMode.SourceOver;
            int dy = popTarget > 0 ? -Px((1 - PopT) * 4 * S) : 0;
            using (ImageAttributes ia = new ImageAttributes()) {
                ColorMatrix cm = new ColorMatrix();
                cm.Matrix33 = PopT;
                ia.SetColorMatrix(cm);
                g.DrawImage(popOver, new Rectangle(0, dy, popOver.Width, popOver.Height), 0, 0, popOver.Width, popOver.Height, GraphicsUnit.Pixel, ia);
            }
        }

        // The window's pixels for r (window px), drawn off-screen: the backdrop
        // and the children over it - everything but the picker, or the picker.
        Bitmap Snapshot(Rectangle r, bool picker)
        {
            Bitmap b = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppPArgb);
            noPanel = !picker;
            try {
                using (Graphics g = Graphics.FromImage(b)) {
                    g.TextRenderingHint = TextHint;
                    g.TranslateTransform(-r.X, -r.Y);
                    PaintBackdrop(g, r);
                    for (int i = Controls.Count - 1; i >= 0; i--) {     // bottom of the z-order first
                        GlassControl c = Controls[i] as GlassControl;
                        if (c == null || c == pickPanel || !c.Bounds.IntersectsWith(r)) continue;
                        bool part = pickParts.Contains(c);
                        if (picker ? !(part && PartLive(c)) : (part || !c.Visible)) continue;
                        GraphicsState st = g.Save();
                        g.TranslateTransform(c.Left, c.Top);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        c.DrawInto(g);
                        g.Restore(st);
                    }
                }
            } finally { noPanel = false; }
            return b;
        }

    }

    // ---------------------------------------------------------- picker panel
    // The popover's surface (painted with the backdrop) and the group a screen
    // reader announces. While it fades it shows the two snapshots instead.
    sealed class PickerPanel : GlassControl
    {
        internal PickerPanel(Window w) : base(w, false) { AccessibleRole = AccessibleRole.Dialog; }
        internal override int Step(double dt, double now) { return W.PopStep(dt); }
        protected override void Draw(Graphics g) { W.DrawPop(g); }
        // The snapshots replace every pixel, so the backdrop under them is skipped.
        protected override void OnPaint(PaintEventArgs e) { W.Buffered(e, Location, Draw, !W.PopCovers(Size)); }
    }

    // -------------------------------------------------------- palette swatch
    // One of the picker's twelve colours: a radio button named by colour and
    // hex. Pointing previews it, a click or Space picks it, Enter picks and
    // closes, the arrows move through the 6 x 2 grid.
    sealed class PaletteSwatch : GlassControl
    {
        static readonly int[] Rgbs = { 0xFF7300, 0xFFB020, 0xFF4D4D, 0xFF5FA2, 0xFF8A65, 0xF5EFE4,
                                       0x3D9BFF, 0x22D3EE, 0x2DD4BF, 0x4ADE80, 0xA3E635, 0xB794F6 };
        static readonly string[] Names = { "Orange", "Amber", "Red", "Pink", "Coral", "Cream",
                                           "Blue", "Cyan", "Teal", "Green", "Lime", "Violet" };
        internal Color Value { get; private set; }
        readonly int index;

        internal PaletteSwatch(Window w, int i) : base(w, true)
        {
            index = i;
            Value = Rgb(Rgbs[i]);
            AccessibleRole = AccessibleRole.RadioButton;
            AccessibleName = Names[i] + " " + GlowConfig.Hex(Value);
            AccAction = "Choose";
            Checkable = true;
        }

        internal void SetChecked(bool on)
        {
            if (on == AccChecked) return;
            AccChecked = on;
            Notify(AccessibleEvents.StateChange);
            Invalidate();
        }

        internal override void Activate() { W.PickerSet(Value, false, false); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); W.PickerHover(Value); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); W.PickerHover(null); }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            int to;
            switch (e.KeyCode) {
                case Keys.Left: to = index % 6 > 0 ? index - 1 : index; break;
                case Keys.Right: to = index % 6 < 5 ? index + 1 : index; break;
                case Keys.Up: to = index >= 6 ? index - 6 : index; break;
                case Keys.Down: to = index < 6 ? index + 6 : index; break;
                case Keys.Enter: e.Handled = true; Activate(); W.PickerDone(); return;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            if (to != index) W.FocusSwatch(to);
        }

        RectangleF Visual { get { return L(4, 4, LW - 8, LH - 8); } }

        protected override void Draw(Graphics g)
        {
            RectangleF v = Visual;
            float r = 8 * S;
            FillRound(g, Value, v, r);
            StrokeRound(g, Color.FromArgb(41 + (int)(40 * HoverT), 255, 255, 255), v, r, Hair);
            TopEdge(g, Color.FromArgb(56, 255, 255, 255), v, r, Hair);
            if (!AccChecked) return;
            // Selected: a 2 px ring 2 px out, and a tick that reads on the colour.
            if (!(Focused && ShowFocusCues)) StrokeRound(g, P.Text, RectangleF.Inflate(v, 4 * S, 4 * S), r + 4 * S, 2 * S);
            DrawText(g, "\uE73E", F.Ic13, TooDark(Value) || Value.GetBrightness() < .45f ? Color.White : Rgb(0x1A0D04),
                     v, StringAlignment.Center, StringAlignment.Center);
        }

        protected override void DrawFocus(Graphics g) { StrokeRound(g, P.Focus, RectangleF.Inflate(Visual, 4 * S, 4 * S), 12 * S, 2 * S); }
    }

    // ------------------------------------------------------------- hex field
    // An owner-drawn one-line edit for #rrggbb: hex digits and one leading #,
    // Backspace, Delete, Left/Right, Home/End, Ctrl+A/C/V. The colour follows
    // only a valid value. The caret blinks only while it has focus.
    sealed class HexField : GlassControl
    {
        string text = "";
        int caret;
        bool all, blink = true;     // all: the whole value is selected
        readonly System.Windows.Forms.Timer blinker = new System.Windows.Forms.Timer();

        internal HexField(Window w) : base(w, true)
        {
            AccessibleRole = AccessibleRole.Text;
            AccessibleName = "Hex";
            AccValue = "";
            Cursor = Cursors.IBeam;
            blinker.Tick += delegate { blink = !blink; Invalidate(); };
        }

        internal bool Bad { get { Color c; return !TryHex(text, out c); } }

        // From the picker: shows the value, raises nothing.
        internal void SetText(string t, bool raise)
        {
            text = Clean(t);
            caret = text.Length;
            all = false;
            AccValue = text;
            Notify(AccessibleEvents.ValueChange);
            Invalidate();
            if (raise) W.PickerHexEdited(text);
        }

        internal override void AccSetValue(string v) { SetText(v, true); }

        // Upper-case hex digits, at most one # and only first, 6 digits at most.
        static string Clean(string s)
        {
            string r = "";
            foreach (char ch in s ?? "") {
                if (ch == '#' && r.Length == 0) r = "#";
                else if (Uri.IsHexDigit(ch)) r += char.ToUpperInvariant(ch);
            }
            int max = r.StartsWith("#", StringComparison.Ordinal) ? 7 : 6;
            return r.Length > max ? r.Substring(0, max) : r;
        }

        void Edit(string t, int at)
        {
            text = t;
            caret = Math.Max(0, Math.Min(at, text.Length));
            all = false;
            AccValue = text;
            Notify(AccessibleEvents.ValueChange);
            Restart();
            W.PickerHexEdited(text);
        }

        void MoveTo(int at) { caret = Math.Max(0, Math.Min(at, text.Length)); all = false; Restart(); }

        void Restart()
        {
            blink = true;
            if (blinker.Enabled) { blinker.Stop(); blinker.Start(); }
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            all = text.Length > 0;
            caret = text.Length;
            blink = true;
            int ms = SystemInformation.CaretBlinkTime;      // -1: blinking is off
            if (ms > 0) { blinker.Interval = ms; blinker.Start(); }
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            blinker.Stop();
            all = false;
            base.OnLostFocus(e);
        }

        protected override void Press(Point p)
        {
            // The caret goes to the nearest gap between characters.
            float x = p.X - TextX;
            int best = 0;
            for (int i = 1; i <= text.Length; i++)
                if (Math.Abs(W.Measure(text.Substring(0, i), F.Mono) - x) < Math.Abs(W.Measure(text.Substring(0, best), F.Mono) - x)) best = i;
            MoveTo(best);
        }

        protected override bool IsInputKey(Keys k)
        {
            switch (k & Keys.KeyCode) {
                case Keys.Left: case Keys.Right: case Keys.Home: case Keys.End: case Keys.Delete: case Keys.Back: return true;
            }
            return base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            e.Handled = true;
            if (e.Control && e.KeyCode == Keys.A) { all = text.Length > 0; caret = text.Length; Restart(); return; }
            if (e.Control && e.KeyCode == Keys.C) { if (text.Length > 0) try { Clipboard.SetText(text); } catch (Exception) { } return; }
            if (e.Control && e.KeyCode == Keys.V) {
                string clip = null;
                try { clip = Clipboard.GetText(); } catch (Exception) { }
                Color c;
                if (TryHex(clip, out c)) Edit(GlowConfig.Hex(c), 7);      // a whole colour replaces the value
                else if (!string.IsNullOrEmpty(clip)) {
                    string head = all ? "" : text.Substring(0, caret), t = Clean(head + clip + (all ? "" : text.Substring(caret)));
                    Edit(t, Clean(head + clip).Length);
                }
                return;
            }
            switch (e.KeyCode) {
                case Keys.Enter: W.PickerDone(); return;
                case Keys.Left: MoveTo(all ? 0 : caret - 1); return;
                case Keys.Right: MoveTo(all ? text.Length : caret + 1); return;
                case Keys.Home: MoveTo(0); return;
                case Keys.End: MoveTo(text.Length); return;
                case Keys.Back:
                    if (all) Edit("", 0); else if (caret > 0) Edit(text.Remove(caret - 1, 1), caret - 1);
                    return;
                case Keys.Delete:
                    if (all) Edit("", 0); else if (caret < text.Length) Edit(text.Remove(caret, 1), caret);
                    return;
            }
            e.Handled = false;      // not the base: Space and Enter aren't presses here
        }

        protected override void OnKeyUp(KeyEventArgs e) { }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.KeyChar < ' ') return;        // control characters arrive as keys
            e.Handled = true;
            string head = all ? "" : text.Substring(0, caret), tail = all ? "" : text.Substring(caret);
            string t = (head + e.KeyChar + tail).ToUpperInvariant();
            if (Clean(t) == t) Edit(t, head.Length + 1);    // else: not hex, a second #, or too long
        }

        float TextX { get { return 41 * S; } }

        protected override void Draw(Graphics g)
        {
            RectangleF v = L(3, 3, LW - 6, LH - 6);
            float r = 7 * S;
            bool bad = Bad;
            FillRound(g, P.Fill, v, r);
            StrokeRound(g, bad ? P.Error : P.HC ? P.Line : Fade(P.Text, .14f), v, r, Hair);
            RectangleF d = L(13, (LH - 18) / 2, 18, 18);
            FillRound(g, W.PickCur, d, 5 * S);
            StrokeRound(g, Color.FromArgb(51, 255, 255, 255), d, 5 * S, Hair);
            float tx = TextX, tw = W.Measure(text, F.Mono), mid = LH * S / 2;
            bool focus = Focused;
            if (focus && all) FillRound(g, Fade(P.Accent, .35f), new RectangleF(tx - S, mid - 9 * S, tw + 2 * S, 18 * S), 2 * S);
            DrawText(g, text, F.Mono, P.Text, new RectangleF(tx, 0, LW * S - tx, LH * S), StringAlignment.Near, StringAlignment.Center);
            if (focus && blink && !all) {
                float cx = tx + W.Measure(text.Substring(0, caret), F.Mono);
                Fill(g, P.Text, new Rectangle(Px(cx), Px(mid - 8 * S), (int)Hair, Px(16 * S)));
            }
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, L(3, 3, LW - 6, LH - 6), 7 * S); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) blinker.Dispose();
            base.Dispose(disposing);
        }
    }

    // -------------------------------------------------- saturation and value
    // The custom section's square for the current hue: saturation across,
    // brightness up. A slider to accessibility; the arrows nudge it.
    sealed class SvSquare : GlassControl
    {
        internal SvSquare(Window w) : base(w, true)
        {
            AccessibleRole = AccessibleRole.Slider;
            AccessibleName = "Saturation and brightness";
            Cursor = Cursors.Cross;
        }

        internal void Sync()
        {
            string v = "Saturation " + Math.Round(W.PickS * 100) + "%, brightness " + Math.Round(W.PickV * 100) + "%";
            if (v != AccValue) { AccValue = v; Notify(AccessibleEvents.ValueChange); }
            Invalidate();
        }

        RectangleF Area { get { return L(8, 8, LW - 16, LH - 16); } }
        PointF Knob { get { RectangleF a = Area; return new PointF(a.X + W.PickS * a.Width, a.Y + (1 - W.PickV) * a.Height); } }

        protected override bool Hits(Point p) { return false; }    // the press already chose
        protected override void Press(Point p) { Drag(p); }
        protected override void Drag(Point p)
        {
            RectangleF a = Area;
            W.PickerHsv(W.PickH, Clamp01((p.X - a.X) / a.Width), 1 - Clamp01((p.Y - a.Y) / a.Height));
        }

        protected override bool IsInputKey(Keys k)
        {
            return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            float ds = 0, dv = 0;
            switch (e.KeyCode) {
                case Keys.Left: ds = -.02f; break;
                case Keys.Right: ds = .02f; break;
                case Keys.Down: dv = -.02f; break;
                case Keys.Up: dv = .02f; break;
                case Keys.Enter: e.Handled = true; W.PickerDone(); return;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            W.PickerHsv(W.PickH, Clamp01(W.PickS + ds), Clamp01(W.PickV + dv));
        }

        protected override void Draw(Graphics g)
        {
            RectangleF a = Area;
            float r = 8 * S;
            using (GraphicsPath p = Round(a, r)) {
                // White to the pure hue across, then clear to black down.
                using (LinearGradientBrush b = new LinearGradientBrush(RectangleF.Inflate(a, 1, 1), Color.White, FromHsv(W.PickH, 1, 1), LinearGradientMode.Horizontal))
                    g.FillPath(b, p);
                using (LinearGradientBrush b = new LinearGradientBrush(RectangleF.Inflate(a, 1, 1), Color.FromArgb(0, 0, 0, 0), Color.Black, LinearGradientMode.Vertical))
                    g.FillPath(b, p);
            }
            StrokeRound(g, Color.FromArgb(36, 255, 255, 255), a, r, Hair);
            PointF h = Knob;
            Dot(g, Color.FromArgb(90, 0, 0, 0), h.X, h.Y + S, 9 * S);
            Circle(g, Color.FromArgb(250, 250, 250), h.X, h.Y, 7 * S, 2 * S);
            Circle(g, Color.FromArgb(64, 0, 0, 0), h.X, h.Y, 5.5f * S, S);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Area, 8 * S); }
    }

    // --------------------------------------------------------------- hue strip
    sealed class HueStrip : GlassControl
    {
        const float X0 = 12;

        internal HueStrip(Window w) : base(w, true)
        {
            AccessibleRole = AccessibleRole.Slider;
            AccessibleName = "Hue";
        }

        internal void Sync()
        {
            string v = Math.Round(W.PickH) + " degrees";
            if (v != AccValue) { AccValue = v; Notify(AccessibleEvents.ValueChange); }
            Invalidate();
        }

        float TrackW { get { return LW - 2 * X0; } }
        RectangleF Track { get { return L(X0, (LH - 12) / 2, TrackW, 12); } }
        PointF Knob { get { return new PointF((X0 + W.PickH / 360f * TrackW) * S, LH / 2 * S); } }

        protected override bool Hits(Point p) { return false; }
        protected override void Press(Point p) { Drag(p); }
        protected override void Drag(Point p) { W.PickerHsv(Clamp01((p.X / S - X0) / TrackW) * 360, W.PickS, W.PickV); }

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
            float h = W.PickH;
            switch (e.KeyCode) {
                case Keys.Left: case Keys.Down: h -= 3; break;
                case Keys.Right: case Keys.Up: h += 3; break;
                case Keys.PageDown: h -= 30; break;
                case Keys.PageUp: h += 30; break;
                case Keys.Home: h = 0; break;
                case Keys.End: h = 360; break;
                case Keys.Enter: e.Handled = true; W.PickerDone(); return;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            W.PickerHsv(Math.Max(0, Math.Min(360, h)), W.PickS, W.PickV);
        }

        protected override void Draw(Graphics g)
        {
            RectangleF t = Track;
            using (GraphicsPath p = Round(t, 6 * S))
            using (LinearGradientBrush b = new LinearGradientBrush(RectangleF.Inflate(t, 1, 0), Color.Red, Color.Red, LinearGradientMode.Horizontal)) {
                ColorBlend cb = new ColorBlend(7);
                cb.Colors = new Color[] { Rgb(0xFF0000), Rgb(0xFFFF00), Rgb(0x00FF00), Rgb(0x00FFFF), Rgb(0x0000FF), Rgb(0xFF00FF), Rgb(0xFF0000) };
                cb.Positions = new float[] { 0, 1 / 6f, 2 / 6f, 3 / 6f, 4 / 6f, 5 / 6f, 1 };
                b.InterpolationColors = cb;
                g.FillPath(b, p);
            }
            StrokeRound(g, Color.FromArgb(36, 255, 255, 255), t, 6 * S, Hair);
            PointF h = Knob;
            Dot(g, Color.FromArgb(90, 0, 0, 0), h.X, h.Y + S, 9 * S);
            Dot(g, FromHsv(W.PickH, 1, 1), h.X, h.Y, 7 * S);
            Circle(g, Color.FromArgb(250, 250, 250), h.X, h.Y, 7 * S, 2 * S);
        }

        protected override void DrawFocus(Graphics g) { W.Ring(g, Track, 6 * S); }
    }
}
