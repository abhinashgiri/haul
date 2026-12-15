#!/usr/bin/env python3
"""Test proxy for Haul's network tests (standard library only).

usage: proxyserver.py --mode http|socks --port N [--user U --password P] [--log FILE]

- http: plain HTTP proxy (absolute-URI requests, one per connection) and CONNECT tunnels.
  With --user it answers 407 + Proxy-Authenticate: Basic until the right Proxy-Authorization comes.
- socks: SOCKS5 (no auth, or RFC 1929 user/password when --user is given) and SOCKS4/4a (user ID = --user).
- --log FILE: one line per connection: "HTTP <url>", "CONNECT host:port", "SOCKS5 host:port",
  "SOCKS4 host:port", "AUTH-FAILED" (never the password).
"""
import argparse
import base64
import socket
import socketserver
import struct
import sys
import threading
import urllib.parse

ap = argparse.ArgumentParser()
ap.add_argument("--mode", choices=["http", "socks"], required=True)
ap.add_argument("--host", default="127.0.0.1")
ap.add_argument("--port", type=int, required=True)
ap.add_argument("--user")
ap.add_argument("--password", default="")
ap.add_argument("--log")
args = ap.parse_args()
LOCK = threading.Lock()


def log(line):
    if args.log:
        with LOCK, open(args.log, "a", encoding="utf-8") as f:
            f.write(line + "\n")


def recv_exact(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            raise ConnectionError("closed")
        data += chunk
    return data


def recv_until(sock, end, limit=65536):
    data = b""
    while not data.endswith(end):
        chunk = sock.recv(1)
        if not chunk:
            raise ConnectionError("closed")
        data += chunk
        if len(data) > limit:
            raise ConnectionError("too long")
    return data


def pipe(a, b):
    def one(src, dst):
        try:
            while True:
                chunk = src.recv(65536)
                if not chunk:
                    break
                dst.sendall(chunk)
        except OSError:
            pass
        for s in (dst,):
            try:
                s.shutdown(socket.SHUT_WR)
            except OSError:
                pass

    t = threading.Thread(target=one, args=(b, a), daemon=True)
    t.start()
    one(a, b)
    t.join()


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        try:
            if args.mode == "http":
                self.http()
            else:
                self.socks()
        except (OSError, ConnectionError, ValueError, struct.error):
            pass
        finally:
            try:
                self.request.close()
            except OSError:
                pass

    # HTTP proxy
    def http(self):
        c = self.request
        head = recv_until(c, b"\r\n\r\n").decode("latin-1")
        lines = head.split("\r\n")
        method, target, version = lines[0].split(" ", 2)
        headers = [l for l in lines[1:] if l]
        if args.user is not None:
            expect = "Basic " + base64.b64encode(f"{args.user}:{args.password}".encode()).decode()
            given = next((l.split(":", 1)[1].strip() for l in headers if l.lower().startswith("proxy-authorization:")), None)
            if given != expect:
                log("AUTH-FAILED")
                c.sendall(b"HTTP/1.1 407 Proxy Authentication Required\r\n"
                          b"Proxy-Authenticate: Basic realm=\"haul-proxy\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                return
        if method == "CONNECT":
            host, _, port = target.rpartition(":")
            log(f"CONNECT {target}")
            upstream = socket.create_connection((host.strip("[]"), int(port)), timeout=10)
            upstream.settimeout(None)
            c.sendall(b"HTTP/1.1 200 Connection established\r\n\r\n")
            pipe(c, upstream)
            upstream.close()
            return
        log(f"HTTP {target}")
        url = urllib.parse.urlsplit(target)
        upstream = socket.create_connection((url.hostname, url.port or 80), timeout=10)
        upstream.settimeout(None)
        path = url.path or "/"
        if url.query:
            path += "?" + url.query
        keep = [h for h in headers if not h.lower().startswith(("proxy-", "connection:", "keep-alive:"))]
        upstream.sendall((f"{method} {path} {version}\r\n" + "\r\n".join(keep + ["Connection: close"]) + "\r\n\r\n").encode("latin-1"))
        # Rewrite the answer's Connection header: this proxy serves one request per connection.
        resp = recv_until(upstream, b"\r\n\r\n").decode("latin-1").split("\r\n")
        out = [resp[0]] + [h for h in resp[1:] if h and not h.lower().startswith(("connection:", "keep-alive:"))] + ["Connection: close"]
        c.sendall(("\r\n".join(out) + "\r\n\r\n").encode("latin-1"))
        while True:
            chunk = upstream.recv(65536)
            if not chunk:
                break
            c.sendall(chunk)
        upstream.close()

    # SOCKS
    def socks(self):
        c = self.request
        version = recv_exact(c, 1)[0]
        if version == 5:
            self.socks5(c)
        elif version == 4:
            self.socks4(c)

    def socks5(self, c):
        n = recv_exact(c, 1)[0]
        methods = recv_exact(c, n)
        if args.user is not None:
            if 2 not in methods:
                c.sendall(b"\x05\xff")
                return
            c.sendall(b"\x05\x02")
            recv_exact(c, 1)
            user = recv_exact(c, recv_exact(c, 1)[0]).decode()
            password = recv_exact(c, recv_exact(c, 1)[0]).decode()
            if user != args.user or password != args.password:
                log("AUTH-FAILED")
                c.sendall(b"\x01\x01")
                return
            c.sendall(b"\x01\x00")
        else:
            if 0 not in methods:
                c.sendall(b"\x05\xff")
                return
            c.sendall(b"\x05\x00")
        ver, cmd, _, atyp = recv_exact(c, 4)
        if atyp == 1:
            host = socket.inet_ntoa(recv_exact(c, 4))
        elif atyp == 3:
            host = recv_exact(c, recv_exact(c, 1)[0]).decode()
        else:
            host = socket.inet_ntop(socket.AF_INET6, recv_exact(c, 16))
        port = struct.unpack(">H", recv_exact(c, 2))[0]
        log(f"SOCKS5 {host}:{port}")
        try:
            upstream = socket.create_connection((host, port), timeout=10)
            upstream.settimeout(None)
        except OSError:
            c.sendall(b"\x05\x05\x00\x01\x00\x00\x00\x00\x00\x00")
            return
        c.sendall(b"\x05\x00\x00\x01" + socket.inet_aton("0.0.0.0") + b"\x00\x00")
        pipe(c, upstream)
        upstream.close()

    def socks4(self, c):
        cmd = recv_exact(c, 1)[0]
        port = struct.unpack(">H", recv_exact(c, 2))[0]
        ip = recv_exact(c, 4)
        user = recv_until(c, b"\x00")[:-1].decode()
        host = socket.inet_ntoa(ip)
        if ip[:3] == b"\x00\x00\x00" and ip[3] != 0:
            host = recv_until(c, b"\x00")[:-1].decode()  # SOCKS4a
        if args.user is not None and user != args.user:
            log("AUTH-FAILED")
            c.sendall(b"\x00\x5d\x00\x00\x00\x00\x00\x00")
            return
        log(f"SOCKS4 {host}:{port}")
        try:
            upstream = socket.create_connection((host, port), timeout=10)
            upstream.settimeout(None)
        except OSError:
            c.sendall(b"\x00\x5b\x00\x00\x00\x00\x00\x00")
            return
        c.sendall(b"\x00\x5a\x00\x00\x00\x00\x00\x00")
        pipe(c, upstream)
        upstream.close()


class Server(socketserver.ThreadingTCPServer):
    daemon_threads = True
    allow_reuse_address = True


if __name__ == "__main__":
    srv = Server((args.host, args.port), Handler)
    print(f"{args.mode} proxy on {args.host}:{args.port}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        sys.exit(0)
