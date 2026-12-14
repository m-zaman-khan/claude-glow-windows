// Colours and fonts for the settings window.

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
    // ------------------------------------------------------------------ colours
    // Spec 13: zinc neutrals, one accent, two text tones per theme. The glow
    // colours are data and never come from here.
    sealed class Palette
    {
        internal bool Dark, Glass, HC;
        internal Color Base, Pane, Line, Text, Muted, Dim, Fill, FillOn, SelText, Hi, Track, Off, Knob, KnobOn,
                       Hover, Error, Screen, Accent, OnAccent, Focus, FocusGap, ChipOn, ChipEdge, ChipText,
                       Warn, PopFill, PopEdge;

        internal static Palette Make(bool dark, bool glass, bool hc)
        {
            Palette p = new Palette();
            p.Dark = dark; p.Glass = glass; p.HC = hc;
            p.Accent = Rgb(0xE0782F); p.OnAccent = Rgb(0x1A0D04); p.Focus = p.Accent;
            p.KnobOn = Rgb(0xFFF8F2); p.Screen = Rgb(0x141417);
            p.ChipOn = Rgba(0xE0782F, .22); p.ChipEdge = Rgba(0xE0782F, .55);
            if (hc) {
                Color win = SystemColors.Window, txt = SystemColors.WindowText;
                p.Base = p.Pane = p.Fill = p.Off = p.FocusGap = win;
                p.Text = p.Muted = p.Error = p.Warn = p.Line = p.Knob = p.Focus = p.PopEdge = txt;
                p.PopFill = win;
                p.Dim = p.Track = SystemColors.GrayText;
                p.FillOn = p.Accent = p.ChipOn = p.ChipEdge = SystemColors.Highlight;
                p.SelText = p.OnAccent = p.KnobOn = p.ChipText = SystemColors.HighlightText;
                p.Hi = Color.Transparent;
                p.Hover = Fade(SystemColors.Highlight, .35f);
                return p;
            }
            // Text tones: labels near-white / near-black, hints a bright grey, so
            // labels lead and hints support. Both still clear 4.5:1 over the worst backdrop (D4D4D8 ~6.4:1).
            if (dark) {
                p.Text = Rgb(0xFAFAFA); p.Muted = Rgb(0xD4D4D8); p.Dim = Rgb(0x8E8E97);
                p.Base = glass ? Rgba(0x18181C, .80) : Rgb(0x0B0B0D);
                p.Pane = glass ? Rgba(0xFFFFFF, .035) : Rgb(0x111114);
                p.Line = Rgba(0xFFFFFF, .09); p.Hi = Rgba(0xFFFFFF, .10);
                p.Fill = Rgba(0xFFFFFF, .06); p.FillOn = Rgba(0xFFFFFF, .13); p.Track = Rgba(0xFFFFFF, .16);
                p.Off = Rgba(0xFFFFFF, .20); p.Knob = Rgb(0xFAFAFA); p.Hover = Rgba(0xFFFFFF, .07);
                p.Error = Rgb(0xFFA3A3); p.Warn = Rgb(0xF2C98A); p.FocusGap = Rgba(0x141418, .9);
                // Over the glass tint this lands at about #222227 at 92%, a raised
                // panel that still clears 4.5:1 for every text tone on a white page.
                p.PopFill = glass ? Rgba(0x27272D, .60) : Rgb(0x222227); p.PopEdge = Rgba(0xFFFFFF, .12);
            } else {
                p.Text = Rgb(0x18181B); p.Muted = Rgb(0x3F3F46); p.Dim = Rgb(0x8A8A93);
                p.Base = glass ? Rgba(0xF6F6F8, .78) : Rgb(0xFAFAFA);
                p.Pane = glass ? Rgba(0xFFFFFF, .40) : Rgb(0xF2F2F4);
                p.Line = Rgba(0x000000, .09); p.Hi = Rgba(0xFFFFFF, .70);
                p.Fill = Rgba(0xFFFFFF, .55); p.FillOn = Rgba(0xFFFFFF, .95); p.Track = Rgba(0x000000, .12);
                p.Off = Rgba(0x000000, .16); p.Knob = Rgb(0xFFFFFF); p.Hover = Rgba(0x000000, .05);
                p.Error = Rgb(0x8F1D12); p.Warn = Rgb(0x6B4100); p.Screen = Rgb(0x1C1C20); p.FocusGap = Rgba(0xFFFFFF, .9);
                p.PopFill = glass ? Rgba(0xFFFFFF, .55) : Rgb(0xFFFFFF); p.PopEdge = Rgba(0x000000, .10);
            }
            p.SelText = p.ChipText = p.Text;
            return p;
        }
    }

    // ----------------------------------------------------------------- fonts
    // Windows 11 fonts first, Windows 10 ones after. Sizes are CSS px, scaled.
    // The type scale: section titles 15 semibold display,
    // labels 14 semibold, hints 13 regular, numbers 12.5 mono. Buttons keep a
    // 13 semibold; the rest are icons.
    sealed class Fonts : IDisposable
    {
        internal readonly Font Title, Label, Button, Hint, HintLink, Mono, Ic9, Ic10, Ic12, Ic13;

        internal Fonts(float s)
        {
            string[] display = { "Segoe UI Variable Display Semib", "Segoe UI Semibold" };
            string[] text    = { "Segoe UI Variable Text", "Segoe UI" };
            string[] strong  = { "Segoe UI Variable Text Semibold", "Segoe UI Semibold" };
            string[] mono    = { "Cascadia Mono", "Consolas" };
            string[] icons   = { "Segoe Fluent Icons", "Segoe MDL2 Assets" };
            Title = Make(display, 15 * s);
            Label = Make(strong, 14 * s); Button = Make(strong, 13 * s);
            Hint = Make(text, 13 * s); HintLink = new Font(Hint, FontStyle.Underline);
            Mono = Make(mono, 12.5f * s);
            Ic9 = Make(icons, 9 * s); Ic10 = Make(icons, 10 * s); Ic12 = Make(icons, 12 * s); Ic13 = Make(icons, 13 * s);
        }

        // A missing family silently becomes Microsoft Sans Serif, so check the name.
        static Font Make(string[] names, float px)
        {
            foreach (string n in names) {
                Font f;
                try { f = new Font(n, px, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch (ArgumentException) { continue; }     // installed without a Regular face
                if (string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)) return f;
                f.Dispose();
            }
            return new Font(FontFamily.GenericSansSerif, px, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        public void Dispose()
        {
            foreach (Font f in new Font[] { Title, Label, Button, Hint, HintLink, Mono, Ic9, Ic10, Ic12, Ic13 }) f.Dispose();
        }
    }
}
