using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace DesktopMonitor.Nearby
{
    public enum IndicatorSafetyState
    {
        Hidden = 0, Verified = 1, HostInactive = 2, Occluded = 3, AwaitingAnchor = 4, DetailOccluded = 5,
        UnsafeWindowStyle = 10, UnsafeWindowRelationship = 11, UnsafeFocus = 12,
        GeometryMismatch = 13, HitTestIntercepted = 14, ProbeUnavailable = 15
    }

    internal class IndicatorEnvironment
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        internal virtual long Milliseconds { get { return clock.ElapsedMilliseconds; } }
        internal virtual long ObservationTime { get { return Stopwatch.GetTimestamp(); } }
        internal virtual IntPtr Foreground { get { return IndicatorWindows.GetForegroundWindow(); } }
        internal virtual IntPtr WindowAt(Point point) { return IndicatorWindows.WindowFromPhysicalPoint(point); }
        internal virtual bool TryCursor(out Point point) { return IndicatorWindows.GetPhysicalCursorPos(out point); }
    }

    /// <summary>Use on the external monitor's UI thread. All bounds are physical screen pixels.</summary>
    public sealed class NearbyIndicator : IDisposable
    {
        private const int DwellMilliseconds = 250, LeaseMilliseconds = 2600, MaxRetryMilliseconds = 30000;
        private readonly IndicatorEnvironment environment;
        private readonly int thread;
        private readonly uint nativeThread;
        private readonly Timer timer;
        private readonly IndicatorSnapshot unavailable = new IndicatorSnapshot();
        private PassiveLayer badge, detail;
        private IntPtr host, monitor;
        private Rectangle clientAtUpdate, workAtUpdate, displayArea, iconBounds, drawnCard;
        private Rectangle[] controls;
        private uint dpi, hostDpi;
        private float scale;
        private bool dark, disposed, paintBadge, paintCard, cardRequested, planCurrent;
        private long hoveredAt = -1, nextThemeRead = -1, nextCardProbe, stamp, rejectedThrough, receivedAt;
        private long retryAt, healthySince = -1;
        private int retryDelay = 1000;
        private bool systemDark;
        private CardPlan plan;
        private IndicatorSnapshot snapshot;

        public NearbyIndicator() : this(new IndicatorEnvironment()) { }

        internal NearbyIndicator(IndicatorEnvironment environment)
        {
            this.environment = environment;
            thread = Thread.CurrentThread.ManagedThreadId;
            nativeThread = IndicatorWindows.GetCurrentThreadId();
            timer = new Timer { Interval = 70 };
            timer.Tick += OnTick;
        }

        public bool IsIconVisible { get { return badge != null && badge.Visible; } }
        public bool IsDetailVisible { get { return detail != null && detail.Visible; } }
        public bool PointerOverIcon { get; private set; }
        public IndicatorSafetyState SafetyState { get; private set; }
        public bool SafetyBlocked { get { return IsFault(SafetyState); } }
        public string LastError { get; private set; }
        internal Rectangle IconBounds { get { return iconBounds; } }
        internal Rectangle DetailBounds { get { return plan == null ? Rectangle.Empty : plan.Bounds; } }
        internal IntPtr IconHandle { get { return badge == null ? IntPtr.Zero : badge.Handle; } }
        internal IntPtr DetailHandle { get { return detail == null ? IntPtr.Zero : detail.Handle; } }

        // Preserve the standalone caller's physical-anchor API. The desktop host supplies its public control proofs below.
        public void Update(IntPtr hostWindow, Rectangle anchorPx, IndicatorSide side, IndicatorSnapshot data, bool hostIsForeground)
        {
            UpdateCore(hostWindow, anchorPx, side, data, hostIsForeground, Rectangle.Empty, environment.ObservationTime, null, 15, null, false);
        }

        /// <summary>Only sides with a fresh, exact physical rectangle and a clear footprint are eligible.</summary>
        public void Update(IntPtr hostWindow, Rectangle anchorPx, IndicatorSide side, IndicatorSnapshot data, bool hostIsForeground,
            Rectangle composerPx, long observationStamp, Rectangle[] protectedBounds, int allowedSides, Rectangle[] verifiedSideBounds)
        {
            UpdateCore(hostWindow, anchorPx, side, data, hostIsForeground, composerPx, observationStamp,
                protectedBounds, allowedSides, verifiedSideBounds, true);
        }

        private void UpdateCore(IntPtr hostWindow, Rectangle anchorPx, IndicatorSide side, IndicatorSnapshot data, bool hostIsForeground,
            Rectangle composer, long observationStamp, Rectangle[] protectedBounds, int sides, Rectangle[] verified, bool requireProof)
        {
            CheckThread();
            if (disposed) throw new ObjectDisposedException("NearbyIndicator");
            if (!hostIsForeground || hostWindow == IntPtr.Zero) { Hide(); return; }
            long now = environment.Milliseconds;
            if (SafetyBlocked && now < retryAt) return;
            long sampleClock = environment.ObservationTime;
            if (observationStamp <= 0 || observationStamp > sampleClock ||
                (requireProof && (sampleClock - observationStamp) / (double)Stopwatch.Frequency > LeaseMilliseconds / 1000.0))
            { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
            if (observationStamp <= rejectedThrough || observationStamp < stamp)
            {
                if (host != IntPtr.Zero) Withdraw(IndicatorSafetyState.AwaitingAnchor);
                return;
            }
            if (observationStamp != stamp) { stamp = observationStamp; receivedAt = now; }
            if (now - receivedAt > LeaseMilliseconds || !ValidRect(anchorPx) ||
                (requireProof && (!ValidRect(composer) || protectedBounds == null || protectedBounds.Length > 128 ||
                    sides <= 0 || (sides & ~15) != 0 || verified == null || verified.Length != 4)))
            { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
            try
            {
                using (IndicatorWindows.PhysicalPixels.Enter())
                {
                    if (!Accept(HostSafety(hostWindow))) return;
                    Rectangle client, work;
                    IntPtr currentMonitor;
                    if (!IndicatorWindows.ClientBounds(hostWindow, out client) || !IndicatorWindows.TryWorkArea(anchorPx, out currentMonitor, out work))
                    { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                    Rectangle area = Rectangle.Intersect(client, work);
                    if (!area.Contains(anchorPx) || (requireProof && !client.IntersectsWith(composer)))
                    { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                    if (protectedBounds != null)
                        foreach (Rectangle r in protectedBounds) if (!ValidRect(r)) { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                    uint currentHostDpi = IndicatorWindows.GetDpiForWindow(hostWindow);
                    if (currentHostDpi == 0) { Fault(IndicatorSafetyState.ProbeUnavailable, null); return; }
                    bool displayChanged = host != hostWindow || currentMonitor != monitor || client != clientAtUpdate ||
                        work != workAtUpdate || currentHostDpi != hostDpi;
                    if (!displayChanged && !Accept(PresentedGeometry())) return;
                    if (displayChanged) HideViews();
                    Point origin = Middle(anchorPx);
                    if (badge == null || badge.Handle == IntPtr.Zero) badge = new PassiveLayer(origin);
                    if (!Accept(badge.Policy())) return;
                    if (displayChanged) badge.MoveForDpi(origin);
                    uint currentDpi = IndicatorWindows.GetDpiForWindow(badge.Handle);
                    if (currentDpi == 0) { Fault(IndicatorSafetyState.ProbeUnavailable, null); return; }
                    float nextScale = currentDpi / 96f;
                    int inset = IndicatorGeometry.Px(2, nextScale);
                    area.Inflate(-inset, -inset);
                    bool protectionChanged = UpdateControls(anchorPx, composer, protectedBounds);
                    Rectangle candidate = IndicatorGeometry.Icon(anchorPx, area, nextScale, side, controls, sides, verified);
                    if (candidate.IsEmpty) { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                    if (displayChanged || candidate != iconBounds || currentDpi != dpi) HideViews();
                    else if (protectionChanged)
                    {
                        if (IsDetailVisible && !IndicatorGeometry.Clear(drawnCard, controls)) detail.HideLayer();
                        planCurrent = false; paintCard = true;
                    }
                    host = hostWindow; hostDpi = currentHostDpi; monitor = currentMonitor; dpi = currentDpi; scale = nextScale;
                    displayArea = area; workAtUpdate = work; clientAtUpdate = client; iconBounds = candidate;

                    var next = data ?? unavailable;
                    if (snapshot == null || !snapshot.HasSameValues(next))
                    {
                        snapshot = next.Copy();
                        planCurrent = false; paintCard = true;
                    }
                    bool nextDark = Theme(snapshot.DarkTheme);
                    if (dark != nextDark) { dark = nextDark; paintBadge = true; paintCard = true; }
                    Observe();
                    if (host != IntPtr.Zero) timer.Start();
                }
            }
            catch (Exception ex) { if (!NativeFailure(ex)) throw; Fault(IndicatorSafetyState.ProbeUnavailable, ex); }
        }

        private static bool ValidRect(Rectangle r)
        {
            return r.Width > 0 && r.Height > 0 && (long)r.X + r.Width <= int.MaxValue && (long)r.Y + r.Height <= int.MaxValue;
        }

        private bool UpdateControls(Rectangle anchor, Rectangle composer, Rectangle[] bounds)
        {
            int count = bounds == null ? 0 : bounds.Length;
            bool same = controls != null && controls.Length == count + 2 && controls[0] == anchor && controls[1] == composer;
            if (same) for (int i = 0; i < count; ++i) if (controls[i + 2] != bounds[i]) { same = false; break; }
            if (same) return false;
            controls = new Rectangle[count + 2];
            controls[0] = anchor; controls[1] = composer;
            if (count != 0) Array.Copy(bounds, 0, controls, 2, count);
            return true;
        }

        private bool Theme(bool? explicitTheme)
        {
            if (explicitTheme.HasValue) return explicitTheme.Value;
            if (environment.Milliseconds < nextThemeRead) return systemDark;
            nextThemeRead = environment.Milliseconds + 4000;
            try
            {
                object light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                systemDark = light is int && (int)light == 0;
            }
            catch (System.Security.SecurityException) { systemDark = false; }
            catch (System.IO.IOException) { systemDark = false; }
            catch (UnauthorizedAccessException) { systemDark = false; }
            return systemDark;
        }

        private bool OwnWindow(IntPtr h)
        {
            return h != IntPtr.Zero && (IndicatorWindows.ContainsWindow(IconHandle, h) || IndicatorWindows.ContainsWindow(DetailHandle, h));
        }

        private IndicatorSafetyState OwnSafety()
        {
            if (badge != null) { var state = badge.Policy(); if (state != IndicatorSafetyState.Verified) return state; }
            if (detail != null) { var state = detail.Policy(); if (state != IndicatorSafetyState.Verified) return state; }
            if (badge != null)
            {
                IndicatorWindows.GuiThreadInfo own;
                if (!IndicatorWindows.ReadQueue(nativeThread, out own)) return IndicatorSafetyState.ProbeUnavailable;
                if (OwnWindow(own.Active) || OwnWindow(own.Focus) || OwnWindow(own.Capture)) return IndicatorSafetyState.UnsafeFocus;
            }
            return IndicatorSafetyState.Verified;
        }

        private IndicatorSafetyState HostSafety(IntPtr target)
        {
            var own = OwnSafety();
            if (own != IndicatorSafetyState.Verified) return own;
            IntPtr front = environment.Foreground;
            if (OwnWindow(front)) return IndicatorSafetyState.UnsafeFocus;
            if (front != target || !IndicatorWindows.IsWindow(target) || !IndicatorWindows.IsWindowVisible(target) ||
                IndicatorWindows.IsIconic(target) || !IndicatorWindows.IsWindowEnabled(target) || IndicatorWindows.GetAncestor(target, 2) != target ||
                (IndicatorWindows.GetWindowLong(target, -20) & IndicatorWindows.ExTopmost) != 0) return IndicatorSafetyState.HostInactive;
            uint pid;
            uint tid = IndicatorWindows.GetWindowThreadProcessId(target, out pid);
            IndicatorWindows.GuiThreadInfo q;
            if (!IndicatorWindows.ReadQueue(tid, out q))
                return environment.Foreground == target && IndicatorWindows.IsWindow(target) ? IndicatorSafetyState.ProbeUnavailable : IndicatorSafetyState.HostInactive;
            if (OwnWindow(q.Active) || OwnWindow(q.Focus) || OwnWindow(q.Capture)) return IndicatorSafetyState.UnsafeFocus;
            if ((q.Flags & 0x1e) != 0 || q.Active != target || !IndicatorWindows.ContainsWindow(target, q.Focus) ||
                (q.Capture != IntPtr.Zero && !IndicatorWindows.ContainsWindow(target, q.Capture))) return IndicatorSafetyState.HostInactive;
            return IndicatorSafetyState.Verified;
        }

        private void OnTick(object sender, EventArgs e) { Poll(); }

        internal void Poll()
        {
            if (disposed || host == IntPtr.Zero) return;
            try
            {
                using (IndicatorWindows.PhysicalPixels.Enter())
                {
                    if (!Accept(HostSafety(host))) return;
                    if (environment.Milliseconds - receivedAt > LeaseMilliseconds || !PlacementCurrent())
                    { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                    if (Accept(PresentedGeometry())) Observe();
                }
            }
            catch (Exception ex) { if (!NativeFailure(ex)) throw; Fault(IndicatorSafetyState.ProbeUnavailable, ex); }
        }

        private bool PlacementCurrent()
        {
            Rectangle client, work;
            IntPtr currentMonitor;
            return IndicatorWindows.ClientBounds(host, out client) && client == clientAtUpdate &&
                IndicatorWindows.TryWorkArea(controls[0], out currentMonitor, out work) && currentMonitor == monitor &&
                work == workAtUpdate && IndicatorWindows.GetDpiForWindow(host) == hostDpi;
        }

        private static Point Middle(Rectangle r) { return new Point(r.Left + r.Width / 2, r.Top + r.Height / 2); }

        private IndicatorSafetyState ActualGeometry(PassiveLayer layer, Rectangle expected)
        {
            IndicatorWindows.NativeRect actual;
            if (!IndicatorWindows.GetWindowRect(layer.Handle, out actual)) return IndicatorSafetyState.ProbeUnavailable;
            if (actual.Rect != expected || !displayArea.Contains(expected) || !IndicatorGeometry.Clear(expected, controls) ||
                (layer == detail && expected.IntersectsWith(iconBounds)) || IndicatorWindows.MonitorFromWindow(layer.Handle, 0) != monitor ||
                IndicatorWindows.GetDpiForWindow(layer.Handle) != dpi) return IndicatorSafetyState.GeometryMismatch;
            return IndicatorSafetyState.Verified;
        }

        private IndicatorSafetyState PresentedGeometry()
        {
            if (IsIconVisible)
            {
                var state = ActualGeometry(badge, iconBounds);
                if (state != IndicatorSafetyState.Verified) return state;
            }
            return IsDetailVisible ? ActualGeometry(detail, drawnCard) : IndicatorSafetyState.Verified;
        }

        private IndicatorSafetyState Hit(Point p)
        {
            IntPtr hit = environment.WindowAt(p);
            if (hit == IntPtr.Zero) return IndicatorSafetyState.ProbeUnavailable;
            if (OwnWindow(hit)) return IndicatorSafetyState.HitTestIntercepted;
            return IndicatorWindows.ContainsWindow(host, hit) ? IndicatorSafetyState.Verified : IndicatorSafetyState.Occluded;
        }

        // Probe fixed physical pixels on both sides of showing a layer. No click or window message is delivered.
        private IndicatorSafetyState HitArea(Rectangle r)
        {
            var result = Hit(Middle(r));
            for (int i = 0; i < 4 && !IsFault(result); ++i)
            {
                int x = (i & 1) == 0 ? r.Left + r.Width / 5 : r.Right - 1 - r.Width / 5;
                int y = (i & 2) == 0 ? r.Top + r.Height / 5 : r.Bottom - 1 - r.Height / 5;
                var sample = Hit(new Point(x, y));
                if (sample != IndicatorSafetyState.Verified) result = sample;
            }
            return result;
        }

        private void Observe()
        {
            if (!Accept(HitArea(iconBounds))) return;
            Point cursor = Point.Empty;
            bool previouslyVisible = IsIconVisible;
            if (previouslyVisible && !environment.TryCursor(out cursor)) { Fault(IndicatorSafetyState.ProbeUnavailable, null); return; }
            bool over = previouslyVisible && iconBounds.Contains(cursor);
            if (over && !Accept(Hit(cursor))) return;
            PointerOverIcon = over;
            long now = environment.Milliseconds;
            if (!over) { hoveredAt = -1; nextCardProbe = 0; }
            else if (hoveredAt < 0) hoveredAt = now;
            bool wantCard = over && now - hoveredAt >= DwellMilliseconds;
            bool detailOccluded = wantCard && now < nextCardProbe;
            if (wantCard && !planCurrent)
            {
                plan = IndicatorGeometry.Card(iconBounds, displayArea, scale, snapshot, controls);
                planCurrent = true;
            }
            wantCard = wantCard && plan != null && !detailOccluded;
            if (wantCard)
            {
                var hits = HitArea(plan.Bounds);
                if (hits == IndicatorSafetyState.Occluded) { detailOccluded = true; wantCard = false; nextCardProbe = now + 500; }
                else if (!Accept(hits)) return;
            }
            if (wantCard != cardRequested) { cardRequested = wantCard; paintBadge = true; }
            bool changed = false;
            if (IsDetailVisible && (!wantCard || drawnCard != plan.Bounds)) { detail.HideLayer(); changed = true; }
            if (paintBadge || !badge.Visible)
            {
                badge.Paint(iconBounds, delegate(Graphics g) { IndicatorArt.DrawIcon(g, iconBounds.Size, dark, wantCard); });
                if (!Accept(ActualGeometry(badge, iconBounds))) return;
                paintBadge = false; changed = true;
            }
            if (wantCard)
            {
                if (detail == null || detail.Handle == IntPtr.Zero) detail = new PassiveLayer(plan.Bounds.Location);
                if (!Accept(detail.Policy())) return;
                if (paintCard || !detail.Visible)
                {
                    detail.Paint(plan.Bounds, delegate(Graphics g) { IndicatorArt.DrawCard(g, plan, snapshot, dark); });
                    drawnCard = plan.Bounds;
                    if (!Accept(ActualGeometry(detail, drawnCard))) return;
                    paintCard = false; changed = true;
                }
            }
            if (!Adjacent(wantCard))
            {
                if (!Accept(HostSafety(host))) return;
                PlaceAboveHost(wantCard);
                changed = true;
            }
            if (changed)
            {
                if (!Accept(HostSafety(host))) return;
                if (!PlacementCurrent()) { Withdraw(IndicatorSafetyState.AwaitingAnchor); return; }
                if (!Accept(PresentedGeometry()) || !Accept(HitArea(iconBounds))) return;
                if (!IsIconVisible || (wantCard && !IsDetailVisible)) { Fault(IndicatorSafetyState.ProbeUnavailable, null); return; }
                if (!Adjacent(wantCard)) { Withdraw(IndicatorSafetyState.Occluded); return; }
                // A stationary pointer may already be over a newly verified badge when the host regains focus.
                if (!previouslyVisible)
                {
                    if (!environment.TryCursor(out cursor)) { Fault(IndicatorSafetyState.ProbeUnavailable, null); return; }
                    if (iconBounds.Contains(cursor))
                    {
                        if (!Accept(Hit(cursor))) return;
                        PointerOverIcon = true; hoveredAt = now;
                    }
                }
                if (wantCard)
                {
                    var hits = HitArea(drawnCard);
                    if (hits == IndicatorSafetyState.Occluded)
                    { detail.HideLayer(); cardRequested = false; paintBadge = true; detailOccluded = true; nextCardProbe = now + 500; }
                    else if (!Accept(hits)) return;
                }
            }
            SafetyState = detailOccluded ? IndicatorSafetyState.DetailOccluded : IndicatorSafetyState.Verified;
            LastError = null;
            if (healthySince < 0) healthySince = now;
            if (now - healthySince >= MaxRetryMilliseconds) retryDelay = 1000;
        }

        // Hidden own windows can still occur in the native z-order. Stop at the first bystander.
        private bool Adjacent(bool showDetail)
        {
            if (!IsIconVisible || (showDetail && !IsDetailVisible)) return false;
            bool foundBadge = false, foundDetail = !showDetail;
            IntPtr h = IndicatorWindows.GetWindow(host, 3);
            for (int i = 0; i < 2 && h != IntPtr.Zero; i++, h = IndicatorWindows.GetWindow(h, 3))
            {
                if (h == IconHandle) foundBadge = true;
                else if (h == DetailHandle) foundDetail = true;
                else break;
                if (foundBadge && foundDetail) return true;
            }
            return false;
        }

        private void PlaceAboveHost(bool showDetail)
        {
            IntPtr before = IndicatorWindows.GetWindow(host, 3);
            for (int i = 0; i < 2 && before != IntPtr.Zero && (before == IconHandle || before == DetailHandle); i++)
                before = IndicatorWindows.GetWindow(before, 3);
            if (before != IntPtr.Zero && (before == IconHandle || before == DetailHandle)) return;
            // Never position another process's window. Avoid joining a predecessor's topmost band.
            if (before != IntPtr.Zero && (IndicatorWindows.GetWindowLong(before, -20) & IndicatorWindows.ExTopmost) != 0) before = IntPtr.Zero;
            if (showDetail) { detail.StackAfter(before); before = detail.Handle; }
            badge.StackAfter(before);
        }

        private static bool IsFault(IndicatorSafetyState state) { return (int)state >= (int)IndicatorSafetyState.UnsafeWindowStyle; }
        private static bool NativeFailure(Exception ex)
        {
            return ex is Win32Exception || ex is ExternalException || ex is ArgumentException ||
                ex is EntryPointNotFoundException || ex is DllNotFoundException;
        }

        private bool Accept(IndicatorSafetyState state)
        {
            if (state == IndicatorSafetyState.Verified) return true;
            if (IsFault(state)) Fault(state, null); else Withdraw(state);
            return false;
        }

        private void CheckThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != thread) throw new InvalidOperationException("请在创建统计图标的界面线程调用。");
        }

        private void HideViews()
        {
            if (detail != null) detail.HideLayer();
            if (badge != null) badge.HideLayer();
            PointerOverIcon = false; hoveredAt = -1; nextCardProbe = 0; cardRequested = false;
            paintBadge = true; paintCard = true; planCurrent = false; plan = null; drawnCard = Rectangle.Empty;
        }

        private void Withdraw(IndicatorSafetyState state)
        {
            timer.Stop();
            HideViews();
            if (stamp > 0) rejectedThrough = Math.Max(rejectedThrough, Math.Max(stamp, environment.ObservationTime));
            stamp = 0; host = IntPtr.Zero; monitor = IntPtr.Zero;
            iconBounds = clientAtUpdate = displayArea = workAtUpdate = Rectangle.Empty;
            controls = null; snapshot = null;
            ReleaseLayers();
            if (!SafetyBlocked) SafetyState = state;
        }

        private void Fault(IndicatorSafetyState state, Exception error)
        {
            Withdraw(state);
            SafetyState = state;
            LastError = error == null ? state.ToString() : state + " (" + error.HResult + ")";
            healthySince = -1; retryAt = environment.Milliseconds + retryDelay;
            retryDelay = Math.Min(MaxRetryMilliseconds, retryDelay * 2);
        }

        public void Hide()
        {
            CheckThread();
            if (disposed) return;
            if (host == IntPtr.Zero && stamp == 0) return;
            if (host != IntPtr.Zero)
            {
                try
                {
                    var state = HostSafety(host);
                    if (IsFault(state)) { Fault(state, null); return; }
                    if (state == IndicatorSafetyState.HostInactive) { Withdraw(state); return; }
                }
                catch (Exception ex)
                {
                    if (!NativeFailure(ex)) { Withdraw(IndicatorSafetyState.Hidden); throw; }
                    Fault(IndicatorSafetyState.ProbeUnavailable, ex); return;
                }
            }
            Withdraw(IndicatorSafetyState.Hidden);
        }

        private void ReleaseLayers()
        {
            if (detail != null) { detail.Dispose(); detail = null; }
            if (badge != null) { badge.Dispose(); badge = null; }
        }

        public void Dispose()
        {
            CheckThread();
            if (disposed) return;
            Withdraw(IndicatorSafetyState.Hidden);
            disposed = true;
            timer.Tick -= OnTick;
            timer.Dispose();
        }
    }
}
