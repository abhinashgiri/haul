#!/usr/bin/env python3
"""Tests Haul's yt-dlp plugin (YtDlpPlugin) with yt-dlp's real code, without the internet or a JavaScript engine.
   python3 Tests/player_cache_test.py FOLDER     FOLDER: where yt-dlp and yt-dlp-ejs are (pip install --target FOLDER ...)
Prints PASS/FAIL per check; exit code 1 when something failed."""
import contextlib
import glob
import importlib.util
import io
import json
import os
import re
import stat
import sys
import tempfile
import threading
import time

sys.dont_write_bytecode = True
sys.path.insert(0, sys.argv[1])
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

import yt_dlp
from yt_dlp.extractor.youtube.jsc import _director, provider as jsc
from yt_dlp.extractor.youtube.jsc._builtin.quickjs import QuickJSJCP
from yt_dlp.utils._jsruntime import JsRuntimeInfo

FILE = os.path.join(ROOT, 'YtDlpPlugin', 'haul', 'yt_dlp_plugins', 'extractor', 'haul_player_cache.py')
spec = importlib.util.spec_from_file_location('haul_player_cache', FILE)
plugin = importlib.util.module_from_spec(spec)
spec.loader.exec_module(plugin)

failed = 0


def check(name, ok, detail=''):
    global failed
    failed += not ok
    print(('PASS ' if ok else 'FAIL ') + name + (f'  {detail}' if not ok else ''), flush=True)


class Engine:
    """Stands in for QuickJS: answers the solver's questions, knows whether it got a raw or a prepared script."""
    def __init__(self):
        self.runs, self.refuse_prepared, self.wrong_answer = [], False, False

    def __call__(self, provider, stdin):
        data, _ = json.JSONDecoder().raw_decode(stdin[stdin.rindex('jsc.default(') + 12:])
        self.runs.append((provider.PROVIDER_NAME, data['type']))
        prepared = data['type'] == 'preprocessed'
        if prepared and self.refuse_prepared:
            return json.dumps({'type': 'error', 'error': 'bad script'})
        if prepared:
            assert data['preprocessed_player'].startswith('PREPARED raw ')
        out = {'type': 'result', 'responses': [
            {'type': 'result', 'data': {c: (c if prepared and self.wrong_answer else f'{c}-solved') for c in r['challenges']}}
            for r in data['requests']]}
        if not prepared:
            out['preprocessed_player'] = 'PREPARED ' + data['player'] + 'é' * 1000
        return json.dumps(out)


engine = Engine()
QuickJSJCP._run_js_runtime = lambda self, stdin: engine(self, stdin)
QuickJSJCP.runtime_info = property(lambda self: JsRuntimeInfo(name='quickjs', path='qjs', version='2026', version_tuple=(2026, 1, 1), supported=True))


def solve(player='https://www.youtube.com/s/player/aaaa/base.js'):
    """One lookup. Returns (all solved, loads of the raw script, engine runs, what yt-dlp printed)."""
    engine.runs = []
    loads = []
    printed = io.StringIO()
    with contextlib.redirect_stderr(printed), yt_dlp.YoutubeDL({'quiet': True, 'cachedir': False, 'js_runtimes': {'quickjs': {}}}) as ydl:
        ie = ydl.get_info_extractor('Youtube')
        ie._load_player = lambda video_id, player_url, fatal=True: loads.append(player_url) or 'raw ' + player_url
        director = _director.initialize_jsc_director(ie)
        answers = director.bulk_solve([
            jsc.JsChallengeRequest(jsc.JsChallengeType.N, jsc.NChallengeInput(player, ['abc']), 'VIDEOID'),
            jsc.JsChallengeRequest(jsc.JsChallengeType.SIG, jsc.SigChallengeInput(player, ['0123']), 'VIDEOID')])
    return len(answers) == 2, len(loads), engine.runs, printed.getvalue()


def files(folder):
    return sorted(glob.glob(os.path.join(folder, '*')))


with tempfile.TemporaryDirectory() as base:
    folder = os.path.join(base, 'Player cache')
    os.environ.pop('HAUL_JSC', None)

    os.environ.pop('HAUL_PLAYER_CACHE', None)
    plain = solve()
    check('without Haul around, yt-dlp works as always', plain[:3] == (True, 1, [('quickjs', 'player')]), plain)

    os.environ['HAUL_PLAYER_CACHE'] = folder
    check('first lookup prepares the script', solve()[:3] == (True, 1, [('haul', 'player')]))
    check('one file kept', len(files(folder)) == 1, files(folder))
    second = solve()
    check('second lookup uses it and does not load the script', second[:3] == (True, 0, [('haul', 'preprocessed')]), second)
    check('nothing printed', not second[3].strip(), second[3])
    if os.name == 'posix':
        check('only this user can read it', stat.S_IMODE(os.stat(folder).st_mode) == 0o700 and stat.S_IMODE(os.stat(files(folder)[0]).st_mode) == 0o600)
        os.chmod(folder, 0o777)
        solve()
        check('an open folder is closed again', stat.S_IMODE(os.stat(folder).st_mode) == 0o700)
    content = open(files(folder)[0], encoding='utf-8').read()
    check('no video id or address in it', 'VIDEOID' not in content and 'http' not in os.path.basename(files(folder)[0]))

    for name, damage in {
        'cut short': lambda b: b[:len(b) // 2], 'empty': lambda b: b'', 'one byte changed': lambda b: b[:-1] + b'x',
        'no content': lambda b: b[:65], 'random bytes': lambda b: os.urandom(5000),
    }.items():
        path = files(folder)[0]
        good = open(path, 'rb').read()
        open(path, 'wb').write(damage(good))
        check(f'damaged file ({name}): prepared again', solve()[:3] == (True, 1, [('haul', 'player')]))
        check(f'damaged file ({name}): replaced', open(files(folder)[0], 'rb').read() == good)

    for name in ('refuse_prepared', 'wrong_answer'):
        setattr(engine, name, True)
        result = solve()
        check(f'kept script no longer works ({name}): redone in the same lookup',
              result[:3] == (True, 1, [('haul', 'preprocessed'), ('haul', 'player')]), result)
        check(f'({name}) nothing printed', not result[3].strip(), result[3])
        setattr(engine, name, False)

    for i in range(8):
        solve(f'https://www.youtube.com/s/player/p{i}/base.js')
        time.sleep(0.02)
    check('only the newest few are kept', len(files(folder)) == plugin.KEEP, len(files(folder)))
    check('the newest is one of them', solve('https://www.youtube.com/s/player/p7/base.js')[1] == 0)
    old, new = os.path.join(folder, 'new-old.tmp'), os.path.join(folder, 'new-now.tmp')
    for p in (old, new):
        open(p, 'w').close()
    os.utime(old, (1, 1))
    solve('https://www.youtube.com/s/player/q/base.js')
    check('leftovers of stopped lookups go, running ones stay', not os.path.exists(old) and os.path.exists(new))

    # Many at once on one entry: everyone gets a whole script or nothing.
    cache = plugin.PlayerCache(os.path.join(base, 'parallel'))
    bodies = {c * 400_000 for c in 'abcd'}
    bad = []

    def hammer(body):
        for _ in range(60):
            cache.store('k', body)
            got = cache.load('k')
            if got is not None and got not in bodies:
                bad.append(got[:20])
    threads = [threading.Thread(target=hammer, args=(b,)) for b in bodies]
    [t.start() for t in threads]
    [t.join() for t in threads]
    check('parallel writing and reading never gives a mixed script', not bad, bad)
    check('... and leaves no temporary files', not glob.glob(os.path.join(cache.folder, '*.tmp')))

    # Places it can't use
    blocked = os.path.join(base, 'a file')
    open(blocked, 'w').close()
    os.environ['HAUL_PLAYER_CACHE'] = blocked
    check('cache folder cannot be used: lookup works', solve()[0])
    if os.name == 'posix':
        os.symlink(folder, os.path.join(base, 'link'))
        os.environ['HAUL_PLAYER_CACHE'] = os.path.join(base, 'link')
        check('a link instead of a folder is not used', solve()[:2] == (True, 1) and solve()[1] == 1)

    # A newer yt-dlp that works differently inside
    os.environ['HAUL_PLAYER_CACHE'] = folder
    for name in ('_get_player', '_construct_stdin', '_run_js_runtime'):
        kept = plugin.HaulPlayerCacheJCP.__dict__[name]

        def broken(self, *a, **k):
            raise TypeError('changed in a newer yt-dlp')
        setattr(plugin.HaulPlayerCacheJCP, name, broken)
        result = solve()
        check(f'{name} changed: yt-dlp solves it itself', result[0] and result[2][-1][0] == 'quickjs', result)
        check(f'{name} changed: no error printed', 'ERROR' not in result[3] and 'Traceback' not in result[3], result[3])
        setattr(plugin.HaulPlayerCacheJCP, name, kept)

    # The Mac's engine
    os.environ['HAUL_JSC'] = os.path.join(base, 'missing')
    check('faster engine missing: QuickJS does it', solve('https://www.youtube.com/s/player/r/base.js')[:3] == (True, 1, [('haul', 'player')]))

print('all passed' if not failed else f'{failed} failed')
sys.exit(bool(failed))
