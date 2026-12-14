// Owner-drawn glass controls used by the settings window.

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
    // ---------------------------------------------------------- base control
    // Owner-drawn, focusable, keyboard-operable, and visible to accessibility.
    abstract class GlassControl : Control
    {
        protected readonly Window W;
        internal float HoverT, PressT;          // eased 0..1
        protected bool Hot, Down;
        internal string AccValue, AccAction;
        internal bool Checkable, AccChecked, Expandable, AccExpanded;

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
            if (W.UnderPicker(this, Clip)) return;
            W.Buffered(e, Location, delegate (Graphics g) {
                Draw(g);
                if (Focused && ShowFocusCues) DrawFocus(g);
            });
        }

        // One animation frame. need: 1 = only the perpetual motion, 2 = a transition.
        internal virtual void InvalidateFrame(int need) { Invalidate(); }

        protected abstract void Draw(Graphics g);
        protected virtual void DrawFocus(Graphics g) { }
        internal virtual void AccSetValue(string v) { }

        // Off-screen, for the picker's fade: the visual without the focus ring.
        internal void DrawInto(Graphics g) { Clip = ClientRectangle; Draw(g); }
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
            W.PointerDown(this);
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
        public override string Value { get { return c.AccValue ?? base.Value; } set { c.AccSetValue(value); } }
        public override string DefaultAction { get { return c.AccAction ?? base.DefaultAction; } }
        public override void DoDefaultAction() { if (c.Enabled) c.Activate(); }
        public override AccessibleStates State {
            get {
                AccessibleStates s = base.State;
                if (c.Checkable && c.AccChecked) s |= AccessibleStates.Checked;
                if (c.Expandable) s |= c.AccExpanded ? AccessibleStates.Expanded : AccessibleStates.Collapsed;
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
        internal bool Strong;       // a semibold label on a text button
        Font TextFont { get { return Solid || Strong ? F.Button : F.Hint; } }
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
            Expandable = true;      // its picker
        }

        internal void Opened(bool on)
        {
            AccExpanded = on;
            Notify(AccessibleEvents.StateChange);
            Invalidate();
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
            if (AccExpanded) {      // the row whose picker is open
                FillRound(g, P.Fill, L(0, 0, LW, LH), 8 * S);
                StrokeRound(g, Fade(P.Text, .10f), L(0, 0, LW, LH), 8 * S, Hair);
            }
            FillRound(g, Fade(P.Hover, Math.Max(HoverT, PressT)), L(0, 0, LW, LH), 6 * S);
            RectangleF sw = L(8, 5, 26, 26);
            FillRound(g, Value, sw, 6 * S);
            StrokeRound(g, Color.FromArgb(51, 255, 255, 255), sw, 6 * S, Hair);
            TopEdge(g, Color.FromArgb(64, 255, 255, 255), sw, 6 * S, Hair);
            DrawText(g, label, F.Label, P.Text, L(46, 0, LW - 46 - 110, LH), StringAlignment.Near, StringAlignment.Center);
            DrawText(g, AccExpanded ? "\uE70D" : "\uE76C", F.Ic10, P.Muted, L(LW - 20, 0, 12, LH), StringAlignment.Center, StringAlignment.Center);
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
        int[] still, glow, frame, lit;      // lit: indexes of the glow's pixels, litCount of them
        int litCount;
        Surface shown;
        Palette keyPal;
        Size keySize;
        Color keyColor;
        double keyIntensity;
        int keyThickness;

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
            bool newStill = still == null || keyPal != P || keySize != Size;
            if (newStill) RenderStill();
            if (newStill || keyColor != c || keyIntensity != W.Cfg.Intensity || keyThickness != W.Cfg.Thickness) RenderGlow(c);

            // Same curve as the overlay: 0.75 + 0.25 cos, so 50-100% of intensity.
            // Outside the glow, frame already holds the still picture.
            double breath = Breathing ? 0.75 + 0.25 * Math.Cos(2 * Math.PI * Window.Now() / W.Cfg.PulseMs) : 1;
            int k = (int)Math.Round(breath * 256);
            for (int n = 0; n < litCount; n++) {
                int i = lit[n], gp = glow[i], bp = still[i];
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

        // The still picture changes only with the theme and the size. A colour,
        // intensity or thickness change (every step of a drag) redraws only the
        // glow, into the same arrays.
        void RenderStill()
        {
            keyPal = P; keySize = Size;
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
            int n = Width * Height;
            still = new int[n]; glow = new int[n]; frame = new int[n]; lit = new int[n];
            Pixels(shown.View, still);
        }

        void RenderGlow(Color c)
        {
            keyColor = c; keyIntensity = W.Cfg.Intensity; keyThickness = W.Cfg.Thickness;
            using (Graphics g = Graphics.FromImage(shown.View)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                DrawGlow(g, c);
            }
            Pixels(shown.View, glow);
            Array.Copy(still, frame, still.Length);
            litCount = 0;
            for (int i = 0; i < glow.Length; i++) if (glow[i] != 0) lit[litCount++] = i;
        }

        static void Pixels(Bitmap b, int[] into)
        {
            BitmapData d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(d.Scan0, into, 0, into.Length);
            b.UnlockBits(d);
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
        internal bool Advice;       // the warning tone, for advice rather than errors
        Color Tone { get { return Advice ? P.Warn : P.Error; } }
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
            DrawText(g, glyph, F.Ic13, Tone, L(3, 3.5f, 20, LineH), StringAlignment.Near, StringAlignment.Center);
            List<List<string>> lines = Lines(LW - 6 - 21);
            float space = W.Measure(" ", F.Hint);
            for (int li = 0; li < lines.Count; li++) {
                float x = 24 * S;
                for (int ti = 0; ti < lines[li].Count; ti++) {
                    bool isLink = link != null && li == lines.Count - 1 && ti == lines[li].Count - 1;
                    Font f = isLink ? F.HintLink : F.Hint;
                    float tw = W.Measure(lines[li][ti], f);
                    DrawText(g, lines[li][ti], f, isLink ? Mix(Tone, P.Text, HoverT * .5f) : Tone,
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
}
