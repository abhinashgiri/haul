#!/usr/bin/env python3
"""Test server for Haul.

Serves files from a folder with Range support, and limits each TCP connection to a set speed,
the way many real servers and CDNs do. That makes the benefit of multiple connections visible
on localhost. It can also drop connections at random to exercise retries, and refuse requests the ways
busy or strict servers do (too many connections, too many requests, a bad moment), with or without Retry-After.
GET /_stats tells how many requests came, were refused and were sent too early.

usage: rangeserver.py DIR [--host 127.0.0.1] [--port 8765] [--per-conn 4M] [--drop 0.0] [--no-ranges] ... (see --help)
"""
import argparse, collections, email.utils, hashlib, json, math, os, random, re, socketserver, sys, threading, time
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
ap.add_argument("--reject-over", type=int, default=0, help="refuse requests while N transfers run already")
ap.add_argument("--slow-over", type=int, default=0, help="slow every transfer 10x while more than N run at once (like servers that punish many connections)")
ap.add_argument("--drop-over", default="", metavar="N[:SIZE]", help="close connections while N transfers run already, "
                "without an answer or after SIZE of data (servers that limit connections without saying so)")
ap.add_argument("--reject-status", type=int, default=503, help="status of every refusal (429 or 503)")
ap.add_argument("--retry-after", default="5", help="Retry-After of refusals: seconds, 'date:SECONDS' (as an HTTP date), "
                "'auto' (when the rate or busy limit really ends) or 'none'")
ap.add_argument("--rate-limit", default="", metavar="R/S", help="refuse requests beyond R within any S seconds")
ap.add_argument("--reject-first", type=int, default=0, help="refuse the first K requests (see --reject-skip)")
ap.add_argument("--reject-skip", type=int, default=0, help="let this many requests through before --reject-first counts")
ap.add_argument("--busy", default="", metavar="A:B", help="refuse every request from A to B seconds after the first one")
ap.add_argument("--drop-every", type=float, default=0.0, metavar="S",
                help="drop one running transfer, picked at random, every S seconds however many run")
ap.add_argument("--cut-request", default="", metavar="N:SIZE", help="break off the Nth request (1 = the first) after SIZE of data")
args = ap.parse_args()
RATE = parse_rate(args.per_conn)
ports = set()
active = 0
sent_total = 0
lock = threading.Lock()
RATE_LIMIT = tuple(float(x) for x in args.rate_limit.split("/")) if args.rate_limit else None
DROP_OVER = (args.drop_over + ":0").split(":")[:2] if args.drop_over else None
CUT_REQUEST = args.cut_request.split(":") if args.cut_request else None
BUSY = tuple(float(x) for x in args.busy.split(":")) if args.busy else None
running = {}                    # transfers now: id -> [asked to drop]
recent = collections.deque()    # times of the requests let through (--rate-limit)
first_request = None
wait_until = 0.0                # the last announced Retry-After ends here
stats = collections.Counter()
refused_at = []

def refusal(now):
    """Why this request is refused, as the seconds until that ends (0 = unknown), or None. Call with the lock."""
    global first_request
    if first_request is None:
        first_request = now
    stats["requests"] += 1
    if now < wait_until:
        stats["early"] += 1     # came before the time we asked for
    number = stats["requests"] - args.reject_skip
    if 0 < number <= args.reject_first:
        return 0
    if BUSY and BUSY[0] <= now - first_request < BUSY[1]:
        return BUSY[1] - (now - first_request)
    if args.reject_over and active >= args.reject_over:
        return 0
    if RATE_LIMIT:
        while recent and recent[0] <= now - RATE_LIMIT[1]:
            recent.popleft()
        if len(recent) >= RATE_LIMIT[0]:
            return recent[0] + RATE_LIMIT[1] - now
        recent.append(now)
    return None

def drop_loop():
    while True:
        time.sleep(args.drop_every)
        with lock:
            if running:
                random.choice(list(running.values()))[0] = True

if args.drop_every:
    threading.Thread(target=drop_loop, daemon=True).start()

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
        if self.path == "/_stats":
            with lock:
                body = json.dumps({"requests": stats["requests"], "refused": stats["refused"], "early": stats["early"],
                                   "dropped": stats["dropped"], "most": stats["most"], "refused_at": refused_at}).encode()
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
        self.cut_after = None
        with lock:
            ends = refusal(time.monotonic())
            if CUT_REQUEST and stats["requests"] == int(CUT_REQUEST[0]):
                self.cut_after = parse_rate(CUT_REQUEST[1])
            if DROP_OVER and not head and active >= int(DROP_OVER[0]):
                self.cut_after = parse_rate(DROP_OVER[1])
                stats["refused"] += 1
                refused_at.append(round(time.monotonic() - first_request, 2))
            if ends is None and not head:
                # Taken in the same step as the check, so requests arriving together can't all slip in.
                active += 1
                stats["most"] = max(stats["most"], active)
        if ends is not None:
            self.refuse(ends); return
        if self.cut_after == 0:
            self.holds_slot = True
            self.release_slot()
            self.close_connection = True; return
        self.holds_slot = not head
        try:
            self.answer(head, path, size, etag, start, end, partial)
        finally:
            self.release_slot()

    def release_slot(self):
        global active
        with lock:
            if self.holds_slot:
                active -= 1
            self.holds_slot = False

    def refuse(self, ends):
        global wait_until
        text = args.retry_after
        seconds = None
        if text == "auto":
            seconds = math.ceil(ends) if ends > 0 else None
            text = str(seconds)
        elif text.startswith("date:"):
            seconds = float(text[5:])
            text = email.utils.formatdate(time.time() + seconds, usegmt=True)
        elif text != "none":
            seconds = float(text)
        with lock:
            stats["refused"] += 1
            refused_at.append(round(time.monotonic() - first_request, 2))
            if seconds:
                # A little grace; an HTTP date has whole seconds only.
                wait_until = max(wait_until, time.monotonic() + seconds - (1.0 if "GMT" in text else 0.05))
        self.send_response(args.reject_status); self.send_header("Content-Length", "0")
        if seconds is not None:
            self.send_header("Retry-After", text)
        self.end_headers()

    def answer(self, head, path, size, etag, start, end, partial):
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
        self.send_body(path, start, end)

    def send_body(self, path, start, end):
        global sent_total
        chunk = 64 * 1024
        t0 = time.monotonic(); sent = 0
        drop = [False]
        with lock:
            running[id(drop)] = drop
        try:
            self.send_chunks(path, start, end, chunk, t0, sent, drop)
        finally:
            with lock:
                del running[id(drop)]

    def send_chunks(self, path, start, end, chunk, t0, sent, drop):
        global sent_total
        with open(path, "rb") as f:
            f.seek(start)
            remaining = end - start + 1
            while remaining > 0:
                data = f.read(min(chunk, remaining))
                if not data:
                    break
                if self.cut_after is not None and sent >= self.cut_after:
                    self.close_connection = True
                    return
                if drop[0] or (args.drop and random.random() < args.drop / 4):
                    self.close_connection = True
                    with lock:
                        stats["dropped"] += 1
                    return
                if len(data) == remaining:
                    # The client may ask for its next range as soon as it has this; that isn't one transfer more.
                    self.release_slot()
                try:
                    self.wfile.write(data)
                    with lock:
                        sent_total += len(data)
                except (BrokenPipeError, ConnectionResetError):
                    return
                sent += len(data); remaining -= len(data)
                if args.slow_over and active > args.slow_over:
                    # Punished: all transfers together get a quarter of one connection's speed.
                    time.sleep(len(data) / (RATE / 4 / max(1, active)))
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
