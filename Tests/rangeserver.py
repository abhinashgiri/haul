#!/usr/bin/env python3
"""Test server for Haul.

Serves files from a folder with Range support, and limits each TCP connection to a set speed,
the way many real servers and CDNs do. That makes the benefit of multiple connections visible
on localhost. It can also drop connections at random to exercise retries.

usage: rangeserver.py DIR [--host 127.0.0.1] [--port 8765] [--per-conn 4M] [--drop 0.0] [--no-ranges]
"""
import argparse, hashlib, os, random, re, socketserver, sys, threading, time
from http.server import BaseHTTPRequestHandler, HTTPServer

def parse_rate(s):
    m = {"K": 1e3, "M": 1e6, "G": 1e9}
    return int(float(s[:-1]) * m[s[-1].upper()]) if s[-1].upper() in m else int(s)

ap = argparse.ArgumentParser()
ap.add_argument("dir")
ap.add_argument("--host", default="127.0.0.1", help="address to listen on (e.g. the Mac side of a VM network)")
ap.add_argument("--port", type=int, default=8765)
ap.add_argument("--per-conn", default="4M")
ap.add_argument("--drop", type=float, default=0.0, help="chance per 256 KB chunk to drop the connection")
ap.add_argument("--no-ranges", action="store_true")
ap.add_argument("--reject-over", type=int, default=0, help="answer 503 when more than N transfers run at once")
ap.add_argument("--slow-over", type=int, default=0, help="slow every transfer 10x while more than N run at once (like servers that punish many connections)")
args = ap.parse_args()
RATE = parse_rate(args.per_conn)
ports = set()
active = 0
sent_total = 0
lock = threading.Lock()

class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def do_HEAD(self):
        self.handle_get(head=True)

    def do_GET(self):
        self.handle_get(head=False)

    def handle_get(self, head):
        global active, sent_total
        with lock:
            ports.add(self.client_address[1])
        if self.path == "/_bytes":  # bytes of file data sent since the last ask (then resets)
            with lock:
                body, sent_total = str(sent_total).encode(), 0
            self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers()
            self.wfile.write(body); return
        if self.path == "/_connections":
            body = str(len(ports)).encode()
            ports.clear()
            self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers()
            self.wfile.write(body); return
        path = os.path.join(args.dir, os.path.basename(self.path.split("?")[0]))
        if not os.path.isfile(path):
            self.send_response(404); self.send_header("Content-Length", "0"); self.end_headers(); return
        size = os.path.getsize(path)
        st = os.stat(path)
        etag = '"%x-%x"' % (int(st.st_mtime), size)
        start, end, partial = 0, size - 1, False
        rng = self.headers.get("Range")
        if_range = self.headers.get("If-Range")
        if rng and not args.no_ranges and (if_range is None or if_range == etag):
            m = re.match(r"bytes=(\d+)-(\d*)", rng)
            if m:
                start = int(m.group(1))
                end = min(int(m.group(2)) if m.group(2) else size - 1, size - 1)
                if start >= size:
                    self.send_response(416); self.send_header("Content-Range", f"bytes */{size}")
                    self.send_header("Content-Length", "0"); self.end_headers(); return
                partial = True
        if args.reject_over and active >= args.reject_over:
            self.send_response(503); self.send_header("Content-Length", "0"); self.send_header("Retry-After", "5")
            self.end_headers(); return
        self.send_response(206 if partial else 200)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(end - start + 1))
        self.send_header("ETag", etag)
        if not args.no_ranges:
            self.send_header("Accept-Ranges", "bytes")
        if partial:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()
        if head:
            return
        with lock:
            active += 1
        try:
            self.send_body(path, start, end)
        finally:
            with lock:
                active -= 1

    def send_headers_only(self):
        pass

    def send_body(self, path, start, end):
        global sent_total
        chunk = 64 * 1024
        t0 = time.monotonic(); sent = 0
        with open(path, "rb") as f:
            f.seek(start)
            remaining = end - start + 1
            while remaining > 0:
                data = f.read(min(chunk, remaining))
                if not data:
                    break
                if args.drop and random.random() < args.drop / 4:
                    self.close_connection = True
                    return
                try:
                    self.wfile.write(data)
                    with lock:
                        sent_total += len(data)
                except (BrokenPipeError, ConnectionResetError):
                    return
                sent += len(data); remaining -= len(data)
                if args.slow_over and active > args.slow_over:
                    # Punished: all transfers together get a quarter of one connection's speed.
                    time.sleep(len(data) / (RATE / 4 / active))
                else:
                    ahead = sent / RATE - (time.monotonic() - t0)
                    if ahead > 0:
                        time.sleep(ahead)
                    elif ahead < -0.1:
                        # Fell behind (the client read slowly, the machine was busy, or this transfer was just
                        # punished): forget the debt beyond 0.1 s instead of bursting to catch up, so the rate
                        # per connection stays a steady cap.
                        t0 -= ahead + 0.1

class Server(socketserver.ThreadingMixIn, HTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    request_queue_size = 128

print(f"serving {args.dir} on http://{args.host}:{args.port} at {args.per_conn}B/s per connection", flush=True)
Server((args.host, args.port), Handler).serve_forever()
