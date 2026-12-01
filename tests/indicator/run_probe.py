"""Run two versioned, synthetic Win32 hosts on separate, unswitched private desktops."""
import ctypes as ct
from ctypes import wintypes as wt
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid


HERE = Path(__file__).resolve().parent
SOURCE = HERE.parents[1] / 'src' / 'nearby'
if not SOURCE.is_dir():  # TestComponents.ps1 copies the four sources next to its tests/ folder.
    SOURCE = HERE.parent
if len(sys.argv) > 2:
    raise SystemExit('usage: run_probe.py [scratch-directory]')
BASE = Path(sys.argv[1]).resolve() if len(sys.argv) == 2 else HERE.parent / 'qa'
RUN = BASE / ('run-' + time.strftime('%Y%m%d-%H%M%S') + '-' + uuid.uuid4().hex[:6])
RUN.mkdir(parents=True)
compiler = str(Path(os.environ['WINDIR']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe')
prod = ['IndicatorGeometry.cs', 'IndicatorArt.cs', 'IndicatorWindows.cs', 'NearbyIndicator.cs']
common = [compiler, '/nologo', '/langversion:5', '/platform:x64', '/optimize+', '/warnaserror+', '/codepage:65001',
          '/r:System.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll']
dll = RUN / 'DesktopMonitor.Nearby.dll'
subprocess.run(common + ['/target:library', '/define:NEARBY_STANDALONE_LIBRARY', '/out:' + str(dll)] + prod, check=True, cwd=SOURCE)

user32 = ct.WinDLL('user32', use_last_error=True)
kernel32 = ct.WinDLL('kernel32', use_last_error=True)


class STARTUPINFO(ct.Structure):
    _fields_ = [('cb', wt.DWORD), ('lpReserved', wt.LPWSTR), ('lpDesktop', wt.LPWSTR), ('lpTitle', wt.LPWSTR),
                ('dwX', wt.DWORD), ('dwY', wt.DWORD), ('dwXSize', wt.DWORD), ('dwYSize', wt.DWORD),
                ('dwXCountChars', wt.DWORD), ('dwYCountChars', wt.DWORD), ('dwFillAttribute', wt.DWORD),
                ('dwFlags', wt.DWORD), ('wShowWindow', wt.WORD), ('cbReserved2', wt.WORD), ('lpReserved2', wt.LPBYTE),
                ('hStdInput', wt.HANDLE), ('hStdOutput', wt.HANDLE), ('hStdError', wt.HANDLE)]


class PROCESSINFO(ct.Structure):
    _fields_ = [('hProcess', wt.HANDLE), ('hThread', wt.HANDLE), ('dwProcessId', wt.DWORD), ('dwThreadId', wt.DWORD)]


def api(lib, name, result, *params):
    call = getattr(lib, name)
    call.restype = result
    call.argtypes = params
    return call


create_desktop = api(user32, 'CreateDesktopW', wt.HANDLE, wt.LPCWSTR, wt.LPCWSTR, wt.LPVOID, wt.DWORD, wt.DWORD, wt.LPVOID)
close_desktop = api(user32, 'CloseDesktop', wt.BOOL, wt.HANDLE)
get_station = api(user32, 'GetProcessWindowStation', wt.HANDLE)
get_info = api(user32, 'GetUserObjectInformationW', wt.BOOL, wt.HANDLE, ct.c_int, wt.LPVOID, wt.DWORD, ct.POINTER(wt.DWORD))
create_proc = api(kernel32, 'CreateProcessW', wt.BOOL, wt.LPCWSTR, wt.LPWSTR, wt.LPVOID, wt.LPVOID, wt.BOOL, wt.DWORD,
                  wt.LPVOID, wt.LPCWSTR, ct.POINTER(STARTUPINFO), ct.POINTER(PROCESSINFO))
wait_proc = api(kernel32, 'WaitForSingleObject', wt.DWORD, wt.HANDLE, wt.DWORD)
get_exit = api(kernel32, 'GetExitCodeProcess', wt.BOOL, wt.HANDLE, ct.POINTER(wt.DWORD))
close_handle = api(kernel32, 'CloseHandle', wt.BOOL, wt.HANDLE)
end_child = api(kernel32, 'TerminateProcess', wt.BOOL, wt.HANDLE, wt.UINT)


def check(result):
    if not result:
        raise ct.WinError(ct.get_last_error())
    return result


station = ct.create_unicode_buffer(512)
needed = wt.DWORD()
check(get_info(get_station(), 2, station, ct.sizeof(station), ct.byref(needed)))


def start(exe, folder, name, children, role):
    si = STARTUPINFO()
    si.cb = ct.sizeof(si)
    si.lpDesktop = station.value + '\\' + name
    pi = PROCESSINFO()
    cmd = ct.create_unicode_buffer(subprocess.list2cmdline([str(exe), role, str(folder), name]))
    check(create_proc(str(exe), cmd, None, None, False, 0x08000000, None, str(folder), ct.byref(si), ct.byref(pi)))
    close_handle(pi.hThread)
    children.append((role, pi.hProcess))
    return pi.hProcess


def run(version, defines):
    folder = RUN / version
    folder.mkdir()
    exe = folder / 'DesktopMonitor.Nearby.Probe.exe'
    shutil.copy2(dll, folder / dll.name)
    subprocess.run(common + defines + ['/target:winexe', '/r:System.Web.Extensions.dll', '/r:' + str(dll),
                                       '/out:' + str(exe), str(HERE / 'IndicatorProbe.cs')], check=True)
    name = 'NearbyIndicatorQA_' + uuid.uuid4().hex
    desktop = check(create_desktop(name, None, None, 0, 0xC7, None))
    children = []
    shutdown = {}
    try:
        host = start(exe, folder, name, children, 'editor')
        deadline = time.monotonic() + 12
        while not (folder / 'ready.txt').is_file():
            if wait_proc(host, 0) == 0 or time.monotonic() >= deadline:
                error = folder / 'editor-error.txt'
                raise RuntimeError(error.read_text(encoding='utf-8-sig') if error.exists() else 'Private editor did not start')
            time.sleep(.02)
        probe = start(exe, folder, name, children, 'check')
        if wait_proc(probe, 45000) != 0:
            raise TimeoutError('Private UI test timed out')
    finally:
        (folder / 'stop').write_text('exit', encoding='ascii')
        for role, child in reversed(children):
            graceful = wait_proc(child, 3000) == 0
            if not graceful:
                end_child(child, 124)
                wait_proc(child, 2000)
            code = wt.DWORD()
            shutdown[role] = {'exit_code': code.value if get_exit(child, ct.byref(code)) else None, 'graceful': graceful}
            close_handle(child)
        desktop_closed = bool(close_desktop(desktop))
    result = folder / 'result.json'
    if not result.is_file():
        raise RuntimeError('Private check produced no report: ' + str(folder))
    report = json.loads(result.read_text(encoding='utf-8-sig'))
    report.update(private_process_exit=shutdown, private_desktop_handle_closed=desktop_closed)
    result.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    if not (report.get('passed') and report.get('fixture_file_version') == version and desktop_closed and
            all(item['graceful'] and item['exit_code'] == 0 for item in shutdown.values())):
        raise RuntimeError(str(result) + ' ' + report.get('error', str(shutdown)))
    print(version, len(report['checks']), 'checks passed', result, flush=True)
    return report


reports = [run('26.1120.6357.0', []), run('31.4.99.0', ['/define:FUTURE_PACKAGE_FIXTURE'])]
assert len({r['tested_dll_sha256'] for r in reports}) == 1
