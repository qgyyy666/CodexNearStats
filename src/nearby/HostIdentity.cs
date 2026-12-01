using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Xml;
using Microsoft.Win32.SafeHandles;

namespace DesktopMonitor.Nearby
{
    internal sealed class HostProcess
    {
        internal int Pid;
        internal DateTime Started;
        internal string Package, Version, Image;
    }

    internal static class HostIdentity
    {
        internal const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
        internal const string AppId = Family + "!App";
        internal const int NoApplication = 15703;
        private const string PackageName = "OpenAI.Codex", PublisherId = "2p2nqsd0c76g0";
        private static readonly object cacheLock = new object();
        private static string cachedPackage, cachedRoot, cachedEntry;
        private static volatile string observedVersion;
        private static volatile FamilyPresence observedFamily;
        // Diagnostic evidence only. It does not establish a GUI image, HWND, or permission to draw.
        internal static string LastObservedVersion { get { return observedVersion; } }

        private sealed class FamilyPresence
        {
            internal readonly int Pid;
            internal readonly DateTime Started;
            internal FamilyPresence(int pid, DateTime started) { Pid = pid; Started = started; }
        }

        internal static bool ObservedFamilyStillAlive()
        {
            var observation = observedFamily;
            return observation != null && SameLiveGeneration(observation.Pid, observation.Started);
        }

        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern ProcessHandle OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int GetPackageFamilyName(ProcessHandle process, ref uint size, StringBuilder value);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int GetPackageFullName(ProcessHandle process, ref uint size, StringBuilder value);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int GetApplicationUserModelId(ProcessHandle process, ref uint size, StringBuilder value);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        private static extern int GetPackagePathByFullName(string package, ref uint size, StringBuilder value);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        private static extern bool QueryFullProcessImageNameW(ProcessHandle process, uint flags, StringBuilder value, ref uint size);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetProcessTimes(ProcessHandle process, out long born, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing, IntPtr security,
            uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out ObjectId value, uint size);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern uint GetFileType(SafeFileHandle file);

        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectId
        {
            internal ulong VolumeSerial, Low, High;
        }

        private sealed class ProcessHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public ProcessHandle() : base(true) { }
            protected override bool ReleaseHandle() { return CloseHandle(handle); }
        }

        private static bool Equal(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string PackageVersion(string family, string fullName)
        {
            if (!Equal(Family, family) || String.IsNullOrEmpty(fullName)) return null;
            string[] parts = fullName.Split('_');
            if (parts.Length != 5 || !Equal(parts[0], PackageName) || !Equal(parts[4], PublisherId) ||
                parts[2].Length == 0) return null;
            string[] numbers = parts[1].Split('.');
            if (numbers.Length != 4) return null;
            foreach (string n in numbers)
            {
                ushort component;
                if (!UInt16.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out component) ||
                    n != component.ToString(CultureInfo.InvariantCulture)) return null;
            }
            return parts[1];
        }

        // Manifest paths may use either slash. Accept only ordinary relative components.
        private static string RelativeEntry(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            string entry = value.Replace('/', '\\');
            foreach (string part in entry.Split('\\'))
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) ||
                    part.EndsWith(" ", StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            return entry.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? entry : null;
        }

        private static string DrivePath(string value)
        {
            if (String.IsNullOrEmpty(value)) return null;
            if (value.StartsWith(@"\\?\", StringComparison.Ordinal)) value = value.Substring(4);
            if (value.Length < 3 || !Char.IsLetter(value[0]) || value[1] != ':' || value[2] != '\\') return null;
            if (value.IndexOf(':', 2) >= 0 || value.IndexOf('/') >= 0) return null;
            // These strings come from the OS. Reject traversal rather than folding it into a trusted path.
            foreach (string part in value.Substring(3).Split('\\'))
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) ||
                    part.EndsWith(" ", StringComparison.Ordinal) || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            return value;
        }

        internal static bool TryMatch(string family, string fullName, int aumidStatus, string aumid,
            string registeredRoot, string registeredExecutable, string actualImage, out string version)
        {
            return TryMatchRegistered(family, fullName, aumidStatus, aumid, registeredRoot, registeredExecutable,
                actualImage, null, out version);
        }

        internal static bool TryMatchRegistered(string family, string fullName, int aumidStatus, string aumid,
            string registeredRoot, string registeredExecutable, string actualImage,
            Func<string, string, bool, bool> sameObject, out string version)
        {
            version = null;
            string parsed = PackageVersion(family, fullName);
            if (parsed == null || !(aumidStatus == 0 && Equal(AppId, aumid) ||
                aumidStatus == NoApplication && String.IsNullOrEmpty(aumid))) return false;
            string root = DrivePath(registeredRoot), entry = RelativeEntry(registeredExecutable), image = DrivePath(actualImage);
            if (root == null || entry == null || image == null) return false;
            string registeredImage = Path.Combine(root, entry);
            if (!Equal(registeredImage, image))
            {
                // Store volume moves can expose a registration alias and a different physical DOS path.
                // A same-name copy or a single hard-linked executable elsewhere is insufficient.
                string suffix = "\\" + entry;
                if (sameObject == null || !image.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return false;
                string imageRoot = DrivePath(image.Substring(0, image.Length - suffix.Length));
                if (imageRoot == null || !sameObject(root, imageRoot, true) || !sameObject(registeredImage, image, false)) return false;
            }
            version = parsed;
            return true;
        }

        internal static bool SameRegisteredObject(string first, string second, bool directory)
        {
            const FileShare sharing = FileShare.ReadWrite | FileShare.Delete;
            uint flags = directory ? 0x02000000u : 0u;
            using (var a = CreateFileW(first, 0x80, sharing, IntPtr.Zero, 3, flags, IntPtr.Zero))
            using (var b = CreateFileW(second, 0x80, sharing, IntPtr.Zero, 3, flags, IntPtr.Zero))
            {
                if (a.IsInvalid || b.IsInvalid || GetFileType(a) != 1 || GetFileType(b) != 1) return false;
                ObjectId x, y; uint size = (uint)Marshal.SizeOf(typeof(ObjectId));
                // FILE_ID_INFO includes the volume and the full 128-bit file ID, including for directory objects.
                return GetFileInformationByHandleEx(a, 18, out x, size) && GetFileInformationByHandleEx(b, 18, out y, size) &&
                    (x.Low != 0 || x.High != 0) && x.VolumeSerial == y.VolumeSerial && x.Low == y.Low && x.High == y.High;
            }
        }

        // The inspected XML is the system-resolved registered package manifest, never a path supplied by a process.
        internal static string ManifestEntry(Stream stream, string version)
        {
            const string foundation = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = 2 * 1024 * 1024, IgnoreWhitespace = true };
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(stream, settings)) doc.Load(reader);
            var manager = new XmlNamespaceManager(doc.NameTable);
            manager.AddNamespace("p", foundation);
            var identity = doc.SelectNodes("/p:Package/p:Identity", manager);
            var apps = doc.SelectNodes("/p:Package/p:Applications/p:Application[@Id='App']", manager);
            if (identity.Count != 1 || apps.Count != 1) return null;
            var id = (XmlElement)identity[0];
            if (!Equal(id.GetAttribute("Name"), PackageName) || id.GetAttribute("Version") != version ||
                String.IsNullOrWhiteSpace(id.GetAttribute("Publisher"))) return null;
            return RelativeEntry(((XmlElement)apps[0]).GetAttribute("Executable"));
        }

        private static string RegisteredEntry(string package, string root, string version)
        {
            root = DrivePath(root);
            if (root == null) return null;
            lock (cacheLock)
            {
                if (Equal(package, cachedPackage) && Equal(root, cachedRoot)) return cachedEntry;
                string value;
                try
                {
                    using (var file = new FileStream(Path.Combine(root, "AppxManifest.xml"), FileMode.Open,
                        FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) value = ManifestEntry(file, version);
                }
                // An old entrypoint can become an ordinary helper inside a newer registration.
                // A familiar file cannot replace proof of the active App entrypoint.
                catch (UnauthorizedAccessException) { return null; }
                catch (SecurityException) { return null; }
                catch (IOException) { return null; }
                catch (XmlException) { return null; }
                if (value != null) { cachedPackage = package; cachedRoot = root; cachedEntry = value; }
                return value;
            }
        }

        // PROCESS_QUERY_LIMITED_INFORMATION suffices. No handle with memory access is opened.
        internal static HostProcess FromPid(int pid)
        {
            if (pid <= 0) return null;
            using (var process = OpenProcess(0x1000, false, pid))
            {
                if (process.IsInvalid) return null;
                var buffer = new StringBuilder(512);
                uint size = (uint)buffer.Capacity;
                if (GetPackageFamilyName(process, ref size, buffer) != 0 || !Equal(Family, buffer.ToString())) return null;
                buffer.Clear(); size = (uint)buffer.Capacity;
                if (GetPackageFullName(process, ref size, buffer) != 0) return null;
                string package = buffer.ToString(), version = PackageVersion(Family, package);
                if (version == null) return null;
                observedVersion = version;
                DateTime observedStart;
                if (!CreationTime(process, out observedStart)) return null;
                var previous = observedFamily;
                if (previous == null || previous.Pid != pid || previous.Started != observedStart)
                    observedFamily = new FamilyPresence(pid, observedStart);
                buffer.Clear(); size = (uint)buffer.Capacity;
                int idStatus = GetApplicationUserModelId(process, ref size, buffer);
                if (idStatus != 0 && idStatus != NoApplication) return null;
                string aumid = idStatus == 0 ? buffer.ToString() : null;
                if (idStatus == 0 && !Equal(AppId, aumid)) return null;

                // Query the application's active registration, including installs on other volumes.
                size = 0;
                if (GetPackagePathByFullName(package, ref size, null) != 122 || size < 4 || size > 32768) return null;
                var folder = new StringBuilder((int)size);
                if (GetPackagePathByFullName(package, ref size, folder) != 0) return null;
                string root = folder.ToString(), entry = RegisteredEntry(package, root, version);
                string image = ProcessImage(process);
                DateTime born;
                if (!TryMatchRegistered(Family, package, idStatus, aumid, root, entry, image, SameRegisteredObject, out version) ||
                    !CreationTime(process, out born) || born != observedStart) return null;
                return new HostProcess { Pid = pid, Started = born, Package = package, Version = version, Image = DrivePath(image) };
            }
        }

        private static string ProcessImage(ProcessHandle process)
        {
            var path = new StringBuilder(512);
            uint size = (uint)path.Capacity;
            if (QueryFullProcessImageNameW(process, 0, path, ref size)) return path.ToString();
            if (Marshal.GetLastWin32Error() != 122) return null;
            path = new StringBuilder(32768); size = (uint)path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString() : null;
        }

        private static bool CreationTime(ProcessHandle process, out DateTime started)
        {
            started = DateTime.MinValue;
            long born, exited, kernel, user;
            if (!GetProcessTimes(process, out born, out exited, out kernel, out user) || exited != 0 || born <= 0) return false;
            started = DateTime.FromFileTimeUtc(born);
            return true;
        }

        internal static bool IsAlive(HostProcess identity)
        {
            return identity != null && SameLiveGeneration(identity.Pid, identity.Started);
        }

        private static bool SameLiveGeneration(int pid, DateTime generation)
        {
            using (var process = OpenProcess(0x1000, false, pid))
            {
                DateTime started;
                return !process.IsInvalid && CreationTime(process, out started) && generation == started;
            }
        }
    }
}
