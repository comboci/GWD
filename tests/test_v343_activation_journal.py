"""Portable journal policy oracle, not Windows PowerShell or IIS execution."""
import json
import os
import pathlib
import tempfile
import uuid


def publish(path, model):
    pending = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    with pending.open('xb') as f:
        f.write(json.dumps(model).encode())
        f.flush()
        os.fsync(f.fileno())
    # No replacement of an existing completion receipt.
    os.link(pending, path)
    pending.unlink()


def validate(root, journal_path):
    result_path = journal_path.with_name(journal_path.name + '.result')
    if journal_path.is_symlink() or result_path.is_symlink():
        raise ValueError('unsafe receipt')
    j, r = (json.loads(p.read_bytes()) for p in (journal_path, result_path))
    if j['status'] != 'PREPARED' or r['status'] not in ('HEALTHY', 'ROLLED_BACK_HEALTHY', 'ROLLED_BACK_STOPPED'):
        raise ValueError('unverified outcome')
    for key in ('old', 'next'):
        if pathlib.Path(j[key]).resolve().parent != (root / 'releases').resolve():
            raise ValueError('foreign release path')
    if r['old'] != j['old']:
        raise ValueError('old path mismatch')
    if r['status'] == 'HEALTHY':
        if r['next'] != j['next']:
            raise ValueError('next path mismatch')
    else:
        if r['attempted'] != j['next']:
            raise ValueError('attempted path mismatch')
        if type(j['priorRunning']) is not bool or j['priorRunning'] != (r['status'] == 'ROLLED_BACK_HEALTHY'):
            raise ValueError('prior state mismatch')
    if 'activationId' in j:
        if uuid.UUID(hex=j['activationId']).hex != j['activationId'] or j['siteId'] <= 0 or r.get('activationId') != j['activationId'] or r.get('siteId') != j['siteId']:
            raise ValueError('activation identity mismatch')


def rejects(action):
    try:
        action()
    except (ValueError, KeyError, FileNotFoundError, FileExistsError):
        return True
    return False


def check(ok, label):
    assert ok, label
    print('PASS', label)


with tempfile.TemporaryDirectory() as temp:
    root = pathlib.Path(temp)
    releases = root / 'releases'
    releases.mkdir()
    j = {'status': 'PREPARED', 'old': str(releases / 'A'), 'next': str(releases / 'B'), 'priorRunning': True,
         'activationId': uuid.uuid4().hex, 'siteId': 42}
    journal = root / 'activation-test.json'
    result = journal.with_name(journal.name + '.result')
    good = {'status': 'HEALTHY', 'old': j['old'], 'next': j['next'], 'activationId': j['activationId'], 'siteId': 42}
    publish(journal, j)
    check(rejects(lambda: validate(root, journal)), 'missing result blocks next activation')
    publish(result, good)
    validate(root, journal)
    check(True, 'verified healthy result accepted')
    before = result.read_bytes()
    check(rejects(lambda: publish(result, dict(good, status='NOT_ACCEPTED'))) and result.read_bytes() == before, 'completion receipt cannot be overwritten')
    def replace_result(model):
        result.unlink()
        publish(result, model)
    replace_result(dict(good, status='NOT_ACCEPTED'))
    check(rejects(lambda: validate(root, journal)), 'unverified failure result blocks retry')
    replace_result(dict(good, siteId=43))
    check(rejects(lambda: validate(root, journal)), 'foreign site ID rejected')
    replace_result(dict(good, activationId=uuid.uuid4().hex))
    check(rejects(lambda: validate(root, journal)), 'foreign activation ID rejected')
    replace_result(dict(good, next=str(releases / 'C')))
    check(rejects(lambda: validate(root, journal)), 'mismatched release path rejected')
    result.write_text('{"status":')
    check(rejects(lambda: validate(root, journal)), 'truncated result rejected')
    rollback = dict(good, status='ROLLED_BACK_HEALTHY', attempted=j['next'])
    replace_result(rollback)
    validate(root, journal)
    check(True, 'healthy verified rollback permits retry')
    replace_result(dict(rollback, status='ROLLED_BACK_STOPPED'))
    check(rejects(lambda: validate(root, journal)), 'stopped rollback cannot mask previously running state')
    j['priorRunning'] = False
    journal.write_text(json.dumps(j))
    validate(root, journal)
    check(True, 'verified rollback to originally stopped site permits retry')
    j['next'] = str(root / 'foreign')
    journal.write_text(json.dumps(j))
    replace_result(dict(rollback, status='ROLLED_BACK_STOPPED', attempted=j['next']))
    check(rejects(lambda: validate(root, journal)), 'journal path outside retained releases rejected')
print('12/12 portable activation journal policy checks passed; Windows integration NOT_RUN')
