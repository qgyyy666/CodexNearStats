"""Build-and-run-independent fixture checks for the Windows catalog reader."""
import hashlib
import ctypes
import json
import os
from pathlib import Path
import sqlite3
import struct
import subprocess
import tempfile
import threading
import queue
import uuid

base=Path(__file__).resolve().parent
exe=base/'CatalogCheck.exe'
counts=0


def check(condition,name):
    global counts
    if not condition:raise AssertionError(name)
    counts+=1


def gid(i):return str(uuid.UUID(int=i))


def sample(root, requests):
    data=json.dumps([{'Id':gid(key),'Expected':title} for key,title in requests],ensure_ascii=False).encode('utf-8')
    p=subprocess.run([str(exe),'--synthetic',str(root)],input=data,capture_output=True,timeout=12,
                     creationflags=subprocess.CREATE_NO_WINDOW)
    if p.returncode:raise RuntimeError(f'catalog verifier returned {p.returncode}')
    return json.loads(p.stdout)


def fixture(root):
    path=root/'sqlite/codex.db';path.parent.mkdir(parents=True)
    conn=sqlite3.connect(path)
    conn.execute("CREATE TABLE local_thread_catalog(host_id TEXT NOT NULL,thread_id TEXT NOT NULL,display_title TEXT NOT NULL,source_kind TEXT,missing_candidate INTEGER NOT NULL, PRIMARY KEY(host_id,thread_id))")
    conn.execute("CREATE TABLE local_thread_catalog_hosts(host_id TEXT PRIMARY KEY,host_kind TEXT)")
    conn.executemany('INSERT INTO local_thread_catalog_hosts VALUES (?,?)',[('local','local'),('ssh-dev','ssh'),('cloud','chatgpt')])
    conn.commit();return conn,path


def row(c,n,title,host='local',kind='codex',missing=0):
    c.execute('INSERT INTO local_thread_catalog VALUES(?,?,?,?,?)',(host,gid(n),title,kind,missing))


def stamp(path):
    s=path.stat()
    return (s.st_size,s.st_mtime_ns,hashlib.sha256(path.read_bytes()).digest())


def snapshot(root):
    return {p.name:stamp(p) for p in (root/'sqlite').iterdir() if p.is_file()}


def shape(entry,local,exact,unique,found=None):
    if found is None:found=bool(exact)
    return (entry['read'] and entry['local']==local and entry['exact']==exact and entry['unique']==unique
            and entry['found']==found and entry['uniqueMatch']==bool(unique and found))


def main():
    with tempfile.TemporaryDirectory(prefix='catalog-tests-',dir=base) as temp:
        parent=Path(temp);root=parent/'catalog #10% 中文'
        c,path=fixture(root)
        row(c,1,'  标题 🔬  ');row(c,2,'duplicate');row(c,3,'duplicate')
        row(c,4,'other host label');row(c,5,'other host label','ssh-dev')
        row(c,6,'unregistered host duplicate');row(c,7,'unregistered host duplicate','unknown')
        row(c,8,'cross host id');row(c,8,'remote side','ssh-dev')
        row(c,9,'remote only','ssh-dev');row(c,10,'chatgpt','cloud','chatgpt')
        row(c,11,'local chatgpt','local','chatgpt');row(c,12,'marked missing',missing=1)
        row(c,13,'');row(c,14,'Canonical');row(c,15,'canonical');row(c,16,'inert')
        row(c,17,'inert',host='ssh-dev',missing=1);row(c,18,'unregistered unique','unknown')
        row(c,19,'contains \0 text');row(c,20,'x'*1025);row(c,21,'norm')
        row(c,22,'\uFEFFnorm\u00A0');row(c,23,'live and cloud');row(c,24,'live and cloud','cloud','chatgpt')
        row(c,25,'status');row(c,25,'unknown-id','unknown');row(c,26,'pending',kind=None)
        c.commit();c.close()
        before=snapshot(root)
        inp=[(1,'标题 🔬'),(2,'duplicate'),(4,'other host label'),(6,'unregistered host duplicate'),
             (8,'cross host id'),(9,'remote only'),(10,'chatgpt'),(11,'local chatgpt'),(12,'marked missing'),
             (13,''),(14,'Canonical'),(15,'canonical'),(16,'inert'),(18,'unregistered unique'),(19,'contains \0 text'),
             (20,'x'*1025),(21,'norm'),(23,'live and cloud'),(25,'status'),(26,'pending'),(27,'absent'),(1,'TITLE')]
        out=sample(root,inp)
        expected=[(1,1,1),(1,1,0),(1,1,0),(1,1,0),(0,0,0),(0,0,0),(0,0,0),(0,0,0),(0,0,0),
                  (1,0,0),(1,1,1),(1,1,1),(1,1,1),(0,0,0),(1,0,0),(1,0,0),(1,1,0),(1,1,0),(0,0,0),
                  (0,0,0),(0,0,0),(1,1,1,False)]
        for j,(res,args) in enumerate(zip(out,expected)):check(shape(res,*args),'result '+str(j))
        check(all(x['wal'] is False for x in out),'no WAL')
        check(snapshot(root)==before,'all source bytes, mtimes, and file set stable without WAL')
        check(sample(root,[(0,'empty ID')])[0]['read'] is False,'zero GUID')
        check(sample(parent/'absent-dir',[(1,'none')])[0]['read'] is False,'missing database')
        check(not (parent/'absent-dir').exists(),'missing database is never created')
        # Genuine WAL-only additions and renames. Keep a live writer connection, without copying the database.
        live=parent/'wal-active'
        c,live_db=fixture(live)
        c.execute('PRAGMA journal_mode=WAL')
        c.execute('PRAGMA wal_autocheckpoint=0')
        row(c,100,'checkpoint title');c.commit();c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
        c.execute("UPDATE local_thread_catalog SET display_title='uncheckpointed rename' WHERE thread_id=?",(gid(100),))
        row(c,101,'uncheckpointed addition');c.commit()
        before=snapshot(live)
        values=sample(live,[(100,'checkpoint title'),(100,'uncheckpointed rename'),(101,'uncheckpointed addition')])
        check(all(x['wal'] is True for x in values),'external WAL signaled')
        check(shape(values[0],True,1,1,False),'old checkpoint title rejected')
        check(shape(values[1],True,1,1),'committed WAL-only rename immediately visible')
        check(shape(values[2],True,1,1),'committed WAL-only addition immediately visible')
        check(snapshot(live)==before,'WAL writer and all DB/WAL/SHM bytes and mtimes untouched')
        c.execute('UPDATE local_thread_catalog SET display_title=? WHERE thread_id=?',('uncheckpointed rename',gid(101)));c.commit()
        values=sample(live,[(100,'uncheckpointed rename'),(101,'uncheckpointed rename')])
        check(all(shape(x,True,1,0) for x in values),'WAL-only collision blocks both previously unique conversations')
        c.execute('UPDATE local_thread_catalog SET display_title=? WHERE thread_id=?',('uncheckpointed addition',gid(101)));c.commit()
        row(c,102,'uncheckpointed rename','ssh-dev');c.commit()
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],True,1,0),'WAL-only remote owner collision blocks local label')
        c.execute('DELETE FROM local_thread_catalog WHERE thread_id=?',(gid(102),));c.commit()
        c.execute('UPDATE local_thread_catalog_hosts SET host_kind=? WHERE host_id=?',('ssh','local'));c.commit()
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],False,0,0),'WAL-only change in host kind blocks attribution')
        c.execute('UPDATE local_thread_catalog_hosts SET host_kind=? WHERE host_id=?',('local','local'));c.commit()
        c.execute('BEGIN IMMEDIATE')
        c.execute('UPDATE local_thread_catalog SET display_title=? WHERE thread_id=?',('uncommitted',gid(100)))
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],True,1,1),'uncommitted writer does not replace committed title')
        c.rollback()
        # Reuse only this synthetic fixture to test independent damaged replica files.
        for mode in ('mismatch-headers','bad-end-frame','bad-map','bad-title-checksum','missing-shm','linked-wal'):
            bad=parent/mode; (bad/'sqlite').mkdir(parents=True)
            for target in ('codex.db','codex.db-wal','codex.db-shm'):
                if target.endswith('-shm') and mode=='missing-shm':continue
                (bad/'sqlite'/target).write_bytes((live/'sqlite'/target).read_bytes())
            w=bad/'sqlite'/'codex.db-wal';s=bad/'sqlite'/'codex.db-shm'
            if mode=='mismatch-headers':
                with s.open('r+b') as f:f.seek(48+8);b=f.read(1);f.seek(-1,1);f.write(bytes([b[0]^1]))
            if mode=='bad-map':
                with s.open('r+b') as f:f.seek(136);b=f.read(1);f.seek(-1,1);f.write(bytes([b[0]^1]))
            if mode=='bad-end-frame':
                with s.open('rb') as f:f.seek(16);mx=struct.unpack('<I',f.read(4))[0]
                with w.open('r+b') as f:
                    f.seek(8);ps=struct.unpack('>I',f.read(4))[0];f.seek(32+(mx-1)*(24+ps)+4);f.write(b'\0'*4)
            if mode=='bad-title-checksum':
                # The host table's last committed frame supplies a row used by the query.
                with s.open('rb') as f:f.seek(16);mx=struct.unpack('<I',f.read(4))[0]
                with w.open('r+b') as f:
                    f.seek(8);ps=struct.unpack('>I',f.read(4))[0];f.seek(32+(mx-1)*(24+ps)+24+100);b=f.read(1);f.seek(-1,1);f.write(bytes([b[0]^1]))
            if mode=='linked-wal':os.link(w,bad/'sqlite'/'wal-alias')
            before_bad=snapshot(bad)
            check(not sample(bad,[(100,'uncheckpointed rename')])[0]['read'],mode+' refused')
            check(snapshot(bad)==before_bad,mode+' untouched')
        c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
        values=sample(live,[(100,'uncheckpointed rename'),(101,'uncheckpointed addition')])
        check(all(shape(x,True,1,1) for x in values),'renamed and new titles visible after an actual writer checkpoint')
        # All newly linked pages are read from their latest committed frames and verified through DBSTAT.
        for n in range(200,450):row(c,n,'a'*240+str(n))
        c.commit()
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],True,1,1),'valid WAL-only B-tree split is read with no checkpoint')
        c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],True,1,1),'changed tree reopens after writer checkpoint')
        c.execute('CREATE TABLE ignored_payload(body BLOB)');c.commit();c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
        c.execute('INSERT INTO ignored_payload VALUES(zeroblob(14000))');c.commit()
        before=snapshot(live)
        check(shape(sample(live,[(100,'uncheckpointed rename')])[0],True,1,1),'unrelated user table WAL leaves names usable')
        check(snapshot(live)==before,'unrelated data and source directory remain identical')
        # This closed, synthetic replica has no writer handles that could affect the delete-sharing check.
        shared=parent/'shared'; (shared/'sqlite').mkdir(parents=True)
        for target in ('codex.db','codex.db-wal','codex.db-shm'):
            (shared/'sqlite'/target).write_bytes((live/'sqlite'/target).read_bytes())
        ignored=c.execute("SELECT rootpage FROM sqlite_schema WHERE name='ignored_payload'").fetchone()[0]
        with subprocess.Popen([str(exe),'--synthetic-hold',str(shared),gid(100),str(ignored)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,creationflags=subprocess.CREATE_NO_WINDOW) as held:
            response=queue.Queue()
            threading.Thread(target=lambda:response.put(held.stdout.readline().strip()),daemon=True).start()
            try:
                check(response.get(timeout=6)=='ready','current projection contains only requested trees, SQL denies private column')
                from ctypes import wintypes as wt
                api=ctypes.WinDLL('kernel32',use_last_error=True)
                api.CreateFileW.argtypes=[wt.LPCWSTR,wt.DWORD,wt.DWORD,wt.LPVOID,wt.DWORD,wt.DWORD,wt.HANDLE]
                api.CreateFileW.restype=wt.HANDLE;api.CloseHandle.argtypes=[wt.HANDLE]
                for name in ('codex.db','codex.db-wal','codex.db-shm'):
                    handle=api.CreateFileW(str(shared/'sqlite'/name),0x10000,7,None,3,0,None)
                    check(handle!=ctypes.c_void_p(-1).value,'concurrent DELETE access is shared on '+name)
                    api.CloseHandle(handle)
                main=shared/'sqlite'/'codex.db';moved=main.with_name('renamed-original')
                main.rename(moved);main.write_bytes(moved.read_bytes())
                check(moved.is_file() and main.is_file(),'main database name can be replaced while all snapshot handles are held')
                report,_=held.communicate('resume\n',timeout=6)
                check(held.returncode==0 and report.strip()=='changed','identical-byte replacement with a new file ID invalidates proof')
            finally:
                if held.poll() is None:held.kill();held.wait(timeout=5)
        # Keep a cross-host collision present across all revisions while a separate writer commits/checkpoints.
        row(c,500,'uncheckpointed rename','ssh-dev');c.commit();c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
        done=threading.Event(); ready=threading.Event(); errors=[]; writes=[]
        def write_loop():
            writer=sqlite3.connect(live_db,timeout=0,check_same_thread=True)
            try:
                writer.execute('PRAGMA wal_autocheckpoint=0')
                while not done.is_set():
                    writer.execute('UPDATE ignored_payload SET body=randomblob(700)');writer.commit();writes.append(None)
                    if len(writes)%11==0:
                        busy,_,_=writer.execute('PRAGMA wal_checkpoint(TRUNCATE)').fetchone()
                        if busy:raise RuntimeError('writer checkpoint busy')
                    ready.set();done.wait(.001)
            except Exception as exc:errors.append(type(exc).__name__);ready.set()
            finally:writer.close()
        worker=threading.Thread(target=write_loop);worker.start()
        try:
            check(ready.wait(5),'writer started')
            race=sample(live,[(100,'uncheckpointed rename')]*24)
            check(all(not x['uniqueMatch'] and not x['unique'] for x in race),'commit/reset race never attributes a colliding label')
        finally:done.set();worker.join(5)
        check(not worker.is_alive() and len(writes)>=2 and not errors,'writer and truncating checkpoints finish with zero busy failures')
        c.close()
        # Small pages exercise index-interior cells and overflow chains in WITHOUT ROWID tables.
        wide=parent/'wide';wp=wide/'sqlite/codex.db';wp.parent.mkdir(parents=True)
        w=sqlite3.connect(wp);w.execute('PRAGMA page_size=512')
        w.execute('CREATE TABLE local_thread_catalog(host_id TEXT,thread_id TEXT,display_title TEXT,source_kind TEXT,missing_candidate INTEGER,private_payload BLOB,PRIMARY KEY(host_id,thread_id)) WITHOUT ROWID')
        w.execute('CREATE TABLE local_thread_catalog_hosts(host_id TEXT PRIMARY KEY, host_kind TEXT) WITHOUT ROWID')
        w.execute("INSERT INTO local_thread_catalog_hosts VALUES('local','local')")
        for n in range(60):w.execute('INSERT INTO local_thread_catalog VALUES(?,?,?,?,?,zeroblob(1100))',('local',gid(4000+n),'w'*300+str(n),'codex',0))
        w.commit();w.execute('PRAGMA journal_mode=WAL');w.execute('PRAGMA wal_autocheckpoint=0')
        w.execute('UPDATE local_thread_catalog SET display_title=? WHERE thread_id=?',('new-wide',gid(4000)));w.commit()
        check(shape(sample(wide,[(4000,'new-wide')])[0],True,1,1),'WITHOUT ROWID index branches and three-page payload chains')
        before=snapshot(wide);check(shape(sample(wide,[(4001,'w'*300+'1')])[0],True,1,1) and snapshot(wide)==before,'overflow source is stable and returns only the requested name')
        w.execute('PRAGMA wal_checkpoint(TRUNCATE)');w.close()
        # The true root now has children. Point one to itself, then out of bounds, in independent synthetic copies.
        w=sqlite3.connect(wp);tree_root=w.execute("SELECT rootpage FROM sqlite_schema WHERE name='local_thread_catalog'").fetchone()[0];w.close()
        for name,child in [('cycle',tree_root),('absent-page',0x7fffffff)]:
            damaged=parent/name;dp=damaged/'sqlite/codex.db';dp.parent.mkdir(parents=True);data=bytearray(wp.read_bytes())
            pos=(tree_root-1)*512;check(data[pos] in (2,5),'fixture has an interior root')
            data[pos+8:pos+12]=struct.pack('>I',child);dp.write_bytes(data)
            check(not sample(damaged,[(4000,'new-wide')])[0]['read'],name+' is never accepted as a closed catalog tree')
        hard=path.with_name('hardlink-test')
        os.link(path,hard)
        try:check(not sample(root,[(1,'标题 🔬')])[0]['read'],'multiply linked database rejected')
        finally:hard.unlink()
        wrong=parent/'wrong-schema';wp=wrong/'sqlite/codex.db';wp.parent.mkdir(parents=True)
        with sqlite3.connect(wp) as c:
            c.execute("CREATE TABLE local_thread_catalog_hosts(host_id TEXT,host_kind TEXT)")
            c.execute("CREATE VIEW local_thread_catalog AS SELECT 'local' host_id,'example' thread_id,'a' display_title,'codex' source_kind,0 missing_candidate")
        c.close()
        check(not sample(wrong,[(1,'invalid schema')])[0]['read'],'catalog view rejected')
        corrupt=parent/'corrupt';cp=corrupt/'sqlite/codex.db';cp.parent.mkdir(parents=True);cp.write_bytes(b'fixture-corrupt')
        before=stamp(cp);check(not sample(corrupt,[(1,'bad')])[0]['read'],'corrupt input unknown')
        check(stamp(cp)==before,'corrupt input remains byte-identical')
        print('synthetic_checks_passed',counts)


if __name__=='__main__':main()
