using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DesktopMonitor.Nearby;

internal static class JournalChecks
{
    private const string Version = "26.1120.6357.0", NewVersion = "26.1202.1.0";
    private static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "journal-fixtures");
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static int checks;

    private static string Location(string name)
    {
        string parent = Path.Combine(Root, name);
        Directory.CreateDirectory(parent);
        return Path.Combine(parent, "diagnostics");
    }

    private static string Current(string path) { return Path.Combine(path, CompatibilityJournal.CurrentFile); }
    private static string Previous(string path) { return Path.Combine(path, CompatibilityJournal.PreviousFile); }
    private static CompatibilityJournal Journal(string path) { return new CompatibilityJournal(path, 10, 30, 100, 400); }

    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        checks++;
    }

    private static void Wait(Func<bool> ok, string label)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 6000)
        {
            if (ok()) { checks++; return; }
            Thread.Sleep(10);
        }
        throw new InvalidOperationException(label);
    }

    private static string Body(string name)
    {
        if (!File.Exists(name)) return "";
        using (var f = new FileStream(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var r = new StreamReader(f, Utf8)) return r.ReadToEnd();
    }

    private static Dictionary<string, string>[] Rows(string file)
    {
        return Body(file).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => Json.Deserialize<Dictionary<string, string>>(x)).ToArray();
    }

    private static bool Has(string file, string area, string reason, string result)
    {
        try { return Rows(file).Any(x => x["area"] == area && x["finding"] == reason && x["result"] == result); }
        catch (IOException) { return false; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static void PrivacyAndTransitions()
    {
        string dir = Location("privacy"), file = Current(dir);
        using (var journal = Journal(dir))
        {
            journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Probe);
            journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Available);
            journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Available);
            Wait(() => Has(file, "Surface", "Available", "available"), "initial events were not written");
            int attempts = journal.Attempts;
            long length = new FileInfo(file).Length;
            for (int i = 0; i < 20000; i++)
            {
                journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Probe);
                journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Available);
                journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Available);
                journal.Record(Version, (CompatibilityArea)(-1), CompatibilityFinding.ProviderUnavailable);
                journal.Record(Version, CompatibilityArea.Surface, (CompatibilityFinding)999);
                journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Probe);
            }
            Thread.Sleep(75);
            Check(journal.Attempts == attempts && length == new FileInfo(file).Length, "stable samples or undefined enums touched storage");
            journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.NoContextRing);
            Wait(() => Has(file, "Surface", "NoContextRing", "unavailable"), "actual failure missing");
            journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Waiting);
            journal.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Available);
            string[] secrets = { @"C:\account-SENSITIVE\thread-SECRET", "SENSITIVE\n\"record\":\"FORGED", "A0B1-SECRET", "26.０.1.0",
                "65536.1.2.3", "01.2.3.4", "1.2.3", "1.2.3.4.5", "1.2.3.4\n", "1.2.3.4 ", "", null, new string('X', 14000) };
            foreach (string input in secrets) journal.Record(input, CompatibilityArea.TokenFields, CompatibilityFinding.InvalidFields);
            journal.Record("65535.65535.65535.65535", CompatibilityArea.Host, CompatibilityFinding.Probe);
            Wait(() => Has(file, "Surface", "Available", "recovered") && Has(file, "TokenFields", "InvalidFields", "unavailable"),
                "recovery or redacted field diagnostics missing");
        }
        var rows = Rows(file);
        string[] fields = { "area", "codexVersion", "finding", "result", "utc" };
        Check(rows.All(x => x.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(fields)), "persistent schema includes unapproved fields");
        Check(rows.All(x => x["codexVersion"] == Version || x["codexVersion"] == "unknown" || x["codexVersion"] == "65535.65535.65535.65535"),
            "a noncanonical version survived");
        Check(rows.Count(x => x["codexVersion"] == "unknown") == 1 && rows.Count(x => x["codexVersion"] == "65535.65535.65535.65535") == 1,
            "version canonicalization or duplicate suppression failed");
        Check(!Body(file).Contains("SECRET") && !Body(file).Contains("SENSITIVE") && !Body(file).Contains("FORGED") && Directory.GetFiles(dir).Length == 1,
            "free-form input persisted or redundant file created");
        string first = Body(file);
        using (var reopened = Journal(dir))
        {
            reopened.Record(Version, CompatibilityArea.Surface, CompatibilityFinding.Available);
            reopened.Record("invalid", CompatibilityArea.TokenFields, CompatibilityFinding.InvalidFields);
        }
        Check(Body(file) == first, "a restart duplicated unchanged outcomes");
        using (var reopened = Journal(dir))
        {
            reopened.Record("invalid", CompatibilityArea.TokenFields, CompatibilityFinding.Available);
            reopened.Record(NewVersion, CompatibilityArea.Host, CompatibilityFinding.Probe);
            reopened.Record(NewVersion, CompatibilityArea.Surface, CompatibilityFinding.Available);
        }
        Check(Has(file, "TokenFields", "Available", "recovered"), "recovery across restart missing");
        Check(Rows(file).Where(x => x["codexVersion"] == NewVersion).Select(x => x["result"]).SequenceEqual(new[] { "observed", "available" }),
            "new version was classified as faulty");
    }

    private static void BackoffAndRepair()
    {
        string dir = Location("retry"), file = Current(dir);
        Directory.CreateDirectory(dir);
        using (var journal = new CompatibilityJournal(dir, 10, 1000, 150, 600))
        {
            using (var locked = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
            {
                journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.FocusRisk);
                Wait(() => journal.Attempts > 0, "first attempt missing");
                var watch = Stopwatch.StartNew();
                int calls = 0;
                while (watch.ElapsedMilliseconds < 400)
                {
                    journal.Record(Version, CompatibilityArea.Interaction,
                        (calls++ & 1) == 0 ? CompatibilityFinding.Available : CompatibilityFinding.HitTestFailed);
                }
                journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Available);
                Check(calls > 1000 && journal.Attempts <= 3 && locked.Length == 0, "hot calls blocked, wrote while locked or retried without backoff");
            }
            Wait(() => Has(file, "Interaction", "Available", "recovered"), "pending transition did not recover when storage returned");
            Check(Has(file, "Interaction", "FocusRisk", "unavailable") && Rows(file).Length <= 3, "throttling lost first failure or exceeded bounded pending history");
            int settled = journal.Attempts;
            for (int i = 0; i < 20000; i++) journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Available);
            Thread.Sleep(100);
            Check(journal.Attempts == settled, "a steady recovery retried storage");
        }
        File.AppendAllText(file, "{\"utc\":\"2026-", Utf8);
        using (var journal = Journal(dir)) journal.Record(Version, CompatibilityArea.Overlay, CompatibilityFinding.PlacementUnavailable);
        Check(Has(file, "Overlay", "PlacementUnavailable", "unavailable") && Body(file).EndsWith("\n", StringComparison.Ordinal),
            "incomplete final append was not repaired");
        File.AppendAllText(file, "{\"utc\":\"2026-01-01T00:00:00Z\",\"codexVersion\":\"26.1120.6357.0\",\"area\":\"Thread\",\"finding\":\"Unverified\",\"result\":\"unavailable\"}", Utf8);
        using (var journal = Journal(dir)) journal.Record(Version, CompatibilityArea.Thread, CompatibilityFinding.Available);
        Check(Has(file, "Thread", "Unverified", "unavailable") && Has(file, "Thread", "Available", "recovered"),
            "a complete final record without a separator was discarded");
        string frozen = Body(file);
        File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
        try
        {
            using (var journal = Journal(dir))
            {
                journal.Record(Version, CompatibilityArea.Overlay, CompatibilityFinding.Available);
                Wait(() => journal.Attempts > 0, "read-only test did not run");
                Thread.Sleep(50);
                Check(Body(file) == frozen, "read-only endpoint changed");
            }
        }
        finally { File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly); }
    }

    private static void WritableChatter()
    {
        string dir = Location("chatter"), file = Current(dir);
        using (var journal = new CompatibilityJournal(dir, 30, 140, 500, 1000))
        {
            journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Available);
            journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.FocusRisk);
            journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Waiting);
            journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.SourceChanged);
            journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Available);
            Wait(() => Has(file, "Interaction", "FocusRisk", "unavailable") && Has(file, "Interaction", "Available", "recovered"),
                "normal intermediate states displaced the causal failure");
            int first = journal.Attempts;
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 420)
            {
                journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.HitTestFailed);
                journal.Record(Version, CompatibilityArea.Interaction, CompatibilityFinding.Available);
                Thread.Sleep(1);
            }
            Check(journal.Attempts - first >= 1 && journal.Attempts - first <= 1 + elapsed.ElapsedMilliseconds / 140,
                "persistent state chatter exceeded the successful write rate");
        }
        Check(Has(file, "Interaction", "HitTestFailed", "unavailable") && Rows(file).Length <= 18,
            "successful writes did not preserve bounded outcome history");
    }

    private static string Seed(bool alternate)
    {
        const string prefix = "{\"utc\":\"2026-01-01T00:00:00Z\",\"codexVersion\":\"26.1120.6357.0\",\"area\":\"Surface\",\"finding\":\"";
        string a = prefix + "NoComposer\",\"result\":\"unavailable\"}\n";
        string b = prefix + "Available\",\"result\":\"recovered\"}\n";
        var result = new StringBuilder();
        while (true)
        {
            string row = alternate ? a : b;
            if (result.Length + row.Length > CompatibilityJournal.FileLimit) return result.ToString();
            result.Append(row);
            alternate = !alternate;
        }
    }

    private static void Rotation()
    {
        string dir = Location("rotation"), file = Current(dir), prev = Previous(dir);
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 3; i++)
        {
            string seed = Seed(i % 2 == 0);
            File.WriteAllText(file, seed, Utf8);
            using (var journal = Journal(dir))
            {
                string v = "1.2.3." + i;
                journal.Record(v, CompatibilityArea.Host, CompatibilityFinding.Probe);
                journal.Record(v, CompatibilityArea.TokenFields, CompatibilityFinding.MissingFields);
            }
            Check(Body(prev) == seed && Rows(file).Length == 2, "rotation lost or duplicated a segment");
            var files = new DirectoryInfo(dir).GetFiles();
            Check(files.Length == 2 && files.All(f => f.Length <= CompatibilityJournal.FileLimit) &&
                files.Sum(f => f.Length) <= 2L * CompatibilityJournal.FileLimit, "disk bound exceeded");
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string target, IntPtr security);

    private static void Destinations()
    {
        string target = Path.Combine(Root, "link-target");
        const string marker = "unrelated file must survive";
        string witness = Path.Combine(target, "owned-fixture.txt");
        File.WriteAllText(witness, marker, Utf8);
        foreach (string endpoint in new[] { CompatibilityJournal.CurrentFile, CompatibilityJournal.PreviousFile })
        {
            string dir = Location("hard-link-" + endpoint);
            Directory.CreateDirectory(dir);
            Check(CreateHardLinkW(Path.Combine(dir, endpoint), witness, IntPtr.Zero), "could not create an NTFS hard-link fixture");
            using (var journal = Journal(dir)) journal.Record(Version, CompatibilityArea.Overlay, CompatibilityFinding.RenderFailed);
            Check(Body(witness) == marker && (endpoint == CompatibilityJournal.CurrentFile || String.IsNullOrEmpty(Body(Current(dir)))),
                "a linked endpoint or an unrelated file was written");
        }
        foreach (string name in new[] { "junction-leaf", "junction-parent", "junction-file" })
        {
            string requested = Path.Combine(Root, name, "diagnostics");
            using (var journal = Journal(requested)) journal.Record(Version, CompatibilityArea.Overlay, CompatibilityFinding.RenderFailed);
            Check(Directory.GetFileSystemEntries(target).Length == 1 && Body(witness) == marker, "a reparse point redirected a write");
        }
        string denied = Path.Combine(Root, "ordinary", "other");
        foreach (string path in new[] { @"\\journal-fixture.invalid\share\diagnostics", denied, Location("normal") + ":ads",
            Path.Combine(Root, "other", "..", "normal", "diagnostics"), Path.Combine(Root, ".codex", "diagnostics") })
        {
            using (var journal = Journal(path))
            {
                journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Probe);
                journal.Dispose();
                journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Available);
                Check(journal.Attempts == 0, "an unauthorized path scheduled I/O");
            }
        }
        Check(!Directory.Exists(denied) && !Directory.Exists(Path.Combine(Root, "normal", "diagnostics")), "unauthorized destination was created");
        foreach (string contents in new[] { marker, new string('p', CompatibilityJournal.FileLimit + 1),
            "{\"utc\":\"another application's content", "{\"utc\":\"2026-01-01T00:00:00Z\",\"account\":\"private\"}",
            "{\"utc\":\"2026-01-01T00:00:00Z\",\"codexVersion\":\"26.1.2.3\",\"area\":\"PrivateArea" })
        {
            string dir = Location("preexisting-" + contents.Length);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Current(dir), contents, Utf8);
            using (var journal = Journal(dir)) journal.Record(Version, CompatibilityArea.Thread, CompatibilityFinding.Unverified);
            Check(Body(Current(dir)) == contents && !File.Exists(Previous(dir)), "unrecognized data was overwritten or copied");
        }
    }

    private static int Worker(string areaName)
    {
        string dir = Location("shared");
        var area = (CompatibilityArea)Enum.Parse(typeof(CompatibilityArea), areaName);
        using (var journal = Journal(dir))
        {
            journal.Record(Version, CompatibilityArea.Host, CompatibilityFinding.Probe);
            journal.Record(Version, area, CompatibilityFinding.Available);
            Wait(() => Has(Current(dir), areaName, "Available", "available"), "child writer could not complete");
        }
        return 0;
    }

    private static void Processes()
    {
        string[] areas = { "Surface", "Thread", "SessionLog", "TokenFields", "Overlay", "Interaction" };
        var children = new List<Process>();
        try
        {
            foreach (string area in areas)
            {
                var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--writer " + area);
                info.UseShellExecute = false; info.CreateNoWindow = true;
                children.Add(Process.Start(info));
            }
            foreach (var process in children) Check(process.WaitForExit(8000) && process.ExitCode == 0, "a concurrent writer failed");
        }
        finally { foreach (var process in children) process.Dispose(); }
        var rows = Rows(Current(Location("shared")));
        Check(rows.Count(x => x["finding"] == "Probe") == 1 && rows.Length == areas.Length + 1 &&
            areas.All(area => rows.Any(x => x["area"] == area && x["result"] == "available")),
            "multi-process storage duplicated or lost an event");
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "--writer") return Worker(args[1]);
            PrivacyAndTransitions();
            BackoffAndRepair();
            WritableChatter();
            Rotation();
            Destinations();
            Processes();
            Console.WriteLine("Local compatibility journal passed " + checks + " checks. Includes six concurrent writers.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
