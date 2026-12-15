#!/usr/bin/env python3
"""Tiny test web site for Haul's site grabber (standard library only).

    python3 -I siteserver.py SITE_DIR --port 8000 [--sizes sizes.txt] [--no-head] [--delay 0.2]

Serves SITE_DIR as a directory tree with real content types (text/html for .html, image/jpeg for .jpg …),
like an ordinary web server, plus:
  * files listed in the sizes file ("path size" per line) are made up on the fly (no binary files in git),
    with Range support (206) for the grabber's size check;
  * "__PORT__" in .html pages is replaced by the server's port (for links to http://localhost:PORT/…,
    which is another site than 127.0.0.1 to the grabber);
  * /download.php?f=NAME sends files/NAME as an attachment (application/octet-stream + Content-Disposition);
  * /redirect?to=PATH answers 302 to PATH;
  * GET /__log lists the requests so far ("METHOD HOST PATH", plus " [cookie]" when a Cookie header came), GET /__reset clears it,
    GET /__stats gives {"max_concurrent": N};
  * --no-head answers HEAD with 405; --delay sleeps before every answer.
Listens on 127.0.0.1 only.
"""
import argparse
import json
import mimetypes
import os
import posixpath
import sys
import threading
import time
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOCK = threading.Lock()
LOG = []
ACTIVE = 0
MAX_ACTIVE = 0


def synthetic(n):
    return bytes((i * 31 + 7) % 256 for i in range(n))


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "HaulSiteServer/1"

    def log_message(self, *args):
        pass

    def do_HEAD(self):
        if self.server.opts.no_head:
            self.send_response(405)
            self.send_header("Allow", "GET")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        self.handle_any(head=True)

    def do_GET(self):
        self.handle_any(head=False)

    def handle_any(self, head):
        global ACTIVE, MAX_ACTIVE
        parsed = urllib.parse.urlsplit(self.path)
        path = urllib.parse.unquote(parsed.path)
        if path in ("/__log", "/__reset", "/__stats"):
            return self.control(path)
        with LOCK:
            LOG.append(f"{self.command} {self.headers.get('Host', '')} {self.path}" + (" [cookie]" if self.headers.get("Cookie") else ""))
            ACTIVE += 1
            MAX_ACTIVE = max(MAX_ACTIVE, ACTIVE)
        try:
            if self.server.opts.delay:
                time.sleep(self.server.opts.delay)
            self.serve(path, parsed.query, head)
        finally:
            with LOCK:
                ACTIVE -= 1

    def control(self, path):
        global MAX_ACTIVE
        with LOCK:
            if path == "/__reset":
                LOG.clear()
                MAX_ACTIVE = 0
                body = b"ok"
            elif path == "/__stats":
                body = json.dumps({"max_concurrent": MAX_ACTIVE}).encode()
            else:
                body = ("\n".join(LOG) + "\n").encode()
        self.send(200, "text/plain", body, head=False)

    def serve(self, path, query, head):
        opts = self.server.opts
        if path == "/download.php":
            name = urllib.parse.parse_qs(query).get("f", [""])[0]
            data = self.content("files/" + posixpath.basename(name))
            if data is None:
                return self.send(404, "text/plain", b"not found", head)
            return self.send(200, "application/octet-stream", data, head,
                             extra={"Content-Disposition": f'attachment; filename="{posixpath.basename(name)}"'})
        if path == "/redirect":
            to = urllib.parse.parse_qs(query).get("to", ["/"])[0]
            self.send_response(302)
            self.send_header("Location", to)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        rel = posixpath.normpath(path).lstrip("/")
        if rel in ("", "."):
            rel = "index.html"
        if rel.startswith(".."):
            return self.send(404, "text/plain", b"not found", head)
        if rel.endswith("/"):
            rel += "index.html"
        full = os.path.join(opts.root, *rel.split("/"))
        if os.path.isdir(full):
            rel = rel.rstrip("/") + "/index.html"
        data = self.content(rel)
        if data is None:
            return self.send(404, "text/html", b"<html><body>Not found</body></html>", head)
        ctype = mimetypes.guess_type(rel)[0] or "application/octet-stream"
        if ctype.startswith("text/"):
            ctype += "; charset=utf-8"
        if rel.endswith(".html"):
            data = data.replace(b"__PORT__", str(self.server.server_address[1]).encode())
        self.send(200, ctype, data, head, ranges=not ctype.startswith("text/"))

    def content(self, rel):
        opts = self.server.opts
        if rel in opts.sizes:
            return synthetic(opts.sizes[rel])
        full = os.path.join(opts.root, *rel.split("/"))
        if os.path.isfile(full):
            with open(full, "rb") as f:
                return f.read()
        return None

    def send(self, status, ctype, data, head, extra=None, ranges=False):
        rng = self.headers.get("Range")
        start, end = 0, len(data) - 1
        if ranges and rng and rng.startswith("bytes=") and status == 200 and len(data) > 0:
            a, _, b = rng[6:].partition("-")
            try:
                start = int(a)
                end = min(int(b), len(data) - 1) if b else len(data) - 1
                status = 206
            except ValueError:
                start, end = 0, len(data) - 1
        body = data[start:end + 1]
        self.send_response(status)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        if ranges:
            self.send_header("Accept-Ranges", "bytes")
        if status == 206:
            self.send_header("Content-Range", f"bytes {start}-{end}/{len(data)}")
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        if not head:
            try:
                self.wfile.write(body)
            except (BrokenPipeError, ConnectionResetError):
                pass


def main():
    p = argparse.ArgumentParser()
    p.add_argument("root")
    p.add_argument("--port", type=int, default=8000)
    p.add_argument("--sizes", default=None)
    p.add_argument("--no-head", action="store_true")
    p.add_argument("--delay", type=float, default=0.0)
    opts = p.parse_args()
    opts.root = os.path.abspath(opts.root)
    sizes_file = opts.sizes or os.path.join(os.path.dirname(opts.root), "sizes.txt")
    opts.sizes = {}
    if os.path.isfile(sizes_file):
        with open(sizes_file, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line and not line.startswith("#"):
                    name, size = line.rsplit(" ", 1)
                    opts.sizes[name] = int(size)
    # Fixed types, so a PC's registry (Windows) can't change what the tests see.
    for ctype, ext in [("text/html", ".html"), ("text/plain", ".txt"), ("text/css", ".css"), ("image/jpeg", ".jpg"),
                       ("image/png", ".png"), ("image/webp", ".webp"), ("image/x-icon", ".ico"), ("application/zip", ".zip"),
                       ("application/pdf", ".pdf"), ("application/x-7z-compressed", ".7z"), ("video/mp4", ".mp4"),
                       ("audio/mpeg", ".mp3")]:
        mimetypes.add_type(ctype, ext)
    server = ThreadingHTTPServer(("127.0.0.1", opts.port), Handler)
    server.daemon_threads = True
    server.opts = opts
    print(f"serving {opts.root} on http://127.0.0.1:{opts.port}/", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    sys.exit(main())
