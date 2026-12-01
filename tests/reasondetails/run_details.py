"""Render the shipped Windows Forms view on a new, unswitched private desktop."""
import argparse
import ctypes as ct
from ctypes import wintypes as wt
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import uuid


HERE = Path(__file__).resolve().parent
PROJECT = HERE.parent.parent
sys.path.insert(0, str(HERE.parent / "acceptance"))
from run_acceptance import CSC, Startup, ProcessInfo, run


def safe_sample(path):
    if path.stat().st_size > 100_000:
        raise ValueError("Use a small, anonymous aggregate JSON file.")
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if (data.get("scope"), data.get("source"), data.get("history_status")) != (
            "completed_root_turn", "owner_response_receipts", "observed_only"):
        raise ValueError("Unsupported or unverified aggregate scope.")
    date = datetime.fromisoformat(data["verified_utc"].replace("Z", "+00:00"))
    if date.tzinfo is None:
        raise ValueError("verified_utc must include its time zone.")

    def metrics(record, names):
        result = {}
        for name in names.split():
            value = record.get(name)
            if value is not None and (type(value) is not int or not 0 <= value < 2**63):
                raise ValueError("Invalid metric: " + name)
            result[name] = value
        return result

    def settings(record):
        model = record.get("model")
        ok = isinstance(model, str) and re.fullmatch(
            r"(gpt-[0-9.]+(-(astra|sol|terra|luna|mini|nano|codex|pro))?|o[1-9](-mini)?|codex-(mini|max))", model)
        effort = record.get("effort")
        return {"model": model if ok else None,
                "effort": effort if effort in ("none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra") else None}

    result = {"verified_utc": date.isoformat(), **settings(data)}
    result["tier"] = data.get("tier") if data.get("tier") in ("priority", "ultrafast", "default", "flex", "auto", "scale") else None
    for name, fields in (("latest", "reasoning output input cached_input total"), ("turn", "reasoning output requests"),
                         ("agents", "count reasoning output requests"), ("combined", "reasoning output requests")):
        result[name] = metrics(data[name], fields)
    rows = data.get("agent_rows", [])
    if not isinstance(rows, list) or len(rows) > 256:
        raise ValueError("Invalid list of anonymous agent aggregates.")
    result["agent_rows"] = [{**metrics(item, "reasoning output requests"), **settings(item)} for item in rows]
    # No additional strings, IDs, paths or original records are passed to the renderer.
    return result


def private_run(exe, release, folder):
    user = ct.WinDLL("user32", use_last_error=True)
    kernel = ct.WinDLL("kernel32", use_last_error=True)

    def api(lib, name, restype, *argtypes):
        f = getattr(lib, name)
        f.restype, f.argtypes = restype, argtypes
        return f

    def must(value):
        if not value:
            raise ct.WinError(ct.get_last_error())
        return value

    station = api(user, "GetProcessWindowStation", wt.HANDLE)
    info = api(user, "GetUserObjectInformationW", wt.BOOL, wt.HANDLE, ct.c_int, wt.LPVOID, wt.DWORD, ct.POINTER(wt.DWORD))
    create = api(user, "CreateDesktopW", wt.HANDLE, wt.LPCWSTR, wt.LPCWSTR, wt.LPVOID, wt.DWORD, wt.DWORD, wt.LPVOID)
    end = api(user, "CloseDesktop", wt.BOOL, wt.HANDLE)
    spawn = api(kernel, "CreateProcessW", wt.BOOL, wt.LPCWSTR, wt.LPWSTR, wt.LPVOID, wt.LPVOID, wt.BOOL, wt.DWORD,
                wt.LPVOID, wt.LPCWSTR, ct.POINTER(Startup), ct.POINTER(ProcessInfo))
    close = api(kernel, "CloseHandle", wt.BOOL, wt.HANDLE)
    wait = api(kernel, "WaitForSingleObject", wt.DWORD, wt.HANDLE, wt.DWORD)
    exit_code = api(kernel, "GetExitCodeProcess", wt.BOOL, wt.HANDLE, ct.POINTER(wt.DWORD))
    stop = api(kernel, "TerminateProcess", wt.BOOL, wt.HANDLE, wt.UINT)
    name = "ReasoningDetailsQA_" + uuid.uuid4().hex
    station_name, needed = ct.create_unicode_buffer(256), wt.DWORD()
    must(info(station(), 2, station_name, ct.sizeof(station_name), ct.byref(needed)))
    desktop = must(create(name, None, None, 0, 0xc7, None))
    process = ProcessInfo()
    try:
        startup = Startup()
        startup.cb, startup.desktop = ct.sizeof(startup), station_name.value + chr(92) + name
        cmd = ct.create_unicode_buffer(subprocess.list2cmdline([str(exe), str(release), str(folder), name]))
        must(spawn(str(exe), cmd, None, None, False, subprocess.CREATE_NO_WINDOW,
                   None, str(folder), ct.byref(startup), ct.byref(process)))
        must(close(process.thread))
        if wait(process.process, 45_000) != 0:
            stop(process.process, 124)
            wait(process.process, 4000)
            raise TimeoutError("Private details window test timed out.")
        code = wt.DWORD()
        must(exit_code(process.process, ct.byref(code)))
        return code.value
    finally:
        if process.process:
            close(process.process)
        must(end(desktop))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, help="Parent directory for a new, independent run")
    parser.add_argument("--release", type=Path, help="Use the requested release binary instead of compiling the four view source files")
    parser.add_argument("--snapshot", type=Path, help="Anonymous numeric aggregate, in the completed_root_turn fixture schema")
    args = parser.parse_args()
    base = args.out.resolve() if args.out else Path(tempfile.gettempdir())
    folder = base / ("details-" + uuid.uuid4().hex[:12])
    folder.mkdir(parents=True)
    common = [CSC, "/nologo", "/langversion:5", "/platform:x64", "/optimize+", "/warnaserror+", "/utf8output",
              "/codepage:65001", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll"]
    if args.release:
        release = args.release.resolve(strict=True)
    else:
        release = folder / "ReasoningDetails.View.dll"
        run([*common, "/target:library", "/out:" + str(release), HERE / "ArchiveContractFixture.cs",
             *sorted((PROJECT / "src/host").glob("ReasoningDetails*.cs"))], folder)
    probe = folder / "DetailsProbe.exe"
    run([*common, "/target:winexe", "/out:" + str(probe), "/r:System.Web.Extensions.dll",
         "/win32manifest:" + str(PROJECT / "src/host/app.manifest"), *sorted(HERE.glob("Probe*.cs"))], folder)
    if args.snapshot:
        (folder / "anonymous.json").write_text(json.dumps(safe_sample(args.snapshot)), encoding="utf-8")
    fingerprint = hashlib.sha256(release.read_bytes()).hexdigest()
    code = private_run(probe, release, folder)
    path = folder / "details.json"
    report = json.loads(path.read_text(encoding="utf-8-sig")) if path.exists() else {}
    report.update(privateDesktopClosed=True, processExitCode=code, assemblySha256=fingerprint,
                  assemblySource="release" if args.release else "isolated-view-sources")
    path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    if code or not report.get("passed") or fingerprint != hashlib.sha256(release.read_bytes()).hexdigest():
        raise RuntimeError(f"Details probe failed: {path}  {report.get('error')}")
    print(json.dumps({"checks": len(report["checks"]), "report": str(path), "screenshots": report["images"]}, ensure_ascii=True))


if __name__ == "__main__":
    main()
