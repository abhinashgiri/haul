#!/usr/bin/env python3
"""Mac side of the Windows VM test (UTM, "Shared Network").

usage: python3 -I windows/tests/vm-host.py BUNDLE_DIR [--ip 192.168.64.1]

Listens only on the Mac's address inside the VM network, so nothing else on your
Wi-Fi/LAN can reach it. It waits until the VM is running (that address only exists then).

  http://IP:8000/NAME          files from BUNDLE_DIR (haul-*.exe, vm-*.ps1, zips)
  http://IP:8000/sums.txt      sha256 of the test files below
  POST http://IP:8000/results/NAME   the VM sends its test log here -> BUNDLE_DIR/results/NAME
  http://IP:8765/...           Tests/rangeserver.py serving BUNDLE_DIR/served at 2 MB/s per connection
"""
import argparse, hashlib, os, random, socket, subprocess, sys, time
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from functools import partial

ap = argparse.ArgumentParser()
ap.add_argument("bundle")
ap.add_argument("--ip", default="192.168.64.1")
args = ap.parse_args()
bundle = os.path.abspath(args.bundle)
served = os.path.join(bundle, "served")
results = os.path.join(bundle, "results")
os.makedirs(served, exist_ok=True)
os.makedirs(results, exist_ok=True)

# Test files with fixed contents, so the VM can check every byte.
def make(name, size, seed):
    path = os.path.join(served, name)
    if not os.path.exists(path) or os.path.getsize(path) != size:
        random.seed(seed)
        with open(path, "wb") as f:
            f.write(random.randbytes(size))
    return path

files = {"big.bin": make("big.bin", 30_000_000, 7), "uni.bin": make("uni.bin", 200_000, 3),
         "odd.bin": make("odd.bin", 1_234_567, 11)}
with open(os.path.join(bundle, "sums.txt"), "w") as f:
    for name, path in files.items():
        f.write(f"{hashlib.sha256(open(path, 'rb').read()).hexdigest()}  {name}\n")

print(f"waiting for the VM network ({args.ip}) - start the Windows VM in UTM...", flush=True)
while True:
    try:
        with socket.socket() as s:
            s.bind((args.ip, 0))
        break
    except OSError:
        time.sleep(2)

rangeserver = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "Tests", "rangeserver.py")
rs = subprocess.Popen([sys.executable, "-I", rangeserver, served, "--host", args.ip, "--port", "8765", "--per-conn", "2M"])

class Handler(SimpleHTTPRequestHandler):
    def do_POST(self):
        name = os.path.basename(self.path.rstrip("/"))
        if not self.path.startswith("/results/") or not name:
            self.send_error(404); return
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        with open(os.path.join(results, name), "wb") as f:
            f.write(body)
        print(f"received results/{name} ({len(body)} bytes)", flush=True)
        self.send_response(200); self.send_header("Content-Length", "0"); self.end_headers()

    def log_message(self, fmt, *a):
        print(f"{self.client_address[0]} {fmt % a}", flush=True)

print(f"serving {bundle} on http://{args.ip}:8000 and test files on http://{args.ip}:8765", flush=True)
try:
    ThreadingHTTPServer((args.ip, 8000), partial(Handler, directory=bundle)).serve_forever()
finally:
    rs.kill()
