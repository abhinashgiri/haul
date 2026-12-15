#!/usr/bin/env python3
"""Small FTP server for Haul's tests (standard library only). Read-only, passive mode only.

usage: ftpserver.py DIR --port N [--user U --password P] [--per-conn 1M] [--max-conns N]
                    [--no-epsv] [--no-rest] [--no-size] [--tls-cert C --tls-key K] [--log FILE]

Commands: USER PASS AUTH(TLS) PBSZ PROT FEAT OPTS(UTF8) SYST PWD CWD TYPE NOOP SIZE MDTM REST EPSV PASV RETR ABOR QUIT.
- Without --user every login (anonymous too) is accepted; with it only that user and password.
- --per-conn throttles each data connection (bytes per second, K/M suffixes).
- --max-conns: control connections above this get "421 Too many connections".
- --tls-cert/--tls-key enable explicit FTPS (AUTH TLS, PROT P protects data connections).
- --refuse-prot: answer PROT P with 534 (data connections can't be encrypted).
- --abort-double: an interrupted transfer is answered with 426 and then 226 (some servers do; clients must drain).
- --log FILE: "CONNECT", "LOGIN <user>", "LOGIN-FAILED <user>", "RETR <path> <offset>" lines (never passwords).
Like real servers, commands that arrive during a transfer are answered only after it ended (except ABOR).
"""
import argparse
import os
import socket
import socketserver
import ssl
import sys
import threading
import time

ap = argparse.ArgumentParser()
ap.add_argument("dir")
ap.add_argument("--host", default="127.0.0.1")
ap.add_argument("--port", type=int, default=2121)
ap.add_argument("--user")
ap.add_argument("--password", default="")
ap.add_argument("--per-conn", default="0")
ap.add_argument("--max-conns", type=int, default=0)
ap.add_argument("--no-epsv", action="store_true")
ap.add_argument("--no-rest", action="store_true")
ap.add_argument("--no-size", action="store_true")
ap.add_argument("--tls-cert")
ap.add_argument("--tls-key")
ap.add_argument("--abort-double", action="store_true")
ap.add_argument("--refuse-prot", action="store_true")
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
LOCK = threading.Lock()
ACTIVE = [0]
TLS = None
if args.tls_cert:
    TLS = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    TLS.load_cert_chain(args.tls_cert, args.tls_key)


def log(line):
    if args.log:
        with LOCK, open(args.log, "a", encoding="utf-8") as f:
            f.write(line + "\n")


class Session(socketserver.BaseRequestHandler):
    def setup(self):
        self.sock = self.request
        self.reader = self.sock.makefile("rb")
        self.send_lock = threading.Lock()
        self.user = None
        self.logged_in = False
        self.rest = 0
        self.listener = None
        self.prot_p = False
        self.transfer = None
        self.abort = threading.Event()
        self.data = None

    def reply(self, code, text):
        with self.send_lock:
            self.sock.sendall(f"{code} {text}\r\n".encode("utf-8"))

    def handle(self):
        with LOCK:
            ACTIVE[0] += 1
            count = ACTIVE[0]
        try:
            log("CONNECT")
            if args.max_conns and count > args.max_conns:
                self.reply(421, "Too many connections, try again later.")
                return
            self.reply(220, "Haul test FTP server ready.")
            while True:
                line = self.reader.readline()
                if not line:
                    return
                line = line.decode("utf-8", "surrogateescape").rstrip("\r\n")
                cmd, _, arg = line.partition(" ")
                cmd = cmd.upper()
                if cmd != "ABOR" and self.transfer is not None:
                    self.transfer.join()
                    self.transfer = None
                if not self.command(cmd, arg):
                    return
        except (OSError, ssl.SSLError):
            pass
        finally:
            with LOCK:
                ACTIVE[0] -= 1
            self.close_listener()

    def path(self, arg):
        rel = arg.lstrip("/")
        full = os.path.abspath(os.path.join(ROOT, rel))
        if not (full == ROOT or full.startswith(ROOT + os.sep)) or not os.path.isfile(full):
            return None
        return full

    def close_listener(self):
        if self.listener:
            try:
                self.listener.close()
            except OSError:
                pass
            self.listener = None

    def open_listener(self):
        self.close_listener()
        self.listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listener.bind((args.host, 0))
        self.listener.listen(1)
        self.listener.settimeout(10)
        return self.listener.getsockname()[1]

    def command(self, cmd, arg):
        if cmd == "QUIT":
            self.reply(221, "Bye.")
            return False
        if cmd == "AUTH":
            if TLS is None or arg.upper() not in ("TLS", "SSL"):
                self.reply(504, "AUTH not supported.")
                return True
            self.reply(234, "AUTH TLS OK.")
            self.sock = TLS.wrap_socket(self.sock, server_side=True)
            self.reader = self.sock.makefile("rb")
            return True
        if cmd == "USER":
            self.user = arg
            self.logged_in = False
            self.reply(331, "Password please.")
            return True
        if cmd == "PASS":
            if args.user is None or (self.user == args.user and arg == args.password):
                self.logged_in = True
                log(f"LOGIN {self.user}")
                self.reply(230, "Logged in.")
            else:
                log(f"LOGIN-FAILED {self.user}")
                self.reply(530, "Login incorrect.")
            return True
        if cmd == "FEAT":
            with self.send_lock:
                feats = ["EPSV", "PASV", "SIZE", "MDTM", "REST STREAM", "UTF8"] + (["AUTH TLS", "PBSZ", "PROT"] if TLS else [])
                self.sock.sendall(("211-Features:\r\n" + "".join(f" {f}\r\n" for f in feats) + "211 End\r\n").encode())
            return True
        if cmd == "PBSZ":
            self.reply(200, "PBSZ=0")
            return True
        if cmd == "PROT":
            if args.refuse_prot and arg.upper() == "P":
                self.reply(534, "Request denied for policy reasons.")
                return True
            self.prot_p = arg.upper() == "P"
            self.reply(200, "Protection set.")
            return True
        if cmd == "OPTS":
            self.reply(200, "UTF8 on.")
            return True
        if cmd == "SYST":
            self.reply(215, "UNIX Type: L8")
            return True
        if cmd == "NOOP":
            self.reply(200, "OK")
            return True
        if not self.logged_in:
            self.reply(530, "Please log in.")
            return True
        if cmd == "PWD":
            self.reply(257, '"/" is the current directory.')
        elif cmd == "CWD":
            self.reply(250, "OK")
        elif cmd == "TYPE":
            self.reply(200, "Type set.")
        elif cmd == "SIZE":
            p = self.path(arg)
            if args.no_size:
                self.reply(502, "SIZE not implemented.")
            elif p is None:
                self.reply(550, "No such file.")
            else:
                self.reply(213, str(os.path.getsize(p)))
        elif cmd == "MDTM":
            p = self.path(arg)
            if p is None:
                self.reply(550, "No such file.")
            else:
                self.reply(213, time.strftime("%Y%m%d%H%M%S", time.gmtime(os.path.getmtime(p))))
        elif cmd == "REST":
            if args.no_rest:
                self.reply(502, "REST not implemented.")
            else:
                try:
                    self.rest = int(arg)
                    self.reply(350, f"Restarting at {self.rest}.")
                except ValueError:
                    self.reply(501, "Bad offset.")
        elif cmd == "EPSV":
            if args.no_epsv:
                self.reply(500, "EPSV not understood.")
            else:
                port = self.open_listener()
                self.reply(229, f"Entering Extended Passive Mode (|||{port}|)")
        elif cmd == "PASV":
            port = self.open_listener()
            # Deliberately report a wrong address: clients must use the control connection's address.
            self.reply(227, f"Entering Passive Mode (10,255,255,1,{port // 256},{port % 256})")
        elif cmd == "RETR":
            self.retr(arg)
        elif cmd == "ABOR":
            if self.transfer and self.transfer.is_alive():
                self.abort.set()
                self.close_data()
                self.transfer.join(5)
            self.reply(226, "ABOR OK.")
        else:
            self.reply(502, "Command not implemented.")
        return True

    def close_data(self):
        d = self.data
        if d:
            try:
                d.close()
            except OSError:
                pass

    def retr(self, arg):
        p = self.path(arg)
        offset, self.rest = self.rest, 0
        if p is None:
            self.reply(550, "No such file.")
            return
        if not self.listener:
            self.reply(425, "Use PASV or EPSV first.")
            return
        log(f"RETR {arg} {offset}")
        try:
            conn, _ = self.listener.accept()
        except OSError:
            self.reply(425, "Can't open data connection.")
            self.close_listener()
            return
        self.close_listener()
        self.reply(150, "Opening BINARY mode data connection.")
        if self.prot_p and TLS is not None:
            try:
                conn = TLS.wrap_socket(conn, server_side=True)
            except (OSError, ssl.SSLError):
                self.reply(522, "TLS on the data connection failed.")
                return
        self.data = conn
        self.abort.clear()
        self.transfer = threading.Thread(target=self.send_file, args=(conn, p, offset), daemon=True)
        self.transfer.start()

    def send_file(self, conn, path, offset):
        ok = False
        try:
            with open(path, "rb") as f:
                f.seek(offset)
                began = time.monotonic()
                sent = 0
                while not self.abort.is_set():
                    chunk = f.read(16384)
                    if not chunk:
                        ok = True
                        break
                    conn.sendall(chunk)
                    sent += len(chunk)
                    if RATE > 0:
                        ahead = sent / RATE - (time.monotonic() - began)
                        if ahead > 0:
                            time.sleep(ahead)
        except (OSError, ssl.SSLError):
            ok = False
        try:
            if ok and isinstance(conn, ssl.SSLSocket):
                conn = conn.unwrap()
        except (OSError, ssl.SSLError):
            pass
        try:
            conn.close()
        except OSError:
            pass
        self.data = None
        try:
            if ok:
                self.reply(226, "Transfer complete.")
            else:
                self.reply(426, "Connection closed; transfer aborted.")
                if args.abort_double:
                    self.reply(226, "Abort successful.")
        except OSError:
            pass


class Server(socketserver.ThreadingTCPServer):
    daemon_threads = True
    allow_reuse_address = True


if __name__ == "__main__":
    srv = Server((args.host, args.port), Session)
    print(f"ftp serving {ROOT} on {args.host}:{args.port}", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        sys.exit(0)
