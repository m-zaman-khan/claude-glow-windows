// Settings window painting and animation.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;

internal static partial class GlowSettings
{
    sealed partial class Window
    {
        // ------------------------------------------------------------ painting
        internal float Measure(string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            float w;
            if (DWrite.TryMeasure(s, f, out w)) return w;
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

        // Every paint, the window's and each child's, renders the backdrop under
        // its clip and then its own drawing into one window-sized premultiplied
        // buffer, and BitBlts that out so the alpha reaches DWM's glass.
        Surface buffer;

        internal void Buffered(PaintEventArgs e, Point origin, Action<Graphics> local, bool backdrop = true)
        {
            Rectangle r = e.ClipRectangle;
            if (r.Width <= 0 || r.Height <= 0 || Pal == null || F == null) return;
            Size need = new Size(Math.Max(r.Width, ClientSize.Width), Math.Max(r.Height, ClientSize.Height));
            if (buffer == null || buffer.Width < need.Width || buffer.Height < need.Height) {
                if (buffer != null) buffer.Dispose();
                buffer = new Surface(need.Width, need.Height);
            }
            using (Graphics g = Graphics.FromImage(buffer.View))
            using (DWrite.Bind(buffer, g, !Pal.Glass)) {
                g.SetClip(new Rectangle(0, 0, r.Width, r.Height));
                g.TextRenderingHint = TextHint;
                if (backdrop) {
                    g.TranslateTransform(-r.X - origin.X, -r.Y - origin.Y);
                    PaintBackdrop(g, new Rectangle(r.X + origin.X, r.Y + origin.Y, r.Width, r.Height));
                }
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

        protected override void OnPaint(PaintEventArgs e)
        {
            if (!UnderPicker(this, e.ClipRectangle)) Buffered(e, Point.Empty, null);
        }

        // Whether the open picker hides all of clip (in c's pixels). Painting it
        // would be wasted; it's repainted when the picker closes.
        internal bool UnderPicker(Control c, Rectangle clip)
        {
            if (!pickPanel.Visible || c == pickPanel || pickParts.Contains(c as GlassControl)) return false;
            if (c != this) clip.Offset(c.Location);
            return pickPanel.Bounds.Contains(clip);
        }

        // Tint, left pane, hairlines, the group outlines and the static text.
        // Clip is in window pixels.
        internal void PaintBackdrop(Graphics g, Rectangle clip)
        {
            Palette p = Pal;
            int h = Hair;
            // Copied, not blended: this is the first layer, so no separate clear.
            g.CompositingMode = CompositingMode.SourceCopy;
            Fill(g, p.Base, clip);
            g.CompositingMode = CompositingMode.SourceOver;
            Fill(g, p.Pane, R(0, 0, Split, Hgt));
            Fill(g, p.Line, new Rectangle(Px((Split - 1) * S), 0, h, Px(Hgt * S)));
            Fill(g, p.Line, new Rectangle(0, 0, Px(Wid * S), h));

            for (int i = 0; i < statusLines.Count; i++)
                Label(g, clip, statusLines[i], F.Hint, p.Muted, 24, statusY + i * 20, 292, 20, StringAlignment.Near);
            Label(g, clip, KindTitle[PreviewKind == WaitKind.Done ? 1 : 0], F.Caption, p.Dim, 24, captionY, showBtn.Left / S - 24, 24, StringAlignment.Near);
            Label(g, clip, "Waiting for you", F.Label, p.Text, 24, waitY, 292, 22, StringAlignment.Near);
            if (waitingCount == 0 && emptyLine != null) {
                // Every child repaints the backdrop under it, so wrap once, not per paint.
                if (wrappedFor != emptyLine || wrappedFont != F.Caption) {
                    wrapped = Wrap(emptyLine, F.Caption, 292);
                    wrappedFor = emptyLine;
                    wrappedFont = F.Caption;
                }
                for (int i = 0; i < wrapped.Count; i++)
                    Label(g, clip, wrapped[i], F.Caption, p.Dim, 24, rowsTop + i * 16, 292, 16, StringAlignment.Near);
            } else if (rows.Count > 0 && rowsTop + rows.Count * RowH + 22 <= Hgt - 6) {
                Label(g, clip, "Click a session to go to its window.", F.Caption, p.Dim, 24, rowsTop + rows.Count * RowH + 4, 292, 18, StringAlignment.Near);
            }

            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float right = CX + CW;
            for (int k = 0; k < 2; k++) {
                RectangleF box = new RectangleF(CX * S, groupY[k] * S, CW * S, groupH[k] * S);
                if (!Rectangle.Ceiling(RectangleF.Inflate(box, 2, 2)).IntersectsWith(clip)) continue;
                FillRound(g, p.Pane, box, 8 * S);
                StrokeRound(g, p.Line, box, 8 * S, h);
                Dot(g, k == 0 ? Cfg.BlockedColor : Cfg.DoneColor, (CX + 21) * S, (groupY[k] + 20.5f) * S, 5 * S);
                float tw = colour[k].Left / S - 12 - (CX + 34);
                Label(g, clip, KindTitle[k], F.Group, p.Text, CX + 34, groupY[k] + 9, tw, 22, StringAlignment.Near);
                if (!warnOn[k]) Label(g, clip, KindCaption[k], F.Caption, p.Dim, CX + 34, groupY[k] + 30, tw, 16, StringAlignment.Near);
            }
            StrokeRound(g, p.Line, new RectangleF(CX * S, foldY * S, CW * S, (foldBottom - foldY) * S), 8 * S, h);
            g.SmoothingMode = sm;

            HLine(g, CX, right, FooterY);
            if (confirmingReset)
                Label(g, clip, "Reset colours, alerts and glow appearance?", F.Hint, p.Text, CX, FooterY, cancelBtn.Left / S - 12 - CX, RowH, StringAlignment.Near);
            if (PickKind != WaitKind.None && !noPanel) PaintPicker(g, clip);
        }

        // Pointing at (or tabbing into) a group shows its colour in the preview.
        internal void PointAt(WaitKind k)
        {
            if (k == WaitKind.None || k == PreviewKind || PickActive) return;
            PreviewKind = k;
            preview.Sync();
            Invalidate(R(24, captionY, 292, 24));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            for (int k = 0; k < 2; k++)
                if (R(CX, groupY[k], CW, groupH[k]).Contains(e.Location)) PointAt(k == 0 ? WaitKind.Blocked : WaitKind.Done);
        }

        // The popover's surface is part of the backdrop while it's open, so
        // every part paints over it. Inside its outline the window's own text
        // and hairlines are wiped back to the bare tint first.
        void PaintPicker(Graphics g, Rectangle clip)
        {
            if (!PopOuter().IntersectsWith(clip)) return;
            Palette p = Pal;
            RectangleF r = new RectangleF(panelR.X * S, panelR.Y * S, panelR.Width * S, panelR.Height * S);
            float rad = 12 * S;
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int a = p.HC ? 0 : (int)((p.Dark ? 12 : 5) * (PopAnimating ? PopT : 1));
            // The shadow fades in with the panel. The panel's fill wipes it inside,
            // so only the edge is drawn: eight antialiased fills over the whole
            // panel cost milliseconds a paint.
            RectangleF inner = RectangleF.Inflate(r, -rad - 1, -rad - 1);
            if (a > 0 && !inner.Contains(clip)) {
                Region keep = g.Clip;
                g.SetClip(inner, CombineMode.Exclude);
                for (int i = 1; i <= 8; i++) {
                    RectangleF sr = RectangleF.Inflate(r, i * 1.5f * S, i * 1.5f * S);
                    sr.Offset(0, (6 + i) * S);
                    FillRound(g, Color.FromArgb(a, 0, 0, 0), sr, rad + i * 1.5f * S);
                }
                g.Clip = keep;
                keep.Dispose();
            }
            using (GraphicsPath path = PanelPath(r, rad)) {
                Region keep = g.Clip;
                g.SetClip(path, CombineMode.Intersect);
                g.CompositingMode = CompositingMode.SourceCopy;
                Fill(g, p.Base, Rectangle.Ceiling(path.GetBounds()));
                g.CompositingMode = CompositingMode.SourceOver;
                g.Clip = keep;
                keep.Dispose();
                using (SolidBrush b = new SolidBrush(p.PopFill)) g.FillPath(b, path);
                using (Pen pen = new Pen(p.PopEdge, Hair)) g.DrawPath(pen, path);
            }
            if (!p.HC) {        // the top highlight, broken where the caret rises
                Region keep = g.Clip;
                if (caret) g.SetClip(new RectangleF((caretX - 10) * S, r.Y - 9 * S, 20 * S, 11 * S), CombineMode.Exclude);
                TopEdge(g, p.Hi, RectangleF.Inflate(r, -Hair, -Hair), rad - Hair, Hair);
                g.Clip = keep;
                keep.Dispose();
            }
            g.SmoothingMode = sm;
            float x0 = panelR.X + 18, cw = panelR.Width - 36;
            Label(g, clip, KindTitle[PickKind == WaitKind.Done ? 1 : 0], F.Label, p.Text, x0, pickCapY, cw, 20, StringAlignment.Near);
            Label(g, clip, "Shows on your screen as you point", F.Hint, p.Muted, x0, pickCapY, cw, 20, StringAlignment.Far);
            Label(g, clip, "Hex", F.Hint, p.Muted, x0, pickHexY, cw, 18, StringAlignment.Near);
            HLine(g, x0, x0 + cw, pickFootY);
        }

        // A rounded rectangle with a caret rising from its top edge, under the
        // colour button's swatch.
        GraphicsPath PanelPath(RectangleF r, float rad)
        {
            float d = rad * 2, cx = caretX * S, half = 9 * S, tip = 7.5f * S;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            if (caret) {
                p.AddLine(cx - half, r.Y, cx, r.Y - tip);
                p.AddLine(cx, r.Y - tip, cx + half, r.Y);
            }
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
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

    }
}
