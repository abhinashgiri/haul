"""Start the real Haul.exe (WPF app) on Windows and drive it through its browser bridge.

usage: python -I app_smoke.py PATH\\TO\\Haul.exe PATH\\TO\\rangeserver.py

Checks, with a fresh data folder (HAUL_DATA_DIR) so a real install is never touched:
  - the app starts and stays running; its bridge answers the extension's ping
  - web pages are refused (403)
  - a download sent like the extension does is saved byte-identical and recorded as done in downloads.json
  - a second Haul.exe hands its link to the first one and exits (single instance)
  - settings.json and downloads.json are written
"""
import hashlib, json, os, socket, subprocess, sys, tempfile, time, urllib.request, urllib.error

HAUL, RANGESERVER = sys.argv[1], sys.argv[2]
failures = 0


def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def bridge(path, body=None, origin="chrome-extension://haul-test"):
    req = urllib.request.Request(f"http://127.0.0.1:17823{path}", method="POST",
                                 data=json.dumps(body or {}).encode(), headers={"Content-Type": "application/json"})
    if origin:
        req.add_header("Origin", origin)
    try:
        with urllib.request.urlopen(req, timeout=5) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()
    except OSError:
        return None, ""


def sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def wait_for(cond, seconds):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        v = cond()
        if v:
            return v
        time.sleep(0.5)
    return None


root = tempfile.mkdtemp(prefix="haul-app-")
data, served, out = (os.path.join(root, d) for d in ("data", "served", "out"))
for d in (data, served, out):
    os.makedirs(d)
source = os.path.join(served, "smoke.bin")
with open(source, "wb") as f:
    f.write(os.urandom(6_000_000))
second = os.path.join(served, "second.bin")
with open(second, "wb") as f:
    f.write(os.urandom(1_000_000))

# Downloads go straight to `out` without the Add dialog (that's what "ask before" off does).
with open(os.path.join(data, "settings.json"), "w", encoding="utf-8") as f:
    json.dump({"downloadFolder": out, "askBeforeBrowserDownloads": False, "watchClipboard": False,
               "extensionSetupShown": True, "startWithWindows": False}, f)

port = free_port()
server = subprocess.Popen([sys.executable, "-I", RANGESERVER, "--port", str(port), "--per-conn", "4M", served])
env = dict(os.environ, HAUL_DATA_DIR=data)
app = subprocess.Popen([HAUL], env=env)
try:
    pong = wait_for(lambda: (lambda r: r if r[0] == 200 else None)(bridge("/ping")), 60)
    check(pong is not None and '"Haul"' in pong[1], f"app started and its bridge answers ({pong})")
    check(app.poll() is None, "app keeps running")
    check(bridge("/ping", origin="https://evil.example")[0] == 403, "web page refused")
    check(bridge("/ping", origin=None)[0] == 403, "request without Origin refused")

    status, _ = bridge("/add", {"url": f"http://127.0.0.1:{port}/smoke.bin", "filename": "smoke.bin", "direct": True})
    check(status == 200, f"download handed to the app (HTTP {status})")
    saved = os.path.join(out, "smoke.bin")
    done = wait_for(lambda: os.path.exists(saved) and not os.path.exists(saved + ".haul") and sha(saved) == sha(source), 60)
    check(bool(done), "file saved byte-identical")

    def recorded():
        try:
            with open(os.path.join(data, "downloads.json"), encoding="utf-8") as f:
                text = f.read()
            return "smoke.bin" in text and '"done"' in text.lower()
        except OSError:
            return False
    check(bool(wait_for(recorded, 15)), "downloads.json records it as done")
    check(os.path.exists(os.path.join(data, "settings.json")), "settings.json kept")

    # Single instance: a second Haul.exe passes its link on and exits.
    link = f"haul://add?url=http://127.0.0.1:{port}/second.bin"
    t0 = time.monotonic()
    other = subprocess.Popen([HAUL, link], env=env)
    try:
        code = other.wait(timeout=20)
        check(code == 0, f"second Haul.exe handed over and exited in {time.monotonic() - t0:.1f} s")
    except subprocess.TimeoutExpired:
        other.kill()
        check(False, "second Haul.exe did not exit (single instance broken)")
    check(app.poll() is None, "first app still running")
finally:
    if os.name == "nt":
        subprocess.run(["taskkill", "/PID", str(app.pid), "/T", "/F"], capture_output=True)
    else:
        app.kill()
    server.kill()

log = os.path.join(data, "errors.log")
if os.path.exists(log):
    print("---- errors.log ----")
    with open(log, encoding="utf-8", errors="replace") as f:
        print(f.read()[-6000:])
    failures += 1
    print("FAIL the app logged errors")
print(f"{failures} failure(s)")
sys.exit(1 if failures else 0)
