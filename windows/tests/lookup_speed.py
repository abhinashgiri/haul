"""How long a person waits for a video, measured in the real, installed Haul: from the browser's Download button to the
quality list, and from "Download now" to the first byte of the video.

usage: python -I lookup_speed.py --setup NAME=PATH\\TO\\Haul-Setup.exe [--setup NAME=PATH ...] [--runs 3]
                                 [--youtube URL] [--out lookup-speed.json] [--check NAME]

Give two --setup (e.g. old=Haul-Setup-0.1.1.exe new=Haul-Setup-0.2.0.exe) for before/after. Needs Windows, an interactive
desktop and `pip install pywinauto`; administrator rights make "cold" runs really cold. Use a throwaway PC: it installs and
uninstalls Haul for this user and removes %LOCALAPPDATA%\\Haul\\bin.

Where the video comes from is written with every result as "source":
  local    a test page on this PC (tests/media): the site's own time is almost zero, so this shows Haul's share
  youtube  --youtube URL: a real site. YouTube often refuses cloud machines; then "error" says so and the numbers of
           that source are missing, never replaced by the local ones.
Every run starts Haul anew with empty settings, so nothing is remembered from the run before. "cold" first empties
Windows' file cache (like the first video after switching the PC on), "warm" doesn't.

Phases, all in seconds:
  window          click -> the Add window is on the screen
  quality_list    click -> the qualities can be chosen
  first_byte      "Download now" -> first request for the video itself (local) / first video data on disk (youtube)
  lookups_after_click   yt-dlp starts between "Download now" and the first byte: 1 = the page is looked up a second time
  second_lookup   how long those took
and with yt-dlp alone, as Haul calls it:
  process_start   yt-dlp --version
  page_and_js     a whole lookup minus process_start: network, page and JavaScript

--check NAME: exit 1 unless that version looks each video up once, stops yt-dlp when the window is closed during a lookup,
and offers the same qualities as every other version given.
"""
import sys
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
import argparse, ctypes, http.server, json, os, platform, re, shutil, socket, statistics, subprocess, tempfile, threading, time, \
    urllib.request
from ctypes import wintypes

if os.name != "nt":
    sys.exit("lookup_speed.py runs on Windows only")
try:
    from pywinauto.uia_defines import IUIA
except ImportError:
    sys.exit("pywinauto is missing: pip install pywinauto")

ap = argparse.ArgumentParser()
ap.add_argument("--setup", action="append", required=True, metavar="NAME=PATH")
ap.add_argument("--runs", type=int, default=3)
ap.add_argument("--youtube", default=None, metavar="URL")
ap.add_argument("--out", default="lookup-speed.json")
ap.add_argument("--check", default=None, metavar="NAME")
args = ap.parse_args()
SETUPS = [s.split("=", 1) for s in args.setup]
for pair in SETUPS:
    if len(pair) != 2 or not os.path.isfile(pair[1]):
        sys.exit(f"--setup needs NAME=PATH of an installer: {'='.join(pair)}")
if args.check and args.check not in [n for n, _ in SETUPS]:
    sys.exit(f"--check {args.check}: no such --setup")

MEDIA = os.path.join(os.path.dirname(os.path.abspath(__file__)), "media")
BRIDGE = "http://127.0.0.1:17823"
work = tempfile.mkdtemp(prefix="haul-speed-")
now = time.perf_counter


def wait_for(cond, seconds, every=0.02):
    end = now() + seconds
    while True:
        v = cond()
        if v or now() > end:
            return v
        time.sleep(every)


# The test page --------------------------------------------------------------------------------------------------

class Page(http.server.BaseHTTPRequestHandler):
    """/N.html shows /N.mpd (test.mpd); /slow.html shows a video list that never comes. Every request is noted with its time."""
    protocol_version = "HTTP/1.1"
    log = []
    release = threading.Event()

    def log_message(self, *a):
        pass

    def do_HEAD(self):
        self.answer(False)

    def do_GET(self):
        self.answer(True)

    def answer(self, body):
        name = self.path.split("?")[0].strip("/")
        Page.log.append((now(), self.command, name))
        if name == "slow.mpd":
            Page.release.wait(120)
        if name.endswith(".html"):
            data, kind = (f'<!DOCTYPE html><html><head><title>Haul test {name}</title></head><body><video controls>'
                          f'<source src="{name[:-5]}.mpd" type="application/dash+xml"></video></body></html>').encode(), "text/html"
        else:
            file = os.path.join(MEDIA, "test.mpd" if name.endswith(".mpd") else os.path.basename(name))
            if not os.path.isfile(file):
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            with open(file, "rb") as f:
                data = f.read()
            kind = "application/dash+xml" if name.endswith(".mpd") else "video/mp4"
        start, end = 0, len(data) - 1
        m = re.match(r"bytes=(\d+)-(\d*)", self.headers.get("Range") or "")
        if m:
            start, end = int(m.group(1)), min(int(m.group(2) or end), end)
            self.send_response(206)
            self.send_header("Content-Range", f"bytes {start}-{end}/{len(data)}")
        else:
            self.send_response(200)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(end - start + 1))
        self.end_headers()
        if body:
            try:
                self.wfile.write(data[start:end + 1])
            except OSError:
                pass


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Page)
server.daemon_threads = True
threading.Thread(target=server.serve_forever, daemon=True).start()
LOCAL = f"http://127.0.0.1:{server.server_address[1]}"


# Windows: processes, file cache, the Add window -------------------------------------------------------------------

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
user32 = ctypes.WinDLL("user32", use_last_error=True)


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("pid", wintypes.DWORD),
                ("heap", ctypes.c_size_t), ("module", wintypes.DWORD), ("threads", wintypes.DWORD),
                ("parent", wintypes.DWORD), ("priority", wintypes.LONG), ("flags", wintypes.DWORD),
                ("name", wintypes.WCHAR * 260)]


k32.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
k32.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
k32.Process32FirstW.argtypes = k32.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PROCESSENTRY32W)]
k32.CloseHandle.argtypes = [wintypes.HANDLE]


def ytdlps():
    """{pid: parent pid} of every running yt-dlp.exe"""
    snap = k32.CreateToolhelp32Snapshot(2, 0)
    found, entry = {}, PROCESSENTRY32W()
    entry.dwSize = ctypes.sizeof(entry)
    ok = k32.Process32FirstW(snap, ctypes.byref(entry))
    while ok:
        if entry.name.lower() == "yt-dlp.exe":
            found[entry.pid] = entry.parent
        ok = k32.Process32NextW(snap, ctypes.byref(entry))
    k32.CloseHandle(snap)
    return found


class Watcher(threading.Thread):
    """Notes when each yt-dlp starts and ends. The one-file kind runs as two processes; only the first counts."""
    def __init__(self):
        super().__init__(daemon=True)
        self.runs, self.stopping = {}, False
        self.start()

    def run(self):
        while not self.stopping:
            current, t = ytdlps(), now()
            for pid, parent in current.items():
                if parent not in current and parent not in self.runs and pid not in self.runs:
                    self.runs[pid] = [t, None]
            for pid, r in self.runs.items():
                if r[1] is None and pid not in current:
                    r[1] = t
            time.sleep(0.01)

    def between(self, a, b):
        return [(s, e) for s, e in list(self.runs.values()) if a <= s <= b]


def empty_file_cache():
    """Drops Windows' standby list (needs administrator rights). True if it worked."""
    class LUID_ATTR(ctypes.Structure):
        _fields_ = [("count", wintypes.DWORD), ("low", wintypes.DWORD), ("high", wintypes.LONG), ("attr", wintypes.DWORD)]
    advapi, ntdll = ctypes.WinDLL("advapi32", use_last_error=True), ctypes.WinDLL("ntdll")
    k32.GetCurrentProcess.restype = wintypes.HANDLE
    advapi.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
    advapi.AdjustTokenPrivileges.argtypes = [wintypes.HANDLE, wintypes.BOOL, ctypes.c_void_p, wintypes.DWORD, ctypes.c_void_p, ctypes.c_void_p]
    token, luid = wintypes.HANDLE(), (wintypes.DWORD * 2)()
    if not advapi.OpenProcessToken(k32.GetCurrentProcess(), 0x28, ctypes.byref(token)):
        return False
    advapi.LookupPrivilegeValueW(None, "SeProfileSingleProcessPrivilege", ctypes.byref(luid))
    new = LUID_ATTR(1, luid[0], luid[1], 2)
    advapi.AdjustTokenPrivileges(token, False, ctypes.byref(new), 0, None, None)
    k32.CloseHandle(token)
    ok = True
    for command in (2, 4):   # empty working sets, purge the standby list
        value = ctypes.c_int(command)
        ok = ntdll.NtSetSystemInformation(80, ctypes.byref(value), 4) == 0 and ok
    return ok


uia = IUIA()
TREE_DESCENDANTS, PROP_AUTOMATION_ID, PATTERN_INVOKE = 4, 30011, 10000


def add_window(pid):
    found = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def each(hwnd, _):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(wintypes.HWND(hwnd), ctypes.byref(owner))
        if owner.value == pid and user32.IsWindowVisible(wintypes.HWND(hwnd)):
            text = ctypes.create_unicode_buffer(200)
            user32.GetWindowTextW(wintypes.HWND(hwnd), text, 200)
            if text.value == "Add a download":
                found.append(hwnd)
        return True
    user32.EnumWindows(each, 0)
    return found[0] if found else None


def control(hwnd, automation_id):
    """The element if it is shown (WPF leaves collapsed ones out)."""
    try:
        condition = uia.iuia.CreatePropertyCondition(PROP_AUTOMATION_ID, automation_id)
        e = uia.iuia.ElementFromHandle(hwnd).FindFirst(TREE_DESCENDANTS, condition)
        return e if e else None
    except Exception:   # COM errors while the window is changing
        return None


def name_of(element):
    try:
        return element.CurrentName if element else ""
    except Exception:
        return ""


# Haul -----------------------------------------------------------------------------------------------------------

def bridge(path, body):
    request = urllib.request.Request(BRIDGE + path, method="POST", data=json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json", "Origin": "chrome-extension://haul-test"})
    try:
        with urllib.request.urlopen(request, timeout=5) as r:
            return r.status == 200
    except OSError:
        return False


def kill(proc):
    subprocess.run(["taskkill", "/PID", str(proc.pid), "/T", "/F"], capture_output=True)
    try:
        proc.wait(timeout=15)
    except subprocess.TimeoutExpired:
        pass


class Haul:
    """The installed app with new, empty settings, ready and quiet (its own start-up checks are over)."""
    def __init__(self, folder):
        self.data = tempfile.mkdtemp(prefix="data-", dir=work)
        self.downloads = os.path.join(self.data, "downloads")
        os.makedirs(self.downloads)
        with open(os.path.join(self.data, "settings.json"), "w", encoding="utf-8") as f:
            json.dump({"downloadFolder": self.downloads, "askBeforeBrowserDownloads": True, "watchClipboard": False,
                       "extensionSetupShown": True, "startWithWindows": False, "checkForUpdates": False, "autoUpdateTools": False}, f)
        env = {k: v for k, v in os.environ.items() if k not in ("HAUL_TOOLS_DIR", "HAUL_BUNDLED_ONLY")}
        self.proc = subprocess.Popen([os.path.join(folder, "Haul.exe")], env=dict(env, HAUL_DATA_DIR=self.data))
        if not wait_for(lambda: bridge("/ping", {}), 60, 0.2):
            kill(self.proc)
            raise RuntimeError("Haul didn't start")
        quiet_since = [now()]

        def quiet():
            if ytdlps():
                quiet_since[0] = now()
            return now() - quiet_since[0] > 5
        wait_for(quiet, 60, 0.1)

    def close(self):
        kill(self.proc)
        shutil.rmtree(self.data, ignore_errors=True)


def video_data(folder):
    """True once a stream or part file with data exists (YouTube: no server log to look at)."""
    for d, _, files in os.walk(os.path.join(folder, ".haul-media")):
        for f in files:
            try:
                if f.endswith(".haul-state"):
                    with open(os.path.join(d, f), encoding="utf-8") as s:
                        if any(x.get("received", 0) > 0 for x in json.load(s).get("segments", [])):
                            return True
                elif f.startswith("output.") and os.path.getsize(os.path.join(d, f)) > 0:
                    return True
            except (OSError, ValueError, AttributeError):
                pass
    return any(f.endswith((".mp4", ".m4a", ".mp3")) for f in os.listdir(folder))


run_number = 0


def measure(folder, source, cold):
    global run_number
    run_number += 1
    url = args.youtube if source == "youtube" else f"{LOCAL}/{run_number}.html"
    haul, watcher = Haul(folder), Watcher()
    result = {"source": source, "temperature": "cold" if cold else "warm"}
    try:
        if cold:
            result["file_cache_emptied"] = empty_file_cache()
        t0 = now()
        if not bridge("/add", {"url": url}):
            raise RuntimeError("Haul didn't take the link")
        window = wait_for(lambda: add_window(haul.proc.pid), 30)
        if not window:
            raise RuntimeError("the Add window didn't open")
        result["window"] = round(now() - t0, 3)
        if not wait_for(lambda: control(window, "QualityBox"), 90):
            raise RuntimeError("no quality list: " + (name_of(control(window, "StatusText")) or "nothing shown"))
        result["quality_list"] = round(now() - t0, 3)
        result["lookup_in_app"] = [round(e - s, 3) for s, e in watcher.between(t0, now()) if e]
        time.sleep(1)   # a person needs longer to choose; it also separates the phases
        button = control(window, "StartButton")
        invoke = button.GetCurrentPattern(PATTERN_INVOKE).QueryInterface(uia.UIA_dll.IUIAutomationInvokePattern)
        t1 = now()
        invoke.Invoke()

        def first_byte():
            if source == "youtube":
                return now() if video_data(haul.downloads) else None
            return next((t for t, _, n in list(Page.log) if t >= t1 and n.endswith((".mp4", ".m4a"))), None)
        t2 = wait_for(first_byte, 120)
        if not t2:
            raise RuntimeError("the download didn't start")
        result["first_byte"] = round(t2 - t1, 3)
        time.sleep(0.1)
        after = watcher.between(t1, t2)
        result["lookups_after_click"] = len(after)
        result["second_lookup"] = round(sum((e or t2) - s for s, e in after), 3)
        if source == "local":
            result["page_lookups"] = sum(1 for _, c, n in list(Page.log) if c == "GET" and n == f"{run_number}.mpd")
    except Exception as e:
        result["error"] = str(e)
    finally:
        watcher.stopping = True
        haul.close()
    print(f"   {json.dumps(result)}", flush=True)
    return result


def close_during_lookup(folder):
    """Closing the Add window must stop yt-dlp at once."""
    haul = Haul(folder)
    try:
        before = len(Page.log)
        bridge("/add", {"url": f"{LOCAL}/slow.html"})
        window = wait_for(lambda: add_window(haul.proc.pid), 30)
        if not window or not wait_for(lambda: any(n == "slow.mpd" for _, _, n in Page.log[before:]), 60) or not ytdlps():
            return {"error": "no lookup was running"}
        t = now()
        user32.PostMessageW(wintypes.HWND(window), 0x10, 0, 0)   # WM_CLOSE
        gone = wait_for(lambda: not ytdlps(), 15)
        return {"stopped": bool(gone), "seconds": round(now() - t, 3), "haul_still_runs": haul.proc.poll() is None}
    finally:
        Page.release.set()
        haul.close()


def alone(folder, source):
    """yt-dlp by itself, with the arguments Haul gives it."""
    tools = os.path.join(folder, "tools")
    unpacked = os.path.join(tools, "yt-dlp", "yt-dlp.exe")
    exe = unpacked if os.path.isfile(unpacked) else os.path.join(tools, "yt-dlp.exe")
    url = args.youtube if source == "youtube" else f"{LOCAL}/alone.html"
    lookup = [exe, "--no-js-runtimes", "--js-runtimes", "quickjs:" + os.path.join(tools, "qjs.exe"), "--ffmpeg-location", tools,
              "--dump-json", "--no-playlist", "--no-warnings", "--no-progress", url]
    result = {"kind": "unpacked" if exe == unpacked else "one-file"}
    for temperature in ("cold", "warm"):
        starts, lookups = [], []
        for _ in range(args.runs):
            if temperature == "cold":
                empty_file_cache()
            t = now()
            subprocess.run([exe, "--ignore-config", "--version"], capture_output=True, stdin=subprocess.DEVNULL, timeout=180)
            starts.append(round(now() - t, 3))
            if temperature == "cold":
                empty_file_cache()
            t = now()
            r = subprocess.run(lookup, capture_output=True, text=True, errors="replace", stdin=subprocess.DEVNULL, timeout=180)
            if r.returncode == 0:
                lookups.append(round(now() - t, 3))
            else:
                result["error"] = "yt-dlp: " + (r.stderr.strip().splitlines() or ["failed"])[-1][:300]
        start = statistics.median(starts)
        result[temperature] = {"process_start": starts, "whole_lookup": lookups,
                               "page_and_js": round(statistics.median(lookups) - start, 3) if lookups else None}
    return result


def qualities(folder, source):
    url = args.youtube if source == "youtube" else f"{LOCAL}/list.html"
    r = subprocess.run([os.path.join(folder, "haul-cli.exe"), "--list", url], capture_output=True, text=True, encoding="utf-8",
                       errors="replace", stdin=subprocess.DEVNULL, timeout=180)
    return [" ".join(l.split()) for l in r.stdout.splitlines()] if r.returncode == 0 else None


def install(setup, folder):
    code = subprocess.run(f'"{os.path.abspath(setup)}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR="{folder}"', timeout=600).returncode
    if code != 0 or not os.path.isfile(os.path.join(folder, "Haul.exe")):
        sys.exit(f"{setup}: installing failed (exit code {code})")


def uninstall(folder):
    unins = os.path.join(folder, "unins000.exe")
    subprocess.run(f'"{unins}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART', timeout=300)
    wait_for(lambda: not os.path.exists(unins), 60, 0.5)
    time.sleep(5)   # its copy in %TEMP% removes %LOCALAPPDATA%\Haul\bin last
    shutil.rmtree(os.path.join(os.environ["LOCALAPPDATA"], "Haul", "bin"), ignore_errors=True)


def defender():
    r = subprocess.run(["powershell", "-NoProfile", "-Command", "(Get-MpComputerStatus).RealTimeProtectionEnabled"], capture_output=True, text=True)
    return {"True": True, "False": False}.get(r.stdout.strip())


with socket.socket() as s:
    if s.connect_ex(("127.0.0.1", 17823)) == 0:
        sys.exit("Haul is already running on this PC: close it first")
sources = ["local"] + (["youtube"] if args.youtube else [])
report = {"pc": {"windows": platform.version(), "machine": platform.machine(), "cores": os.cpu_count(), "antivirus_on": defender()},
          "runs_each": args.runs, "versions": {}}
for name, setup in SETUPS:
    print(f"== {name}: {os.path.basename(setup)}", flush=True)
    folder = os.path.join(work, "Haul " + name)
    install(setup, folder)
    v = report["versions"][name] = {"setup": os.path.basename(setup), "app": [], "yt_dlp_alone": {}, "qualities": {}}
    try:
        for source in sources:
            for cold in (True, False):
                v["app"] += [measure(folder, source, cold) for _ in range(args.runs)]
            v["yt_dlp_alone"][source] = alone(folder, source)
            v["qualities"][source] = qualities(folder, source)
        Page.release.clear()
        v["close_during_lookup"] = close_during_lookup(folder)
    finally:
        uninstall(folder)

PHASES = ["window", "quality_list", "first_byte", "second_lookup"]
print(f"\nMedian seconds of {args.runs} runs (Defender real-time protection: {report['pc']['antivirus_on']})")
print(f"{'version':10}{'source':9}{'cache':6}" + "".join(f"{p:>14}" for p in PHASES) + f"{'start':>9}{'page+JS':>9}")
for name, v in report["versions"].items():
    v["median"] = []
    for source in sources:
        for temperature in ("cold", "warm"):
            good = [r for r in v["app"] if r["source"] == source and r["temperature"] == temperature and "error" not in r]
            solo = v["yt_dlp_alone"][source][temperature]
            row = {"source": source, "temperature": temperature, "runs": len(good), "process_start": statistics.median(solo["process_start"]),
                   "page_and_js": solo["page_and_js"], **{p: round(statistics.median(r[p] for r in good), 3) if good else None for p in PHASES}}
            v["median"].append(row)
            cell = lambda x, w: f"{'-' if x is None else format(x, '.2f'):>{w}}"
            print(f"{name:10}{source:9}{temperature:6}" + "".join(cell(row[p], 14) for p in PHASES) + cell(row["process_start"], 9) + cell(row["page_and_js"], 9))
        errors = {r["error"] for r in v["app"] if r["source"] == source and "error" in r}
        if errors:
            print(f"{name:10}{source}: NOT MEASURED in some or all runs: {'; '.join(sorted(errors))}")
    print(f"{name:10}closing the window during a lookup: {v['close_during_lookup']}")

failures = []
if args.check:
    v = report["versions"][args.check]
    local = [r for r in v["app"] if r["source"] == "local"]
    failures += [f"local run failed: {r['error']}" for r in local if "error" in r]
    failures += [f"{r['page_lookups']} lookups for one video, {r['lookups_after_click']} after the click" for r in v["app"]
                 if "error" not in r and (r["lookups_after_click"] != 0 or r.get("page_lookups", 1) != 1)]
    if not v["close_during_lookup"].get("stopped"):
        failures.append(f"closing the window: {v['close_during_lookup']}")
    if not v["qualities"]["local"]:
        failures.append("no quality list for the local page")
    for name, other in report["versions"].items():
        for source in sources:
            a, b = v["qualities"][source], other["qualities"][source]
            if a and b and a != b:
                failures.append(f"{source}: qualities differ from {name}: {a} / {b}")
# Versions only compared with: one bad run on a shared machine doesn't matter, but nothing left to compare does.
warnings = []
for name, v in report["versions"].items():
    if name == args.check:
        continue
    bad = [r["error"] for r in v["app"] if r["source"] == "local" and "error" in r]
    if len(bad) == 1:
        warnings.append(f"{name}: 1 local run failed: {bad[0]}")
    elif bad and args.check:
        failures.append(f"{name}: {len(bad)} local runs failed: {'; '.join(sorted(set(bad)))}")
report["failures"], report["warnings"] = failures, warnings
with open(args.out, "w", encoding="utf-8") as f:
    json.dump(report, f, indent=1, ensure_ascii=False)
print(f"\nwritten: {os.path.abspath(args.out)}")
for w in warnings:
    print("WARNING " + w)
for f in failures:
    print("FAIL " + f)
shutil.rmtree(work, ignore_errors=True)
sys.exit(1 if failures else 0)
