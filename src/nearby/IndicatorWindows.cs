using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopMonitor.Nearby
{
    internal static class IndicatorWindows
    {
        internal const int ExTopmost = 0x8, ExTransparent = 0x20, ExToolWindow = 0x80, ExLayered = 0x80000, ExNoActivate = 0x08000000;
        internal const int RequiredExStyles = ExTransparent | ExLayered | ExNoActivate | ExToolWindow;
        internal const int Disabled = 0x08000000, Popup = unchecked((int)0x80000000), Child = 0x40000000, ExAppWindow = 0x40000;
        internal const int NoSize = 0x1, NoMove = 0x2, NoOrder = 0x4, NoActivate = 0x10, Show = 0x40, HideWindow = 0x80, NoOwnerOrder = 0x200;

        [StructLayout(LayoutKind.Sequential)] internal struct NativeRect
        {
            internal int Left, Top, Right, Bottom;
            internal NativeRect(Rectangle r) { Left = r.Left; Top = r.Top; Right = r.Right; Bottom = r.Bottom; }
            internal Rectangle Rect { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
        }
        [StructLayout(LayoutKind.Sequential)] internal struct MonitorInfo { internal int Size; internal NativeRect Screen, Work; internal int Flags; }
        [StructLayout(LayoutKind.Sequential)] internal struct GuiThreadInfo
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal NativeRect CaretRect;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct BitmapHeader
        {
            internal int Size, Width, Height;
            internal short Planes, BitCount;
            internal int Compression, ImageSize, XPixels, YPixels, Used, Important;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] internal struct Blend { internal byte Operation, Flags, Opacity, Format; }

        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool GetPhysicalCursorPos(out Point point);
        [DllImport("user32.dll")] internal static extern IntPtr WindowFromPhysicalPoint(Point point);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] internal static extern IntPtr GetParent(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll")] internal static extern IntPtr MonitorFromRect(ref NativeRect rect, int flags);
        [DllImport("user32.dll")] internal static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint tid, ref GuiThreadInfo info);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentProcessId();
        [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr hwnd, uint relationship);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] internal static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int w, int h, int flags);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref Point dst, ref Size size,
            IntPtr sourceDc, ref Point source, uint key, ref Blend blend, uint flags);
        [DllImport("gdi32.dll", SetLastError = true)] internal static extern IntPtr CreateCompatibleDC(IntPtr source);
        [DllImport("gdi32.dll", SetLastError = true)] internal static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader info, uint usage, out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] internal static extern bool DeleteDC(IntPtr dc);

        internal struct PhysicalPixels : IDisposable
        {
            private readonly IntPtr previous;
            private PhysicalPixels(IntPtr value) { previous = value; }
            internal static PhysicalPixels Enter()
            {
                IntPtr old = SetThreadDpiAwarenessContext(new IntPtr(-4));
                if (old == IntPtr.Zero) old = SetThreadDpiAwarenessContext(new IntPtr(-3));
                Ensure(old != IntPtr.Zero, "无法取得屏幕物理像素坐标。");
                return new PhysicalPixels(old);
            }
            public void Dispose() { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        }

        internal static bool ContainsWindow(IntPtr root, IntPtr candidate)
        {
            return root != IntPtr.Zero && candidate != IntPtr.Zero && (root == candidate || GetAncestor(candidate, 2) == root);
        }

        internal static bool ReadQueue(uint tid, out GuiThreadInfo info)
        {
            info = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            return tid != 0 && GetGUIThreadInfo(tid, ref info);
        }

        internal static bool TryWorkArea(Rectangle anchor, out IntPtr monitor, out Rectangle work)
        {
            var r = new NativeRect(anchor);
            monitor = MonitorFromRect(ref r, 0);
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            work = Rectangle.Empty;
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
            work = info.Work.Rect;
            return work.Width > 0 && work.Height > 0;
        }

        internal static bool ClientBounds(IntPtr host, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            NativeRect r;
            var origin = Point.Empty;
            if (!GetClientRect(host, out r) || !ClientToScreen(host, ref origin)) return false;
            var far = new Point(r.Right, r.Bottom);
            if (!ClientToScreen(host, ref far)) return false;
            bounds = Rectangle.FromLTRB(Math.Min(origin.X, far.X), Math.Min(origin.Y, far.Y), Math.Max(far.X, origin.X), Math.Max(far.Y, origin.Y));
            return bounds.Width > 0 && bounds.Height > 0;
        }

        internal static void Ensure(bool ok, string action)
        {
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), action);
        }
    }

    internal sealed class PassiveLayer : NativeWindow, IDisposable
    {
        private readonly uint tid = IndicatorWindows.GetCurrentThreadId(), pid = IndicatorWindows.GetCurrentProcessId();
        private bool OurHandle
        {
            get {
                uint owner;
                return Handle != IntPtr.Zero && IndicatorWindows.GetWindowThreadProcessId(Handle, out owner) == tid && owner == pid;
            }
        }
        internal bool Visible { get { return OurHandle && IndicatorWindows.IsWindowVisible(Handle); } }

        internal PassiveLayer(Point origin)
        {
            CreateHandle(new CreateParams {
                Caption = "会话统计", Parent = IntPtr.Zero, X = origin.X, Y = origin.Y, Width = 1, Height = 1,
                Style = IndicatorWindows.Popup | IndicatorWindows.Disabled,
                ExStyle = IndicatorWindows.RequiredExStyles
            });
        }

        internal IndicatorSafetyState Policy()
        {
            if (!OurHandle || IndicatorWindows.GetAncestor(Handle, 2) != Handle || IndicatorWindows.GetParent(Handle) != IntPtr.Zero ||
                IndicatorWindows.GetWindow(Handle, 4) != IntPtr.Zero) return IndicatorSafetyState.UnsafeWindowRelationship;
            int style = IndicatorWindows.GetWindowLong(Handle, -16), extended = IndicatorWindows.GetWindowLong(Handle, -20);
            if ((extended & IndicatorWindows.RequiredExStyles) != IndicatorWindows.RequiredExStyles ||
                (extended & (IndicatorWindows.ExTopmost | IndicatorWindows.ExAppWindow)) != 0 ||
                (style & (IndicatorWindows.Popup | IndicatorWindows.Disabled | IndicatorWindows.Child)) != (IndicatorWindows.Popup | IndicatorWindows.Disabled) ||
                IndicatorWindows.IsWindowEnabled(Handle)) return IndicatorSafetyState.UnsafeWindowStyle;
            return IndicatorSafetyState.Verified;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }  // HTTRANSPARENT, in addition to layered pass-through.
            if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; }   // MA_NOACTIVATE.
            base.WndProc(ref m);
        }

        internal void MoveForDpi(Point position)
        {
            IndicatorWindows.Ensure(OurHandle, "统计窗口归属失效。");
            IndicatorWindows.Ensure(IndicatorWindows.SetWindowPos(Handle, IntPtr.Zero, position.X, position.Y, 1, 1,
                IndicatorWindows.NoOrder | IndicatorWindows.NoActivate | IndicatorWindows.NoOwnerOrder), "定位统计图标失败。");
        }

        // Render into a newly allocated premultiplied BGRA DIB. No screen/window content is read back.
        internal void Paint(Rectangle bounds, Action<Graphics> draw)
        {
            IndicatorWindows.Ensure(OurHandle, "统计窗口归属失效。");
            IntPtr dc = IndicatorWindows.CreateCompatibleDC(IntPtr.Zero);
            IndicatorWindows.Ensure(dc != IntPtr.Zero, "创建统计绘图上下文失败。");
            IntPtr dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                var header = new IndicatorWindows.BitmapHeader { Size = 40, Width = bounds.Width, Height = -bounds.Height, Planes = 1, BitCount = 32 };
                IntPtr bits;
                dib = IndicatorWindows.CreateDIBSection(dc, ref header, 0, out bits, IntPtr.Zero, 0);
                IndicatorWindows.Ensure(dib != IntPtr.Zero && bits != IntPtr.Zero, "创建统计位图失败。");
                old = IndicatorWindows.SelectObject(dc, dib);
                IndicatorWindows.Ensure(old != IntPtr.Zero && old != new IntPtr(-1), "选择统计位图失败。");
                using (var bitmap = new Bitmap(bounds.Width, bounds.Height, bounds.Width * 4, PixelFormat.Format32bppPArgb, bits))
                using (var g = Graphics.FromImage(bitmap)) draw(g);
                var dst = bounds.Location;
                var size = bounds.Size;
                var src = Point.Empty;
                var alpha = new IndicatorWindows.Blend { Opacity = 255, Format = 1 };
                IndicatorWindows.Ensure(IndicatorWindows.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, dc, ref src, 0, ref alpha, 2), "提交统计绘图失败。");
            }
            finally
            {
                if (old != IntPtr.Zero && old != new IntPtr(-1)) IndicatorWindows.SelectObject(dc, old);
                if (dib != IntPtr.Zero) IndicatorWindows.DeleteObject(dib);
                IndicatorWindows.DeleteDC(dc);
            }
        }

        internal void StackAfter(IntPtr predecessor)
        {
            IndicatorWindows.Ensure(OurHandle, "统计窗口归属失效。");
            IndicatorWindows.Ensure(IndicatorWindows.SetWindowPos(Handle, predecessor, 0, 0, 0, 0,
                IndicatorWindows.NoSize | IndicatorWindows.NoMove | IndicatorWindows.NoActivate | IndicatorWindows.NoOwnerOrder | IndicatorWindows.Show), "显示统计层失败。");
        }

        internal void HideLayer()
        {
            if (!OurHandle || !Visible) return;
            IndicatorWindows.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, IndicatorWindows.NoSize | IndicatorWindows.NoMove |
                IndicatorWindows.NoOrder | IndicatorWindows.NoActivate | IndicatorWindows.NoOwnerOrder | IndicatorWindows.HideWindow);
            if (Visible && OurHandle) DestroyHandle();
        }
        public void Dispose() { if (OurHandle) DestroyHandle(); }
    }
}
