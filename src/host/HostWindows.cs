using System;
using System.Runtime.InteropServices;

namespace DesktopMonitor.Nearby
{
    internal static class HostWindows
    {
        internal const string Family = HostIdentity.Family;
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        internal delegate bool EnumCallback(IntPtr hwnd, IntPtr context);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumCallback visit, IntPtr context);

        internal static HostProcess FromWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || GetAncestor(hwnd, 2) != hwnd) return null;
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == 0 || pid > Int32.MaxValue) return null;
            return HostIdentity.FromPid((int)pid);
        }

        internal static bool SameProcess(HostProcess a, HostProcess b)
        {
            return a != null && b != null && a.Pid == b.Pid && a.Started == b.Started &&
                String.Equals(a.Package, b.Package, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsAlive(HostProcess identity) { return HostIdentity.IsAlive(identity); }

        internal static HostProcess FindDesktop()
        {
            HostProcess found = null;
            EnumWindows(delegate(IntPtr hwnd, IntPtr ignored) {
                if (IsWindowVisible(hwnd)) found = FromWindow(hwnd);
                return found == null;
            }, IntPtr.Zero);
            return found;
        }
    }
}
