#!/usr/bin/env python3
"""Test HTTP server for Haul's network tests (standard library only).

usage: netserver.py DIR --port N [--per-conn 1M] [--first-byte-delay 0.6]
                    [--auth basic|digest --user U --password P [--protect PREFIX]]
                    [--redirect-to BASEURL] [--log FILE]

- Serves files from DIR with Range support (206, Content-Range, ETag, Last-Modified).
- --per-conn: throttle each connection (bytes per second; K/M suffixes).
- --first-byte-delay: every new TCP connection waits this long before its first answer
  (like a far-away server: TCP + TLS round trips). --delay-from N: only from the Nth connection on
  (1 = all; 3 = the probe's and the first download connection answer at once, later ones lag).
- --auth: files need HTTP Basic or Digest (MD5, qop=auth) login; only paths under --protect (default /) do.
- /r/NAME answers 302 to BASEURL/NAME when --redirect-to is given ("self": /NAME on this server).
- --etag: strong (default, changes with the modification time), weak (W/"size"), or none.
- --log: one line per request: "<method> <path> cookie=<Cookie or -> range=<Range or -> ua=<User-Agent>
  auth=<yes|no>" (never the password).
"""
import argparse
import base64
import email.utils
import hashlib
import http.server
import os
import secrets
import sys
import threading
import time
import urllib.parse

ap = argparse.ArgumentParser()
ap.add_argument("dir")
ap.add_argument("--host", default="127.0.0.1")
ap.add_argument("--port", type=int, default=8780)
ap.add_argument("--per-conn", default="0")
ap.add_argument("--first-byte-delay", type=float, default=0.0)
ap.add_argument("--delay-from", type=int, default=1)
ap.add_argument("--auth", choices=["basic", "digest"])
ap.add_argument("--user", default="")
ap.add_argument("--password", default="")
ap.add_argument("--protect", default="/")
ap.add_argument("--realm", default="haul-test")
ap.add_argument("--redirect-to")
ap.add_argument("--etag", choices=["strong", "weak", "none"], default="strong")
ap.add_argument("--log")
args = ap.parse_args()


def parse_rate(text):
    text = text.strip().upper()
    mult = 1
    if text.endswith("K"):
        mult, text = 1000, text[:-1]
    elif text.endswith("M"):
        mult, text = 1000_000, text[:-1]
    return int(float(text) * mult)


RATE = parse_rate(args.per_conn)
ROOT = os.path.abspath(args.dir)
LOG_LOCK = threading.Lock()
NONCES = set()
CONNECTIONS = [0]


def log(line):
    if args.log:
        with LOG_LOCK, open(args.log, "a", encoding="utf-8") as f:
            f.write(line + "\n")


def md5(text):
    return hashlib.md5(text.encode("utf-8")).hexdigest()


def parse_digest(value):
    out = {}
    for part in split_header(value):
        if "=" in part:
            k, v = part.split("=", 1)
            out[k.strip().lower()] = v.strip().strip('"')
    return out


def split_header(value):
    parts, cur, quoted = [], "", False
    for ch in value:
        if ch == '"':
            quoted = not quoted
        if ch == "," and not quoted:
            parts.append(cur)
            cur = ""
        else:
            cur += ch
    if cur:
        parts.append(cur)
    return parts


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def setup(self):
        super().setup()
        self.first = True

    def log_message(self, *a):
        pass

    def authorized(self, path):
        if not args.auth or not path.startswith(args.protect):
            return True
        header = self.headers.get("Authorization", "")
        if args.auth == "basic" and header.lower().startswith("basic "):
            try:
                user, _, pw = base64.b64decode(header[6:]).decode("utf-8").partition(":")
            except Exception:
                return False
            return user == args.user and pw == args.password
        if args.auth == "digest" and header.lower().startswith("digest "):
            p = parse_digest(header[7:])
            if p.get("username") != args.user or p.get("realm") != args.realm or p.get("nonce") not in NONCES:
                return False
            ha1 = md5(f"{args.user}:{args.realm}:{args.password}")
            ha2 = md5(f"{self.command}:{p.get('uri', '')}")
            if p.get("qop") == "auth":
                expect = md5(f"{ha1}:{p['nonce']}:{p.get('nc', '')}:{p.get('cnonce', '')}:auth:{ha2}")
            else:
                expect = md5(f"{ha1}:{p['nonce']}:{ha2}")
            return p.get("response") == expect
        return False

    def challenge(self):
        self.send_response(401)
        if args.auth == "basic":
            self.send_header("WWW-Authenticate", f'Basic realm="{args.realm}"')
        else:
            nonce = secrets.token_hex(16)
            NONCES.add(nonce)
            self.send_header("WWW-Authenticate",
                             f'Digest realm="{args.realm}", qop="auth", nonce="{nonce}", algorithm=MD5')
        body = b"login required"
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.first:
            # Count connections by their first request (a bare connect, like a readiness check, doesn't count).
            with LOG_LOCK:
                CONNECTIONS[0] += 1
                number = CONNECTIONS[0]
            if args.first_byte_delay > 0 and number >= args.delay_from:
                time.sleep(args.first_byte_delay)
        self.first = False
        path = urllib.parse.unquote(urllib.parse.urlsplit(self.path).path)
        log(f"{self.command} {path} cookie={self.headers.get('Cookie') or '-'} range={self.headers.get('Range') or '-'} "
            f"ua={(self.headers.get('User-Agent') or '-').replace(' ', '_')} auth={'yes' if self.headers.get('Authorization') else 'no'}")

        if args.redirect_to and path.startswith("/r/"):
            self.send_response(302)
            base = "" if args.redirect_to == "self" else args.redirect_to.rstrip("/")
            self.send_header("Location", base + "/" + path[3:])
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if not self.authorized(path):
            self.challenge()
            return

        full = os.path.abspath(os.path.join(ROOT, path.lstrip("/")))
        if not full.startswith(ROOT) or not os.path.isfile(full):
            body = b"not found"
            self.send_response(404)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        size = os.path.getsize(full)
        mtime = os.path.getmtime(full)
        etag = {"strong": f'"{int(mtime)}-{size}"', "weak": f'W/"{size}"', "none": None}[args.etag]
        start, end = 0, size - 1
        status = 200
        rng = self.headers.get("Range")
        if rng and rng.startswith("bytes=") and size > 0:
            a, _, b = rng[6:].partition("-")
            start = int(a) if a else 0
            end = min(int(b), size - 1) if b else size - 1
            if start >= size:
                self.send_response(416)
                self.send_header("Content-Range", f"bytes */{size}")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            status = 206
        self.send_response(status)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Accept-Ranges", "bytes")
        if etag:
            self.send_header("ETag", etag)
        self.send_header("Last-Modified", email.utils.formatdate(mtime, usegmt=True))
        length = max(0, end - start + 1)
        self.send_header("Content-Length", str(length))
        if status == 206:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()
        with open(full, "rb") as f:
            f.seek(start)
            left = length
            began = time.monotonic()
            sent = 0
            while left > 0:
                chunk = f.read(min(left, 16384))
                if not chunk:
                    break
                try:
                    self.wfile.write(chunk)
                except OSError:
                    return
                left -= len(chunk)
                sent += len(chunk)
                if RATE > 0:
                    ahead = sent / RATE - (time.monotonic() - began)
                    if ahead > 0:
                        time.sleep(ahead)
                    elif ahead < -0.1:
                        # Fell behind (the client read slowly, or the machine was busy): forget the debt beyond
                        # 0.1 s instead of bursting to catch up, so the rate per connection stays a steady cap.
                        began -= ahead + 0.1


class Server(http.server.ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True


if __name__ == "__main__":
    srv = Server((args.host, args.port), Handler)
    print(f"serving {ROOT} on {args.host}:{args.port}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        sys.exit(0)
