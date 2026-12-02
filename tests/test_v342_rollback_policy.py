"""Portable filesystem oracle for V342 rollback policy; not the Windows C# engine."""
import hashlib
import json
import pathlib
import shutil
import tempfile


def inventory(root):
    result = {'D:.': ''}
    for path in sorted(root.rglob('*')):
        if path.is_symlink():
            raise ValueError('link not allowed')
        relative = path.relative_to(root).as_posix()
        result[('D:' if path.is_dir() else 'F:') + relative] = (
            '' if path.is_dir() else hashlib.sha256(path.read_bytes()).hexdigest())
    return result


def require(root, expected):
    if inventory(root) != expected:
        raise ValueError('approved inventory changed')


def prepare(backup, prepared, receipt, approved, hook=None):
    raw = receipt.read_bytes()
    if hashlib.sha256(raw).hexdigest() != approved:
        raise ValueError('receipt changed')
    manifest = json.loads(raw)
    require(backup, manifest)
    if hook:
        hook()
    shutil.copytree(backup, prepared)
    require(prepared, manifest)
    require(backup, manifest)
    return manifest


def preserve(live, prepared, dirs=('Data', 'Attachments'), files=('appsettings.json',)):
    # Preflight all protected paths before writing the prepared copy.
    data = {}
    settings = {}
    for relative in dirs:
        current, previous = live / relative, prepared / relative
        if not current.exists() and not previous.exists():
            continue
        if not current.is_dir() or (previous.exists() and not previous.is_dir()):
            raise ValueError('absent or conflicting data directory')
        expected = inventory(current)
        if previous.exists() and not inventory(previous).keys() <= expected.keys():
            raise ValueError('historical-only data')
        data[relative] = expected
    for relative in files:
        current, previous = live / relative, prepared / relative
        if not current.exists():
            if previous.exists():
                raise ValueError('historical-only settings')
            continue
        if not current.is_file() or (previous.exists() and not previous.is_file()):
            raise ValueError('settings conflict')
        settings[relative] = current.read_bytes()
    for relative, expected in data.items():
        shutil.copytree(live / relative, prepared / relative, dirs_exist_ok=True)
        require(live / relative, expected)
        require(prepared / relative, expected)
    for relative, content in settings.items():
        (prepared / relative).write_bytes(content)
        assert (live / relative).read_bytes() == (prepared / relative).read_bytes() == content


def rejects(action):
    try:
        action()
    except (ValueError, FileExistsError):
        return True
    return False


def check(ok, label):
    assert ok, label
    print('PASS', label)


with tempfile.TemporaryDirectory() as temp:
    root = pathlib.Path(temp)
    live, backup, prepared = (root / name for name in ('live', 'backup', 'prepared'))
    for path in (live, backup):
        (path / 'Data').mkdir(parents=True)
        (path / 'Data' / 'record').write_text('old' if path == backup else 'current')
        (path / 'appsettings.json').write_text('old settings' if path == backup else 'current settings')
        (path / 'release.dll').write_text('old binary' if path == backup else 'current binary')
    (live / 'Data' / 'new').write_text('new data')
    (live / 'Attachments').mkdir()
    (live / 'Attachments' / 'new').write_text('new attachment')
    expected = inventory(backup)
    receipt = root / 'backup.complete.json'
    receipt.write_text(json.dumps(expected, sort_keys=True))
    approved = hashlib.sha256(receipt.read_bytes()).hexdigest()
    original_live = inventory(live)
    prepare(backup, prepared, receipt, approved)
    check(inventory(prepared) == expected, 'approved rollback payload prepared before touching live')
    check(rejects(lambda: prepare(backup, prepared, receipt, approved)), 'existing prepared folder refused')
    preserve(live, prepared)
    check(inventory(prepared / 'Data') == inventory(live / 'Data'), 'current data exact inventory preserved')
    check(inventory(prepared / 'Attachments') == inventory(live / 'Attachments'), 'new attachment directory preserved')
    check((prepared / 'appsettings.json').read_text() == 'current settings', 'current configuration preserved')
    check((prepared / 'release.dll').read_text() == 'old binary', 'old release binary preserved')
    check(inventory(live) == original_live and inventory(backup) == expected, 'live and historical backup untouched')
    stale = root / 'stale'; shutil.copytree(backup, stale)
    (stale / 'Data' / 'deleted').write_text('historical record')
    stale_before = inventory(stale)
    check(rejects(lambda: preserve(live, stale)) and inventory(stale) == stale_before, 'historical-only file refuses before prepared writes')
    stale_dir = root / 'stale-dir'; shutil.copytree(backup, stale_dir)
    (stale_dir / 'Data' / 'deleted-empty').mkdir()
    check(rejects(lambda: preserve(live, stale_dir)), 'historical-only empty directory rejected')
    absent = root / 'absent-settings'; shutil.copytree(backup, absent)
    (live / 'appsettings.json').unlink()
    check(rejects(lambda: preserve(live, absent)), 'deleted production setting not resurrected')
    receipt.write_text(receipt.read_text() + '\n')
    check(rejects(lambda: prepare(backup, root / 'changed-receipt', receipt, approved)), 'changed approved receipt rejected')
    receipt.write_text(json.dumps(expected, sort_keys=True))
    def tamper():
        (backup / 'release.dll').write_text('tampered after initial verification')
    check(rejects(lambda: prepare(backup, root / 'raced-copy', receipt, approved, tamper)), 'backup change during copy rejected against original inventory')
print('12/12 portable rollback policy checks passed; Windows integration NOT_RUN')
