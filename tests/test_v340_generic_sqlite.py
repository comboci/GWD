"""Exercise native SQLite snapshot invariants on Linux; not the Windows C# wrapper."""
import base64
import gzip
import hashlib
import pathlib
import sqlite3
import tempfile


def verify(path):
    if any(pathlib.Path(str(path) + suffix).exists() for suffix in ('-wal', '-shm', '-journal')):
        raise ValueError('snapshot has sidecar')
    before = hashlib.sha256(path.read_bytes()).digest()
    with sqlite3.connect(path.as_uri() + '?mode=ro&immutable=1', uri=True) as db:
        if db.execute('PRAGMA integrity_check').fetchall() != [('ok',)]:
            raise ValueError('snapshot integrity check failed')
    assert hashlib.sha256(path.read_bytes()).digest() == before


def reject(action):
    try:
        action()
    except (ValueError, sqlite3.DatabaseError):
        return True
    return False


def check(ok, name):
    assert ok, name
    print('PASS', name)


with tempfile.TemporaryDirectory() as temp:
    root = pathlib.Path(temp)
    source = root / 'داده #1.db'
    with sqlite3.connect(source) as db:
        db.execute('PRAGMA page_size=512')
        db.execute('CREATE TABLE parent(id INTEGER PRIMARY KEY)')
        db.execute('CREATE TABLE child(id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id))')
        db.execute('INSERT INTO parent VALUES(1)')
        db.execute('INSERT INTO child VALUES(1,1)')
        db.commit()
    verify(source)
    check(True, 'generic schema and Unicode URI')
    initial = source.read_bytes()
    check(source.read_bytes() == initial, 'read-only immutable verification leaves bytes unchanged')
    print('FIXTURE_BASE64', base64.b64encode(gzip.compress(initial, mtime=0)).decode())
    corrupt = root / 'corrupt.db'
    damaged = bytearray(initial)
    damaged[100] = 255
    corrupt.write_bytes(damaged)
    check(reject(lambda: verify(corrupt)), 'corrupt page rejected despite valid SQLite header')
    invalid = root / 'invalid.db'
    invalid.write_bytes(b'not a database')
    check(reject(lambda: verify(invalid)), 'non-database rejected')
    for suffix in ('-wal', '-shm', '-journal'):
        sidecar = pathlib.Path(str(source) + suffix)
        sidecar.write_bytes(b'fixture')
        check(reject(lambda: verify(source)), f'{suffix} sidecar rejected without deleting it')
        assert sidecar.read_bytes() == b'fixture'
        sidecar.unlink()
    with sqlite3.connect(source) as db:
        db.execute('PRAGMA foreign_keys=OFF')
        db.execute('INSERT INTO child VALUES(2,999)')
        db.commit()
        assert db.execute('PRAGMA foreign_key_check').fetchall()
    verify(source)
    check(True, 'generic physical check does not impose application-specific FK policy')
print('8/8 native SQLite snapshot checks passed; Windows C# wrapper NOT_RUN')
