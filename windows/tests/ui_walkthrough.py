"""Click through the real, installed Haul for Windows like a person would, and keep a screenshot of every screen.

usage: python -I ui_walkthrough.py PATH\\TO\\Haul-Setup-X.exe PATH\\TO\\rangeserver.py --out DIR
                                   [--set-resolution 1920x1080] [--keep-installed]
       python -I ui_walkthrough.py PATH\\TO\\Haul.exe ...        (an already built/installed Haul: nothing is installed)

Needs Windows, an interactive desktop and `pip install pywinauto` (UI Automation). GitHub's Windows runners have both.
Everything runs against local test servers (Tests/rangeserver.py and a tiny page server in this file); nothing
goes to the internet (the update check is switched off and "Check now" is not clicked).

What it does, in order (see windows/TESTING-BY-HAND.md for the by-hand version):
  install silently (per user) -> first start: browser-extension setup window -> tray icon and its menu ->
  Add dialog: a file (byte-identical) -> "Download complete" box -> the list, right-click menu, Properties ->
  Add dialog: a video page, pick a quality (checked with ffprobe) -> Settings: every tab, site logins (add one,
  see it in Credential Manager, remove it), a new queue -> dark mode -> Scheduler and the Queues menu ->
  Tasks menu: batch download (downloads 3 files), import list, export list, site grabber, drop box,
  extension setup -> Downloads and View menus -> command line `Haul.exe /d URL /p DIR /n` -> Exit Haul ->
  errors.log -> uninstall.

Screenshots (window captures, PNG) go to --out as NN-what.png; summary.md lists every step and screenshot.
Every step prints PASS/FAIL/WARN/SKIP and the run goes on after a failure. The exit code is 1 if a functional step
failed (downloads, windows opening), if Haul showed its "Something went wrong" box or crashed, or if errors.log was
written. On failure, errors.log and Haul's entries in the Windows Application event log are saved to --out too.
"""
import sys as _sys
_sys.stdout.reconfigure(encoding="utf-8", errors="replace")
_sys.stderr.reconfigure(encoding="utf-8", errors="replace")
import argparse, ctypes, hashlib, http.server, json, os, re, shutil, socket, socketserver, struct, subprocess, sys, \
    tempfile, threading, time, traceback, zlib
from ctypes import wintypes

if os.name != "nt":
    sys.exit("ui_walkthrough.py runs on Windows only")

# Physical pixels everywhere (screenshots and clicks), before pywinauto is loaded.
try:
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))   # per-monitor v2
except (AttributeError, OSError):
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except (AttributeError, OSError):
        pass

try:
    from pywinauto import Desktop
    from pywinauto.keyboard import send_keys
except ImportError:
    sys.exit("pywinauto is missing: pip install pywinauto")

ap = argparse.ArgumentParser()
ap.add_argument("setup", help="Haul-Setup-*.exe to install, or a Haul.exe to use as it is")
ap.add_argument("rangeserver")
ap.add_argument("--out", default="ui-screenshots")
ap.add_argument("--set-resolution", default=None, help="e.g. 1920x1080: change the screen size first (CI)")
ap.add_argument("--keep-installed", action="store_true", help="don't uninstall at the end")
args = ap.parse_args()

TESTS = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.abspath(args.out)
os.makedirs(OUT, exist_ok=True)
RANGESERVER = os.path.abspath(args.rangeserver)
STARTED = time.time()
desk = Desktop(backend="uia")

# ---------------------------------------------------------------------------------------------------------------
# Win32: windows of a process, screenshots, PNG
# ---------------------------------------------------------------------------------------------------------------
user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32")
dwmapi = ctypes.WinDLL("dwmapi")
WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
user32.EnumWindows.argtypes = [WNDENUMPROC, wintypes.LPARAM]
user32.EnumChildWindows.argtypes = [wintypes.HWND, WNDENUMPROC, wintypes.LPARAM]
user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
user32.IsWindowVisible.argtypes = [wintypes.HWND]
user32.IsWindow.argtypes = [wintypes.HWND]
user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
user32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
user32.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
user32.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]
user32.GetDC.argtypes = [wintypes.HWND]
user32.GetDC.restype = wintypes.HDC
user32.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
user32.GetSystemMetrics.argtypes = [ctypes.c_int]
gdi32.CreateCompatibleDC.argtypes = [wintypes.HDC]
gdi32.CreateCompatibleDC.restype = wintypes.HDC
gdi32.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
gdi32.CreateCompatibleBitmap.restype = wintypes.HBITMAP
gdi32.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
gdi32.SelectObject.restype = wintypes.HGDIOBJ
gdi32.BitBlt.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.HDC,
                         ctypes.c_int, ctypes.c_int, wintypes.DWORD]
gdi32.GetDIBits.argtypes = [wintypes.HDC, wintypes.HBITMAP, wintypes.UINT, wintypes.UINT, ctypes.c_void_p,
                            ctypes.c_void_p, wintypes.UINT]
gdi32.DeleteObject.argtypes = [wintypes.HGDIOBJ]
gdi32.DeleteDC.argtypes = [wintypes.HDC]
dwmapi.DwmGetWindowAttribute.argtypes = [wintypes.HWND, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD]
WM_CLOSE = 0x0010


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG), ("biHeight", wintypes.LONG),
                ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", wintypes.LONG), ("biYPelsPerMeter", wintypes.LONG),
                ("biClrUsed", wintypes.DWORD), ("biClrImportant", wintypes.DWORD)]


def window_pid(hwnd):
    pid = wintypes.DWORD()
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def window_text(hwnd):
    buf = ctypes.create_unicode_buffer(512)
    user32.GetWindowTextW(hwnd, buf, 512)
    return buf.value


def window_class(hwnd):
    buf = ctypes.create_unicode_buffer(256)
    user32.GetClassNameW(hwnd, buf, 256)
    return buf.value


def top_windows(pid=None, visible=True):
    """[(hwnd, title, class)] of top-level windows (owned dialogs and popups included), front to back."""
    found = []

    def cb(hwnd, _):
        if (pid is None or window_pid(hwnd) == pid) and (not visible or user32.IsWindowVisible(hwnd)):
            found.append((hwnd, window_text(hwnd), window_class(hwnd)))
        return True
    user32.EnumWindows(WNDENUMPROC(cb), 0)
    return found


def child_texts(hwnd):
    texts = []

    def cb(child, _):
        t = window_text(child)
        if t:
            texts.append(t)
        return True
    user32.EnumChildWindows(hwnd, WNDENUMPROC(cb), 0)
    return texts


def rect_of(hwnd):
    """The visible frame (without Windows 10/11's invisible resize borders)."""
    r = wintypes.RECT()
    if dwmapi.DwmGetWindowAttribute(hwnd, 9, ctypes.byref(r), ctypes.sizeof(r)) != 0:   # DWMWA_EXTENDED_FRAME_BOUNDS
        user32.GetWindowRect(hwnd, ctypes.byref(r))
    return r.left, r.top, r.right, r.bottom


def screen_rect():
    x, y = user32.GetSystemMetrics(76), user32.GetSystemMetrics(77)
    return x, y, x + user32.GetSystemMetrics(78), y + user32.GetSystemMetrics(79)


def _dib(mem, bmp, w, h):
    bi = BITMAPINFOHEADER(ctypes.sizeof(BITMAPINFOHEADER), w, -h, 1, 32, 0, 0, 0, 0, 0, 0)
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    return buf.raw


def grab_rect(left, top, right, bottom):
    sl, st, sr, sb = screen_rect()
    left, top, right, bottom = max(left, sl), max(top, st), min(right, sr), min(bottom, sb)
    w, h = right - left, bottom - top
    if w <= 0 or h <= 0:
        return None
    screen = user32.GetDC(None)
    mem = gdi32.CreateCompatibleDC(screen)
    bmp = gdi32.CreateCompatibleBitmap(screen, w, h)
    old = gdi32.SelectObject(mem, bmp)
    gdi32.BitBlt(mem, 0, 0, w, h, screen, left, top, 0x00CC0020 | 0x40000000)   # SRCCOPY | CAPTUREBLT
    data = _dib(mem, bmp, w, h)
    gdi32.SelectObject(mem, old)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(None, screen)
    return w, h, data


def blank(data):
    sample = data[::4 * 97] + data[1::4 * 97] + data[2::4 * 97]
    return not any(sample)


def grab_window(hwnd):
    """The window itself (PrintWindow, so other windows on top don't matter); falls back to the screen area."""
    wr = wintypes.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(wr))
    w, h = wr.right - wr.left, wr.bottom - wr.top
    fl, ft, fr, fb = rect_of(hwnd)
    if w > 0 and h > 0:
        screen = user32.GetDC(None)
        mem = gdi32.CreateCompatibleDC(screen)
        bmp = gdi32.CreateCompatibleBitmap(screen, w, h)
        old = gdi32.SelectObject(mem, bmp)
        ok = user32.PrintWindow(hwnd, mem, 2)   # PW_RENDERFULLCONTENT: WPF draws with DirectX
        data = _dib(mem, bmp, w, h)
        gdi32.SelectObject(mem, old)
        gdi32.DeleteObject(bmp)
        gdi32.DeleteDC(mem)
        user32.ReleaseDC(None, screen)
        if ok and not blank(data):
            x0, y0 = max(0, fl - wr.left), max(0, ft - wr.top)
            cw, ch = min(w - x0, fr - fl), min(h - y0, fb - ft)
            if cw > 0 and ch > 0 and (cw, ch) != (w, h):
                data = b"".join(data[(y0 + y) * w * 4 + x0 * 4:(y0 + y) * w * 4 + (x0 + cw) * 4] for y in range(ch))
                return cw, ch, data
            return w, h, data
    return grab_rect(fl, ft, fr, fb)


def write_png(path, image):
    w, h, bgra = image
    rgb = bytearray(w * h * 3)
    rgb[0::3], rgb[1::3], rgb[2::3] = bgra[2::4], bgra[1::4], bgra[0::4]
    stride = w * 3
    raw = b"".join(b"\x00" + bytes(rgb[y * stride:(y + 1) * stride]) for y in range(h))

    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def set_resolution(spec):
    """Best effort: GitHub's runners start at 1024x768, smaller than Haul's main window."""
    try:
        want_w, want_h = (int(x) for x in spec.lower().split("x"))
    except ValueError:
        print(f"   bad --set-resolution {spec!r}")
        return

    class DEVMODEW(ctypes.Structure):
        _fields_ = [("dmDeviceName", wintypes.WCHAR * 32), ("dmSpecVersion", wintypes.WORD),
                    ("dmDriverVersion", wintypes.WORD), ("dmSize", wintypes.WORD), ("dmDriverExtra", wintypes.WORD),
                    ("dmFields", wintypes.DWORD), ("dmUnion", ctypes.c_byte * 16), ("dmColor", ctypes.c_short),
                    ("dmDuplex", ctypes.c_short), ("dmYResolution", ctypes.c_short), ("dmTTOption", ctypes.c_short),
                    ("dmCollate", ctypes.c_short), ("dmFormName", wintypes.WCHAR * 32), ("dmLogPixels", wintypes.WORD),
                    ("dmBitsPerPel", wintypes.DWORD), ("dmPelsWidth", wintypes.DWORD), ("dmPelsHeight", wintypes.DWORD),
                    ("dmDisplayFlags", wintypes.DWORD), ("dmDisplayFrequency", wintypes.DWORD),
                    ("dmICMMethod", wintypes.DWORD), ("dmICMIntent", wintypes.DWORD), ("dmMediaType", wintypes.DWORD),
                    ("dmDitherType", wintypes.DWORD), ("dmReserved1", wintypes.DWORD), ("dmReserved2", wintypes.DWORD),
                    ("dmPanningWidth", wintypes.DWORD), ("dmPanningHeight", wintypes.DWORD)]
    dm = DEVMODEW()
    dm.dmSize = ctypes.sizeof(DEVMODEW)
    try:
        if not user32.EnumDisplaySettingsW(None, -1, ctypes.byref(dm)):   # ENUM_CURRENT_SETTINGS
            print("   couldn't read the display settings")
            return
        if dm.dmPelsWidth >= want_w and dm.dmPelsHeight >= want_h:
            return
        dm.dmPelsWidth, dm.dmPelsHeight = want_w, want_h
        dm.dmFields = 0x00080000 | 0x00100000   # DM_PELSWIDTH | DM_PELSHEIGHT
        code = user32.ChangeDisplaySettingsW(ctypes.byref(dm), 0)
        print(f"   change screen to {want_w}x{want_h}: {'done' if code == 0 else f'not possible (code {code})'}")
        time.sleep(2)
    except OSError as e:
        print(f"   couldn't change the screen size: {e}")


# ---------------------------------------------------------------------------------------------------------------
# Steps, results, screenshots
# ---------------------------------------------------------------------------------------------------------------
results = []          # (number, title, status, details, functional)
shots = []            # (file, step)
shot_number = [0]
current = [None]
error_dialog_seen = []   # descriptions of "Something went wrong" boxes, crashes, Windows error reports


class Skip(Exception):
    pass


class StepFailed(Exception):
    pass


class Step:
    def __init__(self, title, functional):
        self.title, self.functional = title, functional
        self.failures, self.notes, self.skipped = [], [], None

    def expect(self, ok, what):
        print(("   ok   " if ok else "   FAIL ") + what, flush=True)
        (self.notes if ok else self.failures).append(what)
        return ok

    def require(self, value, what):
        if not value:
            self.expect(False, what)
            raise StepFailed(what)
        self.expect(True, what)
        return value


def slug(text):
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-")[:60] or "screen"


def shot(name, hwnd=None, rect=None):
    """Saves NN-name.png: a window (hwnd), a screen area (rect) or the whole screen."""
    shot_number[0] += 1
    file = f"{shot_number[0]:02d}-{slug(name)}.png"
    try:
        image = grab_window(hwnd) if hwnd else grab_rect(*(rect or screen_rect()))
        if image is None:
            print(f"   (no screenshot {file}: nothing to capture)")
            return None
        write_png(os.path.join(OUT, file), image)
        shots.append((file, current[0].title if current[0] else ""))
        print(f"   screenshot {file}", flush=True)
        return file
    except Exception as e:   # a screenshot must never break the walkthrough
        print(f"   (screenshot {file} failed: {e})")
        return None


def shot_popups(name, pid, extra=None):
    """A menu is its own little window: capture the area of every visible window of Haul (+ extra rect)."""
    rects = [rect_of(h) for h, _, _ in top_windows(pid)]
    if extra:
        rects.append(extra)
    if not rects:
        return shot(name)
    pad = 8
    return shot(name, rect=(min(r[0] for r in rects) - pad, min(r[1] for r in rects) - pad,
                            max(r[2] for r in rects) + pad, max(r[3] for r in rects) + pad))


def wait_until(cond, timeout, interval=0.3):
    end = time.monotonic() + timeout
    while True:
        try:
            value = cond()
        except Exception:
            value = None
        if value:
            return value
        if time.monotonic() > end:
            return None
        time.sleep(interval)


# ---------------------------------------------------------------------------------------------------------------
# Test servers
# ---------------------------------------------------------------------------------------------------------------
def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def port_open(port):
    try:
        socket.create_connection(("127.0.0.1", port), timeout=0.2).close()
        return True
    except OSError:
        return False


def sha(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


class Pages(http.server.BaseHTTPRequestHandler):
    """Web pages (text/html) the range server can't give: a video page and a page for the site grabber."""
    pages = {}

    def log_message(self, *a):
        pass

    def do_HEAD(self):
        self.answer(head=True)

    def do_GET(self):
        self.answer(head=False)

    def answer(self, head):
        page = self.pages.get(self.path.split("?")[0])
        if page is None:
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        body = page.encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if not head:
            self.wfile.write(body)


class ThreadingServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True


# ---------------------------------------------------------------------------------------------------------------
# Haul: install, start, find its windows
# ---------------------------------------------------------------------------------------------------------------
work = tempfile.mkdtemp(prefix="haul-ui-")
_long = ctypes.create_unicode_buffer(1024)
if ctypes.windll.kernel32.GetLongPathNameW(work, _long, 1024):
    work = _long.value   # C:\Users\RUNNER~1\… -> the real name (a "~" typed into a dialog is Enter for send_keys)
DATA, SERVED, DOWNLOADS, LISTS = (os.path.join(work, d) for d in ("data", "served", "Downloads", "lists"))
for d in (DATA, SERVED, DOWNLOADS, LISTS):
    os.makedirs(d)
INSTALL = os.path.join(work, "Haul Install")
installing = os.path.basename(args.setup).lower() != "haul.exe"
HAUL = os.path.join(INSTALL, "Haul.exe") if installing else os.path.abspath(args.setup)
haul = [None]     # the running Haul.exe (Popen)
main_hwnd = [None]


def write_settings(first_start):
    path = os.path.join(DATA, "settings.json")
    try:
        with open(path, encoding="utf-8") as f:
            s = json.load(f)
    except (OSError, ValueError):
        s = {}
    s.update({"downloadFolder": DOWNLOADS, "askBeforeBrowserDownloads": False, "watchClipboard": False,
              "startWithWindows": False, "checkForUpdates": False, "autoUpdateTools": False, "playSound": False,
              "scanAfterDownload": False, "showCompleteDialog": True})
    if first_start:
        s["extensionSetupShown"] = False
    with open(path, "w", encoding="utf-8") as f:
        json.dump(s, f)


def start_haul(first_start=False):
    write_settings(first_start)
    haul[0] = subprocess.Popen([HAUL], env=dict(os.environ, HAUL_DATA_DIR=DATA))
    main_hwnd[0] = wait_until(lambda: find_top(title="Haul", cls_re=r"^HwndWrapper", timeout=0), 60)
    return main_hwnd[0]


def pid():
    return haul[0].pid if haul[0] else -1


def find_top(title=None, title_re=None, cls_re=None, timeout=15, owner_pid=None):
    """A visible top-level window of Haul by exact title / title regex / class regex."""
    def look():
        for hwnd, t, c in top_windows(owner_pid or pid()):
            if title is not None and t != title:
                continue
            if title_re is not None and not re.search(title_re, t):
                continue
            if cls_re is not None and not re.search(cls_re, c):
                continue
            return hwnd
        return None
    return look() if timeout == 0 else wait_until(look, timeout)


def gone(hwnd, timeout=10):
    return bool(wait_until(lambda: not user32.IsWindow(hwnd) or not user32.IsWindowVisible(hwnd), timeout))


def ui(hwnd):
    return desk.window(handle=hwnd)


def child(hwnd, timeout=15, **criteria):
    """An element inside a window (auto_id = WPF x:Name or AutomationProperties.AutomationId; title = its name)."""
    return ui(hwnd).child_window(**criteria).wait("exists visible", timeout=timeout)


def find_anywhere(timeout=10, **criteria):
    """An element in any window of Haul, menus and popups included (they are separate windows)."""
    def look():
        roots = [desk.window(process=pid(), control_type="Menu")] + [ui(h) for h, _, _ in top_windows(pid())]
        for root in roots:
            try:
                spec = root.child_window(**criteria)
                if spec.exists(timeout=0):
                    return spec.wrapper_object()
            except Exception:   # this root is gone or ambiguous: try the next one
                continue
        return None
    return wait_until(look, timeout, interval=0.4)


def click(element):
    """A real mouse click, like a person; Invoke if that isn't possible."""
    try:
        element.click_input()
    except Exception:
        element.invoke()


def front(hwnd):
    try:
        ui(hwnd).wrapper_object().set_focus()
    except Exception:
        pass


def main_menu(menu_id, item_id):
    """Opens a menu of the main window and returns the item (not clicked)."""
    front(main_hwnd[0])
    send_keys("{ESC}")
    click(child(main_hwnd[0], auto_id=menu_id))
    item = find_anywhere(auto_id=item_id) if item_id else True
    if not item:
        raise StepFailed(f"menu item {item_id} not found")
    return item


def files_under(folder, pattern):
    found = []
    for d, _, names in os.walk(folder):
        found += [os.path.join(d, n) for n in names if re.search(pattern, n)]
    return found


def finished(folder, name, source):
    """The downloaded copy of `source` (anywhere under folder), complete and byte-identical."""
    for path in files_under(folder, "^" + re.escape(name) + "$"):
        if not os.path.exists(path + ".haul") and sha(path) == sha(source):
            return path
    return None


def close_complete_boxes(count, timeout=30, screenshot=None):
    """Closes `count` "Download complete" boxes as they come (screenshot of the first if asked)."""
    closed = 0
    end = time.monotonic() + timeout
    while closed < count and time.monotonic() < end:
        box = find_top(title="Download complete", timeout=max(0.5, end - time.monotonic()))
        if not box:
            break
        if screenshot and closed == 0:
            shot(screenshot, box)
        try:
            click(child(box, title="Close", control_type="Button", timeout=5))
        except Exception:
            user32.PostMessageW(box, WM_CLOSE, 0, 0)
        gone(box, 5)
        closed += 1
    return closed


def message_box_text(hwnd):
    return " / ".join(t for t in child_texts(hwnd) if t not in ("OK", "Cancel", "&Yes", "&No", "Yes", "No"))


def check_error_windows(step):
    """Haul's "Something went wrong" box, other message boxes left open, and Windows error reports."""
    for hwnd, title, cls in top_windows(pid()):
        if cls != "#32770":
            continue
        text = message_box_text(hwnd)
        if "Something went wrong" in text:
            error_dialog_seen.append(f"{step.title}: {text}")
            shot(f"error-box-{step.title}", hwnd)
            step.expect(False, f"Haul showed its error box: {text}")
        else:
            shot(f"unexpected-box-{step.title}", hwnd)
            step.expect(False, f"a message box was left open: {title}: {text}")
        user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
    for hwnd, title, cls in top_windows(None):
        if re.search(r"(?i)^haul(\.exe)?$|haul.*(stopped|not responding)", title) and window_pid(hwnd) != pid():
            error_dialog_seen.append(f"{step.title}: Windows error window '{title}'")
            shot(f"windows-error-{step.title}", hwnd)
            step.expect(False, f"Windows shows an error window for Haul: {title}")
            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)


def close_extra_windows():
    """Back to just the main window between steps (popups get Esc, windows get WM_CLOSE, front first)."""
    for _ in range(3):
        extra = [(h, t, c) for h, t, c in top_windows(pid()) if h != main_hwnd[0]]
        if not extra:
            return
        if any(not t for _, t, _ in extra):
            send_keys("{ESC}")
        for h, t, c in extra:
            if t:
                user32.PostMessageW(h, WM_CLOSE, 0, 0)
        time.sleep(0.8)


def crash_info(reason):
    """errors.log and Haul's entries in the Windows Application event log, printed and kept in --out."""
    print(f"---- crash info ({reason}) ----", flush=True)
    log = os.path.join(DATA, "errors.log")
    if os.path.exists(log):
        shutil.copy(log, os.path.join(OUT, "errors.log"))
        with open(log, encoding="utf-8", errors="replace") as f:
            print("errors.log (end):\n" + f.read()[-6000:], flush=True)
    minutes = int((time.time() - STARTED) / 60) + 2
    ps = ("Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-%d)} "
          "-ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'Haul' } | "
          "Format-List TimeCreated,ProviderName,Id,LevelDisplayName,Message | Out-String -Width 300") % minutes
    try:
        events = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True,
                                timeout=120).stdout.strip()
    except (OSError, subprocess.TimeoutExpired) as e:
        events = f"(couldn't read the event log: {e})"
    with open(os.path.join(OUT, "eventlog.txt"), "a", encoding="utf-8") as f:
        f.write(f"==== {reason} ====\n{events or '(no Application log entries mentioning Haul)'}\n\n")
    print("Application event log (Haul):\n" + (events[-6000:] or "(nothing)"), flush=True)


def run(title, fn, functional=True, needs_haul=True):
    step = Step(title, functional)
    current[0] = step
    print(f"\n==== {len(results) + 1}. {title}", flush=True)
    if needs_haul and (haul[0] is None or haul[0].poll() is not None):
        if haul[0] is not None:
            error_dialog_seen.append(f"before '{title}': Haul was not running (exit code {haul[0].returncode})")
            crash_info(f"Haul exited before '{title}'")
        print("   (re)starting Haul", flush=True)
        if not (os.path.exists(HAUL) and start_haul()):
            step.expect(False, "Haul is running")
    if not step.failures:
        try:
            fn(step)
        except Skip as e:
            step.skipped = str(e)
        except StepFailed:
            shot(f"fail-{title}")
        except Exception as e:
            step.expect(False, f"{type(e).__name__}: {e}")
            traceback.print_exc()
            shot(f"fail-{title}")
    if haul[0] is not None and haul[0].poll() is None:
        check_error_windows(step)
        close_extra_windows()
    elif needs_haul and haul[0] is not None and title != "Exit Haul":
        check_error_windows(step)
        error_dialog_seen.append(f"'{title}': Haul exited (code {haul[0].returncode})")
        step.expect(False, f"Haul is still running (it exited with code {haul[0].returncode})")
        crash_info(f"Haul exited during '{title}'")
    if step.skipped:
        status = "SKIP"
    elif step.failures:
        status = "FAIL" if functional else "WARN"
    else:
        status = "PASS"
    detail = step.skipped or "; ".join(step.failures) or "; ".join(step.notes[-3:])
    results.append((len(results) + 1, title, status, detail, functional))
    print(f"{status} {title}" + (f" ({detail})" if status != "PASS" else ""), flush=True)


# ---------------------------------------------------------------------------------------------------------------
# The walkthrough
# ---------------------------------------------------------------------------------------------------------------
def make_test_files():
    for name, size in [("big-file.bin", 30_000_000), ("batch1.bin", 300_000), ("batch2.bin", 300_000),
                       ("batch3.bin", 300_000), ("grab1.bin", 200_000), ("grab2.bin", 200_000), ("grab3.bin", 200_000),
                       ("import1.bin", 100_000), ("import2.bin", 100_000), ("command-line.bin", 1_000_000)]:
        with open(os.path.join(SERVED, name), "wb") as f:
            f.write(os.urandom(size))
    for name in os.listdir(os.path.join(TESTS, "media")):
        shutil.copy(os.path.join(TESTS, "media", name), SERVED)


def install(step):
    if not installing:
        step.require(os.path.exists(HAUL), f"using {HAUL}")
        return
    log = os.path.join(work, "install.log")
    cmd = f'"{os.path.abspath(args.setup)}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR="{INSTALL}" /LOG="{log}"'
    code = subprocess.run(cmd, timeout=600).returncode
    if code != 0 and os.path.exists(log):
        with open(log, encoding="utf-8", errors="replace") as f:
            print(f.read()[-4000:])
    step.require(code == 0, f"silent per-user install (exit code {code})")
    step.require(os.path.exists(HAUL), f"Haul.exe installed in {INSTALL}")


def first_start(step):
    step.require(start_haul(first_start=True), "Haul starts and its main window appears")
    setup = step.require(find_top(title="Set up the browser extension", timeout=30),
                         "first start shows the browser-extension setup window")
    time.sleep(1)
    shot("first-start-extension-setup", setup)
    shot("first-start-main-window", main_hwnd[0])
    click(child(setup, title="Done", control_type="Button"))
    step.expect(gone(setup), "Done closes it")
    time.sleep(0.5)
    shot("main-window-empty", main_hwnd[0])


def tray(step):
    taskbar = next((h for h, t, c in top_windows(None) if c == "Shell_TrayWnd"), None)
    if not taskbar:
        raise Skip("no taskbar on this machine")

    def haul_button(root, strict=True):
        # The tray icon's name is its tooltip ("Haul — nothing downloading", "Haul — 1.2 MB/s, …"). Haul's main window
        # also has a taskbar button named "Haul" / "Haul - 1 running window", which comes first in the taskbar and
        # whose right-click opens Explorer's jump list, not Haul's menu: skip it.
        fallback = None
        for b in ui(root).wrapper_object().descendants(control_type="Button"):
            name = b.window_text()
            if not name.startswith("Haul"):
                continue
            cls = b.element_info.class_name or ""
            if "running window" in name or "TaskList" in cls or "MSTaskList" in cls:
                continue
            if re.match(r"Haul\s+\u2014", name):
                return b
            fallback = fallback or b
        return None if strict else fallback
    icon = haul_button(taskbar)
    if not icon:
        for b in ui(taskbar).wrapper_object().descendants(control_type="Button"):
            if re.search(r"(?i)hidden icons|chevron|show more", b.window_text()):
                click(b)
                time.sleep(1.5)
                break
        for h, t, c in top_windows(None):
            if c in ("TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow", "Xaml_WindowedPopupClass"):
                icon = haul_button(h)
                if icon:
                    break
    if not icon:  # an older shell that names the icon differently
        icon = haul_button(taskbar, strict=False)
    if not icon:
        send_keys("{ESC}")
        raise Skip("Haul's tray icon is not reachable through UI Automation here (checked the taskbar and hidden icons)")
    step.expect(True, f"tray icon: {icon.window_text()}")
    r = icon.rectangle()
    icon.click_input(button="right")
    # The menu is a WinForms ContextMenuStrip: its own top-level window of Haul (class "WindowsForms10.Window.…").
    menu = wait_until(lambda: next((h for h, t, c in top_windows(pid()) if "WindowsForms" in c and h != main_hwnd[0]), None), 5)
    if step.expect(bool(menu), "right-click opens the tray menu"):
        names = [m.window_text() for m in ui(menu).wrapper_object().descendants(control_type="MenuItem")]
        step.expect("Open Haul" in names and "Exit Haul" in names, f"tray menu items: {names}")
        shot_popups("tray-menu", pid(), extra=(r.left, r.top, r.right, r.bottom))
    send_keys("{ESC}")


def open_add():
    front(main_hwnd[0])
    click(child(main_hwnd[0], auto_id="AddLinkButton"))
    add = find_top(title="Add a download")
    if not add:
        raise StepFailed("the Add dialog didn't open")
    return add


def add_file(step):
    add = open_add()
    step.expect(True, "＋ Add link opens the Add dialog")
    url = f"{BASE}/big-file.bin"
    child(add, auto_id="UrlBox").set_edit_text(url)
    shot("add-dialog-link-pasted", add)
    click(child(add, auto_id="CheckButton"))
    start = child(add, auto_id="StartButton")
    step.require(wait_until(lambda: start.is_enabled(), 30), "Check finds the file (name and size)")
    time.sleep(0.5)
    shot("add-dialog-file-checked", add)
    click(start)
    step.expect(gone(add), "Download now closes the dialog")
    time.sleep(1.5)
    shot("main-window-downloading", main_hwnd[0])
    step.require(wait_until(lambda: finished(DOWNLOADS, "big-file.bin", os.path.join(SERVED, "big-file.bin")), 120),
                 "the file is downloaded byte-identical")
    # In the same step: between steps every window but the main one is closed, the box included.
    step.expect(close_complete_boxes(1, timeout=30, screenshot="download-complete-box") == 1,
                "the Download complete box appears and Close closes it")


def complete_box(step):
    time.sleep(0.5)
    shot("main-window-download-done", main_hwnd[0])


def row_of(name):
    lst = child(main_hwnd[0], auto_id="List")
    for kind in ("DataItem", "ListItem"):
        rows = [r for r in lst.descendants(control_type=kind) if r.window_text() == name]
        if rows:
            return rows[0]
    return None


def context_menu(step):
    front(main_hwnd[0])
    lst = child(main_hwnd[0], auto_id="List")
    texts = [t.window_text() for t in lst.descendants(control_type="Text")]
    step.expect(not any("DownloadRow" in t for t in texts) and "big-file.bin" in texts,
                f"the list shows columns (name, size, status), not the row's type name: {texts[:8]}")
    row = step.require(wait_until(lambda: row_of("big-file.bin"), 10), "the download is in the list")
    row.click_input()
    row.click_input(button="right")
    item = step.require(find_anywhere(auto_id="MenuItemProperties"), "right-click opens the menu (Properties in it)")
    time.sleep(0.4)
    shot_popups("right-click-menu", pid())
    click(item)
    props = step.require(find_top(title_re=r"^Properties"), "Properties opens")
    time.sleep(0.5)
    shot("properties", props)
    click(child(props, title="Cancel", control_type="Button"))
    step.expect(gone(props), "Cancel closes Properties")


def add_video(step):
    add = open_add()
    mode = None
    for url in (f"{PAGES}/video.html", f"{PAGES}/video-manifest.html"):
        child(add, auto_id="UrlBox").set_edit_text(url)
        if mode is None:
            shot("add-dialog-video-page", add)
        click(child(add, auto_id="CheckButton"))

        def which():
            if ui(add).child_window(auto_id="QualityBox").exists(timeout=0) and \
                    ui(add).child_window(auto_id="QualityBox").is_visible():
                return "video"
            if ui(add).child_window(auto_id="NameBox").exists(timeout=0) and \
                    ui(add).child_window(auto_id="NameBox").is_visible():
                return "file"
            return None
        mode = wait_until(which, 120)
        if mode == "video":
            break
        print(f"   {url}: Haul saw {mode or 'nothing'} instead of a video; trying the next page", flush=True)
    step.require(mode == "video", "Check finds the video and its qualities")
    time.sleep(0.5)
    shot("add-dialog-video-found", add)
    quality = child(add, auto_id="QualityBox")
    choices = quality.texts()
    step.expect(any("360p" in c for c in choices) and any("180p" in c for c in choices), f"qualities: {choices}")
    pick = next((c for c in choices if "180p" in c), None)
    step.require(pick, "a 180p choice exists")
    quality.select(pick)
    time.sleep(0.5)
    step.expect("180p" in (quality.selected_text() or ""), f"picked {pick.strip()}")
    shot("add-dialog-video-quality-picked", add)
    click(child(add, auto_id="StartButton"))
    step.expect(gone(add), "Download now closes the dialog")
    video = step.require(wait_until(lambda: next((p for p in files_under(DOWNLOADS, r"180p.*\.mp4$")
                                                  if os.path.getsize(p) > 10_000), None), 180),
                         "the video is downloaded (…180p….mp4)")
    ffprobe = os.path.join(os.path.dirname(HAUL), "tools", "ffprobe.exe")
    if os.path.exists(ffprobe):
        r = subprocess.run([ffprobe, "-v", "error", "-show_entries", "stream=codec_name,width,height", "-of", "csv=p=0",
                            video], capture_output=True, text=True)
        step.expect("320,180" in r.stdout and "aac" in r.stdout, f"ffprobe: {r.stdout.split()}")
    close_complete_boxes(1, timeout=30, screenshot="download-complete-video")
    time.sleep(0.5)
    shot("main-window-with-video", main_hwnd[0])


def open_settings():
    front(main_hwnd[0])
    click(child(main_hwnd[0], auto_id="SettingsButton"))
    settings = find_top(title="Haul settings")
    if not settings:
        raise StepFailed("Settings didn't open")
    return settings


def settings_tab(settings, key):
    tab = child(settings, auto_id=f"SettingsTab_{key}")
    click(tab)
    time.sleep(0.6)
    return tab


def settings_tabs(step):
    settings = open_settings()
    step.expect(True, "⚙ Settings opens")
    tabs = ui(settings).wrapper_object().descendants(control_type="TabItem")
    step.require(len(tabs) >= 10, f"{len(tabs)} tabs: {[t.window_text() for t in tabs]}")
    for tab in tabs:
        name = tab.window_text()
        click(tab)
        time.sleep(0.7)
        shot(f"settings-{name}", settings)
    print("   SKIP General › Check now (asks GitHub; this walkthrough stays offline)", flush=True)
    settings_tab(settings, "queues")
    click(child(settings, title="Add queue", control_type="Button"))
    time.sleep(0.6)
    shot("settings-queues-new-queue", settings)
    click(child(settings, title="Cancel", control_type="Button"))
    step.expect(gone(settings), "Cancel closes Settings")


def cmdkey_list():
    return subprocess.run(["cmdkey", "/list"], capture_output=True, text=True, errors="replace").stdout


def site_logins(step):
    site = "haul-ui-test.example"
    settings = open_settings()
    settings_tab(settings, "logins")
    click(child(settings, title="Manage site logins…", control_type="Button"))
    logins = step.require(find_top(title="Site logins"), "Manage site logins… opens the Site logins window")
    time.sleep(0.5)
    shot("site-logins", logins)
    click(child(logins, title="Add…", control_type="Button"))
    editor = step.require(find_top(title="Add login"), "Add… opens the Add login box")
    child(editor, auto_id="LoginSite").set_edit_text(site)
    child(editor, auto_id="LoginUserName").set_edit_text("ui-walkthrough")
    shot("site-logins-add", editor)
    click(child(editor, title="Save", control_type="Button"))
    step.expect(gone(editor), "Save closes the box")

    def listed():
        return [r for r in child(logins, auto_id="LoginsList").descendants(control_type="DataItem")
                + child(logins, auto_id="LoginsList").descendants(control_type="ListItem") if site in r.window_text()]
    rows = step.expect(bool(wait_until(listed, 10)), "the login is in the list") and listed()
    shot("site-logins-added", logins)
    step.expect(f"Haul:{site}" in cmdkey_list(), f"Credential Manager has Haul:{site}")
    if rows:
        rows[0].click_input()
        click(child(logins, title="Remove", control_type="Button"))
        ask = step.require(find_top(title="Haul", cls_re=r"^#32770$", timeout=10), "Remove asks first")
        shot("site-logins-remove-question", ask)
        click(child(ask, title="Yes", control_type="Button"))
        step.expect(bool(wait_until(lambda: not listed(), 10)), "the login is gone from the list")
        step.expect(f"Haul:{site}" not in cmdkey_list(), "and from Credential Manager")
    click(child(logins, title="Close", control_type="Button", found_index=0))
    step.expect(gone(logins), "Close closes Site logins")
    click(child(settings, title="Cancel", control_type="Button"))


def theme(step):
    for colours, name in (("Dark", "dark"), ("Light", "light")):
        settings = open_settings()
        settings_tab(settings, "general")
        combo = child(settings, title="Colours", control_type="ComboBox")
        combo.select(colours)
        click(child(settings, title="Save", control_type="Button"))
        step.expect(gone(settings), f"Save with Colours = {colours}")
        time.sleep(1)
        shot(f"main-window-{name}", main_hwnd[0])
        if name == "dark":
            settings = open_settings()
            shot("settings-dark", settings)
            add = open_add()
            shot("add-dialog-dark", add)
            close_extra_windows()


def scheduler(step):
    front(main_hwnd[0])
    click(child(main_hwnd[0], auto_id="SchedulerButton"))
    settings = step.require(find_top(title="Haul settings"), "⏰ Scheduler opens Settings")
    time.sleep(0.5)
    shot("scheduler", settings)
    click(child(settings, title="Cancel", control_type="Button"))
    main_menu("MenuQueues", None)
    time.sleep(0.6)
    shot_popups("queues-menu", pid())
    # Its items are made when it opens; UI Automation doesn't always see them, so Up Up Enter (last item but one)
    # is the fallback.
    item = find_anywhere(timeout=5, auto_id="MenuQueuesScheduler") or find_anywhere(timeout=2, title_re=r"^Queues and scheduler")
    if item:
        click(item)
    else:
        print("   (Queues and scheduler… not visible to UI Automation; using the keyboard)", flush=True)
        send_keys("{UP}{UP}{ENTER}")
    settings = step.require(find_top(title="Haul settings"), "Queues › Queues and scheduler… opens Settings")
    click(child(settings, title="Cancel", control_type="Button"))


def tasks_menu(step):
    main_menu("MenuTasks", "MenuBatch")
    time.sleep(0.4)
    shot_popups("tasks-menu", pid())
    projects = find_anywhere(auto_id="GrabberProjectsMenu")
    if projects:
        projects.click_input()
        time.sleep(0.6)
        shot_popups("tasks-menu-grabber-projects", pid())
    send_keys("{ESC}{ESC}")


def batch(step):
    click(main_menu("MenuTasks", "MenuBatch"))
    win = step.require(find_top(title="Add many downloads"), "Tasks › Add batch download… opens")
    child(win, auto_id="PatternBox").set_edit_text(f"{BASE}/batch[1-3].bin")
    start = child(win, auto_id="StartButton")
    step.require(wait_until(lambda: start.is_enabled(), 10), "the pattern makes links")
    preview = child(win, auto_id="PreviewText").window_text()
    step.expect(preview.startswith("3 links"), f"preview: {preview}")
    time.sleep(0.4)
    shot("batch-pattern", win)
    click(child(win, title="List of links", control_type="TabItem"))
    time.sleep(0.5)
    shot("batch-list-tab", win)
    click(child(win, title="Numbered files (pattern)", control_type="TabItem"))
    step.require(wait_until(lambda: start.is_enabled(), 10), "back on the pattern tab")
    click(start)
    step.expect(gone(win), "Add and start closes the window")
    for i in (1, 2, 3):
        step.expect(bool(wait_until(lambda: finished(DOWNLOADS, f"batch{i}.bin", os.path.join(SERVED, f"batch{i}.bin")), 60)),
                    f"batch{i}.bin downloaded byte-identical")
    close_complete_boxes(3, timeout=20)
    time.sleep(0.5)
    shot("main-window-after-batch", main_hwnd[0])


def type_file_name(dialog, path):
    """Types a path into a file dialog's "File name:" box like a person (click, select all, type)."""
    box = child(dialog, title="File name:", control_type="Edit")
    box.click_input()
    send_keys("^a{BACKSPACE}")
    send_keys(re.sub(r"([+^%~(){}\[\]])", r"{\1}", path), with_spaces=True, pause=0.01)
    time.sleep(0.3)
    if (box.get_value() if hasattr(box, "get_value") else box.window_text()) != path:
        box.set_edit_text(path)   # typing was mangled: set it directly
    return box


def press_dialog_button(dialog):
    """The dialog's Open/Save button (id 1; a split button on newer Windows), or Enter."""
    try:
        click(ui(dialog).child_window(auto_id="1", found_index=0).wait("exists visible", timeout=3))
    except Exception:
        send_keys("{ENTER}")


def import_list(step):
    links = os.path.join(LISTS, "links.txt")
    with open(links, "w", encoding="utf-8") as f:
        f.write(f"# links for the UI walkthrough\n{BASE}/import1.bin\n{BASE}/import2.bin\n")
    click(main_menu("MenuTasks", "MenuImportList"))
    dialog = step.require(find_top(title="Import a list of links", timeout=20), "Tasks › Import list… asks for a file")
    time.sleep(1)
    shot("import-list-file-dialog", dialog)
    type_file_name(dialog, links)
    press_dialog_button(dialog)
    win = step.require(find_top(title="Add many downloads"), "the list opens in the batch window")
    preview = child(win, auto_id="PreviewText")
    step.expect(bool(wait_until(lambda: preview.window_text().startswith("2 links"), 10)), f"preview: {preview.window_text()}")
    time.sleep(0.4)
    shot("import-list-batch-window", win)
    click(child(win, title="Cancel", control_type="Button", found_index=0))
    step.expect(gone(win), "Cancel closes it")


def selected_count():
    """Rows selected: UI Automation's count, and Haul's own (the status bar says "N selected")."""
    try:
        status = child(main_hwnd[0], auto_id="StatusText").window_text()
    except Exception:
        status = "?"
    return f"{_uia_selected()} on screen; Haul: {status!r}"


def _uia_selected():
    try:
        lst = child(main_hwnd[0], auto_id="List")
        return len(lst.iface_selection.GetCurrentSelection())
    except Exception:
        try:
            return sum(1 for r in child(main_hwnd[0], auto_id="List").descendants(control_type="DataItem")
                       if r.is_selected())
        except Exception:
            return -1


def export_list(step):
    target = os.path.join(LISTS, "exported.json")
    front(main_hwnd[0])
    row = step.require(wait_until(lambda: row_of("big-file.bin"), 10), "the downloads are in the list")
    row.click_input()
    send_keys("^a")   # with downloads selected, Export saves those: select them all (Ctrl+A)
    time.sleep(0.3)
    print(f"   selected rows right after Ctrl+A: {selected_count()}", flush=True)
    shot("export-list-after-ctrl-a", main_hwnd[0])
    time.sleep(2)
    print(f"   selected rows 2 s later: {selected_count()}", flush=True)
    # Like a person: just click Tasks (main_menu's window focus + Esc are measured separately below).
    click(child(main_hwnd[0], auto_id="MenuTasks"))
    item = step.require(find_anywhere(auto_id="MenuExportList"), "Tasks menu has Export list…")
    print(f"   selected rows with the Tasks menu open: {selected_count()}", flush=True)
    shot("export-list-tasks-menu-open")
    click(item)
    dialog = step.require(find_top(title_re=r"^Export \d", timeout=20), "Tasks › Export list… asks where to save")
    title = window_text(dialog)
    print(f"   selected rows with the Export dialog open: {selected_count()} (dialog: {title})", flush=True)
    ctrl_a = not title.startswith("Export 1 ")
    print(f"   Ctrl+A in the list {'selected all' if ctrl_a else 'did NOT select all'} ({title})", flush=True)
    if not ctrl_a:
        # Tell a Haul bug from a keypress that didn't arrive: the menu's Select all must work either way.
        shot("export-after-ctrl-a", dialog)
        send_keys("{ESC}")
        time.sleep(0.5)
        click(main_menu("MenuDownloads", "MenuSelectAll"))
        time.sleep(0.3)
        print(f"   selected rows after Downloads › Select all: {selected_count()}", flush=True)
        front(main_hwnd[0])
        print(f"   ... after the test focuses the window: {selected_count()}", flush=True)
        send_keys("{ESC}")
        time.sleep(0.3)
        print(f"   ... after Esc: {selected_count()}", flush=True)
        click(main_menu("MenuDownloads", "MenuSelectAll"))
        time.sleep(0.3)
        shot("export-list-after-select-all-menu", main_hwnd[0])
        click(child(main_hwnd[0], auto_id="MenuTasks"))
        find_anywhere(auto_id="MenuExportList").invoke()   # this time without a mouse click on the item
        dialog = step.require(find_top(title_re=r"^Export \d", timeout=20), "Export list asks again")
        print(f"   with Invoke instead of a click: {window_text(dialog)}", flush=True)
        title = window_text(dialog)
    step.expect(not title.startswith("Export 1 "), f"all downloads selected ({title}; Ctrl+A worked: {ctrl_a})")
    time.sleep(1)
    shot("export-list-save-dialog", dialog)
    type_file_name(dialog, target)
    shot("export-list-name-typed", dialog)
    press_dialog_button(dialog)
    confirm = find_top(title_re=r"^Confirm", cls_re=r"^#32770$", timeout=2)
    if confirm:
        click(child(confirm, title="Yes", control_type="Button"))
    if not wait_until(lambda: os.path.exists(target) and os.path.getsize(target) > 0, 15):
        since = STARTED - 5
        elsewhere = [p for d in (LISTS, os.path.join(os.environ.get("USERPROFILE", ""), "Documents"))
                     for p in files_under(d, r"\.(json|txt|ef2)$") if os.path.getmtime(p) > since]
        step.require(False, f"the list file is written (written instead: {elsewhere or 'nothing'}; "
                            f"dialog still open: {bool(find_top(title=title, timeout=0))})")
    step.expect(True, "the list file is written")
    with open(target, encoding="utf-8") as f:
        text = f.read()
    step.expect("big-file.bin" in text and "batch1.bin" in text, "it has the downloads in it")


def grabber(step):
    click(main_menu("MenuTasks", "MenuGrabber"))
    win = step.require(find_top(title="Grab files from a site"), "Tasks › Site grabber… opens")
    time.sleep(0.5)
    shot("grabber-step1-where", win)
    child(win, auto_id="UrlBox").set_edit_text(f"{PAGES}/files.html")
    click(child(win, auto_id="NextButton"))
    ext = child(win, auto_id="CustomExtBox")
    step.expect(True, "Next › goes to Which files")
    ext.set_edit_text("bin")
    shot("grabber-step2-which", win)
    click(child(win, auto_id="NextButton"))
    nxt = ui(win).child_window(auto_id="NextButton")
    done = wait_until(lambda: nxt.exists(timeout=0) and nxt.is_visible() and nxt.window_text() == "Add and start", 60)
    step.require(done, "Search finishes")
    step.expect(nxt.is_enabled(), "files were found (Add and start is enabled)")
    lst = child(win, auto_id="ResultList")
    rows = lst.descendants(control_type="DataItem") or lst.descendants(control_type="ListItem")
    step.expect(len(rows) >= 3, f"{len(rows)} files listed")
    time.sleep(0.4)
    shot("grabber-step4-results", win)
    click(child(win, auto_id="CloseButton"))
    step.expect(gone(win), "Close closes the grabber")


def drop_box(step):
    click(main_menu("MenuTasks", "MenuDropBox"))
    box = step.require(find_top(title="Haul drop box"), "Tasks › Show drop box shows it")
    time.sleep(0.5)
    r = rect_of(box)
    shot("drop-box", rect=(r[0] - 40, r[1] - 40, r[2] + 40, r[3] + 40))
    click(main_menu("MenuTasks", "MenuDropBox"))
    step.expect(gone(box), "clicking it again hides it")


def extension_setup(step):
    click(main_menu("MenuTasks", "MenuExtensionSetup"))
    win = step.require(find_top(title="Set up the browser extension"), "Tasks › Set up browser extension… opens")
    time.sleep(0.5)
    shot("extension-setup-from-tasks", win)
    click(child(win, title="Done", control_type="Button"))
    step.expect(gone(win), "Done closes it")


def other_menus(step):
    item = main_menu("MenuDownloads", "MenuSpeedLimiter")
    time.sleep(0.4)
    shot_popups("downloads-menu", pid())
    item.click_input()
    time.sleep(0.6)
    shot_popups("downloads-menu-speed-limiter", pid())
    send_keys("{ESC}{ESC}{ESC}")
    main_menu("MenuView", "MenuGroup")
    time.sleep(0.4)
    shot_popups("view-menu", pid())
    send_keys("{ESC}{ESC}")


def command_line(step):
    folder = os.path.join(work, "From the command line")
    r = subprocess.run([HAUL, "/d", f"{BASE}/command-line.bin", "/p", folder, "/n"], env=dict(os.environ, HAUL_DATA_DIR=DATA),
                       timeout=60)
    step.expect(r.returncode == 0, f"a second Haul.exe hands the link over and exits ({r.returncode})")
    step.require(wait_until(lambda: finished(folder, "command-line.bin", os.path.join(SERVED, "command-line.bin")), 60),
                 "Haul.exe /d URL /p folder /n downloads without a dialog, byte-identical")
    close_complete_boxes(1, timeout=20)


def exit_haul(step):
    click(main_menu("MenuTasks", "MenuExit"))
    step.require(wait_until(lambda: haul[0].poll() is not None, 30), "Tasks › Exit Haul closes Haul")
    step.expect(haul[0].returncode == 0, f"exit code {haul[0].returncode}")


def errors_log(step):
    log = os.path.join(DATA, "errors.log")
    if os.path.exists(log):
        with open(log, encoding="utf-8", errors="replace") as f:
            text = f.read()
        print(text[-6000:])
        shutil.copy(log, os.path.join(OUT, "errors.log"))
        error_dialog_seen.append("errors.log was written")
    step.expect(not os.path.exists(log), "Haul wrote nothing to errors.log")


def uninstall(step):
    if not installing or args.keep_installed:
        raise Skip("nothing installed by this run" if not installing else "--keep-installed")
    unins = os.path.join(INSTALL, "unins000.exe")
    code = subprocess.run(f'"{unins}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART', timeout=300).returncode
    step.expect(code == 0, f"silent uninstall (exit code {code})")
    step.expect(bool(wait_until(lambda: not os.path.exists(HAUL), 60)), "Haul.exe removed")


# ---------------------------------------------------------------------------------------------------------------
servers = []
try:
    print(f"Haul UI walkthrough: {args.setup}\nscreenshots: {OUT}", flush=True)
    if args.set_resolution:
        set_resolution(args.set_resolution)
    l, t, r, b = screen_rect()
    print(f"screen: {r - l}x{b - t}", flush=True)
    make_test_files()
    port = free_port()
    servers.append(subprocess.Popen([sys.executable, "-I", RANGESERVER, SERVED, "--port", str(port), "--per-conn", "1M"],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
    BASE = f"http://127.0.0.1:{port}"
    with open(os.path.join(SERVED, "test.mpd"), encoding="utf-8") as f:
        mpd = f.read().replace("<BaseURL>", f"<BaseURL>{BASE}/")
    Pages.pages = {
        # A web page with an HTML5 video (DASH): what Haul's Add dialog sees on a real video site.
        "/video.html": f'<!doctype html><html><head><title>Haul UI walkthrough video</title></head><body>'
                       f'<h1>Test video</h1><video controls width="640">'
                       f'<source src="{BASE}/test.mpd" type="application/dash+xml"></video></body></html>',
        # The same manifest sent as a web page: yt-dlp's generic extractor recognises it by its content.
        "/video-manifest.html": mpd,
        "/files.html": '<!doctype html><html><head><title>Files</title></head><body><ul>'
                       + "".join(f'<li><a href="{BASE}/grab{i}.bin">grab{i}.bin</a></li>' for i in (1, 2, 3))
                       + '</ul><a href="/about.html">About</a></body></html>',
        "/about.html": '<!doctype html><html><head><title>About</title></head><body><p>Nothing here.</p></body></html>',
    }
    pages = ThreadingServer(("127.0.0.1", 0), Pages)
    threading.Thread(target=pages.serve_forever, daemon=True).start()
    PAGES = f"http://127.0.0.1:{pages.server_address[1]}"
    if not wait_until(lambda: port_open(port), 15):
        sys.exit("the test server did not start")

    run("Install Haul (silent, per user)", install, needs_haul=False)
    if not os.path.exists(HAUL):
        print("Haul isn't installed; nothing more to try.", flush=True)
    else:
        run("First start: browser-extension setup window", first_start, needs_haul=False)
        run("Tray icon and its menu", tray, functional=False)
        run("Add dialog: a file, then the Download complete box", add_file)
        run("Main window with the finished download", complete_box, functional=False)
        run("Right-click menu and Properties", context_menu)
        run("Add dialog: a video page, pick a quality", add_video)
        run("Settings: every tab", settings_tabs)
        run("Settings › Site logins: add and remove", site_logins)
        run("Dark and light colours", theme, functional=False)
        run("Scheduler and the Queues menu", scheduler)
        run("Tasks menu", tasks_menu, functional=False)
        run("Tasks › Add batch download (3 files)", batch)
        run("Tasks › Import list", import_list)
        run("Tasks › Export list", export_list)
        run("Tasks › Site grabber", grabber)
        run("Tasks › Show drop box", drop_box)
        run("Tasks › Set up browser extension", extension_setup)
        run("Downloads and View menus", other_menus, functional=False)
        run("Command line: Haul.exe /d URL /p folder /n", command_line)
        run("Exit Haul", exit_haul)
        run("errors.log", errors_log, needs_haul=False)
        run("Uninstall", uninstall, functional=False, needs_haul=False)
except Exception:
    traceback.print_exc()
    results.append((len(results) + 1, "walkthrough itself", "FAIL", "crashed (see the log)", True))
finally:
    if haul[0] is not None and haul[0].poll() is None:
        subprocess.run(["taskkill", "/PID", str(haul[0].pid), "/T", "/F"], capture_output=True)
    for s in servers:
        s.kill()

failed = [r for r in results if r[2] == "FAIL"]
if failed or error_dialog_seen:
    crash_info("end of the walkthrough: " + ", ".join([r[1] for r in failed] + error_dialog_seen)[:300])

lines = ["# Haul UI walkthrough", "", f"Setup: `{os.path.basename(args.setup)}`", "",
         "| # | Step | Result | Details |", "|---|---|---|---|"]
for n, title, status, detail, functional in results:
    lines.append(f"| {n} | {title}{'' if functional else ' (cosmetic)'} | {status} | {detail.replace('|', '/')} |")
if error_dialog_seen:
    lines += ["", "**Errors seen:**", ""] + [f"- {e}" for e in error_dialog_seen]
lines += ["", "## Screenshots", ""] + [f"- `{file}` ({step})" for file, step in shots]
summary = "\n".join(lines) + "\n"
with open(os.path.join(OUT, "summary.md"), "w", encoding="utf-8") as f:
    f.write(summary)
if os.environ.get("GITHUB_STEP_SUMMARY"):
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
        f.write(summary)

print("\n" + "\n".join(f"{status} {title}" for _, title, status, _, _ in results))
print(f"{len(shots)} screenshots in {OUT}")
print(f"{len(failed)} failed step(s), {len(error_dialog_seen)} error(s) seen")
sys.exit(1 if failed or error_dialog_seen else 0)
