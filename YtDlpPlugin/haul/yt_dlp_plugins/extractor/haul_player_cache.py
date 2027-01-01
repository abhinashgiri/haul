"""Haul's addition to yt-dlp: remembers YouTube's prepared player script, so only the first lookup is slow.

Before each lookup yt-dlp turns YouTube's player script into a small solver, which takes QuickJS about 3.5 s. The result
is the same until YouTube changes its player (every few days), so Haul keeps it. yt-dlp can do that too but has it
switched off, because it never deletes old ones.

Haul passes this folder with --plugin-dirs and sets
    HAUL_PLAYER_CACHE   folder for the prepared scripts (Haul's own, readable by this user only)
    HAUL_JSC            optional, Mac: a faster JavaScript engine, called like qjs (Sources/haul-js)

If anything here fails or a newer yt-dlp works differently, this solver steps aside and yt-dlp's own one does the work.
The kept files hold only YouTube's public script: no video links, no cookies.
"""
import hashlib
import json
import os
import subprocess
import tempfile
import time

from yt_dlp.extractor.youtube.jsc._builtin.quickjs import QuickJSJCP
from yt_dlp.extractor.youtube.jsc.provider import (
    JsChallengeProviderError,
    JsChallengeProviderRejectedRequest,
    register_preference,
    register_provider,
)
from yt_dlp.utils import Popen

KEEP = 4                      # a lookup uses one or two player scripts, about 5 MB each
MAX_BYTES = 64 * 1024 * 1024
SUFFIX = '.player'


class PlayerCache:
    """One file per prepared script: the SHA-256 of the content on the first line, then the content."""

    def __init__(self, folder):
        self.folder = folder

    def _path(self, key):
        return os.path.join(self.folder, hashlib.sha256(key.encode()).hexdigest() + SUFFIX)

    def _private_folder(self):
        os.makedirs(self.folder, mode=0o700, exist_ok=True)
        if os.name == 'posix':
            info = os.lstat(self.folder)
            # The content is run as a script, so nobody else may be able to put something here.
            if not os.path.isdir(self.folder) or os.path.islink(self.folder) or info.st_uid != os.getuid():
                raise OSError('the player cache folder belongs to someone else')
            if info.st_mode & 0o077:
                os.chmod(self.folder, 0o700)

    def load(self, key):
        path = self._path(key)
        try:
            self._private_folder()
            if os.path.getsize(path) > MAX_BYTES:
                raise ValueError('too large')
            with open(path, 'rb') as f:
                digest, _, body = f.read().partition(b'\n')
            if not body or hashlib.sha256(body).hexdigest().encode() != digest:
                raise ValueError('damaged')
            text = body.decode()
        except FileNotFoundError:
            return None
        except (OSError, ValueError):
            self.drop(key)
            return None
        try:
            os.utime(path)    # the least recently used ones go first
        except OSError:
            pass
        return text

    def store(self, key, text):
        """Written to a new file and renamed, so a lookup running at the same time sees the old, the new or nothing."""
        temp = None
        try:
            self._private_folder()
            body = text.encode()
            if not body or len(body) > MAX_BYTES:
                return
            fd, temp = tempfile.mkstemp(prefix='new-', suffix='.tmp', dir=self.folder)   # mode 0600
            with os.fdopen(fd, 'wb') as f:
                f.write(hashlib.sha256(body).hexdigest().encode() + b'\n' + body)
            os.replace(temp, self._path(key))
            temp = None
            self._tidy()
        except (OSError, ValueError):
            pass
        finally:
            if temp:
                _remove(temp)

    def drop(self, key):
        _remove(self._path(key))

    def _tidy(self):
        kept = []
        for entry in os.scandir(self.folder):
            try:
                changed = entry.stat(follow_symlinks=False).st_mtime
            except OSError:
                continue
            if entry.name.endswith(SUFFIX):
                kept.append((changed, entry.path))
            elif entry.name.startswith('new-') and changed < time.time() - 3600:
                _remove(entry.path)    # left by a lookup that was stopped
        for _, path in sorted(kept, reverse=True)[KEEP:]:
            _remove(path)


def _remove(path):
    try:
        os.remove(path)
    except OSError:
        pass    # gone already, or in use on Windows: the next lookup tidies up


class _Prepared(str):
    """A player script that is already prepared."""


@register_provider
class HaulPlayerCacheJCP(QuickJSJCP):
    PROVIDER_NAME = 'haul'
    PROVIDER_VERSION = '1'
    BUG_REPORT_LOCATION = 'https://github.com/abhinashgiri/haul/issues'
    _ENABLE_PREPROCESSED_PLAYER_CACHE = False    # yt-dlp's own cache stays off; this class keeps its own

    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        folder = os.environ.get('HAUL_PLAYER_CACHE')
        self._players = PlayerCache(folder) if folder else None
        self._job = None

    def is_available(self, /):
        return bool(self._players or os.environ.get('HAUL_JSC')) and super().is_available()

    def _real_bulk_solve(self, /, requests):
        try:
            yield from super()._real_bulk_solve(requests)
        except JsChallengeProviderRejectedRequest:
            raise
        except Exception as e:
            # "Rejected" makes yt-dlp go on with its own solver without reporting an error.
            raise JsChallengeProviderRejectedRequest(f'Haul: {e!r}') from e

    # yt-dlp calls these three in this order for each player script.

    def _get_player(self, video_id, player_url):
        # Another version of the solver may prepare the script differently.
        key = '|'.join((player_url, self._lib_script.hash, self._core_script.hash))
        prepared = self._players.load(key) if self._players else None
        self._job = (key, video_id, player_url)
        return _Prepared(prepared) if prepared else super()._get_player(video_id, player_url)

    def _construct_stdin(self, player, preprocessed, requests, /):
        self._job = (*self._job[:3], isinstance(player, _Prepared), requests)
        return super()._construct_stdin(player, self._job[3], requests)

    def _run_js_runtime(self, stdin, /):
        key, video_id, player_url, prepared, requests = self._job
        if prepared:
            try:
                stdout = self._run(stdin)
                if self._solved(json.loads(stdout)):
                    return stdout
            except (JsChallengeProviderError, ValueError):
                pass
            # Kept but no longer any good: forget it and prepare the script afresh.
            self.logger.debug('The kept player script did not work; preparing it again')
            self._players.drop(key)
            stdin = super()._construct_stdin(super()._get_player(video_id, player_url), False, requests)
        stdout = self._run(stdin)
        if self._players:
            output = json.loads(stdout)
            if self._solved(output) and isinstance(output.get('preprocessed_player'), str):
                self._players.store(key, output['preprocessed_player'])
        return stdout

    @staticmethod
    def _solved(output):
        if output.get('type') == 'error' or not output.get('responses'):
            return False
        for response in output['responses']:
            if response.get('type') == 'error':
                return False
            # yt-dlp's own check: an answer that ends with the question means the script failed.
            if any(not isinstance(a, str) or a.endswith(q) for q, a in response['data'].items()):
                return False
        return True

    def _run(self, stdin):
        """Haul's faster engine when there is one; QuickJS if that fails in any way."""
        engine = os.environ.get('HAUL_JSC')
        if engine:
            try:
                with Popen([engine], text=True, encoding='utf-8', stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                           stderr=subprocess.PIPE) as process:
                    stdout, stderr = process.communicate_or_kill(stdin, timeout=20)
                if process.returncode == 0 and not stderr and self._solved(json.loads(stdout)):
                    return stdout
                self.logger.debug(f'{engine} failed ({process.returncode}): {stderr[:300]}')
            except (OSError, ValueError, subprocess.SubprocessError) as e:
                self.logger.debug(f'{engine} failed: {e!r}')
        return super()._run_js_runtime(stdin)


@register_preference(HaulPlayerCacheJCP)
def _before_the_others(provider, requests):
    return 2000
