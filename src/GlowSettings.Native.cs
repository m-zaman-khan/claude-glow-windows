// GDI surface and Win32 interop for the settings window.

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal static partial class GlowSettings
{
    // A 32bpp top-down DIB section that GDI+ draws into directly. BitBlt from it
    // is a raw copy, premultiplied alpha included, and many times cheaper than
    // GDI+ DrawImage onto a window DC.
    sealed class Surface : IDisposable
    {
        internal readonly int Width, Height;
        internal readonly IntPtr Bits;
        internal readonly Bitmap View;
        readonly IntPtr dc, dib, old;

        internal IntPtr Dc { get { return dc; } }

        internal Surface(int w, int h)
        {
            Width = w; Height = h;
            N.BITMAPINFOHEADER bi = new N.BITMAPINFOHEADER();
            bi.biSize = 40; bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            dc = N.CreateCompatibleDC(IntPtr.Zero);
            IntPtr bits;
            dib = N.CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) { N.DeleteDC(dc); throw new OutOfMemoryException("CreateDIBSection"); }
            Bits = bits;
            old = N.SelectObject(dc, dib);
            View = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
        }

        internal void BlitTo(Graphics target, Rectangle dst, int srcX, int srcY)
        {
            IntPtr hdc = target.GetHdc();
            try { N.BitBlt(hdc, dst.X, dst.Y, dst.Width, dst.Height, dc, srcX, srcY, 0x00CC0020 /* SRCCOPY */); }
            finally { target.ReleaseHdc(hdc); }
        }

        internal void BlitTo(Graphics target, Rectangle dst) { BlitTo(target, dst, 0, 0); }

        public void Dispose()
        {
            View.Dispose();
            N.SelectObject(dc, old);
            N.DeleteObject(dib);
            N.DeleteDC(dc);
        }
    }

    static class N
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct BITMAPINFOHEADER {
            internal uint biSize; internal int biWidth, biHeight; internal ushort biPlanes, biBitCount;
            internal uint biCompression, biSizeImage; internal int biXPelsPerMeter, biYPelsPerMeter; internal uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_MEMORY_COUNTERS {
            internal uint cb, PageFaultCount;
            internal IntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("kernel32.dll")] internal static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll")] internal static extern bool K32GetProcessMemoryInfo(IntPtr h, ref PROCESS_MEMORY_COUNTERS c, uint size);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] internal static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] internal static extern bool GdiFlush();

        internal delegate bool EnumProc(IntPtr h, IntPtr l);

        [StructLayout(LayoutKind.Sequential)]
        internal struct MARGINS { internal int L, R, T, B; internal MARGINS(int v) { L = v; R = v; T = v; B = v; } }

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { internal int L, T, R, B; }

        [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr v);
        [DllImport("shcore.dll")] internal static extern int SetProcessDpiAwareness(int v);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetProp(IntPtr h, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool SetProp(IntPtr h, string name, IntPtr v);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr RemoveProp(IntPtr h, string name);
        [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] internal static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] internal static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] internal static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr id, string text);
        [DllImport("user32.dll")] internal static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr tpm);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string name);
        [DllImport("kernel32.dll")] static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetPreferredAppModeFn(int mode);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void FlushMenuThemesFn();
        static bool darkTried;
        static FlushMenuThemesFn flushMenus;

        // Native menus are light unless the process opts in through two uxtheme
        // exports known only by ordinal (135 SetPreferredAppMode, AllowDark = 1,
        // following the Windows app theme; 136 FlushMenuThemes). They exist from
        // Windows 10 1809; before it the ordinals may be other functions.
        internal static void DarkMenus()
        {
            if (!darkTried) {
                darkTried = true;
                try {
                    object build = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
                    int b;
                    if (int.TryParse(build as string, out b) && b >= 17763) {
                        IntPtr ux = LoadLibrary("uxtheme.dll");
                        IntPtr mode = ux == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(ux, (IntPtr)135);
                        IntPtr flush = ux == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(ux, (IntPtr)136);
                        if (mode != IntPtr.Zero && flush != IntPtr.Zero) {
                            ((SetPreferredAppModeFn)Marshal.GetDelegateForFunctionPointer(mode, typeof(SetPreferredAppModeFn)))(1);
                            flushMenus = (FlushMenuThemesFn)Marshal.GetDelegateForFunctionPointer(flush, typeof(FlushMenuThemesFn));
                        }
                    }
                } catch (Exception) { }
            }
            if (flushMenus != null) flushMenus();
        }
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] internal static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint ini);
        [DllImport("dwmapi.dll")] internal static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);
        [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] internal static extern bool PlaySound(string sound, IntPtr module, uint flags);
    }
}
