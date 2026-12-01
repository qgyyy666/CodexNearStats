using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DesktopMonitor
{
    // The worker exclusively owns file handles, parsers and catalog state. A UI read is one
    // volatile reference load. Watcher callbacks only enqueue paths, including both rename ends.
    internal sealed class MonitorService : IDisposable
    {
        private const int MaxSources = 32768, MaxTitles = 32768, MaxSignals = 2048;
        private const int MaxIdentityProbes = 128;
        private const int MaxWarmChildren = 16;
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly SessionData[] NoSessions = new SessionData[0];
        private static readonly RequestPoint[] NoSamples = new RequestPoint[0];
        private static readonly TurnPoint[] NoTurns = new TurnPoint[0];
        private static readonly CompactPoint[] NoCompacts = new CompactPoint[0];
        private static readonly ContextPoint[] NoContextHistory = new ContextPoint[0];
        private readonly object gate = new object();
        private readonly string configuredHome;
        private readonly byte[] block = new byte[128 * 1024];
        private Thread worker;
        private volatile bool stopping, pauseWanted;
        private volatile MonitorFrame frame = new MonitorFrame { Sessions = NoSessions, Note = "等待读取本地会话目录。" };
        private volatile Dictionary<string,string> routes = new Dictionary<string,string>(Names);
        // A requested detail archive must still have precisely one candidate in the last
        // successfully inventoried directory. The replay also verifies the actual file header.
        private volatile Dictionary<string,string> uniqueArchiveRoutes = new Dictionary<string,string>(Names);
        private HashSet<string> signals = new HashSet<string>(Names);
        private string requestedId;
        private bool newRequest, newHistory, clearWanted, overflow, restartWatchers;
        private int requestedDays, serial;

        private sealed class Source
        {
            internal RolloutName Name;
            internal string Id, Fault;
            internal long Length, Skipped;
            internal int Seen, Attempts;
            internal DateTime Written, Signaled, NextProbe, Retry;
            internal bool Dirty, Complete, Pending, Changed, Permanent, Detail, ExplicitHistory, Verified, HeaderOnly;
            internal LogFeed Feed;
            internal Reducer Reducer;
            internal SessionData Data, View;
            internal int ViewCopies;
            internal int LinkRevision;
            internal bool LinksDirty;
            internal SessionData Links;
            internal ReadFileStamp? CachedStamp;
        }

        private sealed class Title
        {
            internal string Text;
            internal DateTime? At;
        }

        private readonly Dictionary<string,Source> sources = new Dictionary<string,Source>(Names);
        private readonly Dictionary<string,Source> chosen = new Dictionary<string,Source>(Names);
        private readonly Dictionary<string,int> counts = new Dictionary<string,int>(Names);
        private readonly Dictionary<string,Title> titles = new Dictionary<string,Title>(Names);
        private readonly Dictionary<string,FileSystemWatcher> watches = new Dictionary<string,FileSystemWatcher>(Names);
        private readonly List<Source> live = new List<Source>();
        private readonly Queue<Source> historyQueue = new Queue<Source>();
        private readonly HashSet<string> identityAttempts = new HashSet<string>(Names);
        private HashSet<string> familyIds = new HashSet<string>(Names);
        private Dictionary<string,AgentLineage> conflictingCopies = new Dictionary<string,AgentLineage>(Names);
        private Source selectedSource, historySource;
        private string home, indexPath, selected;
        private LogFeed indexFeed;
        private IEnumerator<FileInfo> walk;
        private int scanGeneration, directoryErrors, indexSkipped, rr, historyDays;
        private bool homeOk, metadataComplete, inventoryLimited, titleLimited, indexError, watchDegraded;
        private bool paused, historyRequested, indexDirty, planDirty = true, changed = true;
        private DateTime nextScan, nextPlan, nextPublish, indexProbe, nextHistoryRetry = DateTime.MaxValue;
        private long bytesRead, revision;

        public MonitorService(string codexHome) { configuredHome = codexHome; }
        public MonitorFrame Frame { get { return frame; } }

        public void Start()
        {
            lock (gate)
            {
                if (worker != null || stopping) return;
                worker = new Thread(Run) { Name = "Codex 本地日志读取", IsBackground = true };
                worker.Start();
            }
        }

        public void Request(string sessionId)
        {
            string id = J.Id(sessionId);
            if (id == null) return;
            lock (gate)
            {
                if (stopping) return;
                requestedId = id; newRequest = true; Wake();
            }
        }

        public void RequestHistory(int days)
        {
            lock (gate)
            {
                if (stopping) return;
                requestedDays = Math.Max(0, days); clearWanted = false; newHistory = true; Wake();
            }
        }

        public void Refresh()
        {
            lock (gate)
            {
                if (stopping) return;
                overflow = true; Wake();
            }
        }

        public void ClearHistory()
        {
            lock (gate)
            {
                if (stopping) return;
                clearWanted = true; newHistory = true; Wake();
            }
        }

        public void SetPaused(bool value)
        {
            lock (gate)
            {
                if (stopping || pauseWanted == value) return;
                pauseWanted = value; Wake();
            }
        }

        // Caller runs this on its own background thread. Replay is a point-in-time prefix on
        // one independently validated handle. It never moves a live reader's offset.
        internal long ReplayHistory(string id, Reducer reducer, CancellationToken stop)
        { return ReplayHistory(id, reducer, stop, false); }

        // Explicit history navigation reads its own checked prefix even while live sampling is idle.
        internal long ReplaySelectedArchive(string id, Reducer reducer, CancellationToken stop)
        { return ReplayHistory(id, reducer, stop, true); }

        internal ReadFileStamp? CurrentArchiveStamp(string id)
        {
            string route; id=J.Id(id);
            if(stopping || id==null || !uniqueArchiveRoutes.TryGetValue(id,out route))return null;
            using(var file=ReadOnlyFiles.OpenRollout(home,route)){
                var stamp=ReadOnlyFiles.Stamp(file);string still;
                if(!uniqueArchiveRoutes.TryGetValue(id,out still) || !Names.Equals(route,still))return null;
                return stamp;
            }
        }

        private long ReplayHistory(string id, Reducer reducer, CancellationToken stop, bool explicitArchive)
        {
            id = J.Id(id);
            string path;
            if (id == null || reducer == null || !(explicitArchive?uniqueArchiveRoutes:routes).TryGetValue(id, out path))
                throw new IOException("此会话的本地文件尚未发现。");
            long skipped = 0;
            bool verified = false;
            Action checkStop = delegate {
                stop.ThrowIfCancellationRequested();
                if (stopping || (pauseWanted && !explicitArchive)) throw new OperationCanceledException("已停止读取。");
            };
            checkStop();
            RolloutName name;
            if (!ReadOnlyFiles.TryRollout(home, path, out name)) throw new IOException("文件不在会话目录内。");
            Action bad = delegate {
                if (!verified) throw new InvalidDataException("无法核验首条会话记录。");
                skipped++; reducer.UnreadableRow();
            };
            Action<string> row = delegate(string line) {
                checkStop();
                IDictionary<string,object> obj;
                try { obj = Json.Parse(line); }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; bad(); return; }
                if (obj == null) { bad(); return; }
                if (!verified)
                {
                    string actual = J.Str(obj, "type") == "session_meta" ? J.Id(J.Str(J.Obj(obj, "payload"), "id")) : null;
                    if (!String.Equals(actual, id, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("文件的实际会话身份已发生变化。");
                    verified = true;
                }
                try { reducer.Apply(obj); }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; bad(); }
            };
            using (FileStream raw = ReadOnlyFiles.OpenRollout(home, path))
            using (var lines = new JsonLines(row, bad, JsonLines.RolloutLimit))
            {
                ReadFileStamp start = ReadOnlyFiles.Stamp(raw);
                var buffer = new byte[128 * 1024];
                using (var prefix = new PrefixRead(raw, start.Length))
                using (Stream input = name.Compressed ? ZstdArchive.Open(prefix, true) : prefix)
                {
                    for (;;)
                    {
                        checkStop();
                        int n = input.Read(buffer, 0, buffer.Length);
                        if (n == 0) break;
                        lines.Push(buffer, n);
                    }
                    if (!verified) throw new InvalidDataException("无法核验首条会话记录。");
                    if (lines.Pending) bad();
                }
                checkStop();
                using (FileStream current = ReadOnlyFiles.OpenRollout(home, path))
                {
                    ReadFileStamp end = ReadOnlyFiles.Stamp(current);
                    if (!start.SameFile(end) || end.Length < start.Length ||
                        (end.Length == start.Length && end.Written != start.Written) ||
                        (name.Compressed && end.Length != start.Length))
                        throw new IOException("日志在回放期间已替换或改写。");
                }
            }
            string currentPath;
            if (!(explicitArchive?uniqueArchiveRoutes:routes).TryGetValue(id, out currentPath) || !Names.Equals(path, currentPath))
                throw new IOException("会话对应的文件已发生变化。");
            return skipped;
        }

        private void Wake() { unchecked { serial++; } Monitor.PulseAll(gate); }

        public void Dispose()
        {
            Thread thread;
            lock (gate)
            {
                if (stopping) return;
                stopping = true; thread = worker; Wake();
            }
            if (thread != null && thread != Thread.CurrentThread) thread.Join(750);
        }

        private void Signal(string path)
        {
            lock (gate)
            {
                if (stopping || pauseWanted) return;
                if (signals.Count < MaxSignals) signals.Add(path);
                else overflow = true;
                Wake();
            }
        }

        private void WatchError(object sender, ErrorEventArgs args)
        {
            lock (gate)
            {
                if (stopping) return;
                overflow = true; restartWatchers = true; Wake();
            }
        }

        private void AddWatch(string path, string filter, bool recursive)
        {
            if (watches.ContainsKey(path) || !ReadOnlyFiles.IsDirectory(path)) return;
            FileSystemWatcher watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path, filter);
                watcher.IncludeSubdirectories = recursive;
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite;
                watcher.InternalBufferSize = 16384;
                FileSystemEventHandler onChange = delegate(object o, FileSystemEventArgs e) { Signal(e.FullPath); };
                watcher.Created += onChange; watcher.Changed += onChange; watcher.Deleted += onChange;
                watcher.Renamed += delegate(object o, RenamedEventArgs e) { Signal(e.OldFullPath); Signal(e.FullPath); };
                watcher.Error += WatchError;
                watcher.EnableRaisingEvents = true;
                watches.Add(path, watcher);
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                if (watcher != null) watcher.Dispose();
                watchDegraded = true;
            }
        }

        private void CloseWatches()
        {
            foreach (FileSystemWatcher watcher in watches.Values) watcher.Dispose();
            watches.Clear();
        }

        private int Commands()
        {
            HashSet<string> changes;
            bool request, hist, clear, rescan, rebuild, pause;
            string id; int days, seenSerial;
            lock (gate)
            {
                changes = signals.Count > 0 ? signals : null;
                if (changes != null) signals = new HashSet<string>(Names);
                request = newRequest; id = requestedId; newRequest = false;
                hist = newHistory; days = requestedDays; clear = clearWanted; newHistory = false;
                rescan = overflow; rebuild = restartWatchers; overflow = false; restartWatchers = false;
                pause = pauseWanted; seenSerial = serial;
            }
            if (rebuild) { CloseWatches(); watchDegraded = true; }
            if (pause != paused)
            {
                paused = pause; changed = true; nextPublish = DateTime.MinValue;
                if (pause) CloseWatches();
                else
                {
                    nextScan = DateTime.MinValue; indexDirty = true;
                    foreach (Source s in live) s.Dirty = true;
                    if (selectedSource != null) selectedSource.Dirty = true;
                    planDirty = true;
                }
            }
            if (request)
            {
                if (selected != id) identityAttempts.Clear();
                selected = id;
                Source s;
                if (chosen.TryGetValue(id, out s))
                {
                    s.Dirty = true; s.Retry = DateTime.MinValue; s.Attempts = 0;
                    if (s.Fault != null) { s.Permanent = false; s.Fault = null; }
                    s.View = null;
                }
                planDirty = true; nextPlan = DateTime.MinValue; changed = true;
            }
            if (hist)
            {
                identityAttempts.Clear();
                historyRequested = !clear; historyDays = clear ? 0 : days;
                if (clear)
                {
                    foreach (Source s in sources.Values)
                    {
                        if (!s.ExplicitHistory) continue;
                        s.ExplicitHistory = false;
                        if (!live.Contains(s) && s != selectedSource) Forget(s);
                    }
                }
                else
                {
                    // Explicit retry can recover a formerly inaccessible file.
                    foreach (Source s in sources.Values)
                        if (s.Fault != null && InRange(s)) { s.Fault = null; s.Permanent = false; s.Retry = DateTime.MinValue; s.Attempts = 0; s.View = null; }
                    if (walk == null) nextScan = DateTime.MinValue;
                }
                historySource = null; historyQueue.Clear();
                planDirty = true; nextPlan = DateTime.MinValue; changed = true;
            }
            if (rescan)
            {
                nextScan = DateTime.MinValue; indexDirty = true;
                foreach (Source s in live) s.Dirty = true;
                if (selectedSource != null) selectedSource.Dirty = true;
            }
            if (!paused && homeOk && changes != null)
            {
                int processed = 0;
                foreach (string path in changes)
                {
                    if (++processed > 160) { nextScan = DateTime.MinValue; break; }
                    if (String.Equals(path, indexPath, StringComparison.OrdinalIgnoreCase)) indexDirty = true;
                    else Discover(path, null, true);
                }
            }
            return seenSerial;
        }

        private void StartWalk(DateTime now)
        {
            if (uniqueArchiveRoutes.Count > 0) uniqueArchiveRoutes = new Dictionary<string,string>(Names);
            homeOk = home != null && ReadOnlyFiles.IsDirectory(home);
            if (!homeOk)
            {
                CloseWatches();
                foreach (Source s in sources.Values) Forget(s);
                sources.Clear(); chosen.Clear(); counts.Clear(); routes = new Dictionary<string,string>(Names); ResetIndex();
                historySource = null; historyQueue.Clear(); live.Clear(); familyIds.Clear(); conflictingCopies.Clear(); selectedSource = null;
                metadataComplete = false; changed = true; nextScan = now.AddSeconds(5);
                return;
            }
            watchDegraded = false;
            AddWatch(home, "session_index.jsonl", false);
            string sessions = Path.Combine(home, "sessions");
            AddWatch(sessions, "rollout-*.jsonl*", true);
            AddWatch(Path.Combine(home, "archived_sessions"), "rollout-*.jsonl*", false);
            nextScan = watchDegraded || !watches.ContainsKey(sessions) ? now.AddSeconds(45) : now.AddMinutes(10);
            scanGeneration++;
            directoryErrors = 0; inventoryLimited = false;
            walk = ReadOnlyFiles.WalkMetadata(home, delegate { directoryErrors++; }).GetEnumerator();
            indexDirty = true;
        }

        private void ScanSlice()
        {
            if (walk == null) return;
            var time = Stopwatch.StartNew();
            for (int count = 0; count < 64 && time.ElapsedMilliseconds < 16; count++)
            {
                if (pauseWanted || stopping) return;
                if (walk.MoveNext())
                {
                    if (walk.Current != null) Discover(walk.Current.FullName, walk.Current, false);
                }
                else
                {
                    walk.Dispose(); walk = null;
                    // Keep last-known rows on a partial access failure. Never claim full coverage.
                    if (directoryErrors == 0)
                    {
                        foreach (Source missing in sources.Values.Where(s => s.Seen != scanGeneration).ToArray())
                            Remove(missing);
                    }
                    metadataComplete = true; changed = true; planDirty = true; nextPlan = DateTime.MinValue;
                    return;
                }
            }
        }

        private void Discover(string path, FileInfo enumerated, bool fromEvent)
        {
            RolloutName name;
            if (!ReadOnlyFiles.TryRollout(home, path, out name)) return;
            Source s; sources.TryGetValue(name.Path, out s);
            try
            {
                FileInfo info = enumerated ?? ReadOnlyFiles.Metadata(name.Path);
                long size = info.Length;
                DateTime write = info.LastWriteTimeUtc;
                if (s == null)
                {
                    if (sources.Count >= MaxSources)
                    { inventoryLimited = true; uniqueArchiveRoutes = new Dictionary<string,string>(Names); return; }
                    InvalidateArchive(name.Id);
                    s = new Source { Name = name, Id = name.Id, Written = write, Length = size, Dirty = true };
                    sources.Add(name.Path, s);
                    if (fromEvent) s.Signaled = DateTime.UtcNow;
                    changed = true; planDirty = true;
                }
                else
                {
                    bool changedMetadata = s.Length != size || s.Written != write;
                    if (!changedMetadata && s.Feed == null && (s.Complete || s.Verified) && s.CachedStamp.HasValue)
                    {
                        // A compressed/cold summary has no live cursor. An atomic replacement
                        // can preserve length and timestamps while monitoring was paused.
                        using (FileStream current = ReadOnlyFiles.OpenRollout(home, name.Path))
                        {
                            ReadFileStamp prior = s.CachedStamp.Value, next = ReadOnlyFiles.Stamp(current);
                            changedMetadata = !next.SameFile(prior) || next.Length != prior.Length || next.Written != prior.Written;
                        }
                    }
                    if (!changedMetadata && !fromEvent) { s.Seen = scanGeneration; return; }
                    s.Length = size; s.Written = write; s.Dirty = true;
                    s.Signaled = DateTime.UtcNow; s.Permanent = false; s.Retry = DateTime.MinValue; s.Attempts = 0;
                    if (s.Fault != null) { s.Fault = null; s.View = null; changed = true; }
                    // A previously reduced cold source must verify its checkpoint before counting
                    // again. Transient watcher noise alone is handled by the active cursor.
                    if (s.Feed == null && changedMetadata) { Forget(s); s.Verified = false; s.CachedStamp = null; }
                    planDirty = true;
                    if (changedMetadata) { changed = true; s.View = null; }
                }
                s.Seen = scanGeneration;
            }
            catch (FileNotFoundException) { if (s != null) Remove(s); }
            catch (DirectoryNotFoundException) { if (s != null) Remove(s); }
            catch (IOException)
            {
                if (s != null) { s.Seen = scanGeneration; MarkFault(s, "文件暂时不可读或路径不符合读取范围。", false); }
                else if (!fromEvent) directoryErrors++;
            }
            catch (UnauthorizedAccessException)
            {
                if (s != null) { s.Seen = scanGeneration; MarkFault(s, "当前账户无法读取此文件。", false); }
                else if (!fromEvent) directoryErrors++;
            }
        }

        private void Remove(Source s)
        {
            InvalidateArchive(s.Id);
            Forget(s); sources.Remove(s.Name.Path); changed = true; planDirty = true; nextPlan = DateTime.MinValue;
        }

        private void InvalidateArchive(string id)
        {
            var prior = uniqueArchiveRoutes;
            if (id == null || !prior.ContainsKey(id)) return;
            var next = new Dictionary<string,string>(prior, Names);
            next.Remove(id); uniqueArchiveRoutes = next;
        }

        private void ResetIndex()
        {
            if (indexFeed != null) indexFeed.Dispose();
            indexFeed = null; ClearTitles(); indexError = false;
        }

        private void ClearTitles()
        {
            if (titles.Count > 0 || indexSkipped > 0) changed = true;
            titles.Clear(); indexSkipped = 0; titleLimited = false;
        }

        private void IndexRow(string line)
        {
            IDictionary<string,object> obj;
            try { obj = Json.Parse(line); }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; indexSkipped++; changed = true; return; }
            string id = J.Id(J.Str(obj, "id"));
            string text = J.Str(obj, "thread_name");
            if (id == null || String.IsNullOrWhiteSpace(text)) return;
            DateTime? when = J.Time(J.Str(obj, "updated_at"));
            Title prior;
            if (titles.TryGetValue(id, out prior))
            {
                if (when.HasValue && prior.At.HasValue && when.Value < prior.At.Value) return;
            }
            else if (titles.Count >= MaxTitles) { titleLimited = true; return; }
            var cleaned = new StringBuilder(Math.Min(192, text.Length));
            for (int i = 0; i < text.Length && i < 192; i++)
                cleaned.Append(Char.IsControl(text[i]) ? ' ' : text[i]);
            if (cleaned.Length > 0 && Char.IsHighSurrogate(cleaned[cleaned.Length - 1])) cleaned.Length--;
            string value = cleaned.ToString().Trim();
            if (prior == null || prior.Text != value) changed = true;
            titles[id] = new Title { Text = value, At = when };
        }

        private void IndexSlice(DateTime now)
        {
            if (!indexDirty && now < indexProbe && (indexFeed == null || indexFeed.AtEnd)) return;
            bool previousError = indexError;
            bool signaled = indexDirty;
            indexDirty = false; indexProbe = now.AddSeconds(5);
            if (indexFeed == null)
                indexFeed = new LogFeed(delegate { return ReadOnlyFiles.OpenIndex(home); }, false, IndexRow,
                    delegate { indexSkipped++; changed = true; }, ClearTitles);
            try
            {
                int n = indexFeed.Step(block, true, signaled); bytesRead += n;
                indexError = false;
            }
            catch (FileNotFoundException) { ResetIndex(); }
            catch (DirectoryNotFoundException) { ResetIndex(); }
            catch (IOException) { ResetIndex(); indexError = true; }
            catch (UnauthorizedAccessException) { ResetIndex(); indexError = true; }
            if (previousError != indexError) changed = true;
        }

        private bool InRange(Source s)
        {
            if (!historyRequested) return false;
            if (historyDays <= 0 || historyDays >= 3652059) return true;
            DateTime start;
            try { start = DateTime.Today.AddDays(1L - historyDays).ToUniversalTime(); }
            catch (ArgumentOutOfRangeException) { return true; }
            return s.Written >= start || s.Name.Created >= start || (s.Data != null && s.Data.Activity >= start);
        }

        private static bool Prefer(Source a, Source b)
        {
            if (a.Permanent != b.Permanent) return !a.Permanent;
            if (a.Name.Archived != b.Name.Archived) return !a.Name.Archived;
            if (a.Name.Compressed != b.Name.Compressed) return !a.Name.Compressed;
            if (a.Written != b.Written) return a.Written > b.Written;
            return Names.Compare(a.Name.Path, b.Name.Path) < 0;
        }

        private bool NeedsIdentity(Source s)
        {
            Source first;
            if (s.Verified || !chosen.TryGetValue(s.Id, out first)) return false;
            if (counts[s.Id] > 1 && familyIds.Contains(s.Id) && s != selectedSource) return true;
            return first != s && (InRange(s) || String.Equals(selected, s.Id, StringComparison.OrdinalIgnoreCase));
        }

        private bool HistoryWork(Source s)
        {
            if (s.Permanent || s == selectedSource || live.Contains(s)) return false;
            if (NeedsIdentity(s))
                return identityAttempts.Contains(s.Name.Path) || identityAttempts.Count < MaxIdentityProbes;
            Source first;
            return (InRange(s) && !s.Complete || FamilyNeedsRead(s)) && chosen.TryGetValue(s.Id, out first) && first == s;
        }

        private bool FamilyNeedsRead(Source s)
        {
            int copies;
            return familyIds.Contains(s.Id) && counts.TryGetValue(s.Id, out copies) && copies == 1 && (!s.Complete || (s.Data != null && s.Data.TurnCount > 0 &&
                (s.Data.TurnIndex == null || s.Data.TurnIndex.Length == 0)));
        }

        private static void SnapshotLinks(Source s)
        {
            if (!s.LinksDirty || s.Reducer == null) return;
            s.Links = s.Reducer.AgentLinks();
            s.LinksDirty = false;
        }

        private void PlanFamily()
        {
            var links = new List<SessionData>();
            var nextConflicts = new Dictionary<string,AgentLineage>(Names);
            foreach (Source s in sources.Values)
            {
                SnapshotLinks(s);
                if (s.Links == null) continue;
                if (counts[s.Id] > 1)
                {
                    var disputed = s.Links.ShallowCopy();
                    disputed.AmbiguousSource = true; links.Add(disputed);
                }
                else links.Add(s.Links);
                Source first = chosen[s.Id];
                SnapshotLinks(first);
                if (s == first || first.Links == null) continue;
                SessionData a = first.Links, b = s.Links;
                bool differentParent = a.ParentId != null && b.ParentId != null && a.ParentId != b.ParentId;
                string rootA = AgentReasoningGraph.RootOf(a), rootB = AgentReasoningGraph.RootOf(b);
                bool differentRoot = rootA != null && rootB != null && rootA != rootB;
                if (differentParent || differentRoot || (a.Kind == "root" && b.Kind == "subagent") ||
                    (b.Kind == "root" && a.Kind == "subagent") || b.AgentLineage != null && b.AgentLineage.ParentConflict)
                {
                    nextConflicts[s.Id] = new AgentLineage { ParentConflict = true, RootConflict = differentRoot,
                        RootId = rootA, OtherParentId = b.ParentId };
                }
            }
            foreach (string key in conflictingCopies.Keys.Concat(nextConflicts.Keys))
            {
                Source affected;
                if (chosen.TryGetValue(key, out affected)) affected.View = null;
            }
            conflictingCopies = nextConflicts;
            var nextFamily = new HashSet<string>(Names);
            if (selectedSource != null && selectedSource.Links != null)
            {
                var graph = new AgentReasoningGraph(links);
                foreach (var branch in graph.Descendants(selected).Branches)
                    if (branch.Depth > 0) nextFamily.Add(branch.Node.Id);
            }
            var oldFamily = familyIds;
            familyIds = nextFamily;
            // Keep bounded per-turn summaries while this family is selected. Lifetime totals and
            // relation receipts remain available after leaving it. A later selection can replay.
            foreach (string id in oldFamily)
            {
                Source old;
                if (familyIds.Contains(id) || id == selected || !chosen.TryGetValue(id, out old) ||
                    old.Feed != null || old.Data == null) continue;
                var compact = old.Data.ShallowCopy();
                compact.TurnIndex = NoTurns; old.Data = compact; old.View = null;
            }
            live.Clear();
            // Plain feeds hold offsets and the verified prefix, and close their handle after every
            // chunk. Archived, compressed and excess children are read once via the cold queue.
            foreach (var item in familyIds.Select(id => { Source s; return chosen.TryGetValue(id, out s) ? s : null; })
                .Where(s => s != null && counts[s.Id] == 1 && !s.Name.Archived && !s.Name.Compressed && !s.Permanent)
                .OrderByDescending(s => s.Feed != null).ThenByDescending(s => s.Written).ThenBy(s => s.Id, Names)
                .Take(MaxWarmChildren)) live.Add(item);
        }

        private void Plan(DateTime now)
        {
            planDirty = false; nextPlan = now.AddMilliseconds(300);
            chosen.Clear(); counts.Clear();
            foreach (Source s in sources.Values)
            {
                Source existing;
                if (!chosen.TryGetValue(s.Id, out existing)) { chosen.Add(s.Id, s); counts[s.Id] = 1; }
                else { counts[s.Id]++; if (Prefer(s, existing)) chosen[s.Id] = s; }
            }
            var before = routes;
            if (before.Count != chosen.Count || chosen.Any(delegate(KeyValuePair<string,Source> pair) {
                string path; return !before.TryGetValue(pair.Key, out path) || !Names.Equals(path, pair.Value.Name.Path); }))
                routes = chosen.ToDictionary(pair => pair.Key, pair => pair.Value.Name.Path, Names);
            var unique = new Dictionary<string,string>(Names);
            if (homeOk && metadataComplete && walk == null && !inventoryLimited && directoryErrors == 0)
            {
                foreach (var pair in chosen)
                    if (counts[pair.Key] == 1 && pair.Value.Verified && !pair.Value.Permanent) unique.Add(pair.Key,pair.Value.Name.Path);
            }
            uniqueArchiveRoutes = unique;
            selectedSource = null;
            if (selected != null) chosen.TryGetValue(selected, out selectedSource);
            PlanFamily();
            if (selectedSource != null && selectedSource.HeaderOnly) Release(selectedSource);
            foreach (Source s in live) if (s.HeaderOnly) Release(s);

            if (historySource != null && (!HistoryWork(historySource) || historySource.Fault != null))
                historySource = null;
            historyQueue.Clear();
            nextHistoryRetry = DateTime.MaxValue;
            if (historyRequested || selected != null)
            {
                foreach (Source s in sources.Values.Where(s => s != historySource && HistoryWork(s)).OrderByDescending(s => s.Written))
                {
                    if (s.Retry > now)
                    {
                        if (s.Retry < nextHistoryRetry) nextHistoryRetry = s.Retry;
                    }
                    else historyQueue.Enqueue(s);
                }
            }
            foreach (Source s in sources.Values)
                if (s.Feed != null && s != selectedSource && s != historySource && !live.Contains(s))
                    Release(s);
        }

        private void Forget(Source s)
        {
            if (s.Feed != null) { s.CachedStamp = s.Feed.VerifiedStamp; s.Feed.Dispose(); }
            s.Feed = null; s.Reducer = null; s.Data = null; s.Fault = null; s.View = null;
            s.Skipped = 0; s.Complete = false; s.Pending = false; s.Detail = false;
            s.Changed = false; s.Permanent = false; s.Dirty = true; s.Retry = DateTime.MinValue; s.Attempts = 0; s.HeaderOnly = false;
            s.Links = null; s.LinkRevision = 0; s.LinksDirty = false;
        }

        private void Snapshot(Source s)
        {
            if (s.Changed && s.Reducer != null)
            {
                s.Data = s.Reducer.Snapshot(); s.Detail = true; s.Changed = false;
            }
        }

        private void Release(Source s)
        {
            SnapshotLinks(s);
            Snapshot(s);
            if (s.Feed != null)
            {
                s.CachedStamp = s.Feed.VerifiedStamp;
                s.Feed.Dispose();
            }
            s.Feed = null; s.Reducer = null; s.Changed = false; s.View = null; s.HeaderOnly = false;
            if (s.Data != null)
            {
                SessionData compact = s.Data.ShallowCopy();
                compact.Samples = NoSamples; compact.Turns = NoTurns; compact.Compacts = NoCompacts;
                compact.ContextHistory = NoContextHistory;
                if (!familyIds.Contains(s.Id)) compact.TurnIndex = NoTurns;
                s.Data = compact; s.Detail = false;
            }
        }

        private void ResetSource(Source s)
        {
            s.Reducer = null; s.Data = null; s.View = null; s.CachedStamp = null;
            s.Complete = false; s.Pending = false; s.Skipped = 0; s.Verified = false;
            s.Detail = false; s.Changed = false; s.Fault = null; s.Permanent = false;
            if (s.Links != null) planDirty = true;
            s.Links = null; s.LinkRevision = 0; s.LinksDirty = false;
            changed = true;
        }

        private void BadRow(Source s)
        {
            if (s.HeaderOnly && s.Reducer != null) return;
            s.Skipped++; changed = true;
            if (s.Reducer == null) throw new InvalidDataException("首条元数据无法核验。");
            s.Reducer.UnreadableRow(); s.Changed = true; s.View = null;
        }

        private void Row(Source s, string line)
        {
            if (s.HeaderOnly && s.Reducer != null) return;
            IDictionary<string,object> obj;
            try { obj = Json.Parse(line); }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; BadRow(s); return; }
            if (obj == null) { BadRow(s); return; }
            if (s.Reducer == null)
            {
                string id = J.Str(obj, "type") == "session_meta" ? J.Id(J.Str(J.Obj(obj, "payload"), "id")) : null;
                if (id == null) { BadRow(s); return; }
                string old = s.Id;
                s.Id = id; s.Verified = true;
                if (!String.Equals(old, id, StringComparison.OrdinalIgnoreCase))
                {
                    InvalidateArchive(old); InvalidateArchive(id);
                    if (s == selectedSource && selected == old) selected = id;
                    else if (!historyRequested && familyIds.Contains(old)) s.HeaderOnly = true;
                    planDirty = true; nextPlan = DateTime.MinValue;
                }
                s.Reducer = new Reducer(id);
            }
            try
            {
                s.Reducer.Apply(obj); s.Changed = true;
                if (s.LinkRevision != s.Reducer.AgentGraphRevision)
                { s.LinkRevision = s.Reducer.AgentGraphRevision; s.LinksDirty = true; planDirty = true; }
            }
            catch (Exception ex) { if (ex is OutOfMemoryException) throw; BadRow(s); }
        }

        private void MarkFault(Source s, string message, bool permanent)
        {
            if (s.Fault != message || s.Permanent != permanent) { changed = true; planDirty = true; }
            s.Fault = message; s.Permanent = permanent; s.Complete = false; s.Dirty = false;
            s.Attempts = Math.Min(6, s.Attempts + 1);
            s.Retry = DateTime.UtcNow.AddSeconds(Math.Min(240, 2 << s.Attempts));
            if (!permanent && historyRequested && s.Retry < nextHistoryRetry) nextHistoryRetry = s.Retry;
            Release(s);
        }

        private bool Due(Source s, DateTime now)
        {
            // A selected file can be repaired or replaced even if a watcher missed the change.
            if (s == null || (s.Permanent && s != selectedSource) || now < s.Retry) return false;
            return s.Feed == null || s.Dirty || !s.Feed.AtEnd || now >= s.NextProbe;
        }

        private void Read(Source s, DateTime now)
        {
            if (stopping || pauseWanted || !sources.ContainsKey(s.Name.Path)) return;
            bool signaled = s.Dirty;
            bool verify = signaled || now >= s.NextProbe;
            s.Dirty = false;
            if (s.Feed == null)
            {
                ResetSource(s);
                s.Feed = new LogFeed(delegate { return ReadOnlyFiles.OpenRollout(home, s.Name.Path); }, s.Name.Compressed,
                    delegate(string row) { Row(s, row); }, delegate { BadRow(s); }, delegate { ResetSource(s); }, JsonLines.RolloutLimit);
            }
            try
            {
                bool complete = s.Complete, pending = s.Pending;
                int n = s.Feed.Step(block, verify, signaled);
                bytesRead += n;
                if (verify) s.NextProbe = now.AddSeconds(s == selectedSource ? (s.Name.Compressed ? 8 : 2) : 20);
                s.Pending = s.Feed.PendingLine;
                s.Complete = s.Feed.AtEnd && s.Reducer != null && !s.HeaderOnly;
                if (s.Complete) s.Attempts = 0;
                if (s.Name.Compressed && s.Feed.AtEnd && s.Reducer == null)
                    throw new InvalidDataException("归档中没有完整的首条元数据。");
                if (n > 0 || pending != s.Pending || complete != s.Complete) { changed = true; s.View = null; }
            }
            catch (FileNotFoundException) { Remove(s); }
            catch (DirectoryNotFoundException) { Remove(s); }
            catch (InvalidDataException) { MarkFault(s, "日志首条身份无效、归档损坏或编码超出可读范围。", true); }
            catch (ZstdArchive.Unsupported unsupported) { MarkFault(s, unsupported.Message, true); }
            catch (NotSupportedException) { MarkFault(s, "本机未提供兼容的归档解码能力。", true); }
            catch (IOException) { MarkFault(s, "文件暂时不可读或路径不符合读取范围。", false); }
            catch (UnauthorizedAccessException) { MarkFault(s, "当前账户无法读取此文件。", false); }
        }

        private bool ReadSlices(DateTime now)
        {
            if (Due(selectedSource, now)) Read(selectedSource, now);
            int done = 0, total = live.Count;
            for (int i = 0; i < total && done < 3; i++)
            {
                if (rr >= total) rr = 0;
                Source s = live[rr++];
                if (s != selectedSource && Due(s, now)) { Read(s, now); done++; }
            }
            if (historyRequested || historySource != null || historyQueue.Count > 0)
            {
                if (historySource == null)
                {
                    while (historyQueue.Count > 0)
                    {
                        Source candidate = historyQueue.Dequeue();
                        if (!sources.ContainsKey(candidate.Name.Path) || now < candidate.Retry || !HistoryWork(candidate)) continue;
                        historySource = candidate;
                        candidate.HeaderOnly = NeedsIdentity(candidate);
                        if (candidate.HeaderOnly) identityAttempts.Add(candidate.Name.Path);
                        if (historyRequested) candidate.ExplicitHistory = true;
                        break;
                    }
                }
                if (historySource != null)
                {
                    Source s = historySource;
                    if (Due(s, now)) Read(s, now);
                    if (s.HeaderOnly && s.Verified)
                    {
                        Release(s); historySource = null; changed = true; planDirty = true; nextPlan = DateTime.MinValue;
                    }
                    else if (s.Fault != null || s.Complete || !sources.ContainsKey(s.Name.Path) ||
                        (s.Feed != null && s.Feed.AtEnd))
                    {
                        if (!s.Complete && s.Fault == null && sources.ContainsKey(s.Name.Path))
                            MarkFault(s, "等待完整的会话首条记录。", false);
                        Release(s); historySource = null; changed = true;
                    }
                }
            }
            return walk != null || (indexFeed != null && !indexFeed.AtEnd) ||
                (selectedSource != null && selectedSource.Feed != null && !selectedSource.Feed.AtEnd) ||
                live.Any(s => (s.Feed == null && Due(s, now)) || (s.Feed != null && !s.Feed.AtEnd)) ||
                historySource != null || historyQueue.Count > 0;
        }

        private static string AppendNotice(string old, string value)
        { return String.IsNullOrWhiteSpace(old) ? value : old + " " + value; }

        private SessionData View(Source s)
        {
            Title title;
            string name = titles.TryGetValue(s.Id, out title) ? title.Text : null;
            int copies = counts[s.Id];
            if (s.View != null && s.View.Title == name && s.ViewCopies == copies) return s.View;
            Snapshot(s);
            SessionData d = s.Data == null ? new SessionData() : s.Data.ShallowCopy();
            d.Title = name;
            d.Id = s.Id; d.Archived = s.Name.Archived; d.Created = d.Created ?? s.Name.Created;
            d.ArchiveIdentity = s.Feed == null ? s.CachedStamp : s.Feed.VerifiedStamp;
            d.Activity = d.Activity ?? s.Written;
            d.Loaded = s.Complete; d.Skipped += s.Skipped;
            if (s.Fault != null) d.Notice = AppendNotice(d.Notice, s.Fault);
            else if (!s.Complete)
                d.Notice = AppendNotice(d.Notice, s.Feed == null ? (s.Verified ? "已核对会话元数据，选中后读取记录。" : "仅有文件元信息，选中后读取。") :
                    (s.Feed.AtEnd && s.Reducer == null ? "等待完整的会话首条记录。" : "正在读取日志，统计覆盖已读部分。"));
            else if (!s.Detail) d.Notice = AppendNotice(d.Notice, "已缓存汇总，选中后读取明细。");
            bool trailingFragment = s.Pending && (s.Complete || (s.Feed != null && s.Feed.AtEnd));
            if (trailingFragment)
                d.Notice = AppendNotice(d.Notice, "末行尚无换行，统计至上一条完整记录。");
            if (s.Fault != null)
                d.HideCurrentUsage(s.Permanent ? "log-format" : "log-unreadable");
            else if (trailingFragment)
                d.HideCurrentUsage("log-incomplete-line");
            else if (!s.Complete)
                d.HideCurrentUsage(null);
            if (s.Skipped > 0) d.Notice = AppendNotice(d.Notice, "已跳过损坏、超长或无法解释的记录。");
            if (copies > 1)
            {
                d.Notice = AppendNotice(d.Notice, "同一会话有多份文件，可能包含不同分段，仅统计选定的一份。");
                d.Partial = true; d.AmbiguousSource = true;
            }
            AgentLineage conflict;
            if (conflictingCopies.TryGetValue(s.Id, out conflict)) d.AgentLineage = conflict;
            if (!String.Equals(s.Id, s.Name.Id, StringComparison.OrdinalIgnoreCase))
                d.Notice = AppendNotice(d.Notice, "已按首条会话元数据核验身份。");
            d.Partial = d.Partial || s.Fault != null || s.Skipped > 0 || s.Pending || (!s.Complete && s.Feed != null);
            s.View = d; s.ViewCopies = copies;
            return d;
        }

        private void Publish(DateTime now, bool busy)
        {
            bool scanning = !paused && busy;
            if ((!changed && frame.Scanning == scanning && frame.Paused == paused) || now < nextPublish) return;
            var list = new List<SessionData>(chosen.Count);
            int faults = directoryErrors + (indexError || indexSkipped > 0 ? 1 : 0) + (homeOk ? 0 : 1);
            bool covered = historyRequested && homeOk && metadataComplete && walk == null && !inventoryLimited && directoryErrors == 0;
            if (covered && sources.Values.Any(NeedsIdentity)) covered = false;
            foreach (Source s in chosen.Values)
            {
                SessionData d = View(s); list.Add(d);
                if (s.Fault != null || s.Skipped > 0) faults++;
                if (covered && InRange(s) && (!d.Loaded || d.Partial)) covered = false;
            }
            list.Sort(delegate(SessionData a, SessionData b) {
                int cmp = Nullable.Compare(b.Activity, a.Activity);
                return cmp != 0 ? cmp : Names.Compare(a.Id, b.Id); });
            string note = !homeOk ? "Codex 本地目录暂不可用或路径不符合读取范围。" :
                paused ? "已暂停读取，恢复后核对文件变化。" :
                historyRequested ? (covered ? "已回放所选时段的全部候选日志。" :
                    "正在显示已读取的候选日志，历史覆盖尚未完整。") :
                "按需读取选中会话及已核实关联的子智能体日志。";
            if (watchDegraded) note += " 文件通知暂不可用，已启用定时复核。";
            if (inventoryLimited || titleLimited) note += " 大目录达到内存目录上限，覆盖有限。";
            if (identityAttempts.Count >= MaxIdentityProbes) note += " 本次同名来源身份核验已达到上限。";
            if (directoryErrors > 0 || indexError || indexSkipped > 0) note += " 部分目录或标题索引条目无法读取。";
            frame = new MonitorFrame { Revision = ++revision, BytesRead = bytesRead, Paused = paused, Scanning = scanning,
                HistoryComplete = covered, HistoryRequested = historyRequested, HistoryDays = historyDays,
                FilesDiscovered = sources.Count, Failures = faults,
                Note = note, Updated = now, Sessions = list.ToArray() };
            changed = false; nextPublish = now.AddMilliseconds(320);
        }

        private void Run()
        {
            try
            {
                try { home = ReadOnlyFiles.LocalPath(configuredHome); indexPath = Path.Combine(home, "session_index.jsonl"); }
                catch (Exception ex) { if (ex is OutOfMemoryException) throw; home = null; }
                while (!stopping)
                {
                    int seen = Commands();
                    DateTime now = DateTime.UtcNow;
                    bool busy = false;
                    if (!paused && !pauseWanted)
                    {
                        if (walk == null && now >= nextScan) StartWalk(now);
                        if (homeOk)
                        {
                            ScanSlice(); IndexSlice(now);
                            if ((historyRequested || selected != null) && now >= nextHistoryRetry) { planDirty = true; nextPlan = DateTime.MinValue; }
                            if (planDirty && now >= nextPlan) Plan(now);
                            busy = ReadSlices(now);
                            if (planDirty && nextPlan == DateTime.MinValue) Plan(now);
                        }
                    }
                    Publish(DateTime.UtcNow, busy);
                    lock (gate)
                        if (!stopping && seen == serial) Monitor.Wait(gate, !paused && busy ? 3 : 230);
                }
            }
            catch (Exception ex)
            {
                if (ex is OutOfMemoryException) throw;
                uniqueArchiveRoutes = new Dictionary<string,string>(Names);
                var old = frame;
                var unavailable = Array.ConvertAll(old.Sessions, delegate(SessionData item) {
                    var copy = item.ShallowCopy(); copy.HideCurrentUsage("log-unreadable"); copy.Loaded = false; return copy;
                });
                frame = new MonitorFrame { Revision = ++revision, Failures = old.Failures + 1, ReaderStopped = true,
                    Sessions = unavailable, FilesDiscovered = old.FilesDiscovered, BytesRead = old.BytesRead,
                    Updated = DateTime.UtcNow, Note = "读取工作线程已停止，助手将间隔重试。"};
            }
            finally
            {
                CloseWatches();
                if (walk != null) walk.Dispose();
                if (indexFeed != null) indexFeed.Dispose();
                foreach (Source s in sources.Values) if (s.Feed != null) s.Feed.Dispose();
            }
        }
    }
}
