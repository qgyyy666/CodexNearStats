using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DesktopMonitor;

// Exercise the exact shipped EXE. Reflection is limited to internal production entry points.
internal sealed class ProtocolFixture
{
    internal const string Owner = "91817161-5141-4131-8121-110101010101";
    internal const string Other = "91817161-5141-4131-8121-110101010102";
    internal const string First = "19181716-1514-4312-9110-010101010101";
    internal const string Second = "19181716-1514-4312-9110-010101010102";
    internal const string Third = "19181716-1514-4312-9110-010101010103";
    internal const string Astra = "gpt-6.2-astra";
    internal static readonly DateTime Epoch = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    internal static readonly Assembly Release = typeof(SessionData).Assembly;
    internal const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type Reducer = Release.GetType("DesktopMonitor.Reducer", true);
    private static readonly MethodInfo Apply = Reducer.GetMethod("Apply", Members);
    private static readonly MethodInfo Snapshot = Reducer.GetMethod("Snapshot", Members);
    private static readonly MethodInfo Parse = Release.GetType("DesktopMonitor.Json", true).GetMethod(
        "Parse", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly JavaScriptSerializer Encoder = new JavaScriptSerializer();
    private readonly object reader;
    private readonly string owner;
    internal readonly List<string> Lines = new List<string>();

    internal ProtocolFixture(string id = Owner, string parent = null, int keepFirstRequests = 0)
    {
        owner = id;
        reader = Activator.CreateInstance(Reducer, Members, null, new object[] { id }, null);
        if (keepFirstRequests > 0)
            Reducer.GetMethod("RetainPage", Members).Invoke(reader, new object[] { 0L, keepFirstRequests, 0L, 0 });
        var meta = Map("id", id, "thread_source", parent == null ? "user" : "subagent");
        if (parent != null) meta.Add("source", Map("subagent", Map("thread_spawn", Map("parent_thread_id", parent))));
        Row("session_meta", meta);
    }

    internal static Dictionary<string, object> Map(params object[] fields)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        for (int i = 0; i < fields.Length; i += 2) result.Add((string)fields[i], fields[i + 1]);
        return result;
    }

    internal static Dictionary<string, object> Tokens(long input, long cached, long output, long? reasoning)
    {
        var v = Map("input_tokens", input, "cached_input_tokens", cached, "output_tokens", output, "total_tokens", input + output);
        if (reasoning.HasValue) v.Add("reasoning_output_tokens", reasoning.Value);
        return v;
    }

    internal void Row(string kind, object payload, object metadata = null)
    {
        int ordinal = Lines.Count;
        var row = Map("type", kind, "timestamp", Epoch.AddSeconds(ordinal).ToString("o", CultureInfo.InvariantCulture),
            "ordinal", ordinal, "payload", payload);
        if (metadata != null) row.Add("metadata", metadata);
        Replay(Encoder.Serialize(row));
    }

    internal void Replay(string line)
    {
        Lines.Add(line);
        var parsed = Parse.Invoke(null, new object[] { line });
        Apply.Invoke(reader, new object[] { parsed });
    }

    internal void Event(string kind, string turn, params object[] fields)
    {
        var p = Map(fields);
        p.Add("type", kind);
        if (turn != null) p.Add("turn_id", turn);
        Row("event_msg", p);
    }

    internal void Start(string turn, string model = Astra, string effort = "max", string rootTurn = null)
    {
        Event("task_started", turn, "model_context_window", 10000,
            "turn_attribution", Map("turn_trigger", "composer"));
        var context = Map("turn_id", turn, "model_context_window", 10000);
        if (rootTurn != null) context.Add("root_turn_id", rootTurn);
        if (model != null) context.Add("model", model);
        if (effort != null) context.Add("effort", effort);
        Row("turn_context", context);
    }

    internal void Direct(string turn, string response, object usage, object cumulative = null,
        string actualModel = null, string actualEffort = null, string actualTier = null)
    {
        var p = Map("session_id", owner, "thread_id", owner, "turn_id", turn, "usage", usage);
        if (response != null) p.Add("response_id", response);
        if (cumulative != null) p.Add("thread_token_usage", cumulative);
        if (actualModel != null) p.Add("actual_model", actualModel);
        if (actualEffort != null) p.Add("actual_reasoning_effort", actualEffort);
        if (actualTier != null) p.Add("actual_service_tier", actualTier);
        Row("token_usage_record", p);
    }

    internal void Legacy(string turn, object last, object total)
    {
        var info = Map("model_context_window", 10000);
        if (last != null) info.Add("last_token_usage", last);
        if (total != null) info.Add("total_token_usage", total);
        Event("token_count", turn, "info", info);
    }

    internal SessionData State { get { return (SessionData)Snapshot.Invoke(reader, null); } }

    internal RequestPoint[] RequestPage()
    {
        return (RequestPoint[])Reducer.GetMethod("GetRequestPage", Members).Invoke(reader, null);
    }

    internal string Save(string home)
    {
        string day = Path.Combine(home, "sessions", "2026", "11", "20");
        Directory.CreateDirectory(day);
        string path = Path.Combine(day, "rollout-2026-11-20T12-00-00-" + owner + ".jsonl");
        File.WriteAllLines(path, Lines, Utf8);
        return path;
    }
}

// Read through the ordinary selection, asynchronous watcher and replay service.
internal sealed class ReleaseReader : IDisposable
{
    private readonly object service;
    private readonly Type type = ProtocolFixture.Release.GetType("DesktopMonitor.MonitorService", true);

    internal ReleaseReader(string home, string id)
    {
        service = Activator.CreateInstance(type, ProtocolFixture.Members, null, new object[] { home }, null);
        type.GetMethod("Start").Invoke(service, null);
        Select(id);
    }

    internal void Select(string id) { type.GetMethod("Request").Invoke(service, new object[] { id }); }

    internal SessionData Await(string id, Func<SessionData, bool> predicate, string explanation)
    {
        var watch = Stopwatch.StartNew();
        SessionData last = null;
        do
        {
            var frame = (MonitorFrame)type.GetProperty("Frame").GetValue(service, null);
            last = frame.Sessions.SingleOrDefault(x => x.Id == id);
            if (last != null && last.Loaded && predicate(last)) return last;
            Thread.Sleep(25);
        }
        while (watch.ElapsedMilliseconds < 16000);
        throw new InvalidOperationException(explanation + " (last status " + (last == null ? "unobserved" :
            last.Status + " / " + last.UsageCompatibility + ", loaded=" + last.Loaded) + ")");
    }

    public void Dispose() { ((IDisposable)service).Dispose(); }
}
