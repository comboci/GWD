"""Portable SQLite lifecycle oracle; not the Windows GWD service or UI test."""
import contextlib
import hashlib
import json
import pathlib
import shutil
import sqlite3
import tempfile
import uuid

KIND = 'SQLITE_DATABASE_ONLY_ONLINE_V1'
DB = 'snapshot.db'
MANIFEST = 'sqlite-online-backup.json'


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check(ok, label):
    assert ok, label
    print('PASS', label)


def expect_failure(action):
    try:
        action()
    except (ValueError, FileExistsError, FileNotFoundError, sqlite3.DatabaseError):
        return True
    return False


def snapshot(source, dest):
    with dest.open('xb'):
        pass
    with contextlib.closing(sqlite3.connect(source.as_uri() + '?mode=ro', uri=True)) as src:
        with contextlib.closing(sqlite3.connect(dest)) as dst:
            src.backup(dst, pages=8, sleep=.01)
            assert dst.execute('PRAGMA journal_mode=DELETE').fetchone() == ('delete',)


def verified(folder, binding, approved=None):
    if {p.name for p in folder.iterdir()} != {DB, MANIFEST}:
        raise ValueError('incomplete or unexpected inventory')
    raw = (folder / MANIFEST).read_bytes()
    proof = hashlib.sha256(raw).hexdigest()
    if approved is not None and approved != proof:
        raise ValueError('stale approval')
    m = json.loads(raw)
    if m['kind'] != KIND or m['id'] != folder.name or m['binding'] != binding or m['file'] != DB:
        raise ValueError('wrong database-only identity')
    data = folder / DB
    if data.stat().st_size != m['bytes'] or digest(data) != m['sha256']:
        raise ValueError('payload changed')
    with contextlib.closing(sqlite3.connect(data.as_uri() + '?mode=ro&immutable=1', uri=True)) as db:
        if db.execute('PRAGMA integrity_check').fetchall() != [('ok',)]:
            raise ValueError('invalid snapshot')
    return m, proof


def restore(folder, target, binding, approved):
    m, proof = verified(folder, binding, approved)
    target.mkdir()
    with (folder / DB).open('rb') as src, (target / DB).open('xb') as dst:
        shutil.copyfileobj(src, dst)
    if digest(target / DB) != m['sha256']:
        raise ValueError('copy differs')
    verified(folder, binding, approved)
    (target / 'sqlite-online-restore-drill.json').write_text(json.dumps({'sourceManifestSha256': proof}))


with tempfile.TemporaryDirectory() as temp:
    root = pathlib.Path(temp)
    live = root / 'داده #1.db'
    backup = root / uuid.uuid4().hex
    backup.mkdir()
    binding = 'project-A-db-A'
    with contextlib.closing(sqlite3.connect(live)) as writer:
        writer.execute('PRAGMA journal_mode=WAL')
        writer.execute('PRAGMA wal_autocheckpoint=0')
        writer.execute('CREATE TABLE records(id INTEGER PRIMARY KEY, note TEXT)')
        writer.execute("INSERT INTO records VALUES (1,'committed')")
        writer.commit()
        writer.execute("INSERT INTO records VALUES (2,'pending')")
        main_hash, wal_hash = digest(live), digest(pathlib.Path(str(live) + '-wal'))
        snapshot(live, backup / DB)
        with contextlib.closing(sqlite3.connect(backup / DB)) as reader:
            check(reader.execute('SELECT * FROM records').fetchall() == [(1, 'committed')], 'generic WAL snapshot: committed only, Unicode source')
        check(digest(live) == main_hash and digest(pathlib.Path(str(live) + '-wal')) == wal_hash, 'live database and WAL unchanged')
        check(expect_failure(lambda: verified(backup, binding)), 'partial folder without manifest rejected')
        m = {'kind': KIND, 'id': backup.name, 'binding': binding, 'file': DB,
             'bytes': (backup / DB).stat().st_size, 'sha256': digest(backup / DB)}
        (backup / MANIFEST).write_text(json.dumps(m))
        _, proof = verified(backup, binding)
        check(True, 'database-only receipt and structural integrity accepted')
        check(expect_failure(lambda: verified(backup, 'other-project')), 'foreign project/database binding rejected')
        wrong_kind = dict(m, kind='RECOVERY_POINT')
        (backup / MANIFEST).write_text(json.dumps(wrong_kind))
        check(expect_failure(lambda: verified(backup, binding)), 'coordinated recovery point not accepted as DB-only backup')
        (backup / MANIFEST).write_text(json.dumps(m) + '\n')
        check(expect_failure(lambda: verified(backup, binding, proof)), 'changed manifest after approval rejected')
        (backup / MANIFEST).write_text(json.dumps(m))
        (backup / 'unexpected.txt').write_text('extra')
        check(expect_failure(lambda: verified(backup, binding, proof)), 'extra backup entry rejected')
        (backup / 'unexpected.txt').unlink()
        target = root / 'isolated-drill'
        restore(backup, target, binding, proof)
        check(digest(target / DB) == m['sha256'] and (target / 'sqlite-online-restore-drill.json').exists(), 'isolated restore exact hash and receipt')
        check(expect_failure(lambda: restore(backup, target, binding, proof)), 'existing restore destination rejected')
        with (backup / DB).open('ab') as stream:
            stream.write(b'tamper')
        check(expect_failure(lambda: verified(backup, binding, proof)), 'tampered snapshot rejected')
        check(digest(live) == main_hash and digest(pathlib.Path(str(live) + '-wal')) == wal_hash, 'restore drill never replaces live database')
        writer.rollback()
print('12/12 portable lifecycle checks passed; Windows integration NOT_RUN')
