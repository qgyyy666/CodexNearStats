"""Replay the same synthetic workload against one or two Windows .NET release EXEs.

python replay.py --baseline OLD_EXE --candidate NEW_EXE --out results.json
Each version/scenario/repeat receives a fresh temporary home and a separate reader
process. The only writer of fixture files is this Python process. Requires pywin32.
"""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import queue
import subprocess
import tempfile
import threading
import time
import uuid

import win32event


HERE = Path(__file__).resolve().parent
TIME_BASE = datetime(2026, 1, 12, 8, 0, tzinfo=timezone.utc)
SYNTHETIC_PAD = "z" * 8192


def sha_file(path):
    with path.open("rb") as source:
        digest = hashlib.sha256()
        for block in iter(lambda: source.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def thread_id(index):
    return f"90000000-0000-4000-8000-{index:012d}"


def turn_id(index, group):
    return f"a0000000-0000-4000-8000-{index * 1000 + group:012d}"


def usage(index, count):
    value = index % 11 + 10
    return {"input_tokens": 100 * count, "cached_input_tokens": 20 * count, "output_tokens": value * count,
            "reasoning_output_tokens": 7 * count, "total_tokens": (100 + value) * count}


class Rollout:
    def __init__(self, path, index, parent, chunks, children, count=640, turns=32):
        self.index, self.id = index, thread_id(index)
        self.path = path / f"rollout-2026-01-12T08-00-00-{self.id}.jsonl"
        self.ordinal = self.requests = self.size = 0
        self.digest = hashlib.sha256()
        with self.path.open("xb") as out:
            meta = {"id": self.id, "source": "cli"}
            if parent is not None:
                meta["source"] = {"subagent": {"thread_spawn": {"parent_thread_id": thread_id(parent), "agent_role": "worker"}}}
            self.row(out, "session_meta", meta)
            for group in range(turns):
                self.turn = turn_id(index, group)
                root_turn = turn_id(parent, 31) if parent is not None else self.turn
                self.row(out, "event_msg", {"type": "task_started", "turn_id": self.turn, "root_turn_id": root_turn,
                         "turn_attribution": {"turn_trigger": "subagent" if parent is not None else "composer"}})
                self.row(out, "turn_context", {"turn_id": self.turn, "root_turn_id": root_turn,
                         "model": "gpt-6.2-astra", "effort": "max", "service_tier": "priority"})
                if group == turns - 1:
                    for child in children:
                        self.row(out, "event_msg", {"type": "item_completed", "turn_id": self.turn, "thread_id": self.id,
                                 "item": {"type": "SubAgentActivity", "kind": "started", "agent_thread_id": thread_id(child)}})
                self.fill(out, chunks // turns + int(group < chunks % turns))
                for _ in range(count // turns + int(group < count % turns)):
                    self.receipt(out)
                if group + 1 < turns:
                    self.row(out, "event_msg", {"type": "task_complete", "turn_id": self.turn,
                             "root_turn_id": root_turn, "duration_ms": 1000})
        stable_time = int(TIME_BASE.timestamp()) + index
        os.utime(self.path, (stable_time, stable_time))
        self.modified = self.path.stat().st_mtime_ns

    def row(self, out, category, payload):
        stamp = (TIME_BASE + timedelta(milliseconds=self.ordinal)).isoformat(timespec="milliseconds").replace("+00:00", "Z")
        body = (json.dumps({"type": category, "payload": payload, "timestamp": stamp, "ordinal": self.ordinal},
                           ensure_ascii=True, separators=(",", ":")) + "\n").encode("ascii")
        self.ordinal += 1
        out.write(body)
        self.digest.update(body)
        self.size += len(body)

    def fill(self, out, count):
        for _ in range(count):
            self.row(out, "response_item", {"type": "function_call_output", "call_id": f"pad-{self.ordinal}", "output": SYNTHETIC_PAD})

    def receipt(self, out):
        self.requests += 1
        self.row(out, "token_usage_record", {"thread_id": self.id, "turn_id": self.turn,
                 "response_id": f"r-{self.index}-{self.requests}", "usage": usage(self.index, 1),
                 "thread_token_usage": usage(self.index, self.requests), "actual_model": "gpt-6.2-astra",
                 "actual_reasoning_effort": "max", "actual_service_tier": "priority"})
        self.row(out, "event_msg", {"type": "token_count", "info": {"last_token_usage": usage(self.index, 1),
                 "total_token_usage": usage(self.index, self.requests), "model_context_window": 65536}})

    def append(self, chunks):
        with self.path.open("ab") as out:
            self.fill(out, chunks)
            self.receipt(out)
        self.modified = self.path.stat().st_mtime_ns


def reader(exe, product, home):
    event_name = r"Local\NearStatsReplayVerified-" + uuid.uuid4().hex
    event = win32event.CreateEvent(None, False, False, event_name)
    env = dict(os.environ, CODEX_HOME=str(home))
    process = subprocess.Popen([str(exe), str(product), str(home), event_name],
                               env=env, cwd=home.parent, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
                               creationflags=subprocess.CREATE_NO_WINDOW)
    replies = queue.Queue()

    def lines():
        for line in process.stdout:
            replies.put(line)
        replies.put(None)
    threading.Thread(target=lines, daemon=True).start()

    def receive(timeout):
        line = replies.get(timeout=timeout)
        if line is None:
            raise RuntimeError("Replay exited early. " + process.stderr.read())
        return json.loads(line)

    def run(command, writer=None):
        process.stdin.write(json.dumps(command) + "\n")
        process.stdin.flush()
        if win32event.WaitForSingleObject(event, 5000) != win32event.WAIT_OBJECT_0:
            raise RuntimeError("Replay did not arm the phase counter.")
        appended = 0
        when = None
        if writer is not None:
            if callable(writer):
                appended = writer()
            else:
                rollout, count = writer
                old = rollout.size
                rollout.append(count)
                appended = rollout.size - old
            when = time.perf_counter()
        result = receive(65)
        result["writerAppendedBytes"] = appended
        if when is not None:
            result["publishAfterWriterClosedMs"] = round((time.perf_counter() - when) * 1000, 2)
        return result
    return process, receive, run, event


def exercise(exe, product, name, scratch):
    with tempfile.TemporaryDirectory(prefix="nearstat-replay-", dir=scratch) as temporary:
        target = Path(temporary).resolve()
        home = target / "synthetic"
        day = home / "sessions/2026/01/12"
        day.mkdir(parents=True)
        (home / "archived_sessions").mkdir()
        (home / "session_index.jsonl").touch()
        (home / ".synthetic-nearstats-benchmark").touch()
        family_size = {"single": 0, "family": 8, "overflow": 17, "catalog": 0, "stream": 8}[name]
        children = list(range(2, 2 + family_size))
        root = Rollout(day, 1, None, 3072, children)
        members = [Rollout(day, index, 1, 32, [], count=5, turns=1) for index in children]
        other = Rollout(day, 100, None, 384, [], count=7, turns=1) if children else None
        catalog = [Rollout(day, n, None, 0, [], count=0, turns=0) for n in range(1000, 2024)] if name == "catalog" else []
        files = [root] + members + ([other] if other is not None else []) + catalog
        initial = {item.id: {"bytes": item.size, "sha256": item.digest.hexdigest()} for item in files}
        manifest = hashlib.sha256(json.dumps(initial, separators=(",", ":"), sort_keys=True).encode("ascii")).hexdigest()
        initial_tree = {p.relative_to(home) for p in home.rglob("*")}
        process, receive, run, event = reader(exe, product, home)
        points = []
        try:
            version = receive(10)
            def phase(label, selected=root, tested=None, writer=None, min_ms=0, new_frame=False,
                      check_children=True, no_unrelated=False, hovers=1, details=0, archive_page=None):
                expected = selected.requests + int(writer is not None and writer[0] is selected)
                command = {"Phase": label, "Id": selected.id, "Requests": expected,
                           "Output": usage(selected.index, expected)["output_tokens"],
                           "HoldMs": min_ms, "NeedRevision": new_frame, "HoverCalls": hovers, "DetailCalls": details}
                if members and check_children:
                    command["Children"] = [member.id for member in members]
                    command["ChildrenRequests"] = sum(member.requests + int(writer is not None and writer[0] is member) for member in members)
                if tested is not None:
                    command.update(Child=tested.id, ChildOutput=usage(tested.index, tested.requests + 1)["output_tokens"])
                if other is not None and no_unrelated:
                    command["Unread"] = other.id
                if archive_page is not None:
                    command.update(Archive=True, ArchivePage=archive_page)
                point = run(command, writer)
                if point["failures"] != 0:
                    raise RuntimeError(f"Unexpected reader failure in {label}.")
                points.append(point)
            phase("cold", no_unrelated=True)
            phase("idle", min_ms=6100, no_unrelated=True)
            if name == "stream":
                # 24 alternating child/main pairs. The final append always targets the root.
                updates = [item for seq in range(24) for item in (members[seq % len(members)], root)]
                expected = root.requests + 24
                command = {"Phase": "stream-48", "Id": root.id, "Requests": expected, "Output": usage(root.index, expected)["output_tokens"],
                           "Children": [item.id for item in members], "ChildrenRequests": sum(item.requests + 3 for item in members),
                           "ChildOutputs": {item.id: usage(item.index, item.requests + 3)["output_tokens"] for item in members},
                           "Unread": other.id, "ProjectionIntervalMs": 420}
                def send_updates():
                    total = sum(item.size for item in files)
                    start = time.perf_counter()
                    for sequence, item in enumerate(updates):
                        time.sleep(max(0.0, start + 0.2 * sequence - time.perf_counter()))
                        item.append(1)
                    return sum(item.size for item in files) - total
                points.append(run(command, send_updates))
            phase("append-main", writer=(root, 32), no_unrelated=True)
            if members:
                phase("append-child", tested=members[-1], writer=(members[-1], 4),
                      min_ms=0 if version["reasoningProjection"] else 2500, no_unrelated=True)
                if name == "overflow":
                    phase("append-overflow-child", tested=members[0], writer=(members[0], 4),
                          min_ms=0 if version["reasoningProjection"] else 2500, no_unrelated=True)
            if other is not None:
                phase("switch-other", selected=other, new_frame=True, check_children=False)
                phase("return-main", new_frame=True)
            phase("hover-256", hovers=256)
            if version["reasoningProjection"]:
                phase("details-64", details=64)
                phase("history-first", archive_page=0)
                phase("history-adjacent", archive_page=1)
                phase("history-next-block", archive_page=8)
            process.stdin.close()
            if process.wait(timeout=10) != 0:
                raise RuntimeError(process.stderr.read())
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
            event.Close()
        final_tree = {p.relative_to(home) for p in home.rglob("*")}
        changed = any(sha_file(item.path) != item.digest.hexdigest() or item.path.stat().st_mtime_ns != item.modified for item in files)
        if changed or final_tree != initial_tree or any((home / leaf).stat().st_size != 0
                   for leaf in (".synthetic-nearstats-benchmark", "session_index.jsonl")):
            raise AssertionError("Unexpected fixture change.")
        return {"scenario": name, "fixtureSha256Manifest": manifest, "versions": version, "rootBytes": initial[root.id]["bytes"],
                "childrenBytes": sum(initial[child.id]["bytes"] for child in members),
                "unrelatedBytes": (initial[other.id]["bytes"] if other else 0) + sum(initial[item.id]["bytes"] for item in catalog),
                "verifiedFiles": len(files),
                "integrityOK": True, "phases": points}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--rounds", type=int, default=3, choices=range(1, 11), metavar="1..10")
    parser.add_argument("--scenario", choices=("both", "single", "family", "overflow", "catalog", "stream"), default="both")
    args = parser.parse_args()
    versions = {"baseline": args.baseline.resolve(strict=True)}
    if args.candidate is not None:
        versions["candidate"] = args.candidate.resolve(strict=True)
    out = args.out.resolve()
    out.parent.mkdir(parents=True, exist_ok=True)
    document = {"assemblySha256": {key: sha_file(path) for key, path in versions.items()}, "runs": []}
    with tempfile.TemporaryDirectory(prefix="nearstat-replay-bin-", dir=out.parent) as temp_bin:
        scratch = Path(temp_bin)
        driver = scratch / "ReplayProbe.exe"
        framework = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
        subprocess.run([str(framework / "csc.exe"), "/nologo", "/langversion:5", "/platform:x64", "/optimize+",
                        "/r:System.Web.Extensions.dll", f"/out:{driver}", str(HERE / "ReplayProbe.cs")], check=True)
        for i in range(args.rounds):
            for scenario in (["single", "family"] if args.scenario == "both" else [args.scenario]):
                for key in (list(versions) if i % 2 == 0 else list(reversed(versions))):
                    fingerprint = document["assemblySha256"][key]
                    if sha_file(versions[key]) != fingerprint:
                        raise RuntimeError("The selected release binary changed before this repeat.")
                    record = exercise(driver, versions[key], scenario, scratch)
                    if sha_file(versions[key]) != fingerprint:
                        raise RuntimeError("The selected release binary changed during this repeat.")
                    record.update(round=i + 1, assembly=key)
                    document["runs"].append(record)
                    out.write_text(json.dumps(document, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
                    summary = [(v["phase"], v["wallMs"], v["cpuMs"], v["payloadBytesRead"]) for v in record["phases"]]
                    print(f"{key} {i+1}/{args.rounds} {scenario} {summary}", flush=True)
    for scenario in {r["scenario"] for r in document["runs"]}:
        hashes = {r["fixtureSha256Manifest"] for r in document["runs"] if r["scenario"] == scenario}
        if len(hashes) != 1:
            raise AssertionError("Cross-version fixtures differ.")


if __name__ == "__main__":
    main()
