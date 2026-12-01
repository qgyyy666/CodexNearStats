"""Exercise a release EXE plus synthetic cross-stage observations on Windows."""
import argparse
from contextlib import closing
import ctypes as ct
from ctypes import wintypes as wt
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import tempfile
import time
import uuid


HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent.parent
FRAMEWORK = Path(os.environ["WINDIR"]) / "Microsoft.NET" / "Framework64" / "v4.0.30319"
CSC = str(FRAMEWORK / "csc.exe")
A = "10000000-0000-4000-8000-000000000001"
B = "20000000-0000-4000-8000-000000000002"
C = "30000000-0000-4000-8000-000000000003"
D = "40000000-0000-4000-8000-000000000004"


def run(args, cwd, timeout=35, env=None):
    r = subprocess.run([str(x) for x in args], cwd=cwd, env=env, capture_output=True, timeout=timeout,
                       creationflags=subprocess.CREATE_NO_WINDOW)
    if r.returncode:
        raise RuntimeError(r.stdout.decode("utf-8", errors="replace") + r.stderr.decode("utf-8", errors="replace")
                           or f"Test process exited with {r.returncode}")
    return r.stdout


class Startup(ct.Structure):
    _fields_ = [("cb", wt.DWORD), ("reserved", wt.LPWSTR), ("desktop", wt.LPWSTR), ("title", wt.LPWSTR),
                ("x", wt.DWORD), ("y", wt.DWORD), ("w", wt.DWORD), ("h", wt.DWORD),
                ("columns", wt.DWORD), ("rows", wt.DWORD), ("fill", wt.DWORD), ("flags", wt.DWORD),
                ("show", wt.WORD), ("extra_size", wt.WORD), ("extra", wt.LPBYTE),
                ("stdin", wt.HANDLE), ("stdout", wt.HANDLE), ("stderr", wt.HANDLE)]


class ProcessInfo(ct.Structure):
    _fields_ = [("process", wt.HANDLE), ("thread", wt.HANDLE), ("pid", wt.DWORD), ("tid", wt.DWORD)]


def native(exe, folder):
    probe = folder / "PrivateRelease.exe"
    run([CSC, "/nologo", "/target:winexe", "/platform:x64", "/langversion:5", "/optimize+", "/warnaserror+",
         "/codepage:65001", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll", "/r:System.Web.Extensions.dll",
         "/out:" + str(probe), HERE / "PrivateRelease.cs"], folder)
    user = ct.WinDLL("user32", use_last_error=True)
    kernel = ct.WinDLL("kernel32", use_last_error=True)

    def api(lib, name, result, *params):
        f = getattr(lib, name)
        f.restype, f.argtypes = result, params
        return f

    def must(value):
        if not value:
            raise ct.WinError(ct.get_last_error())
        return value

    get_station = api(user, "GetProcessWindowStation", wt.HANDLE)
    info = api(user, "GetUserObjectInformationW", wt.BOOL, wt.HANDLE, ct.c_int, wt.LPVOID, wt.DWORD, ct.POINTER(wt.DWORD))
    make_desktop = api(user, "CreateDesktopW", wt.HANDLE, wt.LPCWSTR, wt.LPCWSTR, wt.LPVOID, wt.DWORD, wt.DWORD, wt.LPVOID)
    close_desktop = api(user, "CloseDesktop", wt.BOOL, wt.HANDLE)
    spawn = api(kernel, "CreateProcessW", wt.BOOL, wt.LPCWSTR, wt.LPWSTR, wt.LPVOID, wt.LPVOID, wt.BOOL, wt.DWORD,
                wt.LPVOID, wt.LPCWSTR, ct.POINTER(Startup), ct.POINTER(ProcessInfo))
    wait = api(kernel, "WaitForSingleObject", wt.DWORD, wt.HANDLE, wt.DWORD)
    exit_code = api(kernel, "GetExitCodeProcess", wt.BOOL, wt.HANDLE, ct.POINTER(wt.DWORD))
    close = api(kernel, "CloseHandle", wt.BOOL, wt.HANDLE)
    terminate = api(kernel, "TerminateProcess", wt.BOOL, wt.HANDLE, wt.UINT)
    station, count = ct.create_unicode_buffer(512), wt.DWORD()
    must(info(get_station(), 2, station, ct.sizeof(station), ct.byref(count)))
    name = "NearReleaseQA_" + uuid.uuid4().hex
    desktop = must(make_desktop(name, None, None, 0, 0xC7, None))
    handles = {}

    def launch(role):
        si, pi = Startup(), ProcessInfo()
        si.cb = ct.sizeof(si)
        si.desktop = station.value + chr(92) + name
        args = ct.create_unicode_buffer(subprocess.list2cmdline([str(probe), role, str(exe), str(folder), name]))
        must(spawn(str(probe), args, None, None, False, subprocess.CREATE_NO_WINDOW, None, str(folder), ct.byref(si), ct.byref(pi)))
        close(pi.thread)
        handles[role] = pi.process
        return pi.process

    # Both child command lines and the desktop are ours. No window station is switched.
    previous_home = os.environ.get("CODEX_HOME")
    report = None
    os.environ["CODEX_HOME"] = str(folder / "synthetic-home")
    try:
        editor = launch("editor")
        start = time.monotonic()
        while not (folder / "ready.json").exists():
            if wait(editor, 0) == 0 or time.monotonic() - start > 10:
                raise RuntimeError("Private editor was unable to initialize")
            time.sleep(.03)
        checker = launch("check")
        if wait(checker, 20000) != 0:
            raise TimeoutError("Release desktop probe did not complete")
        report = json.loads((folder / "check.json").read_text(encoding="utf-8-sig"))
        code = wt.DWORD()
        must(exit_code(checker, ct.byref(code)))
        if code.value:
            raise RuntimeError(str(report))
        return report
    finally:
        if previous_home is None:
            os.environ.pop("CODEX_HOME", None)
        else:
            os.environ["CODEX_HOME"] = previous_home
        (folder / "close-editor").write_bytes(b"")
        forced, codes = [], {}
        for role, handle in handles.items():
            if wait(handle, 3000) != 0:
                terminate(handle, 124)
                wait(handle, 2000)
                forced.append(role)
            code = wt.DWORD()
            codes[role] = code.value if exit_code(handle, ct.byref(code)) else None
            close(handle)
        must(close_desktop(desktop))
        if report is not None:
            report["private desktop closed"] = True
            report["private fixture process exit codes"] = codes
        if forced:
            raise RuntimeError("Private fixture cleanup exceeded its deadline for " + ", ".join(forced))
        if report is not None and any(code != 0 for code in codes.values()):
            raise RuntimeError("Private fixture returned an error " + str(codes))


def inputs(folder):
    home = folder / "synthetic-home"
    database = home / "sqlite" / "codex.db"
    database.parent.mkdir(parents=True)
    with closing(sqlite3.connect(database)) as con, con:
        con.execute("CREATE TABLE local_thread_catalog(host_id TEXT NOT NULL,thread_id TEXT NOT NULL,display_title TEXT NOT NULL,source_kind TEXT,missing_candidate INTEGER NOT NULL,PRIMARY KEY(host_id,thread_id))")
        con.execute("CREATE TABLE local_thread_catalog_hosts(host_id TEXT PRIMARY KEY,host_kind TEXT)")
        con.execute("INSERT INTO local_thread_catalog_hosts VALUES ('local','local')")
        con.executemany("INSERT INTO local_thread_catalog VALUES ('local',? ,? ,'codex',0)",
                        [(A, "acceptance-a-private"), (B, "acceptance-b-private"), (C, "acceptance-c-private"),
                         (D, "acceptance-d-private")])
    duplicate = home / "collision-catalog" / "sqlite" / "codex.db"
    duplicate.parent.mkdir(parents=True)
    with closing(sqlite3.connect(database)) as source, closing(sqlite3.connect(duplicate)) as changed, changed:
        source.backup(changed)
        changed.execute("UPDATE local_thread_catalog SET display_title=? WHERE thread_id=?", ("acceptance-a-private", B))
    now = datetime.now(timezone.utc)
    timestamp = now.isoformat()
    day = home / "sessions" / now.strftime("%Y/%m/%d")
    day.mkdir(parents=True)

    def event(kind, payload):
        return json.dumps({"timestamp": timestamp, "type": kind, "payload": payload}, ensure_ascii=False)

    def write_session(owner, data):
        turn = str(uuid.uuid4())
        rows = [event("session_meta", {"id": owner, "thread_source": "user", "cwd": "D:/fixture-project-private"}),
                event("event_msg", {"type": "task_started", "turn_id": turn, "model_context_window": 1000}),
                event("event_msg", {"type": "user_message", "turn_id": turn, "message": "acceptance-prompt-private"})]
        rows.extend(data(turn))
        path = day / ("rollout-" + now.strftime("%Y-%m-%dT%H-%M-%S") + "-" + owner + ".jsonl")
        path.write_text("\n".join(rows) + "\n", encoding="utf-8")

    def sample(owner, turn, values):
        return [event("token_usage_record", {"thread_id": owner, "turn_id": turn, "response_id": "fixture-r",
                                              "usage": values, "thread_token_usage": values}),
                event("event_msg", {"type": "token_count", "turn_id": turn, "info":
                                    {"last_token_usage": values, "total_token_usage": values, "model_context_window": 1000}})]

    write_session(A, lambda t: sample(A, t, {"input_tokens": 185, "cached_input_tokens": 110, "output_tokens": 15,
                                             "reasoning_output_tokens": 4, "total_tokens": 200}))
    # Equal native context percentage across these two chats must never match the wrong owner.
    write_session(B, lambda t: sample(B, t, {"input_tokens": 165, "output_tokens": 35, "total_tokens": 200}))
    # Valid container with an unrelated/new payload exercises absence of trustworthy counters.
    write_session(C, lambda t: [event("future_writer_event", {"private_field": "acceptance-unknown-private", "value": 8400022})])
    # The next opaque record gives no token-related name. A reader must withdraw the
    # previously observed 265 input tokens even without a clue about its measurement type.
    write_session(D, lambda t: sample(D, t, {"input_tokens": 265, "cached_input_tokens": 40, "output_tokens": 35,
                                             "reasoning_output_tokens": 2, "total_tokens": 300}) +
                  [event("future_writer_event", {"a": 8400023, "b": {"c": "acceptance-opaque-private"}})])
    return home


def recorded(exe, folder, home):
    importer = folder / "ImportSystemUia.exe"
    run([CSC, "/nologo", "/target:exe", "/platform:x64", "/langversion:5", "/out:" + str(importer),
         PROJECT / "scripts" / "ImportSystemUia.cs"], folder)
    run([importer], folder)
    program = folder / "RecordedAcceptance.exe"
    flags = ["/nologo", "/noconfig", "/nostdlib+", "/langversion:5", "/platform:x64", "/target:exe",
             "/optimize+", "/warnaserror+", "/codepage:65001", "/utf8output", "/main:RecordedAcceptance"]
    libraries = ["mscorlib", "System", "System.Core", "System.Drawing", "System.Web.Extensions",
                 "System.Windows.Forms", "System.Security", "System.Xml", "System.Numerics"]
    src = sorted((PROJECT / "src").rglob("*.cs"), key=lambda x: str(x).casefold())
    run([CSC] + flags + ["/out:" + str(program), "/link:" + str(folder / "WindowsUia.dll")] +
        ["/r:" + str(FRAMEWORK / (x + ".dll")) for x in libraries] + src +
        [HERE / "RecordedAcceptance.cs", HERE / "RecordedTree.cs", HERE / "MethodParity.cs"], folder)
    env = dict(os.environ, CODEX_HOME=str(home))
    env.pop("CODEX_THREAD_ID", None)
    return json.loads(run([program, exe, home], folder, timeout=80, env=env))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, default=PROJECT / "CodexNearStats.exe")
    parser.add_argument("--scratch", type=Path, default=Path(tempfile.gettempdir()))
    parser.add_argument("--only", choices=["recorded", "native"])
    args = parser.parse_args()
    exe = args.exe.resolve(strict=True)
    shell = shutil.which("pwsh") or shutil.which("powershell")
    if not shell:
        raise RuntimeError("PowerShell is required for the package's verification-directory check")
    run([shell, "-NoProfile", "-NonInteractive", "-Command",
         ". './scripts/SafePaths.ps1'\nAssert-MonitorTestPath -Path $env:NEAR_STATS_TEST_SCRATCH"], PROJECT,
        env=dict(os.environ, NEAR_STATS_TEST_SCRATCH=str(args.scratch.absolute())))
    args.scratch.mkdir(parents=True, exist_ok=True)
    folder = Path(tempfile.mkdtemp(prefix="compat-acceptance-", dir=args.scratch)).resolve()
    home = inputs(folder)

    def snapshot():
        return {p.relative_to(home): (p.stat().st_mtime_ns, hashlib.sha256(p.read_bytes()).hexdigest())
                for p in home.rglob("*") if p.is_file()}

    initial = snapshot()
    result = {"exeSha256": hashlib.sha256(exe.read_bytes()).hexdigest()}
    if args.only != "native":
        result["recorded"] = recorded(exe, folder, home)
    if args.only != "recorded":
        result["privateDesktop"] = native(exe, folder)
    if initial != snapshot():
        raise AssertionError("Synthetic input set, times or content changed")
    result["syntheticInputsUnmodified"] = True
    result["syntheticInputFiles"] = len(initial)
    (folder / "report.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(result, ensure_ascii=True))


if __name__ == "__main__":
    main()
