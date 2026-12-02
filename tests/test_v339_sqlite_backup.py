import ctypes as C, ctypes.util, hashlib, pathlib, sqlite3, tempfile, time
lib=C.CDLL(ctypes.util.find_library('sqlite3'))
P=C.c_void_p
for n,r,a in [('sqlite3_open_v2',C.c_int,[C.c_char_p,C.POINTER(P),C.c_int,P]),('sqlite3_close',C.c_int,[P]),('sqlite3_busy_timeout',C.c_int,[P,C.c_int]),('sqlite3_backup_init',P,[P,C.c_char_p,P,C.c_char_p]),('sqlite3_backup_step',C.c_int,[P,C.c_int]),('sqlite3_backup_finish',C.c_int,[P])]:
    f=getattr(lib,n); f.restype=r; f.argtypes=a

def snap(src,dst,limit=2.0,pages=128,hook=None):
    # Native Linux exercise of the algorithm; not the Windows P/Invoke runner.
    with dst.open('xb'): pass
    s,d,b=P(),P(),None
    try:
        assert lib.sqlite3_open_v2((src.as_uri()+'?mode=ro').encode(),C.byref(s),1|64,None)==0
        assert lib.sqlite3_open_v2(str(dst).encode(),C.byref(d),2,None)==0
        assert lib.sqlite3_busy_timeout(s,100)==lib.sqlite3_busy_timeout(d,100)==0
        b=lib.sqlite3_backup_init(d,b'main',s,b'main'); assert b
        deadline=time.monotonic()+limit
        while True:
            if time.monotonic()>=deadline: raise TimeoutError('backup deadline')
            rc=lib.sqlite3_backup_step(b,pages)
            if rc==101: break
            if rc not in (0,5,6): raise RuntimeError(rc)
            if hook: hook()
            time.sleep(.005 if rc==0 else .025)
        rc=lib.sqlite3_backup_finish(b); b=None; assert rc==0
    finally:
        if b: lib.sqlite3_backup_finish(b)
        if d: assert lib.sqlite3_close(d)==0
        if s: assert lib.sqlite3_close(s)==0
    with sqlite3.connect(dst) as db:
        assert db.execute('pragma journal_mode=delete').fetchone()==('delete',)
        assert db.execute('pragma integrity_check').fetchone()==('ok',)
    assert not any(pathlib.Path(str(dst)+x).exists() for x in ('-wal','-shm','-journal'))

def check(ok,name):
    assert ok,name
    print('PASS',name)

def digest(path): return hashlib.sha256(path.read_bytes()).hexdigest()
with tempfile.TemporaryDirectory() as td:
    root=pathlib.Path(td); src=root/'source.db'; dst=root/'snapshot.db'
    with sqlite3.connect(src) as w:
        w.execute('pragma journal_mode=wal'); w.execute('pragma wal_autocheckpoint=0')
        w.execute('create table t(id integer primary key, value blob)'); w.commit()
        w.execute('pragma wal_checkpoint(truncate)')
        base=digest(src)
        w.executemany('insert into t values(?,?)',[(i,b'x'*4096) for i in range(1,151)]); w.commit()
        wal=pathlib.Path(str(src)+'-wal'); before=digest(wal)
        check(wal.stat().st_size>0 and digest(src)==base,'committed rows reside in uncheckpointed WAL')
        w.execute('insert into t values(999,?)',(b'uncommitted',))
        snap(src,dst)
        with sqlite3.connect(dst) as d:
            check(d.execute('select count(*) from t').fetchone()==(150,),'snapshot includes committed WAL rows')
            check(d.execute('select count(*) from t where id=999').fetchone()==(0,),'uncommitted transaction excluded')
        check(digest(src)==base and digest(wal)==before,'backup does not checkpoint or change source bytes')
        check(not any(pathlib.Path(str(dst)+x).exists() for x in ('-wal','-shm','-journal')),'standalone snapshot without sidecars')
        w.rollback(); saved=digest(dst)
        try: snap(src,dst); raise AssertionError('overwrote destination')
        except FileExistsError: pass
        check(digest(dst)==saved,'existing destination untouched')
        changed=[False]
        def writer():
            if not changed[0]:
                w.execute('update t set value=?',(b'y'*4096,)); w.commit(); changed[0]=True
        other=root/'concurrent.db'; snap(src,other,pages=8,hook=writer)
        with sqlite3.connect(other) as d:
            check(changed[0] and d.execute('select count(distinct value), count(*) from t').fetchone()==(1,150),'concurrent commit gives coherent snapshot')
    locked=root/'locked.db'
    with sqlite3.connect(locked) as w:
        w.execute('create table a(x)'); w.commit(); w.execute('begin exclusive'); w.execute('insert into a values(1)')
        started=time.monotonic()
        try: snap(locked,root/'timeout.db',limit=.25); raise AssertionError('expected busy deadline')
        except TimeoutError: pass
        check(time.monotonic()-started<2,'busy retry bounded and fails closed')
        w.rollback()
print('8/8 native SQLite algorithm checks passed; Windows integration NOT_RUN')
