// Settings-window text through DirectWrite and a Direct2D DC render target, drawn
// straight into a Surface's DIB. GDI+ greyscale text has no gamma correction and
// comes out thin and uneven on glass; DirectWrite is what Windows 11's own apps use.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

internal static partial class GlowSettings
{
    static class DWrite
    {
        static bool tried, ok;
        static IntPtr d2d, target, brush, dwrite;
        static readonly Dictionary<string, IntPtr> formats = new Dictionary<string, IntPtr>();
        static readonly Dictionary<IntPtr, IntPtr> ellipses = new Dictionary<IntPtr, IntPtr>();
        static readonly string[] WeightSuffixes = { " Semibold", " Semib" };
        static Surface boundSurface;
        static Graphics boundGraphics;
        static bool boundClearType;

        internal static bool Available { get { return Start(); } }

        // While the returned scope is open, DrawText on g draws through DirectWrite into s.
        internal static IDisposable Bind(Surface s, Graphics g, bool clearType)
        {
            Scope prev = new Scope(boundSurface, boundGraphics, boundClearType);
            boundSurface = s; boundGraphics = g; boundClearType = clearType;
            return prev;
        }

        sealed class Scope : IDisposable
        {
            readonly Surface s; readonly Graphics g; readonly bool ct;
            internal Scope(Surface s, Graphics g, bool ct) { this.s = s; this.g = g; this.ct = ct; }
            public void Dispose() { boundSurface = s; boundGraphics = g; boundClearType = ct; }
        }

        internal static bool TryMeasure(string s, Font f, out float width)
        {
            width = 0;
            if (!Start()) return false;
            IntPtr layout = Layout(s, f, 100000, 100000);
            if (layout == IntPtr.Zero) return false;
            try {
                METRICS m;
                if (Call<GetMetricsFn>(layout, 60)(layout, out m) < 0) return false;
                width = m.WidthWithTrailing;
                return true;
            } finally { Release(layout); }
        }

        internal static bool TryDraw(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v)
        {
            if (g != boundGraphics || boundSurface == null || !Start()) return false;
            if (g.IsClipEmpty) return true;
            IntPtr layout = Layout(s, f, Math.Max(0, r.Width), Math.Max(0, r.Height));
            if (layout == IntPtr.Zero) return false;
            try {
                Call<SetIntFn>(layout, 3)(layout, h == StringAlignment.Near ? 0 : h == StringAlignment.Far ? 1 : 2);
                Call<SetIntFn>(layout, 4)(layout, v == StringAlignment.Near ? 0 : v == StringAlignment.Far ? 1 : 2);
                METRICS m;
                if (Call<GetMetricsFn>(layout, 60)(layout, out m) < 0) return false;

                float ox, oy;
                using (Matrix mx = g.Transform) { ox = mx.OffsetX; oy = mx.OffsetY; }
                RectangleF area = RectangleF.Union(r, new RectangleF(r.X + m.Left, r.Y + m.Top, m.WidthWithTrailing, m.Height));
                area.Offset(ox, oy);
                area.Inflate(2, 2);
                RectangleF clip = g.ClipBounds;
                clip.Offset(ox, oy);
                area.Intersect(clip);
                area.Intersect(new RectangleF(0, 0, boundSurface.Width, boundSurface.Height));
                RECT px = new RECT((int)Math.Floor(area.Left), (int)Math.Floor(area.Top), (int)Math.Ceiling(area.Right), (int)Math.Ceiling(area.Bottom));
                if (px.R <= px.L || px.B <= px.T) return true;

                g.Flush(FlushIntention.Sync);
                if (Call<BindDCFn>(target, 57)(target, boundSurface.Dc, ref px) < 0) return Fail();
                Call<VoidFn>(target, 48)(target);
                Call<SetIntVoidFn>(target, 34)(target, boundClearType ? 1 : 2);
                MATRIX t = new MATRIX(ox - px.L, oy - px.T);
                Call<SetTransformFn>(target, 30)(target, ref t);
                COLOR col = new COLOR(c);
                Call<SetColorFn>(brush, 8)(brush, ref col);
                Call<DrawTextLayoutFn>(target, 28)(target, new POINT(r.X, r.Y), layout, brush, 0);
                int hr = Call<EndDrawFn>(target, 49)(target, IntPtr.Zero, IntPtr.Zero);
                if (hr == unchecked((int)0x8899000C)) { DropTarget(); return false; }     // D2DERR_RECREATE_TARGET
                return hr >= 0 || Fail();
            } finally { Release(layout); }
        }

        // A layout for one string: the font's format, no wrapping, an ellipsis when it
        // doesn't fit, and the font's underline.
        static IntPtr Layout(string s, Font f, float w, float h)
        {
            IntPtr fmt = Format(f);
            if (fmt == IntPtr.Zero) return IntPtr.Zero;
            IntPtr layout;
            if (Call<CreateTextLayoutFn>(dwrite, 18)(dwrite, s, s.Length, fmt, w, h, out layout) < 0) return IntPtr.Zero;
            Call<SetIntFn>(layout, 5)(layout, 1);                                    // DWRITE_WORD_WRAPPING_NO_WRAP
            TRIMMING trim = new TRIMMING { Granularity = 1 };                         // by character
            Call<SetTrimmingFn>(layout, 9)(layout, ref trim, Ellipsis(fmt));
            if (f.Underline) Call<SetUnderlineFn>(layout, 36)(layout, 1, new RANGE { Length = (uint)s.Length });
            return layout;
        }

        // GDI names a weight inside the family ("Segoe UI Variable Text Semibold", or
        // "...Display Semib" cut at 31 characters); DirectWrite wants family + weight.
        static IntPtr Format(Font f)
        {
            string family = f.Name;
            int weight = f.Bold ? 700 : 400;
            foreach (string suffix in WeightSuffixes) {
                if (family.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { family = family.Substring(0, family.Length - suffix.Length); weight = 600; break; }
            }
            float px = f.Unit == GraphicsUnit.Pixel ? f.Size : f.SizeInPoints * 96f / 72f;
            string key = family + "|" + weight + "|" + f.Italic + "|" + px.ToString("R");
            IntPtr fmt;
            if (formats.TryGetValue(key, out fmt)) return fmt;
            if (Call<CreateTextFormatFn>(dwrite, 15)(dwrite, family, IntPtr.Zero, weight, f.Italic ? 2 : 0, 5, px, "en-us", out fmt) < 0) fmt = IntPtr.Zero;
            formats[key] = fmt;
            return fmt;
        }

        static IntPtr Ellipsis(IntPtr fmt)
        {
            IntPtr sign;
            if (ellipses.TryGetValue(fmt, out sign)) return sign;
            if (Call<CreateEllipsisFn>(dwrite, 20)(dwrite, fmt, out sign) < 0) sign = IntPtr.Zero;
            ellipses[fmt] = sign;
            return sign;
        }

        static bool Start()
        {
            if (tried) return ok && (target != IntPtr.Zero || MakeTarget());
            tried = true;
            try {
                Guid d2dIid = new Guid("06152247-6f50-465a-9245-118bfd3b6007");
                Guid dwIid  = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
                if (D2D1CreateFactory(0, ref d2dIid, IntPtr.Zero, out d2d) < 0) return false;
                if (DWriteCreateFactory(0, ref dwIid, out dwrite) < 0) return false;
                ok = MakeTarget();
            } catch (DllNotFoundException) { ok = false; }
            catch (EntryPointNotFoundException) { ok = false; }
            return ok;
        }

        static bool MakeTarget()
        {
            // Software: the text is a few small rectangles per frame, and a GPU target
            // would read each one back across the bus.
            RTPROPS p = new RTPROPS { Type = 1, Format = 87, AlphaMode = 1, DpiX = 96, DpiY = 96 };
            if (Call<CreateDCTargetFn>(d2d, 16)(d2d, ref p, out target) < 0) { target = IntPtr.Zero; return Fail(); }
            COLOR white = new COLOR(Color.White);
            if (Call<CreateBrushFn>(target, 8)(target, ref white, IntPtr.Zero, out brush) < 0) { DropTarget(); return Fail(); }
            return true;
        }

        static void DropTarget()
        {
            if (brush != IntPtr.Zero) { Release(brush); brush = IntPtr.Zero; }
            if (target != IntPtr.Zero) { Release(target); target = IntPtr.Zero; }
        }

        static bool Fail() { ok = false; DropTarget(); return false; }

        // ------------------------------------------------------------------ COM
        static readonly Dictionary<IntPtr, Delegate> fns = new Dictionary<IntPtr, Delegate>();

        static T Call<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            Delegate d;
            if (!fns.TryGetValue(fn, out d)) { d = Marshal.GetDelegateForFunctionPointer(fn, typeof(T)); fns[fn] = d; }
            return d as T;
        }

        static void Release(IntPtr obj) { if (obj != IntPtr.Zero) Call<ReleaseFn>(obj, 2)(obj); }

        [DllImport("d2d1.dll")] static extern int D2D1CreateFactory(int type, ref Guid iid, IntPtr options, out IntPtr factory);
        [DllImport("dwrite.dll")] static extern int DWriteCreateFactory(int type, ref Guid iid, out IntPtr factory);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateDCTargetFn(IntPtr self, ref RTPROPS p, out IntPtr rt);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateBrushFn(IntPtr self, ref COLOR c, IntPtr props, out IntPtr brush);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DrawTextLayoutFn(IntPtr self, POINT origin, IntPtr layout, IntPtr brush, int options);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetTransformFn(IntPtr self, ref MATRIX m);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetIntVoidFn(IntPtr self, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void VoidFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EndDrawFn(IntPtr self, IntPtr tag1, IntPtr tag2);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int BindDCFn(IntPtr self, IntPtr hdc, ref RECT r);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void SetColorFn(IntPtr self, ref COLOR c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTextFormatFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string family,
            IntPtr collection, int weight, int style, int stretch, float size, [MarshalAs(UnmanagedType.LPWStr)] string locale, out IntPtr format);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTextLayoutFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string s,
            int length, IntPtr format, float maxWidth, float maxHeight, out IntPtr layout);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateEllipsisFn(IntPtr self, IntPtr format, out IntPtr sign);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetIntFn(IntPtr self, int v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetTrimmingFn(IntPtr self, ref TRIMMING t, IntPtr sign);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetUnderlineFn(IntPtr self, int on, RANGE range);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetMetricsFn(IntPtr self, out METRICS m);

        [StructLayout(LayoutKind.Sequential)] struct RTPROPS { internal int Type, Format, AlphaMode; internal float DpiX, DpiY; internal int Usage, MinLevel; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { internal int L, T, R, B; internal RECT(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; } }
        [StructLayout(LayoutKind.Sequential)] struct POINT { internal float X, Y; internal POINT(float x, float y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct MATRIX
        {
            internal float M11, M12, M21, M22, Dx, Dy;
            internal MATRIX(float dx, float dy) { M11 = 1; M12 = 0; M21 = 0; M22 = 1; Dx = dx; Dy = dy; }
        }
        // D2D brush colours are straight alpha.
        [StructLayout(LayoutKind.Sequential)] struct COLOR
        {
            internal float R, G, B, A;
            internal COLOR(Color c) { R = c.R / 255f; G = c.G / 255f; B = c.B / 255f; A = c.A / 255f; }
        }
        [StructLayout(LayoutKind.Sequential)] struct TRIMMING { internal int Granularity; internal uint Delimiter, DelimiterCount; }
        [StructLayout(LayoutKind.Sequential)] struct RANGE { internal uint Start, Length; }
        [StructLayout(LayoutKind.Sequential)] struct METRICS
        {
            internal float Left, Top, Width, WidthWithTrailing, Height, LayoutWidth, LayoutHeight;
            internal uint MaxBidiDepth, LineCount;
        }
    }
}
