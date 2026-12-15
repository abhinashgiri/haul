"""End-to-end test of the haul command-line tool, as a friend's PC would run it.

usage: python -I windows/tests/cli_e2e.py PATH_TO_HAUL_EXE PATH_TO_RANGESERVER_PY

Runs the published (self-contained) haul.exe against Tests/rangeserver.py:
crash in the middle of a download (process killed), then resume and compare checksums;
--info, a 404, a bad option, a speed limit and a non-ASCII file name.
Prints PASS/FAIL lines and exits non-zero if anything failed.
"""
import hashlib, os, random, socket, subprocess, sys, tempfile, time

haul, rangeserver = sys.argv[1], sys.argv[2]
work = tempfile.mkdtemp(prefix="haul-cli-")
served, out = os.path.join(work, "served"), os.path.join(work, "out")
os.makedirs(served); os.makedirs(out)
failures = 0

def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1
    return ok

def sha(path):
    with open(path, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()

def make(name, size, seed=7):
    random.seed(seed)
    path = os.path.join(served, name)
    with open(path, "wb") as f:
        f.write(random.randbytes(size))
    return path

def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]

def serve(*extra):
    port = free_port()
    proc = subprocess.Popen([sys.executable, "-I", rangeserver, served, "--port", str(port), *extra],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for _ in range(150):
        try:
            socket.create_connection(("127.0.0.1", port), timeout=0.2).close()
            return proc, port
        except OSError:
            time.sleep(0.1)
    raise SystemExit("test server did not start")

def run(*args, timeout=120):
    return subprocess.run([haul, *args], capture_output=True, text=True, encoding="utf-8", timeout=timeout)

big = make("big.bin", 30_000_000)
name_unicode = "vidéo 日本語.bin"  # saved under this name; served as uni.bin (the test server doesn't decode %XX)
uni = make("uni.bin", 200_000, seed=3)
server, port = serve("--per-conn", "2M")
base = f"http://127.0.0.1:{port}"
try:
    # 1. Help works with nothing else installed.
    r = run("--help")
    check(r.returncode == 0 and "usage: haul" in r.stdout, "haul --help runs")

    # 2. --info
    r = run("--info", f"{base}/big.bin")
    check(r.returncode == 0 and "30000000 bytes" in r.stdout and "resumable: yes" in r.stdout, "--info shows size and resumability")

    # 3. Crash mid-download (killed like a power cut / Task Manager), then resume.
    proc = subprocess.Popen([haul, "-c", "4", "--fixed", "-q", "-d", out, f"{base}/big.bin"],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(2.5)
    proc.kill(); proc.wait()
    part, state = os.path.join(out, "big.bin.haul"), os.path.join(out, "big.bin.haul-state")
    check(os.path.exists(part) and os.path.exists(state), "partial file and saved progress survive a crash")
    t0 = time.monotonic()
    r = run("-c", "4", "--fixed", "-q", "-d", out, f"{base}/big.bin")
    resumed_seconds = time.monotonic() - t0
    saved = os.path.join(out, "big.bin")
    check(r.returncode == 0 and os.path.exists(saved) and sha(saved) == sha(big), "resume after crash gives a byte-identical file")
    check(not os.path.exists(part) and not os.path.exists(state), "partial files cleaned up")
    # A full run at 4 x 2 MB/s takes ~3.75 s; resuming must be clearly shorter.
    check(resumed_seconds < 3.4, f"resume continued instead of starting over ({resumed_seconds:.1f} s)")

    # 4. 404
    r = run("-q", "-d", out, f"{base}/missing.bin")
    check(r.returncode == 1 and "404" in r.stderr, "404 is reported plainly")

    # 5. Bad option
    r = run("--bogus")
    check(r.returncode == 2, "unknown option exits with code 2")

    # 6. Speed limit
    t0 = time.monotonic()
    # Not quiet: if it is ever slow, the progress lines show where the time went (a retry, a slow start...).
    r = run("-l", "100K", "-o", os.path.join(out, "limited.bin"), f"{base}/uni.bin")
    seconds = time.monotonic() - t0
    if not check(r.returncode == 0 and 1.4 < seconds < 6, f"speed limit 100K on 200 KB took {seconds:.1f} s"):
        print("   haul said:", (r.stdout + r.stderr)[-1500:], flush=True)

    # 7. Non-ASCII names
    target = os.path.join(out, name_unicode)
    r = run("-q", "-o", target, f"{base}/uni.bin")
    check(r.returncode == 0 and os.path.exists(target) and sha(target) == sha(uni), "non-ASCII file name saved")
finally:
    server.kill()

print(f"{failures} failure(s)")
sys.exit(1 if failures else 0)
