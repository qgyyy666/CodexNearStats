using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Exercises the installed bytes by reflection. Both processes run on a newly created,
// unswitched desktop. This probe sends no keyboard, mouse or window messages.
internal static class PrivateRelease
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
                                         BindingFlags.Public | BindingFlags.NonPublic;
    private static string folder;
    private static readonly Dictionary<string, object> results = new Dictionary<string, object>();

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int size, out int needed);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Point point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WindowClass description);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    private delegate IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    private static readonly WindowProc StandardProc = DefWindowProc;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Size, Style;
        internal WindowProc Proc;
        internal int ExtraClass, ExtraWindow;
        internal IntPtr Module, Icon, Cursor, Brush;
        internal string Menu, Name;
        internal IntPtr IconSmall;
    }

    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        results[name] = true;
    }

    private static object Invoke(Type type, object instance, string name, params object[] args)
    {
        return type.InvokeMember(name, Members | BindingFlags.InvokeMethod, null, instance, args, CultureInfo.InvariantCulture);
    }

    private static object Field(object value, string name)
    { return value.GetType().GetField(name, Members).GetValue(value); }

    private static bool PrivateDesktop(uint thread, string expected)
    {
        var actual = new StringBuilder(256);
        int needed;
        return thread != 0 && expected.StartsWith("NearReleaseQA_", StringComparison.Ordinal) &&
            GetUserObjectInformation(GetThreadDesktop(thread), 2, actual, actual.Capacity * 2, out needed) &&
            actual.ToString() == expected;
    }

    private static void Editor()
    {
        // The real OS package identity remains that of this unpackaged fixture.
        // A familiar class name by itself must never identify the genuine host.
        const string cls = "Chrome_WidgetWin_1";
        IntPtr module = GetModuleHandle(null);
        var description = new WindowClass { Size = (uint)Marshal.SizeOf(typeof(WindowClass)), Module = module, Proc = StandardProc, Name = cls };
        if (RegisterClassEx(ref description) == 0) throw new InvalidOperationException("fixture class");
        var area = Screen.PrimaryScreen.WorkingArea;
        IntPtr ordinary = CreateWindowEx(0x08000080, cls, "fixture", unchecked((int)0x90000000),
            area.Right - 8, area.Bottom - 8, 3, 3, IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        if (ordinary == IntPtr.Zero) throw new InvalidOperationException("fixture window");
        try
        {
            using (var form = new Form())
            using (var edit = new TextBox())
            using (var poll = new System.Windows.Forms.Timer())
            {
                form.ShowInTaskbar = false; form.FormBorderStyle = FormBorderStyle.None;
                form.StartPosition = FormStartPosition.Manual;
                form.Bounds = new Rectangle(area.X + 25, area.Y + 25, Math.Min(640, area.Width - 60), Math.Min(380, area.Height - 60));
                edit.Text = "native fixture only"; edit.Multiline = true; edit.Dock = DockStyle.Fill;
                form.Controls.Add(edit);
                form.Shown += delegate
                {
                    edit.Focus(); Point middle = edit.PointToScreen(new Point(edit.Width / 2, edit.Height / 2));
                    var values = new long[] { form.Handle.ToInt64(), edit.Handle.ToInt64(), ordinary.ToInt64(),
                        Process.GetCurrentProcess().Id, middle.X, middle.Y, GetFocus() == edit.Handle ? 1 : 0 };
                    File.WriteAllText(Path.Combine(folder, "ready.tmp"), new JavaScriptSerializer().Serialize(values));
                    File.Move(Path.Combine(folder, "ready.tmp"), Path.Combine(folder, "ready.json"));
                };
                poll.Interval = 35;
                poll.Tick += delegate
                {
                    string request = Path.Combine(folder, "read-focus");
                    if (File.Exists(request) && !File.Exists(request + ".txt"))
                    {
                        File.WriteAllText(request + ".tmp", GetFocus() == edit.Handle && edit.Text == "native fixture only" ? "intact" : "lost");
                        File.Move(request + ".tmp", request + ".txt");
                    }
                    if (File.Exists(Path.Combine(folder, "close-editor"))) form.Close();
                };
                poll.Start(); Application.Run(form);
            }
        }
        finally { DestroyWindow(ordinary); UnregisterClass(cls, module); }
    }

    private static void Check(Assembly release, string desktop)
    {
        var data = new JavaScriptSerializer().Deserialize<long[]>(File.ReadAllText(Path.Combine(folder, "ready.json")));
        var host = new IntPtr(data[0]); var edit = new IntPtr(data[1]); var ordinary = new IntPtr(data[2]);
        var middle = new Point((int)data[4], (int)data[5]);
        Require(data[6] == 1, "editor has focus before overlay");
        foreach (IntPtr h in new[] { host, edit, ordinary })
        {
            uint pid; uint thread = GetWindowThreadProcessId(h, out pid);
            Require(pid == data[3] && pid != Process.GetCurrentProcess().Id && PrivateDesktop(thread, desktop), "fixture belongs to the private desktop");
        }
        const string prefix = "DesktopMonitor.Nearby.";
        var windows = release.GetType(prefix + "HostWindows", true);
        Require(Invoke(windows, null, "FromWindow", host) == null && Invoke(windows, null, "FromWindow", ordinary) == null,
            "official package proof rejects two real unpackaged windows");
        // The diagnostic also runs in the background. It must reject a class-name lookalike
        // while a second top-level window exists on the same non-input desktop.
        Exception workerError = null;
        var worker = new Thread(delegate()
        {
            try
            {
                Type type = release.GetType(prefix + "Observer", true);
                using (var sampler = (IDisposable)Activator.CreateInstance(type, Members, null, new object[] { true }, null))
                {
                    Invoke(type, sampler, "Start");
                    PropertyInfo latest = type.GetProperty("Latest", Members);
                    var time = Stopwatch.StartNew(); object p;
                    do { Thread.Sleep(35); p = latest.GetValue(sampler, null); }
                    while ((long)Field(p, "Began") <= 0 && time.ElapsedMilliseconds < 5000);
                    Require(Field(p, "Bound") == null && !(bool)p.GetType().GetProperty("Drawable", Members).GetValue(p, null) &&
                        Field(p, "Host") == null && (long)Field(p, "Began") > 0, "release Observer never publishes an unpackaged window");
                }
            } catch (Exception e) { workerError = e; }
        });
        worker.IsBackground = true; worker.SetApartmentState(ApartmentState.MTA); worker.Start();
        Require(worker.Join(12000) && workerError == null, "release background observation completed");
        Type pixels = release.GetType(prefix + "IndicatorWindows+PhysicalPixels", true);
        using ((IDisposable)Invoke(pixels, null, "Enter"))
        {
            Require(WindowFromPhysicalPoint(middle) == edit, "Windows hit test reaches editor before overlay");
            Type layer = release.GetType(prefix + "PassiveLayer", true);
            using (var overlay = (IDisposable)Activator.CreateInstance(layer, Members, null, new object[] { middle }, null))
            {
                IntPtr handle = (IntPtr)layer.GetProperty("Handle", Members).GetValue(overlay, null);
                var box = new Rectangle(middle.X - 9, middle.Y - 9, 18, 18);
                Invoke(layer, overlay, "Paint", box, (Action<Graphics>)(g => g.Clear(Color.SteelBlue)));
                Invoke(layer, overlay, "StackAfter", IntPtr.Zero);
                uint owner; GetWindowThreadProcessId(handle, out owner);
                Require(owner == Process.GetCurrentProcess().Id && IsWindowVisible(handle), "release layer is visible on private desktop");
                const int required = 0x80000 | 0x20 | 0x80 | 0x08000000;
                Require((GetWindowLong(handle, -20) & required) == required && (GetWindowLong(handle, -20) & 8) == 0 &&
                    (GetWindowLong(handle, -16) & 0x08000000) != 0, "release layer is disabled click-through and nonactivating");
                foreach (var point in new[] { middle, new Point(middle.X - 6, middle.Y + 6), new Point(middle.X + 6, middle.Y - 6) })
                    Require(WindowFromPhysicalPoint(point) == edit, "Windows hit test reaches external editor through painted release layer");
                File.WriteAllText(Path.Combine(folder, "read-focus"), "");
                var watch = Stopwatch.StartNew(); string reply = Path.Combine(folder, "read-focus.txt");
                while (!File.Exists(reply) && watch.ElapsedMilliseconds < 2200) Thread.Sleep(20);
                Require(File.Exists(reply) && File.ReadAllText(reply) == "intact", "editor kept focus and original draft");
                Invoke(layer, overlay, "HideLayer");
                Require(!IsWindowVisible(handle) && WindowFromPhysicalPoint(middle) == edit, "release layer withdraws cleanly");
            }
            Type indicator = release.GetType(prefix + "NearbyIndicator", true);
            Type side = release.GetType(prefix + "IndicatorSide", true), dataType = release.GetType(prefix + "IndicatorSnapshot", true);
            using (var screen = (IDisposable)Activator.CreateInstance(indicator))
            {
                var anchor = new Rectangle(middle.X, middle.Y, 20, 20);
                object[] refresh = { host, anchor, Enum.Parse(side, "Left"), Activator.CreateInstance(dataType), true };
                bool ownsForeground = GetForegroundWindow() == host;
                Invoke(indicator, screen, "Update", refresh);
                bool visible = (bool)indicator.GetProperty("IsIconVisible").GetValue(screen, null);
                if (!ownsForeground && GetForegroundWindow() != host)
                    Require(!visible, "public release indicator rechecks an inactive fixture even when caller supplies true");
                results["normal display entry had a foreground fixture"] = ownsForeground;
                results["normal display entry showed its badge"] = visible;
                refresh[4] = false; Invoke(indicator, screen, "Update", refresh);
                Require(!(bool)indicator.GetProperty("IsIconVisible").GetValue(screen, null) &&
                    !(bool)indicator.GetProperty("IsDetailVisible").GetValue(screen, null) && WindowFromPhysicalPoint(middle) == edit,
                    "public release withdrawal removes both layers and keeps the editor hittable");
            }
        }
    }

    [STAThread] private static int Main(string[] args)
    {
        if (args.Length != 4 || !PrivateDesktop(GetCurrentThreadId(), args[3])) return 121;
        folder = args[2];
        try
        {
            var release = Assembly.LoadFrom(args[1]);
            if (args[0] == "editor")
            {
                var pixels = release.GetType("DesktopMonitor.Nearby.IndicatorWindows+PhysicalPixels", true);
                using ((IDisposable)Invoke(pixels, null, "Enter")) Editor();
                return 0;
            }
            if (args[0] != "check") return 122;
            Require(Path.GetFullPath(release.Location).Equals(Path.GetFullPath(args[1]), StringComparison.OrdinalIgnoreCase), "loaded requested release");
            Check(release, args[3]); return 0;
        }
        catch (Exception e) { results["error"] = e.GetBaseException().Message; return 1; }
        finally { File.WriteAllText(Path.Combine(folder, args[0] + ".json"), new JavaScriptSerializer().Serialize(results), Encoding.UTF8); }
    }
}
