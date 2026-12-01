using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

// Calls methods on the selected release assembly. Its Program.Main, UI, diagnostics and
// instance control never run. The only workspace the reader receives is the synthetic home.
internal static class ReplayProbe
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly IntPtr Self = new IntPtr(-1);
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static object observation, frame, archive;
    private static MethodInfo read, project, hover, details, familyReport, archiveAllowed, archiveRead;
    private static Type bindingType;
    private static EventWaitHandle ready;

    public sealed class Demand
    {
        public string Phase { get; set; }
        public string Id { get; set; }
        public long Requests { get; set; }
        public long Output { get; set; }
        public string[] Children { get; set; }
        public int ChildrenRequests { get; set; }
        public Dictionary<string,long> ChildOutputs { get; set; }
        public string Child { get; set; }
        public long ChildOutput { get; set; }
        public string Unread { get; set; }
        public int HoldMs { get; set; }
        public bool NeedRevision { get; set; }
        public int HoverCalls { get; set; }
        public int DetailCalls { get; set; }
        public bool Archive { get; set; }
        public int ArchivePage { get; set; }
        public int ProjectionIntervalMs { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Io
    {
        public ulong ReadCount, WriteCount, OtherCount, ReadBytes, WriteBytes, OtherBytes;
    }
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, out Io io);

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
            PagefileUsage, PeakPagefileUsage, Private;
    }
    [DllImport("psapi", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref Memory value, uint length);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long created, out long ended, out long kernel, out long user);
    private static readonly uint MemorySize = (uint)Marshal.SizeOf(typeof(Memory));
    private static Memory GetMemory()
    {
        var value = new Memory {Size = MemorySize};
        if (!GetProcessMemoryInfo(Self, ref value, MemorySize)) throw new System.ComponentModel.Win32Exception();
        return value;
    }

    private sealed class Mark
    {
        internal Io Io;
        internal long Ticks, Private, Resident;
        internal Mark()
        {
            long created, ended, kernel, user;
            if (!GetProcessTimes(Self, out created, out ended, out kernel, out user)) throw new System.ComponentModel.Win32Exception();
            Ticks = kernel + user;
            Memory value = GetMemory();
            Private = (long)value.Private.ToUInt64();
            Resident = (long)value.WorkingSet.ToUInt64();
            if (!GetProcessIoCounters(Self, out Io)) throw new System.ComponentModel.Win32Exception();
        }
    }

    private static object Field(object value, string name)
    {
        if (value == null) return null;
        FieldInfo field = value.GetType().GetField(name, Flags);
        if (field == null) throw new MissingFieldException(value.GetType().Name, name);
        return field.GetValue(value);
    }
    private static long Number(object value, string name)
    {
        object field = Field(value, name);
        return field == null ? -1 : Convert.ToInt64(field);
    }
    private static object Session(string id)
    {
        var items = (Array)Field(frame, "Sessions");
        if (items != null) foreach (var item in items) if ((string)Field(item, "Id") == id) return item;
        return null;
    }
    private static bool Loaded(object session)
    {
        return session != null && (bool)Field(session, "Loaded");
    }
    private static bool Complete(Demand command, long startRevision)
    {
        if (command.NeedRevision && Number(frame, "Revision") <= startRevision) return false;
        if ((bool)Field(frame, "ReaderStopped")) throw new InvalidOperationException("Reader stopped.");
        if ((bool)Field(frame, "Scanning")) return false;
        object session = Session(command.Id);
        if (!Loaded(session) || Number(session, "Requests") != command.Requests ||
            Number(Field(session, "Total"), "Output") != command.Output) return false;
        if (command.Unread != null && Loaded(Session(command.Unread)))
            throw new InvalidOperationException("Unrelated rollout was loaded.");
        if (command.Children != null)
            foreach (string id in command.Children) if (Loaded(Session(id)) != (hover != null)) return false;
        if (hover != null && command.ChildOutputs != null)
            foreach (var expected in command.ChildOutputs)
                if (Number(Field(Session(expected.Key), "Total"), "Output") != expected.Value) return false;
        return command.Child == null || hover == null ||
            Number(Field(Session(command.Child), "Total"), "Output") == command.ChildOutput;
    }
    private static double MiB(long value) { return Math.Round(value / 1048576.0, 3); }
    private static object Run(Demand command)
    {
        long revision = Number(frame, "Revision");
        long initialBytes = Math.Max(0, Number(frame, "BytesRead"));
        var start = new Mark();
        long peakPrivate = start.Private, peakResident = start.Resident;
        double began = Clock.Elapsed.TotalMilliseconds;
        ready.Set();
        object selected = null;
        object projectedFrame = null;
        double nextProjection = 0;
        int scheduledProjections = 0;
        do
        {
            frame = read.Invoke(observation, new object[] {command.Id});
            Memory memory = GetMemory();
            peakPrivate = Math.Max(peakPrivate, (long)memory.Private.ToUInt64());
            peakResident = Math.Max(peakResident, (long)memory.WorkingSet.ToUInt64());
            double elapsed = Clock.Elapsed.TotalMilliseconds - began;
            if (command.ProjectionIntervalMs > 0 && elapsed >= nextProjection)
            {
                nextProjection = elapsed + command.ProjectionIntervalMs;
                object current = Session(command.Id);
                if (Loaded(current) && projectedFrame != frame)
                {
                    object card = project.Invoke(null, new object[] {current});
                    if (hover != null) hover.Invoke(null, new object[] {frame, current, card});
                    projectedFrame = frame;
                    scheduledProjections++;
                }
            }
            if (elapsed >= command.HoldMs && Complete(command, revision))
            {
                selected = Session(command.Id);
                break;
            }
            if (elapsed >= 50000)
            {
                int childCount = 0;
                if (command.Children != null)
                    foreach (string id in command.Children) if (Loaded(Session(id))) childCount++;
                object observed = Session(command.Id);
                throw new InvalidOperationException("Timeout in " + command.Phase + " (calls=" + Number(observed, "Requests") +
                    ", output=" + Number(Field(observed, "Total"), "Output") + ", loaded children=" + childCount +
                    ", failures=" + Number(frame, "Failures") + ", bytes=" + Number(frame, "BytesRead") + ").");
            }
            Thread.Sleep(command.HoldMs >= 3000 ? 180 : 40);
        } while (true);
        int hovers = Math.Max(1, command.HoverCalls);
        for (int i = 0; i < hovers; i++)
        {
            object card = project.Invoke(null, new object[] {selected});
            if (Number(card, "TotalOutput") != command.Output)
                throw new InvalidOperationException("Current conversation hover card mismatch.");
            if (hover != null)
            {
                hover.Invoke(null, new object[] {frame, selected, card});
                if (Field(card, "Reasoning") == null) throw new InvalidOperationException("Missing reasoning hover.");
            }
        }
        int reports = details == null ? 0 : command.DetailCalls;
        for (int i = 0; i < reports; i++)
        {
            object report = details.Invoke(null, new object[] {frame, selected, DateTime.UtcNow});
            if (report == null) throw new InvalidOperationException("Details view missing.");
            object scope = Field(report, "All");
            if (scope.GetType().GetProperty("Overview", Flags).GetValue(scope, null) == null)
                throw new InvalidOperationException("Details overview page missing.");
        }
        int? manualRows = null;
        if (command.Archive)
        {
            if (!(bool)archiveAllowed.Invoke(null, new object[] {frame, selected, command.Id}))
                throw new InvalidOperationException("Active synthetic thread is not an available history source.");
            object replay = observation.GetType().GetProperty("ArchiveReader", Flags).GetValue(observation, null);
            object[] args = { frame, selected, DateTime.UtcNow, null, IntPtr.Zero, "synthetic-row", 1L, replay };
            var stampSource = observation.GetType().GetProperty("ArchiveStamp", Flags);
            if (stampSource != null)
            {
                if (Field(selected, "ArchiveIdentity") == null)
                    throw new InvalidOperationException("Selected synthetic file has no verified identity.");
                Array.Resize(ref args, 9);
                args[8] = stampSource.GetValue(observation, null);
                if (args[8] == null) throw new InvalidOperationException("Missing archive identity provider.");
            }
            object binding = Activator.CreateInstance(bindingType, Flags, null, args, null);
            object page = archiveRead.Invoke(archive, new object[] {
                binding, selected, true, (long)command.ArchivePage, CancellationToken.None});
            object rows = Field(Field(page, "Table"), "Rows");
            manualRows = ((System.Collections.ICollection)rows).Count;
            if (Number(page, "Index") != command.ArchivePage || Number(page, "Pages") != 1 + (command.Requests - 1) / 40 ||
                manualRows != Math.Min(40, command.Requests - (long)command.ArchivePage * 40))
                throw new InvalidOperationException("History page mismatch in " + command.Phase + ".");
        }
        double ended = Clock.Elapsed.TotalMilliseconds;
        var end = new Mark();
        int? verifiedChildren = null;
        long? childReasoning = null;
        if (command.Children != null && familyReport != null)
        {
            object report = familyReport.Invoke(null, new object[] {frame, selected, Field(selected, "CurrentTurn")});
            object combined = Field(report, "SessionChildren");
            verifiedChildren = ((Array)Field(report, "Members")).Length;
            childReasoning = Number(Field(combined, "Usage"), "Reasoning");
            if (verifiedChildren != command.Children.Length || Number(combined, "ConfirmedRequests") != command.ChildrenRequests ||
                childReasoning != 7L * command.ChildrenRequests || (bool)Field(report, "SessionPartial"))
                throw new InvalidOperationException("Family receipt mismatch in " + command.Phase + " (members=" + verifiedChildren +
                    ", requests=" + Number(combined, "ConfirmedRequests") + ", reasoning=" + childReasoning + ", partial=" +
                    Field(report, "SessionPartial") + ").");
        }
        long payload = Number(frame, "BytesRead");
        int loaded = 0;
        foreach (var item in (Array)Field(frame, "Sessions")) if (Loaded(item)) loaded++;
        return new { phase = command.Phase, wallMs = Math.Round(ended - began, 2),
            cpuMs = (end.Ticks - start.Ticks) / 10000.0, privatePeakSampledMiB = MiB(Math.Max(peakPrivate, end.Private)),
            privateEndMiB = MiB(end.Private), workingSetPeakSampledMiB = MiB(Math.Max(peakResident, end.Resident)),
            workingSetEndMiB = MiB(end.Resident), processReadBytes = end.Io.ReadBytes - start.Io.ReadBytes,
            processWriteBytes = end.Io.WriteBytes - start.Io.WriteBytes, processReadOps = end.Io.ReadCount - start.Io.ReadCount,
            processWriteOps = end.Io.WriteCount - start.Io.WriteCount, payloadBytesRead = payload - initialBytes,
            payloadTotal = payload, loaded, files = Number(frame, "FilesDiscovered"), failures = Number(frame, "Failures"),
            cardCalls = hovers, detailCalls = reports, manualRows, scheduledProjections, verifiedChildren, childReasoning };
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3) throw new ArgumentException("Supply release exe, generated home and readiness event.");
            string home = Path.GetFullPath(args[1]);
            if (Path.GetFullPath(Environment.GetEnvironmentVariable("CODEX_HOME") ?? ".") != home ||
                !File.Exists(Path.Combine(home, ".synthetic-nearstats-benchmark")))
                throw new InvalidOperationException("Only replay.py's generated home is permitted.");
            Assembly product = Assembly.LoadFrom(Path.GetFullPath(args[0]));
            Type source = product.GetType("DesktopMonitor.Nearby.ObservationInputs", true);
            observation = Activator.CreateInstance(source, Flags, null, new object[] {home}, null);
            read = source.GetMethod("ReadSession", Flags);
            project = product.GetType("DesktopMonitor.Nearby.Projection", true).GetMethod("From", Flags);
            Type reason = product.GetType("DesktopMonitor.Nearby.ReasoningProjection");
            if (reason != null)
            {
                hover = reason.GetMethod("Hover", Flags);
                details = reason.GetMethod("Details", Flags);
                familyReport = product.GetType("DesktopMonitor.AgentReasoning", true).GetMethod("Build", Flags);
                archiveAllowed = reason.GetMethod("CanReadArchive", Flags);
                Type archiveType = product.GetType("DesktopMonitor.Nearby.ReasoningArchive", true);
                bindingType = product.GetType("DesktopMonitor.Nearby.ReasoningBinding", true);
                archive = Activator.CreateInstance(archiveType, true);
                archiveRead = archiveType.GetMethod("Read", Flags);
                if (hover == null || details == null || familyReport == null) throw new MissingMethodException("Reasoning projection missing.");
            }
            ready = EventWaitHandle.OpenExisting(args[2]);
            Console.WriteLine(Json.Serialize(new { version = product.GetName().Version.ToString(), reasoningProjection = reason != null }));
            string line;
            while ((line = Console.ReadLine()) != null)
                Console.WriteLine(Json.Serialize(Run(Json.Deserialize<Demand>(line))));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
        finally
        {
            if (ready != null) ready.Dispose();
            if (observation != null) ((IDisposable)observation).Dispose();
        }
    }
}
