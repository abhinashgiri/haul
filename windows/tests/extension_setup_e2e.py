"""Set up Haul's browser extension in the real Chrome and Edge, doing literally what Haul's setup window says.

usage: python -I extension_setup_e2e.py PATH\\TO\\Haul-Setup-X.exe --out DIR [--browsers chrome,edge]
                                        [--set-resolution 1920x1080] [--prepare-browsers] [--keep-installed]
       python -I extension_setup_e2e.py PATH\\TO\\Haul.exe ...    (an already built/installed Haul: nothing is installed)

Needs Windows, an interactive desktop and `pip install pywinauto`. MEANT FOR A THROWAWAY PC (GitHub's runners): it adds
the extension to the browser's normal profile. A browser that is already running is left alone and skipped, unless
--prepare-browsers is given, which is for CI only: it CLOSES running browsers, marks Chrome's and Edge's first-run
screens as seen (so Haul's own "Open in ..." button can be used, not a special profile), and moves an existing
extension folder aside.

For each browser (steps marked "finding" only report, they don't fail the run):
  Haul starts fresh -> the extension folder is complete before anything is clicked -> "Open in ..." -> the clipboard
  holds the folder -> extensions page (finding: did it open by itself?) -> Developer mode (finding: where is the
  switch?) -> Load unpacked -> the folder window: screenshot, who has the keyboard focus, what is in "Folder:" ->
  step 4 of the setup window, literally -> the extension is listed -> Haul says Connected.
Then, as findings with screenshots, what goes wrong elsewhere in that folder window: pasting straight away, into the
Search box, into the address bar, and picking the icons folder.
At the end, in Haul alone: a busy clipboard and a missing extension must be said in the window, with a way to retry.

Screenshots (NN-what.png), control lists (*.txt) and summary.md go to --out. Exit code 1 if a step failed.
"""
import sys as _sys
_sys.stdout.reconfigure(encoding="utf-8", errors="replace")
_sys.stderr.reconfigure(encoding="utf-8", errors="replace")
import argparse, ctypes, json, os, re, socket, struct, subprocess, sys, tempfile, time, traceback, zlib
from ctypes import wintypes

if os.name != "nt":
    sys.exit("extension_setup_e2e.py runs on Windows only")

# Physical pixels everywhere (screenshots and clicks), before pywinauto is loaded.
try:
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))   # per-monitor v2
except (AttributeError, OSError):
    pass

try:
    from pywinauto import Desktop
    from pywinauto.keyboard import send_keys
    from pywinauto.uia_defines import IUIA
    from pywinauto.uia_element_info import UIAElementInfo
except ImportError:
    sys.exit("pywinauto is missing: pip install pywinauto")

ap = argparse.ArgumentParser()
ap.add_argument("setup", help="Haul-Setup-*.exe to install, or a Haul.exe to use as it is")
ap.add_argument("--out", default="extension-screenshots")
ap.add_argument("--browsers", default="chrome,edge", help="chrome, edge or both (comma-separated)")
ap.add_argument("--set-resolution", default=None, help="e.g. 1920x1080: change the screen size first (CI)")
ap.add_argument("--prepare-browsers", action="store_true", help="CI only: close browsers, skip their first-run screens")
ap.add_argument("--keep-installed", action="store_true", help="don't uninstall at the end")
args = ap.parse_args()

OUT = os.path.abspath(args.out)
os.makedirs(OUT, exist_ok=True)
desk = Desktop(backend="uia")

# The helpers down to wait_until are the ones of ui_walkthrough.py (that script can't be imported: it runs at once).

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


results = []          # (number, title, status, details, functional)
shots = []            # (file, step)
shot_number = [0]
current = [None]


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
# More Win32: programs, clipboard, keyboard focus
# ---------------------------------------------------------------------------------------------------------------
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
kernel32.OpenProcess.restype = wintypes.HANDLE
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
kernel32.GlobalAlloc.argtypes = [wintypes.UINT, ctypes.c_size_t]
kernel32.GlobalAlloc.restype = wintypes.HGLOBAL
kernel32.GlobalLock.argtypes = [wintypes.HGLOBAL]
kernel32.GlobalLock.restype = ctypes.c_void_p
kernel32.GlobalUnlock.argtypes = [wintypes.HGLOBAL]
user32.OpenClipboard.argtypes = [wintypes.HWND]
user32.GetClipboardData.argtypes = [wintypes.UINT]
user32.GetClipboardData.restype = wintypes.HANDLE
user32.SetClipboardData.argtypes = [wintypes.UINT, wintypes.HANDLE]
user32.SetClipboardData.restype = wintypes.HANDLE
CF_UNICODETEXT = 13


class GUITHREADINFO(ctypes.Structure):
    _fields_ = [("cbSize", wintypes.DWORD), ("flags", wintypes.DWORD), ("hwndActive", wintypes.HWND),
                ("hwndFocus", wintypes.HWND), ("hwndCapture", wintypes.HWND), ("hwndMenuOwner", wintypes.HWND),
                ("hwndMoveSize", wintypes.HWND), ("hwndCaret", wintypes.HWND), ("rcCaret", wintypes.RECT)]


user32.GetGUIThreadInfo.argtypes = [wintypes.DWORD, ctypes.POINTER(GUITHREADINFO)]
user32.GetDlgCtrlID.argtypes = [wintypes.HWND]


def exe_of(pid):
    """"chrome.exe" for a process id ("" if it can't be read)."""
    handle = kernel32.OpenProcess(0x1000, False, pid)   # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return ""
    try:
        size = wintypes.DWORD(1024)
        buf = ctypes.create_unicode_buffer(1024)
        ok = kernel32.QueryFullProcessImageNameW(handle, 0, buf, ctypes.byref(size))
        return os.path.basename(buf.value).lower() if ok else ""
    finally:
        kernel32.CloseHandle(handle)


def open_clipboard():
    if not wait_until(lambda: user32.OpenClipboard(None), 5, interval=0.1):
        raise StepFailed("this test couldn't open the clipboard")


def get_clipboard():
    open_clipboard()
    try:
        handle = user32.GetClipboardData(CF_UNICODETEXT)
        if not handle:
            return None
        pointer = kernel32.GlobalLock(handle)
        try:
            return ctypes.wstring_at(pointer) if pointer else None
        finally:
            kernel32.GlobalUnlock(handle)
    finally:
        user32.CloseClipboard()


def set_clipboard(text):
    data = text.encode("utf-16-le") + b"\0\0"
    handle = kernel32.GlobalAlloc(0x0002, len(data))   # GMEM_MOVEABLE
    ctypes.memmove(kernel32.GlobalLock(handle), data, len(data))
    kernel32.GlobalUnlock(handle)
    open_clipboard()
    try:
        user32.EmptyClipboard()
        user32.SetClipboardData(CF_UNICODETEXT, handle)
    finally:
        user32.CloseClipboard()
    if get_clipboard() != text:   # Windows may refuse it from a program without a window
        subprocess.run(["powershell", "-NoProfile", "-Command", "Set-Clipboard -Value $env:HAUL_CLIP"],
                       env=dict(os.environ, HAUL_CLIP=text), timeout=60)
        if get_clipboard() != text:
            raise StepFailed("this test couldn't fill the clipboard")


# ---------------------------------------------------------------------------------------------------------------
# UI Automation
# ---------------------------------------------------------------------------------------------------------------
findings = []   # what we learned about the browsers and the folder window (for the wording of the steps)


def finding(text):
    print("   FINDING: " + text, flush=True)
    findings.append((current[0].title if current[0] else "", text))


def ui(hwnd):
    return desk.window(handle=hwnd)


def child(hwnd, timeout=15, **criteria):
    return ui(hwnd).child_window(**criteria).wait("exists visible", timeout=timeout)


def exists(hwnd, **criteria):
    try:
        spec = ui(hwnd).child_window(**criteria)
        return spec.exists(timeout=0) and spec.is_visible()
    except Exception:
        return False


def click(element):
    """A real mouse click, like a person; Invoke if that isn't possible."""
    try:
        element.click_input()
    except Exception as e:
        print(f"   (mouse click not possible: {e}; using Invoke)")
        element.invoke()


def front(hwnd):
    try:
        ui(hwnd).wrapper_object().set_focus()
    except Exception as e:
        print(f"   (couldn't bring window {hwnd} to the front: {e})")


def describe(info):
    """One line about a UIA element."""
    def get(name):
        try:
            return getattr(info, name)
        except Exception:
            return "?"
    r = get("rectangle")
    where = f"({r.left},{r.top})-({r.right},{r.bottom})" if hasattr(r, "left") else "?"
    return f"{get('control_type')} name={get('name')!r} id={get('automation_id')!r} class={get('class_name')!r} at {where}"


def elements(hwnd, name_re=None, types=None):
    """Everything in a window (web pages included) whose name matches."""
    found = []
    try:
        everything = ui(hwnd).wrapper_object().descendants()
    except Exception as e:
        print(f"   (couldn't read window {hwnd}: {e})")
        return found
    for e in everything:
        try:
            if (types is None or e.element_info.control_type in types) and (name_re is None or re.search(name_re, e.window_text() or "")):
                found.append(e)
        except Exception:   # it's gone again
            continue
    return found


def dump(name, hwnd):
    """The window's controls as text, next to the screenshots."""
    try:
        lines = [describe(e.element_info) for e in elements(hwnd)]
        file = f"{shot_number[0]:02d}-{slug(name)}.txt"
        with open(os.path.join(OUT, file), "w", encoding="utf-8") as f:
            f.write(f"{window_text(hwnd)!r} {window_class(hwnd)} {rect_of(hwnd)}\n" + "\n".join(lines) + "\n")
        print(f"   {len(lines)} controls listed in {file}")
    except Exception as e:
        print(f"   (couldn't list the controls: {e})")


def value_of(edit):
    try:
        return edit.get_value()
    except Exception:
        return edit.window_text()


def focus_report(hwnd):
    """Who gets the keyboard: Win32's answer and UI Automation's."""
    info = GUITHREADINFO()
    info.cbSize = ctypes.sizeof(info)
    thread = user32.GetWindowThreadProcessId(hwnd, None)
    win32 = "?"
    if user32.GetGUIThreadInfo(thread, ctypes.byref(info)):
        f = info.hwndFocus
        win32 = f"class {window_class(f)!r} control id {user32.GetDlgCtrlID(f)}" if f else "nothing"
    try:
        uia = describe(UIAElementInfo(IUIA().iuia.GetFocusedElement()))
    except Exception as e:
        uia = f"? ({e})"
    return f"Win32: {win32}; UIA: {uia}"


# ---------------------------------------------------------------------------------------------------------------
# Haul
# ---------------------------------------------------------------------------------------------------------------
work = tempfile.mkdtemp(prefix="haul-ext-")
_long = ctypes.create_unicode_buffer(1024)
if ctypes.windll.kernel32.GetLongPathNameW(work, _long, 1024):
    work = _long.value
INSTALL = os.path.join(work, "Haul Install")
installing = os.path.basename(args.setup).lower() != "haul.exe"
HAUL = os.path.join(INSTALL, "Haul.exe") if installing else os.path.abspath(args.setup)
BUNDLED = os.path.join(os.path.dirname(HAUL), "BrowserExtension")
FOLDER = os.path.join(os.environ["LOCALAPPDATA"], "Haul", "Browser Extension")
EXTENSION_NAME = "Haul Download Manager"
haul = [None]
starts = [0]


def pid():
    return haul[0].pid if haul[0] else -1


def find_top(title, timeout=15):
    return wait_until(lambda: next((h for h, t, _ in top_windows(pid()) if t == title), None), timeout)


def stop_haul():
    if haul[0] is not None and haul[0].poll() is None:
        subprocess.run(["taskkill", "/PID", str(haul[0].pid), "/T", "/F"], capture_output=True)
        haul[0].wait(15)
    haul[0] = None


def fresh_haul(step):
    """Haul with empty settings (never connected, setup window not shown yet); returns the setup window."""
    stop_haul()
    starts[0] += 1
    data = os.path.join(work, f"data{starts[0]}")
    os.makedirs(data)
    with open(os.path.join(data, "settings.json"), "w", encoding="utf-8") as f:
        json.dump({"downloadFolder": os.path.join(work, "Downloads"), "watchClipboard": False, "startWithWindows": False,
                   "checkForUpdates": False, "autoUpdateTools": False, "playSound": False, "extensionSetupShown": False}, f)
    haul[0] = subprocess.Popen([HAUL], env=dict(os.environ, HAUL_DATA_DIR=data))
    return step.require(find_top("Set up the browser extension", 60), "a fresh Haul shows the setup window")


def extension_files(folder):
    """{relative path: content} of the extension's own files (not notes, tools or things left by the user)."""
    found = {}
    for d, folders, names in os.walk(folder):
        if d == folder:   # same rule as ExtensionSetup.IsPartOfExtension
            folders[:] = [x for x in folders if x.lower() not in ("tools", "node_modules", "dist", ".git")]
        for n in names:
            path = os.path.join(d, n)
            if not n.lower().endswith(".md") and not n.startswith("."):
                with open(path, "rb") as f:
                    found[os.path.relpath(path, folder)] = f.read()
    return found


def folder_problems():
    if not os.path.isdir(FOLDER):
        return [f"{FOLDER} doesn't exist"]
    bundled, copy = extension_files(BUNDLED), extension_files(FOLDER)
    wrong = [f"{name}: {'missing' if name not in copy else 'different'}" for name in bundled if copy.get(name) != bundled[name]]
    if "manifest.json" not in bundled:
        wrong.append(f"no manifest.json in {BUNDLED}")
    elif not wrong:
        json.loads(copy["manifest.json"].decode("utf-8-sig"))
    return wrong


def text_of(hwnd, auto_id):
    try:
        return child(hwnd, timeout=1, auto_id=auto_id).window_text()
    except Exception:
        return ""


# ---------------------------------------------------------------------------------------------------------------
# Browsers
# ---------------------------------------------------------------------------------------------------------------
class Browser:
    def __init__(self, name, exe, page, user_data):
        self.name, self.exe, self.page, self.user_data = name, exe, page, user_data
        self.hwnd = None
        self.usable = False     # not somebody's own running browser

    def running(self):
        r = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {self.exe}", "/NH"], capture_output=True, text=True, errors="replace")
        return self.exe in r.stdout.lower()

    def kill(self):
        subprocess.run(["taskkill", "/IM", self.exe, "/T", "/F"], capture_output=True)
        wait_until(lambda: not self.running(), 15)
        self.hwnd = None

    def windows(self, cls="Chrome_WidgetWin_1"):
        return [h for h, t, c in top_windows(None) if c == cls and (t or cls != "Chrome_WidgetWin_1") and exe_of(window_pid(h)) == self.exe]

    def picker(self):
        """The folder window (it may belong to a helper process of the browser)."""
        return next(iter(self.windows("#32770")), None)


LOCAL = os.environ["LOCALAPPDATA"]
BROWSERS = {"chrome": Browser("Chrome", "chrome.exe", "chrome://extensions", os.path.join(LOCAL, "Google", "Chrome", "User Data")),
            "edge": Browser("Edge", "msedge.exe", "edge://extensions", os.path.join(LOCAL, "Microsoft", "Edge", "User Data"))}


def prepare_browsers(step):
    """CI only: no first-run screens, nothing running, no extension folder from before."""
    for b in chosen:
        if not args.prepare_browsers:
            b.usable = not b.running()
            print(f"   {b.name}: {'not running, can be used' if b.usable else 'RUNNING: left alone (see --prepare-browsers)'}")
            continue
        b.kill()
        b.usable = not b.running()
        os.makedirs(b.user_data, exist_ok=True)
        open(os.path.join(b.user_data, "First Run"), "a").close()   # the browsers' own "first run is done" mark
        print(f"   {b.name}: closed, first run marked as done in {b.user_data}")
    if args.prepare_browsers:
        r = subprocess.run(["reg", "add", r"HKCU\Software\Policies\Microsoft\Edge", "/v", "HideFirstRunExperience",
                            "/t", "REG_DWORD", "/d", "1", "/f"], capture_output=True, text=True, errors="replace")
        print(f"   Edge policy HideFirstRunExperience: {'set' if r.returncode == 0 else 'not possible: ' + r.stderr.strip()}")
        if os.path.exists(FOLDER):
            os.rename(FOLDER, FOLDER + f".before-{int(time.time())}")
            print("   an extension folder was already there: moved aside")
    step.require(any(b.usable for b in chosen), "a browser to test with")


# Buttons that get past first-run and sign-in screens without signing in.
NOT_NOW = (r"(?i)^(don.t sign in|stay signed out|use (chrome|edge) without an account|continue without (signing in|an account|your data)"
           r"|start without your data|no,? thanks|not now|skip|maybe later|got it)$")
CI_ONLY = r"(?i)^(confirm and continue|continue|finish|confirm and start browsing|start browsing)$"


def get_past_first_run(b):
    for _ in range(6):
        buttons = [e for h in b.windows() for e in elements(h, NOT_NOW, {"Button", "Hyperlink"})]
        if not buttons and args.prepare_browsers and not page_ready(b):
            buttons = [e for h in b.windows() for e in elements(h, CI_ONLY, {"Button"})]
        if not buttons:
            return
        name = buttons[0].window_text()
        shot(f"{b.name}-first-run", b.windows()[0])
        finding(f"{b.name} showed a first-run or sign-in screen; clicked {name!r}")
        click(buttons[0])
        time.sleep(2)


def address(b):
    for e in elements(b.hwnd, r"(?i)^address and search bar$", {"Edit"}):
        return value_of(e)
    return ""


def edge_menu(b):
    """Edge's ≡ button: in a narrow window it hides the left side, with Developer mode in it."""
    return elements(b.hwnd, r"(?i)^extensions menu$", {"Button"}) if b.exe == "msedge.exe" else []


def page_ready(b):
    return bool(elements(b.hwnd, r"(?i)^developer mode$") or edge_menu(b)) if b.hwnd else False


def go_to_page(b):
    """Step 2 of the setup window: click the address bar, type the address, press Enter."""
    front(b.hwnd)
    bar = elements(b.hwnd, r"(?i)^address and search bar$", {"Edit"})
    if bar:
        click(bar[0])
    else:
        print("   (no address bar found by name: Ctrl+L)")
        send_keys("^l")
    time.sleep(0.5)
    send_keys(b.page, pause=0.02)
    send_keys("{ENTER}")
    time.sleep(2)
    print(f"   address bar now: {address(b)!r}")


def open_picker(step, b):
    step.require(not b.picker(), "no folder window is open yet")
    front(b.hwnd)
    buttons = step.require(wait_until(lambda: elements(b.hwnd, r"(?i)^load unpacked$", {"Button"}), 15), "the page has a button Load unpacked")
    click(buttons[0])
    dialog = step.require(wait_until(b.picker, 20), "Load unpacked opens a folder window")
    time.sleep(1.5)
    return dialog


def folder_box(dialog):
    def look():
        edits = elements(dialog, None, {"Edit"})
        return next((e for e in edits if re.match(r"(?i)^folder:?$", e.window_text() or "")), None) \
            or next((e for e in edits if e.element_info.automation_id == "1152"), None)
    return wait_until(look, 5)


def texts_like(dialog, pattern):
    """Texts a person can see: Edge keeps a hidden, 0x0 "Failed to load extension" box in its page all the time."""
    def visible(e):
        r = e.rectangle()
        return r.right > r.left and r.bottom > r.top
    return [e.window_text() for e in elements(dialog, pattern) if visible(e)]


def close_picker(b):
    for _ in range(3):
        dialog = b.picker()
        if not dialog:
            return
        try:
            click(child(dialog, timeout=3, title="Cancel", control_type="Button"))
        except Exception:
            user32.PostMessageW(dialog, WM_CLOSE, 0, 0)
        wait_until(lambda: not b.picker(), 4)


def select_folder(b, dialog):
    """Clicks Select Folder. True when the folder window closes; says so if one click wasn't enough."""
    for attempt in (1, 2):
        try:
            click(child(dialog, timeout=5, title="Select Folder", control_type="Button"))
        except Exception as e:
            print(f"   (Select Folder: {e})")
        if wait_until(lambda: not b.picker(), 5):
            if attempt == 2:
                finding(f"{b.name}: Select Folder needed a second click (the first only closed the list of suggestions?)")
            return True
        shot(f"{b.name}-picker-still-open", dialog)
    return False


def load_error(b):
    """The browser's own complaint after picking a folder, if any."""
    return [t for t in texts_like(b.hwnd, r"(?i)failed to load|manifest file is missing|could not load|couldn.t load") if t]


# ---------------------------------------------------------------------------------------------------------------
# Steps
# ---------------------------------------------------------------------------------------------------------------
def run(title, fn, functional=True):
    step = Step(title, functional)
    current[0] = step
    print(f"\n==== {len(results) + 1}. {title}", flush=True)
    try:
        fn(step)
    except Skip as e:
        step.skipped = str(e)
    except StepFailed as e:
        if str(e) not in step.failures:
            step.expect(False, str(e))
        shot(f"fail-{title}")
    except Exception as e:
        step.expect(False, f"{type(e).__name__}: {e}")
        traceback.print_exc()
        shot(f"fail-{title}")
    status = "SKIP" if step.skipped else "PASS" if not step.failures else "FAIL" if functional else "WARN"
    detail = step.skipped or "; ".join(step.failures) or "; ".join(step.notes[-3:])
    results.append((len(results) + 1, title, status, detail, functional))
    print(f"{status} {title}" + (f" ({detail})" if status != "PASS" else ""), flush=True)
    return status == "PASS"


def install(step):
    with socket.socket() as s:
        step.require(s.connect_ex(("127.0.0.1", 17823)) != 0, "no other Haul is running (port 17823 is free)")
    if installing:
        log = os.path.join(work, "install.log")
        code = subprocess.run(f'"{os.path.abspath(args.setup)}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER '
                              f'/DIR="{INSTALL}" /LOG="{log}"', timeout=600).returncode
        if code != 0 and os.path.exists(log):
            with open(log, encoding="utf-8", errors="replace") as f:
                print(f.read()[-4000:])
        step.require(code == 0, f"silent per-user install (exit code {code})")
    step.require(os.path.exists(HAUL), f"using {HAUL}")
    step.require(os.path.exists(os.path.join(BUNDLED, "manifest.json")), f"the extension is installed next to it: {BUNDLED}")


def busy_clipboard(step):
    setup = fresh_haul(step)
    copy = child(setup, auto_id="ExtSetupCopyButton", control_type="Button")
    set_clipboard("not the folder")
    open_clipboard()   # held by this test, as a clipboard manager might
    try:
        click(copy)
        said = wait_until(lambda: text_of(setup, "ExtSetupCopyStatus"), 30)
    finally:
        user32.CloseClipboard()
    shot("clipboard-busy", setup)
    step.expect("Couldn't copy" in (said or ""), f"a busy clipboard is said in the window: {said!r}")
    click(child(setup, auto_id="ExtSetupCopyButton", control_type="Button"))
    step.expect(bool(wait_until(lambda: "Copied" in text_of(setup, "ExtSetupCopyStatus"), 15)), "then Copy location says Copied")
    step.expect(get_clipboard() == FOLDER, "and the clipboard holds the folder")


def missing_extension(step):
    if not installing:
        raise Skip("only with a Haul installed by this test (it moves the installed extension away)")
    away = BUNDLED + ".away"
    stop_haul()
    os.rename(BUNDLED, away)
    try:
        setup = fresh_haul(step)
        said = wait_until(lambda: text_of(setup, "ExtSetupProblem"), 20)
        shot("extension-missing", setup)
        step.expect("missing" in (said or ""), f"the window says what's wrong: {said!r}")
        step.expect(not elements(setup, r"^Open in "), "and offers no browser button")
    finally:
        os.rename(away, BUNDLED)
    click(child(setup, auto_id="ExtSetupRetryButton", control_type="Button"))
    step.expect(bool(wait_until(lambda: exists(setup, auto_id="ExtSetupCopyButton"), 20)), "Try again shows the steps once it's repaired")


def browser_steps(b):
    state = {}

    def folder_first(step):
        started = time.monotonic()
        state["setup"] = setup = fresh_haul(step)
        wrong = wait_until(lambda: [] if folder_problems() else ["complete"], 15)
        problems = folder_problems()
        step.require(wrong and not problems, f"before any click, {FOLDER} is complete "
                     f"({len(extension_files(FOLDER)) if os.path.isdir(FOLDER) else 0} files; {problems or 'all the same as the installed ones'})")
        print(f"   {time.monotonic() - started:.1f} s after starting Haul")
        shown = value_of(child(setup, auto_id="ExtSetupFolderBox"))
        step.expect(shown == FOLDER, f"the window shows that folder: {shown}")
        step.expect(not exists(setup, auto_id="ExtSetupProblem"), "no problem is reported")
        shot(f"{b.name}-haul-setup-window", setup)
        for i in (1, 2, 3, 4):
            print(f"   step {i} in the window: {text_of(setup, f'ExtSetupStep{i}')}")

    def open_browser(step):
        setup = state["setup"]
        set_clipboard("not the folder")
        if not exists(setup, title=f"Open in {b.name}", control_type="Button"):
            raise Skip(f"Haul found no {b.name} on this PC")
        click(child(setup, title=f"Open in {b.name}", control_type="Button"))
        state["opened"] = True
        step.expect(bool(wait_until(lambda: "Copied" in text_of(setup, "ExtSetupCopyStatus"), 20)),
                    f"Haul says Copied: {text_of(setup, 'ExtSetupCopyStatus')!r}")
        step.require(get_clipboard() == FOLDER, f"the clipboard holds the folder: {get_clipboard()!r}")
        b.hwnd = step.require(wait_until(lambda: next(iter(b.windows()), None), 60), f"{b.name} opens")
        time.sleep(4)
        shot(f"{b.name}-just-opened")
        get_past_first_run(b)
        b.hwnd = step.require(wait_until(lambda: next(iter(b.windows()), None), 15), f"{b.name}'s window")
        r = rect_of(b.hwnd)
        print(f"   window {window_text(b.hwnd)!r}, {r[2] - r[0]}x{r[3] - r[1]}, address {address(b)!r}")

    def extensions_page(step):
        by_itself = bool(wait_until(lambda: page_ready(b), 8)) or "extensions" in window_text(b.hwnd).lower() \
            or "://extensions" in address(b)
        finding(f"{b.name}: after \"Open in {b.name}\" the extensions page {'opened by itself' if by_itself else 'did NOT open by itself'} "
                f"(title {window_text(b.hwnd)!r}, address {address(b)!r})")
        if not by_itself:
            go_to_page(b)
        if not wait_until(lambda: page_ready(b), 20):
            shot(f"{b.name}-page-not-readable", b.hwnd)
            dump(f"{b.name}-page-not-readable", b.hwnd)
            # The browser may not have noticed that a program reads its pages: start it so that it always shares them,
            # and press Haul's button again (it opens in this running browser).
            print("   the page can't be read through UI Automation: restarting with --force-renderer-accessibility", flush=True)
            b.kill()
            exe = subprocess.run(["reg", "query", rf"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{b.exe}", "/ve"],
                                 capture_output=True, text=True, errors="replace").stdout
            path = re.search(r"REG_SZ\s+(.+?)\s*$", exe, re.M)
            step.require(path, f"{b.exe} found in App Paths")
            subprocess.Popen([path.group(1).strip('"'), "--force-renderer-accessibility", "about:blank"])
            step.require(wait_until(b.windows, 40), f"{b.name} restarted")
            time.sleep(3)
            click(child(state["setup"], title=f"Open in {b.name}", control_type="Button"))
            time.sleep(5)
            b.hwnd = step.require(next(iter(b.windows()), None), f"{b.name}'s window")
            get_past_first_run(b)
            if not wait_until(lambda: page_ready(b), 5):
                go_to_page(b)
        shot(f"{b.name}-extensions-page", b.hwnd)
        dump(f"{b.name}-extensions-page", b.hwnd)
        step.require(wait_until(lambda: page_ready(b), 20), f"{b.page} shows, with a Developer mode switch")

    def developer_mode(step):
        def find_switches():
            return [e for e in elements(b.hwnd, r"(?i)^developer mode$") if e.element_info.control_type in ("Button", "CheckBox")]
        switches = find_switches()
        if not switches and edge_menu(b):
            r = rect_of(b.hwnd)
            finding(f"{b.name}: at {r[2] - r[0]} px wide, Developer mode is hidden behind the ≡ button; step 3 says to maximize the window")
            front(b.hwnd)
            user32.ShowWindow(b.hwnd, 3)   # SW_MAXIMIZE
            switches = wait_until(find_switches, 10) or []
            shot(f"{b.name}-maximized", b.hwnd)
            dump(f"{b.name}-maximized", b.hwnd)
        switch = step.require(switches[0] if switches else None, "the Developer mode switch")
        w, s = rect_of(b.hwnd), switch.rectangle()
        x = ((s.left + s.right) / 2 - w[0]) / max(1, w[2] - w[0])
        y = ((s.top + s.bottom) / 2 - w[1]) / max(1, w[3] - w[1])
        finding(f"{b.name}: Developer mode is at {x:.0%} from the left, {y:.0%} from the top of the window ({describe(switch.element_info)})")
        as_told = x > 0.5 and y < 0.35 if b.exe == "chrome.exe" else x < 0.5 and y > 0.5
        step.expect(as_told, "the switch is where step 3 says (Chrome: top right; Edge: on the left, near the bottom)")

        def is_on():
            try:
                return switches[0].get_toggle_state() == 1
            except Exception:
                return bool(elements(b.hwnd, r"(?i)^load unpacked$", {"Button"}))
        print(f"   it is {'on' if is_on() else 'off'}")
        if not is_on():
            front(b.hwnd)
            click(switch)
        step.require(wait_until(lambda: elements(b.hwnd, r"(?i)^load unpacked$", {"Button"}), 15), "turned on, Load unpacked appears")
        shot(f"{b.name}-developer-mode-on", b.hwnd)

    def load_unpacked(step):
        set_ok = get_clipboard() == FOLDER
        step.expect(set_ok, "the clipboard still holds the folder")
        dialog = open_picker(step, b)
        focus = focus_report(dialog)
        shot(f"{b.name}-picker-just-opened", dialog)
        dump(f"{b.name}-picker-just-opened", dialog)
        box = step.require(folder_box(dialog), "the folder window has a box named Folder:")
        w, r = rect_of(dialog), box.rectangle()
        finding(f"{b.name}: folder window {window_text(dialog)!r} opened; keyboard focus: {focus}")
        finding(f"{b.name}: the Folder: box holds {value_of(box)!r} at first and is {(r.top - w[1]) / max(1, w[3] - w[1]):.0%} down the window")
        step.expect(r.top > (w[1] + w[3]) / 2, "Folder: is in the lower half, as step 4 says")
        # Step 4, literally: click the box, Ctrl+A, Ctrl+V, Select Folder.
        click(box)
        send_keys("^a")
        send_keys("^v")
        time.sleep(1)
        step.expect(value_of(folder_box(dialog)) == FOLDER, f"after Ctrl+A, Ctrl+V the box holds the folder: {value_of(folder_box(dialog))!r}")
        shot(f"{b.name}-picker-pasted")
        step.require(select_folder(b, dialog), "Select Folder closes the folder window")
        listed = wait_until(lambda: elements(b.hwnd, "^" + re.escape(EXTENSION_NAME) + "$"), 20)
        shot(f"{b.name}-extension-loaded", b.hwnd)
        dump(f"{b.name}-extension-loaded", b.hwnd)
        step.expect(not load_error(b), f"no complaint from the browser {load_error(b) or ''}")
        step.require(listed, f"{EXTENSION_NAME} is in the list of extensions")

    def connected(step):
        setup = state["setup"]
        ok = wait_until(lambda: "Connected" in text_of(setup, "ExtSetupStatus"), 60)
        shot(f"{b.name}-haul-connected", setup)
        step.require(ok, f"Haul's window says Connected: {text_of(setup, 'ExtSetupStatus')!r}")

    # What we want to learn about the folder window; every one ends with it closed.
    def just_paste(step):
        set_clipboard(FOLDER)
        dialog = open_picker(step, b)
        try:
            print("   focus: " + focus_report(dialog))
            send_keys("^v")
            time.sleep(1.5)
            held = value_of(folder_box(dialog))
            shot(f"{b.name}-picker-ctrl-v-at-once", dialog)
            finding(f"{b.name}: Ctrl+V right after the folder window opens {'fills' if held == FOLDER else 'does NOT fill'} the Folder: box (it holds {held!r})")
        finally:
            close_picker(b)

    def search_box(step):
        set_clipboard(FOLDER)
        dialog = open_picker(step, b)
        try:
            boxes = [e for e in elements(dialog, None, {"Edit", "Group", "Pane", "Custom"})
                     if re.search(r"(?i)^search", e.window_text() or "") or "Search" in (e.element_info.automation_id or "")]
            boxes.sort(key=lambda e: e.element_info.control_type != "Edit")
            box = step.require(boxes[0] if boxes else None, "the folder window has a Search box")
            print("   " + describe(box.element_info))
            click(box)
            send_keys("^v")
            said = wait_until(lambda: texts_like(dialog, r"(?i)no items match"), 20)
            shot(f"{b.name}-picker-pasted-into-search", dialog)
            dump(f"{b.name}-picker-pasted-into-search", dialog)
            finding(f"{b.name}: the location pasted into the SEARCH box: {said[0] if said else 'no text like No items match your search'}")
        finally:
            close_picker(b)

    def address_bar(step):
        """The old instructions: paste into the box at the top, Enter, Select Folder."""
        set_clipboard(FOLDER)
        dialog = open_picker(step, b)
        try:
            front(dialog)
            send_keys("%d")
            time.sleep(0.7)
            print("   focus after Alt+D: " + focus_report(dialog))
            send_keys("^v")
            time.sleep(0.5)
            send_keys("{ENTER}")
            time.sleep(3)
            said = texts_like(dialog, r"(?i)no items match|folder is empty|can.t find")
            items = [e.window_text() for e in elements(dialog, None, {"ListItem", "DataItem"})]
            shot(f"{b.name}-picker-pasted-into-address-bar", dialog)
            dump(f"{b.name}-picker-pasted-into-address-bar", dialog)
            finding(f"{b.name}: the location pasted into the ADDRESS bar + Enter: it says {said or 'nothing'}, lists {items[:8]}, "
                    f"Folder: holds {value_of(folder_box(dialog))!r}")
            closed = select_folder(b, dialog)
            time.sleep(2)
            finding(f"{b.name}: ... then Select Folder {'closes the window' if closed else 'does NOT close the window'}; browser says {load_error(b) or 'nothing'}")
            shot(f"{b.name}-after-address-bar", b.hwnd)
        finally:
            close_picker(b)

    def icons_folder(step):
        set_clipboard(os.path.join(FOLDER, "icons"))
        dialog = open_picker(step, b)
        try:
            click(step.require(folder_box(dialog), "Folder: box"))
            send_keys("^a")
            send_keys("^v")
            time.sleep(1)
            select_folder(b, dialog)
            said = wait_until(lambda: load_error(b), 10)
            shot(f"{b.name}-picked-icons-folder", b.hwnd)
            dump(f"{b.name}-picked-icons-folder", b.hwnd)
            finding(f"{b.name}: picking the icons folder inside: {said or 'no message found'}")
        finally:
            close_picker(b)
            front(b.hwnd)
            send_keys("{ESC}")

    if not b.usable:
        run(f"{b.name}: use it", lambda step: (_ for _ in ()).throw(Skip("it was already running; close it, or use --prepare-browsers on a throwaway PC")))
        return
    try:
        ok = run(f"{b.name}: the extension folder is ready before any click", folder_first) \
            and run(f"{b.name}: Open in {b.name} copies the folder and starts the browser", open_browser) \
            and run(f"{b.name}: the extensions page (step 2)", extensions_page)
        if ok:
            run(f"{b.name}: Developer mode (step 3)", developer_mode)
            if run(f"{b.name}: Load unpacked and the folder window (step 4)", load_unpacked):
                run(f"{b.name}: Haul says Connected", connected)
            close_picker(b)
            for title, fn in [("Ctrl+V at once in the folder window", just_paste), ("location into the Search box", search_box),
                              ("location into the address bar", address_bar), ("the icons folder", icons_folder)]:
                run(f"{b.name}, finding: {title}", fn, functional=False)
                close_picker(b)
    finally:
        if state.get("opened"):
            b.kill()   # it wasn't running before, so this is the one Haul started


def uninstall(step):
    if not installing or args.keep_installed:
        raise Skip("nothing to uninstall" if not installing else "--keep-installed")
    stop_haul()
    code = subprocess.run(f'"{os.path.join(INSTALL, "unins000.exe")}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART', timeout=300).returncode
    step.expect(code == 0, f"silent uninstall (exit code {code})")


# ---------------------------------------------------------------------------------------------------------------
wanted = [w.strip().lower() for w in args.browsers.split(",") if w.strip()]
if not wanted or any(w not in BROWSERS for w in wanted):
    sys.exit(f"--browsers: choose from {', '.join(BROWSERS)}")
chosen = [BROWSERS[w] for w in wanted]
try:
    print(f"Haul extension setup: {args.setup}\nscreenshots: {OUT}\nextension folder: {FOLDER}", flush=True)
    if args.set_resolution:
        set_resolution(args.set_resolution)
    l, t, r, b_ = screen_rect()
    print(f"screen: {r - l}x{b_ - t}", flush=True)
    if run("Browsers on this PC", prepare_browsers) and run("Install Haul", install):
        for browser in chosen:
            browser_steps(browser)
        run("Haul: the clipboard is busy", busy_clipboard)
        run("Haul: the installed extension is missing", missing_extension)
        run("Uninstall", uninstall, functional=False)
except Exception:
    traceback.print_exc()
    results.append((len(results) + 1, "the test itself", "FAIL", "crashed (see the log)", True))
finally:
    stop_haul()

failed = [r for r in results if r[2] == "FAIL"]
if not any(status == "PASS" and title.endswith("Haul says Connected") for _, title, status, _, _ in results):
    failed.append((0, "no browser got connected", "FAIL", "", True))
lines = ["# Haul browser extension setup, in real browsers", "", "| # | Step | Result | Details |", "|---|---|---|---|"]
for n, title, status, detail, functional in results:
    lines.append(f"| {n} | {title} | {status} | {detail.replace('|', '/')} |")
lines += ["", "## Findings", ""] + [f"- {text}" for _, text in findings]
lines += ["", "## Screenshots", ""] + [f"- `{file}` ({step})" for file, step in shots]
summary = "\n".join(lines) + "\n"
with open(os.path.join(OUT, "summary.md"), "w", encoding="utf-8") as f:
    f.write(summary)
if os.environ.get("GITHUB_STEP_SUMMARY"):
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
        f.write(summary)

print("\nFindings:\n" + "\n".join(f"- {text}" for _, text in findings))
print("\n" + "\n".join(f"{status} {title}" for _, title, status, _, _ in results))
print(f"{len(shots)} screenshots in {OUT}\n{len(failed)} failure(s): {', '.join(f[1] for f in failed) or 'none'}")
sys.exit(1 if failed else 0)
