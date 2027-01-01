#!/usr/bin/env python3
"""Measures yt-dlp's YouTube solver with and without Haul's plugin, on YouTube's current player script and a real
JavaScript engine, and checks that the answers are the same. Fetches only that public script, no video.
   python3 Tests/player_cache_speed.py FOLDER QJS [HAUL_JS]     FOLDER: where yt-dlp and yt-dlp-ejs are
FOLDER from: pip install --target FOLDER yt-dlp yt-dlp-ejs. Exit code 1 when an answer differs or the cache isn't used."""
import importlib.util
import os
import re
import statistics
import sys
import tempfile
import time
import urllib.request

sys.dont_write_bytecode = True
sys.path.insert(0, sys.argv[1])
import yt_dlp
from yt_dlp.extractor.youtube.jsc import _director, provider as jsc

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
QJS, HAUL_JS = os.path.abspath(sys.argv[2]), os.path.abspath(sys.argv[3]) if len(sys.argv) > 3 else None


def get(url):
    with urllib.request.urlopen(url, timeout=30) as r:
        return r.read().decode()


player_id = re.search(r'player\\?/([0-9a-f]{8})\\?/', get('https://www.youtube.com/iframe_api')).group(1)
URL = f'https://www.youtube.com/s/player/{player_id}/player_ias_tcl.vflset/en_US/base.js'
SCRIPT = get(URL)
print(f'player {player_id}, {len(SCRIPT) / 1e6:.1f} MB')
N, SIG = 'ZdZIqFPQK-Ty8wId', 'AJfQdSswRQIhAPc0mUE8yXGb' * 4 + '='


def solve():
    """Returns (seconds, answers). The script is at hand, so this is the solver alone."""
    with yt_dlp.YoutubeDL({'quiet': True, 'cachedir': False, 'js_runtimes': {'quickjs': {'path': QJS}}}) as ydl:
        ie = ydl.get_info_extractor('Youtube')
        ie._load_player = lambda video_id, player_url, fatal=True: SCRIPT
        director = _director.initialize_jsc_director(ie)
        start = time.perf_counter()
        answers = director.bulk_solve([
            jsc.JsChallengeRequest(jsc.JsChallengeType.N, jsc.NChallengeInput(URL, [N]), 'x'),
            jsc.JsChallengeRequest(jsc.JsChallengeType.SIG, jsc.SigChallengeInput(URL, [SIG]), 'x')])
        return time.perf_counter() - start, [a.output.results for _, a in answers]


def report(name, runs):
    times = [t for t, _ in runs]
    print(f'{name:34} median {statistics.median(times):.2f} s  ({min(times):.2f}-{max(times):.2f}, {len(times)} runs)', flush=True)
    return runs[0][1]


solve()    # the first start of the engine on a fresh computer is slow: not counted
answers = report('yt-dlp alone', [solve() for _ in range(5)])
ok = len(answers) == 2

spec = importlib.util.spec_from_file_location('haul_player_cache', os.path.join(
    ROOT, 'YtDlpPlugin', 'haul', 'yt_dlp_plugins', 'extractor', 'haul_player_cache.py'))
spec.loader.exec_module(importlib.util.module_from_spec(spec))
with tempfile.TemporaryDirectory() as base:
    for engine in [None, HAUL_JS] if HAUL_JS else [None]:
        os.environ.pop('HAUL_JSC', None)
        if engine:
            os.environ['HAUL_JSC'] = engine
        name = 'haul-js' if engine else 'QuickJS'
        first = []
        for i in range(5):
            os.environ['HAUL_PLAYER_CACHE'] = os.path.join(base, f'{name}{i}')
            first.append(solve())
        ok &= len(os.listdir(os.environ['HAUL_PLAYER_CACHE'])) == 1
        ok &= report(f'first with the plugin, {name}', first) == answers
        ok &= report(f'after that, {name}', [solve() for _ in range(10)]) == answers
print('same answers, script kept' if ok else 'FAIL: different answers, or nothing kept')
sys.exit(not ok)
