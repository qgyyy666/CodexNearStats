using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

#if FUTURE_PACKAGE_FIXTURE
[assembly:System.Reflection.AssemblyFileVersion("31.4.99.0")]
#else
[assembly:System.Reflection.AssemblyFileVersion("26.1120.6357.0")]
#endif

namespace DesktopMonitor.Nearby.Tests
{
    internal static class IndicatorProbe
    {
        private static readonly List<string> passed = new List<string>();
        private static readonly Dictionary<string, object> facts = new Dictionary<string, object>();
        private static string folder;
        private static IntPtr host, editor;
        private static uint fixturePid;

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle, int kind, StringBuilder value, int bytes, out int needed);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr hwnd, bool enabled);
        [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
        [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(IntPtr a, IntPtr b);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint mode);
        [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint kind);

        [STAThread]
        private static int Main(string[] args)
        {
            // Both processes must start on our unique unswitched desktop before creating any window.
            if (args.Length != 3 || !args[2].StartsWith("NearbyIndicatorQA_", StringComparison.Ordinal)) return 121;
            int needed;
            var actual = new StringBuilder(256);
            if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, actual, actual.Capacity * 2, out needed) || actual.ToString() != args[2]) return 122;
            folder = args[1];
            try
            {
                using (IndicatorWindows.PhysicalPixels.Enter())
                {
                    if (args[0] == "editor") { RunEditor(); return 0; }
                    if (args[0] != "check") return 123;
                    Check();
                }
                facts["passed"] = true;
                return 0;
            }
            catch (Exception e)
            {
                facts["passed"] = false;
                facts["error"] = e.ToString();
                if (args[0] == "editor") File.WriteAllText(Path.Combine(folder, "editor-error.txt"), e.ToString());
                return 1;
            }
            finally
            {
                if (args[0] == "check")
                {
                    facts["checks"] = passed;
                    File.WriteAllText(Path.Combine(folder, "result.json"), new JavaScriptSerializer().Serialize(facts), Encoding.UTF8);
                }
            }
        }

        private static void RunEditor()
        {
            using (var window = new Form())
            using (var input = new TextBox())
            using (var stop = new System.Windows.Forms.Timer())
            {
                window.Text = "专用桌面测试编辑器";
                window.AutoScaleMode = AutoScaleMode.None;
                window.FormBorderStyle = FormBorderStyle.None;
                window.StartPosition = FormStartPosition.Manual;
                var work = Screen.PrimaryScreen.WorkingArea;
                window.Bounds = new Rectangle(work.Left + 28, work.Top + 22, Math.Min(900, work.Width - 60), Math.Min(610, work.Height - 54));
                window.ShowInTaskbar = false;
                input.Multiline = true; input.AcceptsReturn = true; input.Dock = DockStyle.Fill;
                window.Controls.Add(input);
                window.ActiveControl = input;
                window.Shown += delegate {
                    var temp = Path.Combine(folder, "ready.tmp");
                    string version = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion;
                    File.WriteAllLines(temp, new[]{ window.Handle.ToInt64().ToString(), input.Handle.ToInt64().ToString(), Process.GetCurrentProcess().Id.ToString(), version });
                    File.Move(temp, Path.Combine(folder, "ready.txt"));
                };
                stop.Interval = 70;
                stop.Tick += delegate { if (File.Exists(Path.Combine(folder, "stop"))) window.Close(); };
                stop.Start();
                Application.Run(window);
            }
        }

        private sealed class FixtureEnvironment : IndicatorEnvironment
        {
            internal IntPtr front;
            internal long time;
            internal Point cursor;
            internal bool cursorReadable = true;
            internal Func<Point, IntPtr> hit;
            internal int pointReads;
            internal override long Milliseconds { get { return time; } }
            internal override IntPtr Foreground { get { return front; } }
            internal override bool TryCursor(out Point p) { p = cursor; return cursorReadable; }
            internal override IntPtr WindowAt(Point point) { pointReads++; return hit == null ? base.WindowAt(point) : hit(point); }
        }

        private sealed class Cover : NativeWindow, IDisposable
        {
            internal Cover(Rectangle r)
            {
                CreateHandle(new CreateParams { Caption = "专用桌面遮挡窗", Style = unchecked((int)0x80000000), ExStyle = 0x08000080,
                    X = r.Left, Y = r.Top, Width = r.Width, Height = r.Height });
                CoverArea(r);
            }
            internal void CoverArea(Rectangle r)
            {
                Assert(IndicatorWindows.SetWindowPos(Handle, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, 0x250), "cover move");
            }
            public void Dispose() { DestroyHandle(); }
        }

        private static void Assert(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }

        private static void Pass(string description) { passed.Add(description); }
        private static Point Center(Rectangle r) { return new Point(r.Left + r.Width / 2, r.Top + r.Height / 2); }
        private static string Position(Rectangle r) { return string.Format(CultureInfo.InvariantCulture, "{0},{1} {2}x{3}", r.X, r.Y, r.Width, r.Height); }

        private static IndicatorSnapshot Sample()
        {
            return new IndicatorSnapshot {
                ContextUsed = 240000, ContextLimit = 828000, TotalInput = 600000, TotalOutput = 32100, TotalReasoning = 15600,
                CacheHit = 510000, CacheMiss = 90000, DarkTheme = false, ContextNote = "压缩 2 次 · 可见文本估算，另有不可观测项",
                ContextSegments = new[]{
                    new IndicatorSegment("用户消息", 10800, Color.FromArgb(70, 151, 137)),
                    new IndicatorSegment("助手消息", 7200, Color.FromArgb(99, 133, 188)),
                    new IndicatorSegment("工具结果", 8100, Color.FromArgb(177, 126, 77)),
                    new IndicatorSegment("项目规则", 3240, Color.FromArgb(137, 117, 176)),
                    new IndicatorSegment("技能清单", 1520, Color.FromArgb(160, 100, 130)),
                    new IndicatorSegment("压缩摘要", 960, Color.FromArgb(120, 136, 85)) }
            };
        }

        private static IndicatorSnapshot ReasonSample()
        {
            var sample = Sample();
            sample.UsageNote = "本对话累计 · 最近一次用量回执";
            sample.Reasoning = new IndicatorReasoning {
                Model = "gpt-6.2-astra · 轮设置", Effort = "max · 请求", State = "进行中", Scope = "本轮",
                LastModel = "gpt-6.2-astra", LastEffort = "max", Compressions = 2, Reasoning = 12384,
                Output = 17650, LastReasoning = 1856, LastOutput = 2340, Requests = 6,
                MeanReasoning = 2064, PeakReasoning = 3648, Agents = new[] {
                    new IndicatorAgent("主智能体", 12384, 17650),
                    new IndicatorAgent("子智能体 1", 2840, 4420),
                    new IndicatorAgent("子智能体 2", 720, 1310) }
            };
            return sample;
        }

        private static void VerifyFixture(IntPtr h)
        {
            uint pid; GetWindowThreadProcessId(h, out pid);
            Assert(pid == fixturePid && (h == host || h == editor), "Only the fixture's own editor may be checked");
        }

        private static void InputPath(Point p)
        {
            VerifyFixture(editor);
            Assert(IndicatorWindows.WindowFromPhysicalPoint(p) == editor, "Physical hit did not reach the underlying private editor");
            uint pid;
            uint tid = GetWindowThreadProcessId(editor, out pid);
            IndicatorWindows.GuiThreadInfo info;
            Assert(IndicatorWindows.ReadQueue(tid, out info) && info.Active == host && info.Focus == editor,
                "Private editor lost its native active/focus ownership");
        }

        private static void Styles(IntPtr layer)
        {
            const int required = IndicatorWindows.ExLayered | IndicatorWindows.ExTransparent | IndicatorWindows.ExNoActivate | IndicatorWindows.ExToolWindow;
            int ext = IndicatorWindows.GetWindowLong(layer, -20);
            Assert((ext & required) == required && (ext & (IndicatorWindows.ExTopmost | 0x40000)) == 0, "unsafe native overlay style");
            Assert((IndicatorWindows.GetWindowLong(layer, -16) & 0x08000000) != 0, "overlay receives input");
            Assert(IndicatorWindows.GetWindow(layer, 4) == IntPtr.Zero && IndicatorWindows.GetAncestor(layer, 2) == layer, "overlay owner or parent present");
            Assert(!IndicatorWindows.IsWindowEnabled(layer) && IndicatorWindows.GetParent(layer) == IntPtr.Zero, "enabled or parented native window");
        }

        private static bool Above(IntPtr higher, IntPtr lower)
        {
            for (int i = 0; i < 100 && lower != IntPtr.Zero; i++)
            {
                lower = IndicatorWindows.GetWindow(lower, 3);
                if (lower == higher) return true;
            }
            return false;
        }

        private static void CheckOwnNativeImage(IntPtr ownCard, Rectangle bounds)
        {
            uint pid; GetWindowThreadProcessId(ownCard, out pid);
            Assert(pid == Process.GetCurrentProcess().Id, "Only a self-created card can be inspected");
            using (var image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb))
            {
                bool printed;
                using (var g = Graphics.FromImage(image))
                {
                    g.Clear(Color.Magenta);
                    IntPtr dc = g.GetHdc();
                    try { printed = PrintWindow(ownCard, dc, 2); }
                    finally { g.ReleaseHdc(dc); }
                }
                int matching = 0, samples = 0;
                Color background = IndicatorPalette.Create(false).Background;
                for (int y = 4; y < image.Height - 4; y += 5) for (int x = 4; x < image.Width - 4; x += 5)
                {
                    samples++; Color pixel = image.GetPixel(x, y);
                    if (Math.Abs(pixel.R - background.R) < 3 && Math.Abs(pixel.G - background.G) < 3 && Math.Abs(pixel.B - background.B) < 3) matching++;
                }
                facts["private_own_card_print_supported"] = printed && matching > samples / 2;
                facts["private_own_card_print_background_samples"] = matching + "/" + samples;
                if (printed && matching > samples / 2) image.Save(Path.Combine(folder, "native-own-card.png"), ImageFormat.Png);
            }
        }

        private static void CheckRepeatedPaint(NearbyIndicator indicator, FixtureEnvironment env, Rectangle anchor, IndicatorSnapshot data)
        {
            using (var process = Process.GetCurrentProcess())
            {
                long gdi = GetGuiResources(process.Handle, 0), user = GetGuiResources(process.Handle, 1);
                for (int i = 0; i < 512; i++) { env.time++; indicator.Poll(); }
                long? savedHit = data.CacheHit, savedMiss = data.CacheMiss;
                for (int i = 0; i < 40; i++)
                {
                    data.CacheHit = savedHit + i; data.CacheMiss = savedMiss - i;
                    indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                }
                data.CacheHit = savedHit; data.CacheMiss = savedMiss;
                indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                long gdiChange = GetGuiResources(process.Handle, 0) - gdi, userChange = GetGuiResources(process.Handle, 1) - user;
                facts["stable_polls"] = 512; facts["open_card_refreshes"] = 40;
                facts["gdi_object_change"] = gdiChange; facts["user_object_change"] = userChange;
                Assert(indicator.IsDetailVisible && gdiChange <= 1 && userChange <= 1, "repeated display leaked GUI objects");
            }
        }

        private sealed class Proof
        {
            internal Rectangle Anchor, Composer;
            internal Rectangle[] Controls, Sides = new Rectangle[4];
            internal int Mask = 15;
            internal Proof(Rectangle client, Rectangle anchor)
            {
                Anchor = anchor;
                Composer = new Rectangle(client.Left + client.Width / 4, anchor.Top - 45, client.Width / 2, 32);
                Controls = new[] { anchor, Composer };
                Rectangle work;
                IntPtr monitor;
                Assert(IndicatorWindows.TryWorkArea(anchor, out monitor, out work), "fixture monitor");
                var area = Rectangle.Intersect(work, client);
                float scale = IndicatorWindows.GetDpiForWindow(host) / 96f;
                int inset = IndicatorGeometry.Px(2, scale);
                area.Inflate(-inset, -inset);
                for (int i = 0; i < 4; i++) Sides[i] = IndicatorGeometry.SideIcon(anchor, area, scale, (IndicatorSide)i);
            }
            internal long Publish(NearbyIndicator indicator, IndicatorSnapshot data, long source = 0)
            {
                if (source == 0) source = Stopwatch.GetTimestamp();
                indicator.Update(host, Anchor, IndicatorSide.Left, data, true, Composer, source, Controls, Mask, Sides);
                return source;
            }
        }

        private static void Sweep(Rectangle badge, Rectangle card)
        {
            int n = 0;
            for (int x = badge.Left; x < badge.Right; ++x) for (int y = badge.Top; y < badge.Bottom; ++y)
            { Assert(IndicatorWindows.WindowFromPhysicalPoint(new Point(x, y)) == editor, "pass-through at badge pixel"); ++n; }
            for (int x = 0; x <= 8; x++) for (int y = 0; y <= 8; y++)
            {
                var point = new Point(card.Left + x * (card.Width - 1) / 8, card.Top + y * (card.Height - 1) / 8);
                Assert(IndicatorWindows.WindowFromPhysicalPoint(point) == editor, "pass-through at card grid point");
                ++n;
            }
            facts["fixed_physical_hits_with_both_layers"] = n;
        }

        private static void ShowCard(NearbyIndicator indicator, FixtureEnvironment env)
        {
            env.cursor = Center(indicator.IconBounds);
            indicator.Poll(); env.time += 251; indicator.Poll();
            Assert(indicator.IsDetailVisible, "fresh dwell failed: " + indicator.SafetyState + " " + indicator.LastError);
        }

        private static void OurSurface(IntPtr h)
        {
            uint pid;
            Assert(h != IntPtr.Zero && GetWindowThreadProcessId(h, out pid) == GetCurrentThreadId() &&
                pid == Process.GetCurrentProcess().Id, "only the private probe's own layer can be faulted");
        }

        private static void FaultCase(Proof proof, IndicatorSnapshot data, IndicatorSafetyState expected,
            Action<IntPtr,FixtureEnvironment> induce, bool onDetail)
        {
            var env = new FixtureEnvironment { front = host };
            using (var indicator = new NearbyIndicator(env))
            {
                long beforeFault = proof.Publish(indicator, data);
                Assert(indicator.SafetyState == IndicatorSafetyState.Verified, "initial strict proof: " + indicator.SafetyState);
                if (onDetail) ShowCard(indicator, env);
                IntPtr bad = onDetail ? indicator.DetailHandle : indicator.IconHandle;
                OurSurface(bad);
                int previousReads = env.pointReads;
                induce(bad, env);
                indicator.Poll();
                Assert(indicator.SafetyBlocked && indicator.SafetyState == expected && !indicator.PointerOverIcon &&
                    !indicator.IsIconVisible && !indicator.IsDetailVisible && indicator.IconBounds.IsEmpty && indicator.DetailBounds.IsEmpty &&
                    indicator.IconHandle == IntPtr.Zero && indicator.DetailHandle == IntPtr.Zero && !IndicatorWindows.IsWindow(bad),
                    "unsafe layer did not revoke " + expected + ": " + indicator.SafetyState);
                Assert(env.pointReads - previousReads <= 11, "fault probe exceeded its fixed spatial budget");
                env.front = host; env.hit = null; env.cursorReadable = true;
                int atFault = env.pointReads;
                for (int i = 0; i < 100; ++i) { proof.Publish(indicator, data); indicator.Poll(); }
                Assert(!indicator.IsIconVisible && env.pointReads == atFault, "native retry ran during backoff");
                env.time += 1100;
                proof.Publish(indicator, data, beforeFault); indicator.Poll();
                Assert(indicator.SafetyBlocked && env.pointReads == atFault, "a revoked sample reopened the layer");
                data = new IndicatorSnapshot { NativePercent = 73, DarkTheme = false };
                proof.Publish(indicator, data);
                Assert(indicator.IsIconVisible && !indicator.IsDetailVisible && !indicator.SafetyBlocked && indicator.SafetyState == IndicatorSafetyState.Verified,
                    "fresh sample did not recover: " + indicator.SafetyState);
                InputPath(Center(indicator.IconBounds));
            }
        }

        private static void GuardCases(Rectangle client, Rectangle anchor, IndicatorSnapshot data)
        {
            var proof = new Proof(client, anchor);
            var env = new FixtureEnvironment { front = host };
            using (var indicator = new NearbyIndicator(env))
            {
                Rectangle left = proof.Sides[(int)IndicatorSide.Left], right = proof.Sides[(int)IndicatorSide.Right];
                Assert(!left.IsEmpty && !right.IsEmpty, "fixture needs two viable sides");
                proof.Controls = new[] { anchor, proof.Composer, left };
                proof.Publish(indicator, data);
                Assert(indicator.SafetyState == IndicatorSafetyState.Verified && indicator.IconBounds == right, "button did not exclude the left side");
                ShowCard(indicator, env);
                Assert(IndicatorGeometry.Clear(indicator.DetailBounds, proof.Controls), "detail overlapped a protected control");
                Sweep(indicator.IconBounds, indicator.DetailBounds);
                IntPtr sameCard = indicator.DetailHandle;
                Array.Reverse(proof.Controls);
                proof.Publish(indicator, data);
                Assert(indicator.IsDetailVisible && indicator.PointerOverIcon && indicator.DetailHandle == sameCard, "equivalent reordered protected geometry broke hover");
                proof.Mask = 1;
                proof.Publish(indicator, data);
                Assert(!indicator.IsIconVisible && !indicator.IsDetailVisible && indicator.SafetyState == IndicatorSafetyState.AwaitingAnchor && !indicator.SafetyBlocked,
                    "used an unproved side");
                proof.Controls = new[] { anchor, proof.Composer };
                proof.Sides[0] = new Rectangle(left.X + 1, left.Y, left.Width, left.Height);
                proof.Publish(indicator, data);
                Assert(!indicator.IsIconVisible && indicator.SafetyState == IndicatorSafetyState.AwaitingAnchor, "accepted an old DPI/position witness");
                proof.Sides[0] = left;
                long shown = proof.Publish(indicator, data);
                Assert(indicator.IsIconVisible && indicator.IconBounds == left, "fresh coordinates failed");
                env.time += 2601;
                indicator.Poll();
                proof.Publish(indicator, data, shown);
                Assert(!indicator.IsIconVisible && indicator.SafetyState == IndicatorSafetyState.AwaitingAnchor, "old sample outlived its lease");
                proof.Mask = 15;
            }
            Pass("strict side witnesses agree at native DPI; a protected button moves the badge to a proven side and the card clears the editor; stale footprints and stamps revoke");

            foreach (int style in new[] { IndicatorWindows.ExTransparent, IndicatorWindows.ExLayered, IndicatorWindows.ExNoActivate, IndicatorWindows.ExToolWindow })
                FaultCase(proof, data, IndicatorSafetyState.UnsafeWindowStyle,
                    (h, f) => SetWindowLong(h, -20, IndicatorWindows.GetWindowLong(h, -20) & ~style), false);
            FaultCase(proof, data, IndicatorSafetyState.UnsafeWindowStyle, (h, f) => EnableWindow(h, true), true);
            FaultCase(proof, data, IndicatorSafetyState.UnsafeWindowStyle, (h, f) =>
                Assert(IndicatorWindows.SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x213), "private topmost fault"), false);
            using (var owner = new Cover(new Rectangle(client.Left + 3, client.Top + 3, 8, 8)))
                FaultCase(proof, data, IndicatorSafetyState.UnsafeWindowRelationship, (h, f) =>
                {
                    OurSurface(owner.Handle);
                    SetWindowLongPtr(h, -8, owner.Handle);
                    Assert(IndicatorWindows.GetWindow(h, 4) == owner.Handle, "private owner fault");
                }, false);
            FaultCase(proof, data, IndicatorSafetyState.GeometryMismatch, (h, f) =>
            {
                IndicatorWindows.NativeRect r;
                Assert(IndicatorWindows.GetWindowRect(h, out r) && IndicatorWindows.SetWindowPos(h, IntPtr.Zero, r.Left + 3, r.Top, 0, 0, 0x215),
                    "private native geometry fault");
            }, true);
            FaultCase(proof, data, IndicatorSafetyState.UnsafeFocus, (h, f) => f.front = h, false);
            FaultCase(proof, data, IndicatorSafetyState.ProbeUnavailable, (h, f) => f.cursorReadable = false, false);
            FaultCase(proof, data, IndicatorSafetyState.HitTestIntercepted, (h, f) =>
            {
                IndicatorWindows.NativeRect bounds;
                Assert(IndicatorWindows.GetWindowRect(h, out bounds), "private card geometry");
                f.hit = p => bounds.Rect.Contains(p) ? h : IndicatorWindows.WindowFromPhysicalPoint(p);
            }, true);
            Pass("actual private HWND style, enabled, topmost, owner and geometry faults revoke both layers; injected own-foreground and own-hit results exercise the same withdrawal path");

            var failed = new FixtureEnvironment { front = host, hit = p => IntPtr.Zero };
            using (var indicator = new NearbyIndicator(failed))
            {
                proof.Publish(indicator, data);
                var delays = new[] { 1000, 2000, 4000, 8000, 16000, 30000, 30000 };
                foreach (int delay in delays)
                {
                    int before = failed.pointReads;
                    failed.time += delay - 1; proof.Publish(indicator, data);
                    Assert(indicator.SafetyState == IndicatorSafetyState.ProbeUnavailable && failed.pointReads == before, "failure backoff too short");
                    failed.time++; proof.Publish(indicator, data);
                    Assert(indicator.SafetyBlocked && failed.pointReads == before + 1, "retry was skipped or exceeded budget");
                }
                failed.hit = null; failed.time += 30000; proof.Publish(indicator, data);
                Assert(indicator.SafetyState == IndicatorSafetyState.Verified && indicator.IsIconVisible, "capped retries never recovered");
                facts["fault_retry_delays_ms"] = delays;
            }
            var afterShow = new FixtureEnvironment { front = host };
            using (var indicator = new NearbyIndicator(afterShow))
            {
                afterShow.hit = p => indicator.IsIconVisible ? indicator.IconHandle : IndicatorWindows.WindowFromPhysicalPoint(p);
                proof.Publish(indicator, data);
                Assert(indicator.SafetyState == IndicatorSafetyState.HitTestIntercepted && !indicator.IsIconVisible && indicator.IconHandle == IntPtr.Zero,
                    "first presentation missed an actual post-show check");
            }
            Pass("a hit-test failure appearing only after show is withdrawn in the same Update; repeated failure doubles the delay to 30s and a fresh safe observation recovers");
        }

        private static void Check()
        {
            string assembly = typeof(NearbyIndicator).Assembly.Location;
            Assert(string.Equals(Path.GetFullPath(assembly), Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DesktopMonitor.Nearby.dll"), StringComparison.OrdinalIgnoreCase), "probe did not load the candidate DLL");
            using (var file = File.OpenRead(assembly))
            using (var hash = SHA256.Create()) facts["tested_dll_sha256"] = BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            var ids = File.ReadAllLines(Path.Combine(folder, "ready.txt"));
            host = new IntPtr(long.Parse(ids[0])); editor = new IntPtr(long.Parse(ids[1])); fixturePid = uint.Parse(ids[2]);
            facts["fixture_file_version"] = ids[3];
            VerifyFixture(host); VerifyFixture(editor);
            Assert(fixturePid != Process.GetCurrentProcess().Id, "Need an external target process");
            Pass("separate processes on one non-input desktop");
            facts["method"] = "Native point hit tests, window styles, geometry, focus and z-order on an unswitched desktop. The host and bystander are fixtures. Hover, elapsed time and foreground gates are supplied. No input messages or global input are generated.";
            var data = Sample();
            RenderCases(data);
            data = ReasonSample();
            ReasonRenderCases(data);
            Rectangle client;
            Assert(IndicatorWindows.ClientBounds(host, out client), "private host client rectangle");
            var anchor = new Rectangle(client.Left + client.Width * 3 / 5, client.Bottom - 55, 32, 20);
            var env = new FixtureEnvironment { front = host, time = 0, cursor = new Point(client.Left + 16, client.Top + 16) };
            facts["subject_client_px"] = Position(client);
            var basePoint = new Point(anchor.Right + 8, anchor.Top + anchor.Height / 2);
            InputPath(basePoint);
            Pass("fixed physical pixel resolves to the test editor and its native input queue owns focus before any overlay exists");
            IntPtr badgeHandle, detailHandle;
            using (var indicator = new NearbyIndicator(env))
            {
                IntPtr priorDpi = IndicatorWindows.SetThreadDpiAwarenessContext(new IntPtr(-1));
                Assert(priorDpi != IntPtr.Zero, "cannot set test caller DPI context");
                try
                {
                    indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                    Assert(AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new IntPtr(-1)), "caller DPI awareness changed");
                }
                finally { IndicatorWindows.SetThreadDpiAwarenessContext(priorDpi); }
                Assert(indicator.IsIconVisible && !indicator.IsDetailVisible, "Initial badge missing: " + indicator.LastError);
                var icon = indicator.IconBounds;
                facts["icon_px"] = Position(icon);
                badgeHandle = indicator.IconHandle; Styles(badgeHandle);
                Assert(Above(badgeHandle, host), "shown icon sits behind host");
                InputPath(Center(icon));
                Assert(indicator.SafetyState == IndicatorSafetyState.Verified && !indicator.SafetyBlocked, "collapsed status");
                Pass("collapsed indicator is above its host; disabled, independent, click-through, no-activate, no taskbar, no topmost; caller DPI context restored");
                env.cursor = Center(icon); indicator.Poll();
                env.time = 249; indicator.Poll(); Assert(!indicator.IsDetailVisible, "opened before dwell");
                env.time = 251; indicator.Poll();
                Assert(indicator.IsDetailVisible, "dwell did not show card: " + indicator.LastError);
                detailHandle = indicator.DetailHandle; Styles(detailHandle);
                var panel = indicator.DetailBounds; facts["detail_px"] = Position(panel);
                Assert(client.Contains(panel) && !panel.IntersectsWith(icon), "card does not fit");
                Assert(Above(detailHandle, host) && Above(badgeHandle, host), "shown layer sits behind host");
                CheckOwnNativeImage(detailHandle, panel);
                InputPath(Center(icon));
                InputPath(Center(panel));
                Pass("hovering shows the card; the private editor keeps native focus and is the physical hit target under both layers");
                CheckRepeatedPaint(indicator, env, anchor, data);
                Pass("512 stationary polls and 40 open-card data refreshes retain a bounded GUI-object count");
                var pending = new IndicatorSnapshot { Reasoning = new IndicatorReasoning { State = "核对中", Note = "正在核对所选会话" } };
                indicator.Update(host, anchor, IndicatorSide.Right, pending, true);
                Assert(indicator.IsDetailVisible && indicator.DetailBounds.Height < panel.Height && indicator.DetailHandle == detailHandle,
                    "changed binding retained old data or replaced the native window");
                var cleared = indicator.DetailBounds;
                indicator.Update(host, anchor, IndicatorSide.Right, pending.Copy(), true);
                Assert(indicator.IsDetailVisible && indicator.DetailBounds == cleared && indicator.DetailHandle == detailHandle,
                    "unchanged pending readout moved or recreated the card");
                indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                Assert(indicator.DetailBounds == panel && indicator.DetailHandle == detailHandle, "fresh metrics did not restore the original layout");
                InputPath(Center(panel));
                Pass("live reasoning card clears the previous chat on pending, coalesces equal snapshots, restores the fresh layout and keeps editor focus");
                data.DarkTheme = true; data.CacheHit = 120000; data.CacheMiss = 480000;
                indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                Assert(indicator.IsDetailVisible && indicator.DetailHandle == detailHandle && data.CacheFraction == .2m, "live detail repaint");
                Pass("projection replacement while hovered retains focus and the same native surface");
                using (var cover = new Cover(new Rectangle(Center(panel), new Size(24, 24))))
                {
                    var obstruction = new Point(Center(panel).X + 4, Center(panel).Y + 4);
                    Assert(IndicatorWindows.WindowFromPhysicalPoint(obstruction) == cover.Handle && Above(cover.Handle, detailHandle), "cover not on top at panel");
                    indicator.Poll();
                    Assert(indicator.IsIconVisible && !indicator.IsDetailVisible && !indicator.SafetyBlocked &&
                        indicator.SafetyState == IndicatorSafetyState.DetailOccluded && IndicatorWindows.WindowFromPhysicalPoint(obstruction) == cover.Handle,
                        "occluded card was shown or bystander was displaced");
                    cover.CoverArea(icon);
                    Assert(IndicatorWindows.WindowFromPhysicalPoint(Center(icon)) == cover.Handle, "cover not on top at badge");
                    indicator.Poll();
                    Assert(!indicator.IsIconVisible && !indicator.IsDetailVisible && indicator.SafetyState == IndicatorSafetyState.Occluded && !indicator.SafetyBlocked, "visible through foreign occlusion");
                }
                Pass("nonactivating bystander keeps z-order over card; icon occlusion revokes both windows");
                env.time += 100; env.cursor = Center(icon); indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                env.time += 300; indicator.Poll(); Assert(indicator.IsDetailVisible, "resume after fresh frame");
                env.cursor = Center(indicator.DetailBounds); indicator.Poll(); Assert(indicator.IsIconVisible && !indicator.IsDetailVisible, "leave icon did not collapse");
                Pass("moving into the passive card collapses it on the next hover poll");
                env.front = IntPtr.Zero; indicator.Poll(); Assert(!indicator.IsIconVisible && !indicator.IsDetailVisible &&
                    indicator.SafetyState == IndicatorSafetyState.HostInactive && !indicator.SafetyBlocked, "foreground loss");
                env.front = host; indicator.Poll(); Assert(!indicator.IsIconVisible, "unverified foreground rebound");
                indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                Assert(indicator.IsIconVisible, "fresh foreground frame");
                indicator.Update(host, anchor, IndicatorSide.Right, data, false);
                Assert(!indicator.IsIconVisible && !indicator.IsDetailVisible, "explicit revoke");
                Pass("foreground loss and a revoked external foreground gate each hide; reactivation requires a fresh update");
                GuardCases(client, anchor, data);
                indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                VerifyFixture(host);
                IndicatorWindows.Ensure(IndicatorWindows.SetWindowPos(host, IntPtr.Zero, client.Left + 9, client.Top + 7, 0, 0, 0x215), "move private host");
                indicator.Poll(); Assert(!indicator.IsIconVisible, "stale anchor after host move");
                anchor.Offset(9, 7); indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                Assert(indicator.IsIconVisible && indicator.IconBounds.X == icon.X + 9 && indicator.IconBounds.Y == icon.Y + 7, "new physical anchor");
                IndicatorWindows.ShowWindow(host, 6); indicator.Poll(); Assert(!indicator.IsIconVisible, "minimized host");
                IndicatorWindows.ShowWindow(host, 9); indicator.Update(host, anchor, IndicatorSide.Right, data, true);
                Assert(indicator.IsIconVisible, "restore after minimize");
                IndicatorWindows.ShowWindow(host, 0); indicator.Poll(); Assert(!indicator.IsIconVisible, "hidden host");
                Pass("move, reanchor, minimize, restore and hide are respected");
            }
            Assert(!IndicatorWindows.IsWindow(badgeHandle) && !IndicatorWindows.IsWindow(detailHandle), "overlay HWND leak");
            Pass("disposal destroys both native windows");
        }

        private static void RenderCases(IndicatorSnapshot data)
        {
            Assert(IndicatorArt.Percent(data.ContextFraction, 0) == "29%" && IndicatorArt.Percent(data.CacheFraction, 1) == "85.0%", "percentage numerator or denominator");
            Assert(IndicatorArt.ContextLine(data, false) == "已用 240,000 / 上限 828,000" && IndicatorArt.RemainingLine(data, false) == "剩余 588,000 token  ·  71%", "used / effective limit / explicitly remaining");
            Assert(!new IndicatorSnapshot { ContextUsed = 0 }.ContextRemaining.HasValue && !new IndicatorSnapshot { ContextLimit = 10 }.ContextRemaining.HasValue &&
                !new IndicatorSnapshot { ContextUsed = 2, ContextLimit = 0 }.ContextRemaining.HasValue && new IndicatorSnapshot { ContextUsed = 90, ContextLimit = 88 }.ContextRemaining == 0,
                "missing, invalid or exhausted effective capacity");
            Assert(IndicatorArt.RemainingLine(new IndicatorSnapshot { ContextUsed = 2, ContextLimit = 10, ContextEstimated = true }, false) == "剩余 ≈8 token  ·  ≈80%", "estimated remaining marker");
            Assert(IndicatorArt.Share(10800, 31820) == "33.9%" && IndicatorArt.Share(1, 100000) == "<0.1%" && IndicatorArt.Share(0, 0) == "—" && IndicatorArt.Share(0, 1) == "0.0%", "visible estimates share, positive tiny group and absent denominator");
            Assert(!new IndicatorSnapshot { CacheHit = 0, CacheMiss = 0 }.CacheFraction.HasValue, "zero denominator");
            Assert(!new IndicatorSnapshot { CacheHit = 3, CacheMiss = 4, TotalInput = 9 }.CacheFraction.HasValue, "mismatched cache coverage");
            Assert(!new IndicatorSnapshot { CacheHit = 3 }.CacheFraction.HasValue && IndicatorArt.Count(null) == "—", "unknown displayed as zero");
            Assert(new IndicatorSnapshot { CacheHit = long.MaxValue, CacheMiss = long.MaxValue }.CacheFraction == .5m, "64-bit addition overflow");
            Pass("context and cache denominators, missing / zero / inconsistent inputs, 64-bit sums");
            var layoutFacts = new List<string>();
            foreach (float scale in new[] {1f, 1.25f, 1.5f, 2f})
            {
                var area = new Rectangle(-1420, 16, (int)(850 * scale), (int)(575 * scale));
                foreach (var side in new[] { IndicatorSide.Left, IndicatorSide.Right, IndicatorSide.Above, IndicatorSide.Below })
                {
                    var anchor = new Rectangle(area.Right - (int)(150 * scale), area.Bottom - (int)(35 * scale), (int)(40 * scale), (int)(22 * scale));
                    var icon = IndicatorGeometry.Icon(anchor, area, scale, side);
                    var plan = IndicatorGeometry.Card(icon, area, scale, data);
                    Assert(area.Contains(icon) && !icon.IntersectsWith(anchor) && plan != null && area.Contains(plan.Bounds) && !plan.Bounds.IntersectsWith(icon), "DPI/negative monitor bounds");
                    Assert(plan.Entries.Length == 6, "ample space trimmed a category");
                }
                layoutFacts.Add(scale.ToString("0.##", CultureInfo.InvariantCulture) + "x, four preferred sides, negative monitor origin");
            }
            var regular = IndicatorGeometry.Card(new Rectangle(570, 520, 16, 16), new Rectangle(0, 0, 700, 600), 1f, data);
            var narrow = IndicatorGeometry.Card(new Rectangle(260, 330, 16, 16), new Rectangle(0, 0, 292, 354), 1f, data);
            Assert(narrow != null && new Rectangle(0, 0, 292, 354).Contains(narrow.Bounds), "narrow fixture");
            Assert(regular.EstimatedTotal == 31820 && narrow.EstimatedTotal == regular.EstimatedTotal && narrow.Columns == 1 && narrow.Entries.Length == 6, "narrow legend keeps every category and its original denominator");
            var shortArea = new Rectangle(0, 0, 650, 285);
            var shortPlan = IndicatorGeometry.Card(new Rectangle(613, 254, 16, 16), shortArea, 1f, data);
            Assert(shortPlan != null && shortArea.Contains(shortPlan.Bounds) && shortPlan.Entries.Length == 6 && shortPlan.Scale >= .88f, "short display keeps every category at a readable scale");
            var tinyArea = new Rectangle(0, 0, 640, 248);
            var tinyPlan = IndicatorGeometry.Card(new Rectangle(606, 224, 16, 16), tinyArea, 1f, data);
            Assert(tinyPlan != null && tinyArea.Contains(tinyPlan.Bounds) && tinyPlan.Entries.Length < data.ContextSegments.Length, "very short display grouping");
            decimal sum = 0; foreach (var entry in tinyPlan.Entries) sum += entry.Tokens;
            Assert(sum == 31820 && tinyPlan.EstimatedTotal == sum && tinyPlan.Entries[tinyPlan.Entries.Length - 1].Label.StartsWith("其余", StringComparison.Ordinal), "grouped tail and original denominator");
            var large = new IndicatorSnapshot {
                ContextUsed = 9012345678901234567L, ContextLimit = long.MaxValue, ContextEstimated = true,
                TotalInput = long.MaxValue, TotalOutput = 8999999999999999999L, TotalReasoning = 7100000000000000000L,
                CacheHit = 8210000000000000000L, CacheMiss = long.MaxValue - 8210000000000000000L,
                ContextNote = "压缩 12 次 · 可见内容为字节估算，另有不可观测项", UsageNote = "本对话累计 · 合成样例",
                ContextSegments = new[]{
                    new IndicatorSegment("可见系统文本",long.MaxValue,Color.SeaGreen),
                    new IndicatorSegment("宿主工具声明",8999999999999999999L,Color.SteelBlue),
                    new IndicatorSegment("工具结果",1,Color.DarkGoldenrod) }
            };
            var largePlan = IndicatorGeometry.Card(new Rectangle(570, 520, 16, 16), new Rectangle(0, 0, 700, 600), 1f, large);
            var largeNarrow = IndicatorGeometry.Card(new Rectangle(250, 460, 16, 16), new Rectangle(0, 0, 278, 490), 1f, large);
            Assert(largePlan != null && largePlan.LegendRowHeight == 32 && largePlan.EstimatedTotal > long.MaxValue &&
                largeNarrow != null && largeNarrow.Columns == 1 && largeNarrow.Entries.Length == 3, "large counts and adaptive legend");
            Assert(large.ContextRemaining == 211026357953541240L && IndicatorArt.Share(1, largePlan.EstimatedTotal) == "<0.1%", "large remaining value and unrounded tiny share");
            var tinyTarget = new Rectangle(45, 45, 18, 18);
            var invalidSide = IndicatorGeometry.Icon(tinyTarget, new Rectangle(0, 0, 100, 100), 1, (IndicatorSide)42);
            Assert(!invalidSide.IsEmpty && !tinyTarget.IntersectsWith(invalidSide), "invalid side covers anchor");
            SaveCard("card-light", regular, data, false); SaveCard("card-dark", regular, data, true); SaveCard("card-narrow", narrow, data, false);
            SaveCard("card-short", shortPlan, data, false); SaveCard("card-very-short", tinyPlan, data, false); SaveCard("card-long-values", largePlan, large, false); SaveCard("card-long-narrow", largeNarrow, large, false);
            using (var bitmap = new Bitmap(16, 16, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bitmap)) IndicatorArt.DrawIcon(g, bitmap.Size, false, false);
                bitmap.Save(Path.Combine(folder, "badge.png"), ImageFormat.Png);
            }
            var noData = new IndicatorSnapshot { ContextNote = "当前对话的本地统计尚未就绪" };
            var nonePlan = IndicatorGeometry.Card(new Rectangle(570, 520, 16, 16), new Rectangle(0, 0, 700, 600), 1f, noData);
            SaveCard("card-pending", nonePlan, noData, false);
            facts["layout_checks"] = layoutFacts; facts["narrow_card"] = Position(narrow.Bounds);
            var listed = new List<string>(); foreach (var entry in regular.Entries) listed.Add(entry.Label + " " + IndicatorArt.Share(entry.Tokens, regular.EstimatedTotal));
            facts["remaining_context"] = IndicatorArt.RemainingLine(data, false); facts["visible_estimate_total"] = regular.EstimatedTotal; facts["visible_estimate_shares"] = listed;
            facts["short_card"] = Position(shortPlan.Bounds); facts["long_narrow_card"] = Position(largeNarrow.Bounds);
            Pass("16 coordinate-scale / side combinations, narrow card, and light / dark / unresolved raster renders");
            Pass("remaining context and full-denominator category shares, including grouped short-screen, zero / absent denominator, 64-bit counts and tiny positive shares");
        }

        private static CardPlan ReasonFixture(IndicatorSnapshot data, int w, int h)
        {
            var area = new Rectangle(0, 0, w, h);
            var icon = new Rectangle(w - 22, h - 20, 16, 16);
            var p = IndicatorGeometry.Card(icon, area, 1f, data);
            Assert(p != null && area.Contains(p.Bounds) && !p.Bounds.IntersectsWith(icon), "reasoning fixture " + w + "x" + h);
            return p;
        }

        private static void ReasonRenderCases(IndicatorSnapshot data)
        {
            var full = ReasonFixture(data, 790, 820);
            var compact = ReasonFixture(data, 307, 490);
            var brief = ReasonFixture(data, 302, 250);
            var minimum = ReasonFixture(data, 238, 180);
            Assert(full.Reason.View == ReasonView.Full && full.Reason.AgentRows == 3 && full.Entries.Length == 6 &&
                full.Reason.LastIdentityTop >= 0 && full.EstimatedTotal == 31820, "full report boundaries");
            Assert(compact.Reason.View == ReasonView.Compact && compact.Reason.AgentRows == 2, "compact report boundaries");
            Assert(brief.Reason.View == ReasonView.Brief && minimum.Reason.View == ReasonView.Minimum &&
                brief.Scale == 1f && minimum.Scale == 1f, "small screens reduced font size before reducing content");
            Assert(IndicatorGeometry.Card(new Rectangle(130, 75, 16, 16), new Rectangle(0, 0, 150, 100), 1f, data) == null,
                "unreadable card rendered outside the minimum safe area");
            var layouts = new Dictionary<string, string>();
            foreach (var p in new[] { full, compact, brief, minimum })
            {
                string mode = p.Reason.View.ToString().ToLowerInvariant();
                layouts[mode] = Position(p.Bounds);
                SaveCard("reason-" + mode + "-light", p, data, false);
                SaveCard("reason-" + mode + "-dark", p, data, true);
            }
            Assert(ReasonFixture(data.Copy(), 790, 820).Bounds == full.Bounds && ReasonFixture(data.Copy(), 307, 490).Bounds == compact.Bounds &&
                ReasonFixture(data.Copy(), 302, 250).Bounds == brief.Bounds && ReasonFixture(data.Copy(), 238, 180).Bounds == minimum.Bounds,
                "identical data caused position jitter");
            facts["reasoning_card_bounds"] = layouts;
            var shadow = data.Copy();
            Assert(shadow.HasSameValues(ReasonSample()) && !ReferenceEquals(shadow.Reasoning, data.Reasoning) &&
                !ReferenceEquals(shadow.Reasoning.Agents, data.Reasoning.Agents), "reasoning snapshot alias or value mismatch");
            shadow.Reasoning.Agents[0] = new IndicatorAgent("主智能体", 1, 2);
            Assert(!data.HasSameValues(shadow) && data.Reasoning.Agents[0].Reasoning == 12384, "changed agent not observed");
            shadow = data.Copy(); shadow.Reasoning.LastModel = "other";
            Assert(!data.HasSameValues(shadow), "last request model did not invalidate the displayed snapshot");
            shadow = data.Copy(); shadow.Reasoning.ShareUnavailable = true;
            Assert(!data.HasSameValues(shadow) && IndicatorArt.ReasonShare(shadow.Reasoning) == "—", "partial coverage estimated a ratio");
            Assert(IndicatorArt.ReasonShare(0, 2) == "0.0%" && IndicatorArt.ReasonShare(1, 10000) == "<0.1%" &&
                IndicatorArt.ReasonShare(long.MaxValue - 1, long.MaxValue) == ">99.9%" &&
                IndicatorArt.ReasonShare(3, 3) == "100.0%" && IndicatorArt.ReasonShare(null, 1) == "—" &&
                IndicatorArt.ReasonShare(0, 0) == "—" && IndicatorArt.ReasonShare(4, 3) == "—" &&
                IndicatorArt.ReasonShare(-1, 2) == "—", "scope percentage denominator");
            var large = data.Copy();
            var r = large.Reasoning;
            r.Scope = "最近已完成轮"; r.State = "已完成"; r.Speed = "未知"; r.Note = "部分回执的推理字段缺失，仅展示已观测小计";
            r.Reasoning = long.MaxValue - 1; r.Output = long.MaxValue; r.Compressions = long.MaxValue;
            r.LastReasoning = long.MaxValue; r.LastOutput = long.MaxValue; r.Requests = long.MaxValue;
            r.MeanReasoning = 123456789012345678.75m; r.PeakReasoning = long.MaxValue;
            var groups = new List<IndicatorAgent> { null, new IndicatorAgent(" ", 1, 2) };
            var categories = new List<IndicatorSegment>();
            for (int i = 0; i < 16; i++)
            {
                groups.Add(new IndicatorAgent(i == 0 ? "主智能体" : "子智能体 " + i, long.MaxValue - i, long.MaxValue));
                categories.Add(new IndicatorSegment("可见分项 " + (i + 1), long.MaxValue - i, i % 2 == 0 ? Color.SteelBlue : Color.SeaGreen));
            }
            r.Agents = groups.ToArray(); large.ContextSegments = categories.ToArray();
            large.ContextUsed = long.MaxValue - 1; large.ContextLimit = long.MaxValue; large.TotalInput = long.MaxValue;
            large.TotalOutput = long.MaxValue; large.TotalReasoning = long.MaxValue - 1;
            large.CacheHit = long.MaxValue - 2; large.CacheMiss = 2;
            var multi = ReasonFixture(large, 750, 625);
            Assert(multi.Reason.View == ReasonView.Full && multi.Reason.Agents.Length == 16 && multi.Reason.AgentRows <= 3 &&
                multi.DisplayedCategories < 16 && multi.Entries[multi.Entries.Length - 1].Label.StartsWith("其余", StringComparison.Ordinal),
                "many groups did not retain bounded readable rows");
            decimal sum = 0; foreach (var e in multi.Entries) sum += e.Tokens;
            Assert(sum == multi.EstimatedTotal && sum > long.MaxValue, "shortened legend lost original denominator");
            var shortLarge = ReasonFixture(large, 307, 253);
            SaveCard("reason-long-groups-light", multi, large, false); SaveCard("reason-long-groups-dark", multi, large, true);
            SaveCard("reason-long-brief", shortLarge, large, true);
            var pending = new IndicatorSnapshot { Reasoning = new IndicatorReasoning { State = "核对中", Note = "正在核对当前会话的本地读数" } };
            var waiting = ReasonFixture(pending, 525, 320);
            Assert(waiting.Reason.View == ReasonView.Pending && waiting.Reason.AgentRows == 0 &&
                !pending.Reasoning.Reasoning.HasValue && !pending.CacheFraction.HasValue, "waiting displayed obsolete metrics");
            SaveCard("reason-pending", waiting, pending, false);
            foreach (float dpi in new[] { 1f, 1.25f, 1.5f, 2f })
            {
                var area = new Rectangle(-1600, 30, (int)(900 * dpi), (int)(720 * dpi));
                var icon = new Rectangle(area.Right - (int)(42 * dpi), area.Bottom - (int)(30 * dpi), (int)(16 * dpi), (int)(16 * dpi));
                var protectedControls = new[] { new Rectangle(area.Left + (int)(130 * dpi), icon.Top - (int)(45 * dpi), (int)(650 * dpi), (int)(34 * dpi)) };
                var safe = IndicatorGeometry.Card(icon, area, dpi, data, protectedControls);
                Assert(safe != null && area.Contains(safe.Bounds) && !safe.Bounds.IntersectsWith(icon) &&
                    IndicatorGeometry.Clear(safe.Bounds, protectedControls) && safe.Scale == dpi, "DPI/protected-control reasoning layout");
            }
            Pass("production reasoning renderer covers light/dark at four native-size tiers, latest request configuration, known/unknown/partial shares, long numbers, many groups and pending");
            Pass("reasoning snapshot clones mutable arrays, detects scope/receipt/field changes, preserves stable bounds and clears missing data across bindings");
        }

        private static void SaveCard(string name, CardPlan plan, IndicatorSnapshot data, bool dark)
        {
            using (var bitmap = new Bitmap(plan.Bounds.Width, plan.Bounds.Height, PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(bitmap)) IndicatorArt.DrawCard(g, plan, data, dark);
                bitmap.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
            }
        }
    }
}
