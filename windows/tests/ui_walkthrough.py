"""Click through the real, installed Haul for Windows like a person would, and keep a screenshot of every screen.

usage: python -I ui_walkthrough.py PATH\\TO\\Haul-Setup-X.exe PATH\\TO\\rangeserver.py --out DIR
                                   [--set-resolution 1920x1080] [--scale 100|125|150]
                                   [--steps default|layout|extended] [--strict-layout] [--max-minutes N]
                                   [--keep-installed]
       python -I ui_walkthrough.py PATH\\TO\\Haul.exe ...        (an already built/installed Haul: nothing is installed)

Needs Windows, an interactive desktop and `pip install pywinauto` (UI Automation). GitHub's Windows runners have both.
Everything runs against local test servers (Tests/rangeserver.py and a tiny page server in this file); nothing
goes to the internet (the update check is switched off and "Check now" is not clicked).

--steps layout    only opens every window, in light and dark, to see whether it fits (for small screens and scaling)
--steps extended  what the default run doesn't try (each step independent; own settings folders, so what Haul saves can
                  be checked after a restart): first start with spaces and non-English letters in every path, folder shown
                  = folder saved, pause / resume / copy link / redownload by their effect, "file already exists", 404,
                  folders that can't be written, ZIP preview, damaged list, batch filter, categories, a named queue with
                  "_" in its name, the scheduler, moving several downloads, sorting and columns after a restart, speed
                  limiter (menu and tray), exit while downloading, pause then exit, second launch, keyboard, grabber
                  projects, every setting changed and kept.
--set-resolution  changes the screen to exactly this size (smaller too) and back at the end.
--scale           sets Windows' display scaling, live. If this display can't, the log and summary say FALLBACK and windows
                  get a smaller screen (or work area) with the same room instead.
Layout check: at every screenshot of a Haul window, the window must be inside the usable screen, and its buttons, boxes and
texts inside the window, not cut off and not on top of each other. Problems are warnings ("LAYOUT …" in the log and
summary) unless --strict-layout makes them fail the step.

What the default run does, in order (see windows/TESTING-BY-HAND.md for the by-hand version):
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
    tempfile, threading, time, traceback, urllib.request, zipfile, zlib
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
ap.add_argument("--scale", type=int, choices=(100, 125, 150), default=None, help="Windows display scaling in percent")
ap.add_argument("--steps", choices=("default", "layout", "extended"), default="default")
ap.add_argument("--strict-layout", action="store_true", help="layout problems fail their step (otherwise: warnings)")
ap.add_argument("--max-minutes", type=float, default=None,
                help="steps not started by then are reported as failed (default: 20 for layout/extended, else no limit)")
ap.add_argument("--keep-installed", action="store_true", help="don't uninstall at the end")
args = ap.parse_args()
if args.max_minutes is None and args.steps != "default":
    args.max_minutes = 20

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


class LUID(ctypes.Structure):
    _fields_ = [("LowPart", wintypes.DWORD), ("HighPart", wintypes.LONG)]


class DeviceInfoHeader(ctypes.Structure):       # DISPLAYCONFIG_DEVICE_INFO_HEADER
    _fields_ = [("type", ctypes.c_int32), ("size", ctypes.c_uint32), ("adapterId", LUID), ("id", ctypes.c_uint32)]


class GetDpiScale(ctypes.Structure):            # type -3: what Windows' own Settings app uses; not in the SDK headers
    _fields_ = [("header", DeviceInfoHeader), ("minRel", ctypes.c_int32), ("curRel", ctypes.c_int32), ("maxRel", ctypes.c_int32)]


class SetDpiScale(ctypes.Structure):            # type -4
    _fields_ = [("header", DeviceInfoHeader), ("rel", ctypes.c_int32)]


class MONITORINFO(ctypes.Structure):
    _fields_ = [("cbSize", wintypes.DWORD), ("rcMonitor", wintypes.RECT), ("rcWork", wintypes.RECT), ("dwFlags", wintypes.DWORD)]


user32.MonitorFromWindow.argtypes = [wintypes.HWND, wintypes.DWORD]
user32.MonitorFromWindow.restype = ctypes.c_void_p
user32.GetMonitorInfoW.argtypes = [ctypes.c_void_p, ctypes.POINTER(MONITORINFO)]
user32.SystemParametersInfoW.argtypes = [wintypes.UINT, wintypes.UINT, ctypes.c_void_p, wintypes.UINT]
user32.SetWindowPos.argtypes = [wintypes.HWND, wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.UINT]
user32.GetForegroundWindow.restype = wintypes.HWND
user32.IsZoomed.argtypes = [wintypes.HWND]
user32.IsIconic.argtypes = [wintypes.HWND]
DPI_STEPS = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500]
restore_display = []        # functions that put the screen back, last change first
screen_notes = []           # for the summary: what the screen really was


def current_mode():
    """(width, height) of the primary screen, and the DEVMODE."""
    dm = DEVMODEW()
    dm.dmSize = ctypes.sizeof(DEVMODEW)
    if not user32.EnumDisplaySettingsW(None, -1, ctypes.byref(dm)):   # ENUM_CURRENT_SETTINGS
        raise OSError("couldn't read the display settings")
    return (dm.dmPelsWidth, dm.dmPelsHeight), dm


def display_modes():
    modes, i = set(), 0
    while True:
        dm = DEVMODEW()
        dm.dmSize = ctypes.sizeof(DEVMODEW)
        if not user32.EnumDisplaySettingsW(None, i, ctypes.byref(dm)):
            return sorted(modes)
        modes.add((dm.dmPelsWidth, dm.dmPelsHeight))
        i += 1


def try_mode(width, height):
    _, dm = current_mode()
    dm.dmPelsWidth, dm.dmPelsHeight = width, height
    dm.dmFields = 0x00080000 | 0x00100000   # DM_PELSWIDTH | DM_PELSHEIGHT
    code = user32.ChangeDisplaySettingsW(ctypes.byref(dm), 0)
    time.sleep(2)
    ok = current_mode()[0] == (width, height)
    print(f"   change screen to {width}x{height}: {'done' if ok else f'not possible (code {code})'}", flush=True)
    return ok


def set_resolution(width, height):
    """Exactly this size, smaller too. -> True, or False with the screen as it was."""
    before, _ = current_mode()
    if before == (width, height):
        return True
    if try_mode(width, height):
        restore_display.insert(0, lambda: try_mode(*before))
        return True
    print(f"   this display's sizes: {', '.join(f'{w}x{h}' for w, h in display_modes())}", flush=True)
    if current_mode()[0] != before:
        try_mode(*before)
    return False


def work_area(hwnd=None):
    """The usable part of the window's monitor (of the primary one if no window)."""
    info = MONITORINFO()
    info.cbSize = ctypes.sizeof(MONITORINFO)
    if not user32.GetMonitorInfoW(user32.MonitorFromWindow(hwnd, 2 if hwnd else 1), ctypes.byref(info)):
        return screen_rect()
    return info.rcWork.left, info.rcWork.top, info.rcWork.right, info.rcWork.bottom


def set_work_area(width, height):
    """Makes the usable part of the screen smaller, as if the taskbar took the rest: any size, on any display."""
    before = wintypes.RECT(*work_area())
    want = wintypes.RECT(0, 0, width, height)
    if not user32.SystemParametersInfoW(0x002F, 0, ctypes.byref(want), 2):   # SPI_SETWORKAREA, SPIF_SENDCHANGE
        return False
    restore_display.insert(0, lambda: user32.SystemParametersInfoW(0x002F, 0, ctypes.byref(before), 2))
    time.sleep(1)
    print(f"   usable screen is now {work_area()}", flush=True)
    return work_area() == (0, 0, width, height)


def smaller_screen(width, height):
    """A screen this size at 100 %: the real mode, or a usable area of the same size. -> what was done, or None"""
    if set_resolution(width, height):
        return f"a real {width}x{height} screen"
    (w, h), _ = current_mode()
    if width <= w and height <= h and set_work_area(width, height - 48):   # 48: Windows 11's taskbar
        return f"a usable area of {width}x{height - 48} (= a {width}x{height} screen without its taskbar) on the {w}x{h} screen"
    return None


def screen_scale(hwnd=None):
    """Scaling in percent of the window's monitor (or the primary one)."""
    x, y = ctypes.c_uint(), ctypes.c_uint()
    monitor = ctypes.c_void_p(user32.MonitorFromWindow(hwnd, 2 if hwnd else 1))
    if ctypes.windll.shcore.GetDpiForMonitor(monitor, 0, ctypes.byref(x), ctypes.byref(y)) != 0:
        return 100
    return round(x.value * 100 / 96)


def primary_source():
    """(adapter LUID, source id) of the first active display path."""
    paths, modes = ctypes.c_uint32(), ctypes.c_uint32()
    code = user32.GetDisplayConfigBufferSizes(2, ctypes.byref(paths), ctypes.byref(modes))   # QDC_ONLY_ACTIVE_PATHS
    if code != 0 or not paths.value:
        raise OSError(f"GetDisplayConfigBufferSizes: code {code}, {paths.value} active paths")
    path_buf = ctypes.create_string_buffer(72 * paths.value)            # DISPLAYCONFIG_PATH_INFO
    mode_buf = ctypes.create_string_buffer(64 * max(1, modes.value))    # DISPLAYCONFIG_MODE_INFO
    code = user32.QueryDisplayConfig(2, ctypes.byref(paths), path_buf, ctypes.byref(modes), mode_buf, None)
    if code != 0:
        raise OSError(f"QueryDisplayConfig: code {code}")
    return LUID.from_buffer_copy(path_buf.raw, 0), struct.unpack_from("<I", path_buf.raw, 8)[0]


def set_scale(percent):
    """Live per-monitor scaling, like Settings > Display > Scale. -> done?"""
    if screen_scale() == percent:
        return True
    try:
        luid, source = primary_source()
        get = GetDpiScale()
        get.header = DeviceInfoHeader(-3, ctypes.sizeof(GetDpiScale), luid, source)
        code = user32.DisplayConfigGetDeviceInfo(ctypes.byref(get))
        if code != 0:
            raise OSError(f"DisplayConfigGetDeviceInfo(-3): code {code}")
        recommended = -get.minRel                 # the values are steps up or down from Windows' recommended scaling
        possible = DPI_STEPS[:recommended + get.maxRel + 1]
        print(f"   scaling possible here: {possible} %, recommended {DPI_STEPS[recommended]} %, now {screen_scale()} %", flush=True)
        if percent not in possible:
            raise OSError(f"{percent} % isn't offered for this screen size")
        old = get.curRel

        def apply(rel):
            change = SetDpiScale()
            change.header = DeviceInfoHeader(-4, ctypes.sizeof(SetDpiScale), luid, source)
            change.rel = rel
            return user32.DisplayConfigSetDeviceInfo(ctypes.byref(change))
        code = apply(DPI_STEPS.index(percent) - recommended)
        if code != 0:
            raise OSError(f"DisplayConfigSetDeviceInfo(-4): code {code}")
        restore_display.insert(0, lambda: apply(old))
        end = time.monotonic() + 10
        while time.monotonic() < end:
            if screen_scale() == percent:
                time.sleep(2)   # the taskbar and Explorer follow
                return True
            time.sleep(0.5)
        apply(old)
        raise OSError(f"Windows accepted it, but the screen stayed at {screen_scale()} %")
    except (OSError, AttributeError, IndexError, ValueError) as e:
        print(f"   can't set {percent} % scaling: {e}", flush=True)
        return False


def set_up_screen(step):
    """Resolution, then scaling (or, if that's impossible, a smaller screen that gives windows the same room)."""
    want = None
    if args.set_resolution:
        m = re.fullmatch(r"(\d+)x(\d+)", args.set_resolution.lower())
        want = step.require(m and (int(m[1]), int(m[2])), f"--set-resolution {args.set_resolution} is WIDTHxHEIGHT")
        got = smaller_screen(*want)
        if got and not got.startswith("a real"):
            screen_notes.append(f"FALLBACK: this display has no {want[0]}x{want[1]} mode; using {got}")
        step.expect(got, f"screen size: {got or f'{want[0]}x{want[1]} is NOT possible here, it stays {current_mode()[0]}'}")
    if args.scale and not set_scale(args.scale):
        size = want or current_mode()[0]
        room = round(size[0] * 100 / args.scale), round(size[1] * 100 / args.scale)
        set_scale(100)
        got = smaller_screen(*room)
        note = f"{args.scale} % scaling isn't possible on this display; at {screen_scale()} % windows get {got or 'NO smaller screen either'}"
        print("   FALLBACK: " + note, flush=True)
        screen_notes.append("FALLBACK: " + note)
        step.expect(got, f"same room as {size[0]}x{size[1]} at {args.scale} %")
    (w, h), _ = current_mode()
    area, scale = work_area(), screen_scale()
    note = (f"screen {w}x{h} pixels at {scale} %; usable for windows: {area[2] - area[0]}x{area[3] - area[1]} pixels = "
            f"{(area[2] - area[0]) * 100 // scale}x{(area[3] - area[1]) * 100 // scale} units")
    screen_notes.append(note)
    print("   " + note, flush=True)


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
        self.warnings, self.layout = [], []

    def expect(self, ok, what):
        print(("   ok   " if ok else "   FAIL ") + what, flush=True)
        (self.notes if ok else self.failures).append(what)
        return ok

    def warn(self, ok, what):
        """Something this machine may not let a test do: in the summary, but doesn't fail the step."""
        print(("   ok   " if ok else "   warn ") + what, flush=True)
        (self.notes if ok else self.warnings).append(what)
        return ok

    def require(self, value, what):
        if not value:
            self.expect(False, what)
            raise StepFailed(what)
        self.expect(True, what)
        return value


def slug(text):
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-")[:60] or "screen"


def shot(name, hwnd=None, rect=None, image=None):
    """Saves NN-name.png: a window (hwnd), a screen area (rect), the whole screen, or an image taken earlier."""
    shot_number[0] += 1
    file = f"{shot_number[0]:02d}-{slug(name)}.png"
    image_given = image is not None
    try:
        image = image or grab_window(hwnd) if image or hwnd else grab_rect(*(rect or screen_rect()))
        if image is None:
            print(f"   (no screenshot {file}: nothing to capture)")
            return None
        write_png(os.path.join(OUT, file), image)
        shots.append((file, current[0].title if current[0] else ""))
        print(f"   screenshot {file}", flush=True)
        if hwnd and not image_given and current[0]:
            check_layout(current[0], hwnd, file)
        return file
    except Exception as e:   # a screenshot must never break the walkthrough
        print(f"   (screenshot {file} failed: {e})")
        return None


# ---------------------------------------------------------------------------------------------------------------
# Layout check: does everything in a window fit?
# ---------------------------------------------------------------------------------------------------------------
UIA_TYPES = {50000: "Button", 50002: "CheckBox", 50003: "ComboBox", 50004: "Edit", 50005: "Hyperlink", 50007: "ListItem",
             50008: "List", 50009: "Menu", 50010: "MenuBar", 50011: "MenuItem", 50012: "ProgressBar", 50013: "RadioButton",
             50014: "ScrollBar", 50015: "Slider", 50017: "StatusBar", 50018: "Tab", 50019: "TabItem", 50020: "Text",
             50021: "ToolBar", 50023: "Tree", 50025: "Custom", 50026: "Group", 50027: "Thumb", 50028: "DataGrid",
             50029: "DataItem", 50030: "Document", 50031: "SplitButton", 50032: "Window", 50033: "Pane", 50034: "Header",
             50035: "HeaderItem", 50036: "Table", 50037: "TitleBar", 50038: "Separator"}
CONTROLS = {"Button", "CheckBox", "ComboBox", "Edit", "RadioButton", "Slider", "SplitButton", "TabItem"}
LISTS_OF_ROWS = {"List", "DataGrid", "Table", "Tree"}
# They scroll by themselves or draw their own parts: what is inside isn't compared with the window.
CLOSED = LISTS_OF_ROWS | {"ScrollBar", "Header", "TitleBar", "Menu", "MenuBar", "Document", "ComboBox", "Edit"}


class Node:
    """One UI element; rect = (left, top, right, bottom). WPF reports the full size, also of what is cut off."""
    def __init__(self, kind, name="", auto_id="", cls="", rect=(0, 0, 0, 0), offscreen=False, hscroll=False, value="", children=()):
        self.kind, self.name, self.auto_id, self.cls, self.rect = kind, name, auto_id, cls, rect
        self.offscreen, self.hscroll, self.value, self.children = offscreen, hscroll, value, list(children)

    def __str__(self):
        name = (self.name or self.auto_id or self.cls or "?").replace("\n", " ")
        return f"{self.kind} \u201c{name[:60]}\u201d {self.rect}"


def layout_problems(root, scale=1.0, measure=None):
    """(problems, notes, number of controls and texts checked) for a tree of Node. Pure logic: no Windows calls.
    measure(text, font size in pixels) -> width in pixels, for texts UI Automation gives no size for."""
    problems, notes, controls, texts, bars = [], [], [], [], []
    slack = max(2, round(2 * scale))

    def empty(r):
        return r[2] - r[0] <= 1 or r[3] - r[1] <= 1

    def meet(a, b):
        return min(a[2], b[2]) - max(a[0], b[0]), min(a[3], b[3]) - max(a[1], b[1])

    def outside(r, box, sides="ltrb"):
        over = {"l": box[0] - r[0], "t": box[1] - r[1], "r": r[2] - box[2], "b": r[3] - box[3]}
        names = {"l": "left", "t": "top", "r": "right", "b": "bottom"}
        return ", ".join(f"{over[k]} px {names[k]}" for k in sides if over[k] > slack)

    def check_list(node):
        if node.hscroll:
            notes.append(f"{node} needs sideways scrolling")
        for header in (c for c in node.children if c.kind == "Header"):
            for item in (c for c in header.children if c.kind == "HeaderItem" and c.name.strip() and not empty(c.rect)):
                if measure and meet(item.rect, node.rect)[0] > slack:
                    need, room = measure(item.name, 14 * scale), item.rect[2] - item.rect[0] - 24 * scale
                    if need > room * 1.03 + 1:
                        problems.append(f"column title {item} is cut off: needs about {need:.0f} px, has {room:.0f}")

    def walk(node, viewer, path):
        for c in node.children:
            shown = not empty(c.rect)
            if c.cls == "ScrollViewer" and not shown:
                # A page that isn't open (the grabber's other steps): UI Automation can keep the places of what is in it.
                if not c.offscreen:
                    notes.append("a scrolling page without a size: not checked")
                continue
            box = viewer or root
            if shown and c.offscreen:
                # Not shown at all (a hidden panel keeps its old rectangle), or scrolled out of view.
                w, h = meet(c.rect, box.rect)
                if w > 0 and h > 0:
                    continue
            if shown and (c.kind in CONTROLS or c.kind == "Text"):
                # In a scrolling page only the sides count: up and down it scrolls.
                over = outside(c.rect, box.rect, "" if viewer and viewer.hscroll else "lr" if viewer else "ltrb")
                if over:
                    problems.append(f"{c} sticks out of {'its scrolling page' if viewer else 'the window'} {box.rect}: {over}")
                if c.kind == "Text" and node.kind in ("Button", "CheckBox", "RadioButton", "SplitButton") and not empty(node.rect):
                    cut = outside(c.rect, node.rect, "lr")
                    if cut and not over:
                        problems.append(f"{c} is cut off by {node}: {cut}")
                away = viewer and (c.rect[3] <= viewer.rect[1] + slack or c.rect[1] >= viewer.rect[3] - slack)
                if c.kind == "Text":
                    texts.append((c, viewer))
                elif c.kind != "TabItem" and not away:
                    controls.append((c, viewer, path))
                if c.kind == "ComboBox" and c.value and measure and not any(k.kind == "Edit" for k in c.children):
                    need, room = measure(c.value, 14 * scale), c.rect[2] - c.rect[0] - 48 * scale   # padding and arrow
                    if need > room * 1.03 + 1:
                        problems.append(f"{c} cuts off its choice \u201c{c.value}\u201d: needs about {need:.0f} px, has {room:.0f}")
            if shown and c.kind == "ScrollBar" and c.rect[3] - c.rect[1] > c.rect[2] - c.rect[0]:
                bars.append((c, viewer))
            if c.kind in LISTS_OF_ROWS and shown:
                check_list(c)
            if c.kind in CLOSED:
                continue
            walk(c, c if c.cls == "ScrollViewer" and shown else viewer, path + (id(c),))

    walk(root, None, ())
    for i, (a, viewer_a, path_a) in enumerate(controls):
        for b, viewer_b, path_b in controls[i + 1:]:
            if viewer_a is not viewer_b or id(a) in path_b or id(b) in path_a:
                continue
            w, h = meet(a.rect, b.rect)
            if w > slack and h > slack:
                problems.append(f"{a} and {b} overlap by {w}x{h} px")
    for bar, viewer in bars:
        for c, viewer_c, _ in controls:
            w, h = meet(bar.rect, c.rect)
            if viewer is viewer_c and w > slack and h > slack:
                problems.append(f"the scroll bar {bar.rect} covers {w} px of {c}")
    for t, viewer in texts:
        height = t.rect[3] - t.rect[1]
        if not measure or not t.name.strip() or "\n" in t.name or height > 26 * scale:   # one line only
            continue
        end = t.rect[0] + measure(t.name, height / 1.33)
        for c, viewer_c, _ in controls:
            if c.kind in ("Edit", "ComboBox") and viewer is viewer_c and t.rect[0] < c.rect[0] and \
                    c.rect[1] < (t.rect[1] + t.rect[3]) / 2 < c.rect[3] and end > c.rect[0] - 2 * scale:
                problems.append(f"{t} runs into {c}: the text ends at about {end:.0f}, the box starts at {c.rect[0]}")
                break
    return problems, notes, len(controls) + len(texts)


gdi32.CreateFontW.restype = wintypes.HGDIOBJ
gdi32.CreateFontW.argtypes = [ctypes.c_int] * 5 + [wintypes.DWORD] * 8 + [wintypes.LPCWSTR]
gdi32.GetTextExtentPoint32W.argtypes = [wintypes.HDC, wintypes.LPCWSTR, ctypes.c_int, ctypes.POINTER(wintypes.SIZE)]


def text_width(text, size):
    """Width in pixels in Windows' usual font."""
    screen = user32.GetDC(None)
    mem = gdi32.CreateCompatibleDC(screen)
    font = gdi32.CreateFontW(-max(1, round(size)), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI")
    old = gdi32.SelectObject(mem, font)
    out = wintypes.SIZE()
    gdi32.GetTextExtentPoint32W(mem, text, len(text.encode("utf-16-le")) // 2, ctypes.byref(out))
    gdi32.SelectObject(mem, old)
    gdi32.DeleteObject(font)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(None, screen)
    return out.cx


def read_nodes(hwnd):
    """The window's elements in one round trip (asking for each property separately takes seconds)."""
    from pywinauto.uia_defines import IUIA, get_elem_interface
    iuia = IUIA().iuia
    cache = iuia.CreateCacheRequest()
    for prop in (30001, 30003, 30005, 30011, 30012, 30022, 30057):   # rectangle, type, name, id, class, offscreen, h-scrollable
        cache.AddProperty(prop)
    cache.TreeFilter = iuia.RawViewCondition    # the raw view also has the texts inside buttons
    cache.TreeScope = 7                         # the element, its children and all below
    top = iuia.ElementFromHandleBuildCache(hwnd, cache)

    def node(e, depth=0):
        r = e.CachedBoundingRectangle
        kind = UIA_TYPES.get(e.CachedControlType, str(e.CachedControlType))
        cls = e.CachedClassName or ""
        children = []
        if depth < 60 and kind not in ("ListItem", "DataItem", "TitleBar"):
            found = e.GetCachedChildren()
            if found:
                children = [node(found.GetElement(i), depth + 1) for i in range(found.Length)]
        n = Node(kind, e.CachedName or "", e.CachedAutomationId or "", cls, (r.left, r.top, r.right, r.bottom),
                 bool(e.CachedIsOffscreen), e.GetCachedPropertyValue(30057) is True, "", children)
        if kind == "ComboBox" and not n.offscreen:
            try:
                chosen = get_elem_interface(e, "Selection").GetCurrentSelection()
                n.value = (chosen.GetElement(0).CurrentName or "") if chosen.Length else ""
            except Exception:
                pass   # no selection: nothing to compare
        return n
    return node(top)


layout_seen = set()


def check_layout(step, hwnd, file):
    """Adds what doesn't fit to step.layout (see layout_problems). Never raises."""
    try:
        if window_pid(hwnd) != pid() or not window_class(hwnd).startswith("HwndWrapper") or user32.IsIconic(hwnd):
            return
        began = time.monotonic()
        title, frame, area, scale = window_text(hwnd), rect_of(hwnd), work_area(hwnd), screen_scale(hwnd) / 100
        problems = []
        if not user32.IsZoomed(hwnd) and (frame[0] < area[0] - 2 or frame[1] < area[1] - 2 or frame[2] > area[2] + 2 or frame[3] > area[3] + 2):
            problems.append(f"the window {frame} isn't inside the usable screen {area}")
        root = read_nodes(hwnd)
        root.rect = frame
        found, notes, count = layout_problems(root, scale, text_width)
        problems += found
        print(f"   layout \u201c{title}\u201d {frame[2] - frame[0]}x{frame[3] - frame[1]}: {count} controls and texts, "
              f"{f'{len(problems)} problem(s)' if problems else 'all fit'} ({time.monotonic() - began:.1f} s)", flush=True)
        for n in notes:
            print(f"   note   {n}", flush=True)
        if not count:
            step.warn(False, f"layout of \u201c{title}\u201d not checked: UI Automation showed no controls ({file})")
        for p in problems:
            text = f"LAYOUT {title}: {p} [{file}]"
            key = (title, re.sub(r"-?\d+", "#", p))
            print(("   FAIL " if args.strict_layout else "   warn ") + text + (" (again)" if key in layout_seen else ""), flush=True)
            if key not in layout_seen or args.strict_layout:
                step.layout.append(text)
            layout_seen.add(key)
    except Exception as e:
        print(f"   warn layout check of {file} didn't work: {type(e).__name__}: {e}", flush=True)
        step.warnings.append(f"layout check of {file} didn't work: {type(e).__name__}: {e}")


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


profile_seed = [None]    # settings a profile of its own starts with (None = the default run's settings folder)
data_dirs = [DATA]


def write_settings(first_start):
    if profile_seed[0] is not None:
        # Written once: afterwards the file is Haul's own, so the steps see what it really keeps.
        path = os.path.join(DATA, "settings.json")
        if not os.path.exists(path):
            with open(path, "w", encoding="utf-8") as f:
                json.dump(profile_seed[0], f)
        return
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


def read_json(name):
    """A file from Haul's data folder (retried: it may be replaced while we read)."""
    def read():
        with open(os.path.join(DATA, name), encoding="utf-8-sig") as f:
            return json.load(f)
    return wait_until(read, 5) or {}


def saved_settings():
    return read_json("settings.json")


def quit_haul():
    """Tasks > Exit (its question answered with Yes). -> exit code, or None if Haul had to be killed."""
    process = haul[0]
    if process is None or process.poll() is not None:
        haul[0] = None
        return process.returncode if process else 0
    try:
        close_extra_windows()
        click(main_menu("MenuTasks", "MenuExit"))
        end = time.monotonic() + 30
        while process.poll() is None and time.monotonic() < end:
            ask = find_top(title="Exit Haul", timeout=0)
            if ask:
                click(child(ask, title="Yes", control_type="Button"))
            time.sleep(0.3)
    except Exception as e:
        print(f"   (Tasks > Exit: {type(e).__name__}: {e})", flush=True)
    code = process.poll()
    if code is None:
        print("   Haul didn't exit within 30 s; ending it", flush=True)
        subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], capture_output=True)
        process.wait(10)
    haul[0] = None
    return code


def use_profile(name, downloads, **settings):
    """A fresh settings folder, like Haul on another PC. Stays offline: the update checks look just done."""
    global DATA, DOWNLOADS
    quit_haul()
    DATA, DOWNLOADS = os.path.join(work, name), downloads
    os.makedirs(DATA, exist_ok=True)
    os.makedirs(downloads, exist_ok=True)
    data_dirs.append(DATA)
    now = time.strftime("%Y-%m-%dT%H:%M:%S+00:00", time.gmtime())
    profile_seed[0] = {"downloadFolder": downloads, "askBeforeBrowserDownloads": False, "watchClipboard": False,
                       "startWithWindows": False, "checkForUpdates": False, "autoUpdateTools": False, "playSound": False,
                       "lastUpdateCheck": now, "toolsLastUpdateCheck": now, "extensionSetupShown": True,
                       "scanAfterDownload": False, "showCompleteDialog": False, "notifyOnComplete": False, **settings}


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


def in_front():
    """For the log: clicks and keys go nowhere if another program (or the sign-in screen) has them."""
    h = user32.GetForegroundWindow()
    p = wintypes.POINT()
    user32.GetCursorPos(ctypes.byref(p))
    print(f"   in front: {window_text(h)!r} ({window_class(h) if h else 'no window'}, {'Haul' if h and window_pid(h) == pid() else 'not Haul'}); "
          f"mouse at {p.x}, {p.y}", flush=True)


def button(hwnd, title, timeout=15):
    """A button in the window itself, not the one in its title bar ("Close" is the name of both)."""
    return child(hwnd, timeout=timeout, title=title, control_type="Button", class_name="Button")


def edit_named(hwnd, name, timeout=10):
    """A text box by its name. (pywinauto's title= compares a text box's contents instead.)"""
    found = wait_until(lambda: next((e for e in ui(hwnd).wrapper_object().descendants(control_type="Edit") if e.element_info.name == name), None), timeout)
    if not found:
        raise StepFailed(f"text box {name!r} not found")
    return found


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
            click(button(box, "Close", timeout=5))
        except Exception:
            user32.PostMessageW(box, WM_CLOSE, 0, 0)
        gone(box, 5)
        closed += 1
    return closed


def drawn(image):
    """Is anything drawn below the title bar (text on a background)?"""
    w, h, data = image
    top = h // 4
    rows = [data[(y * w + 8) * 4:(y * w + w - 8) * 4] for y in range(top, h - 8, 3)]
    counts = {}
    for row in rows:
        for i in range(0, len(row), 4):
            counts[row[i:i + 3]] = counts.get(row[i:i + 3], 0) + 1
    # Text and buttons have many shades on one background colour. An empty window has one or two shades; one that Windows
    # is still fading in shows the wallpaper through it: many shades, but no background colour.
    return len(counts) > 8 and max(counts.values()) > 0.4 * sum(counts.values())


class BoxWatcher:
    """Watches (in the background) for a window to appear and captures it at once and until something is drawn in it, both
    from the window (PrintWindow) and from the screen, so a blank picture can be blamed on the app or on the capture."""
    def __init__(self, title, seconds=150):
        self.title, self.first, self.hwnd = title, None, None
        self.window_drawn = self.screen_drawn = None       # (milliseconds after it appeared, image)
        self.stop = time.monotonic() + seconds
        self.thread = threading.Thread(target=self._watch, daemon=True)
        self.thread.start()

    def _watch(self):
        try:
            while time.monotonic() < self.stop:
                self.hwnd = next((h for h, t, _ in top_windows(pid()) if t == self.title), None)
                if self.hwnd:
                    break
                time.sleep(0.01)
            if not self.hwnd:
                return
            self.seen = time.monotonic()
            while time.monotonic() < self.seen + 10 and user32.IsWindow(self.hwnd) and not (self.window_drawn and self.screen_drawn):
                at = round((time.monotonic() - self.seen) * 1000)
                window, screen = grab_window(self.hwnd), grab_rect(*rect_of(self.hwnd))
                self.first = self.first or (at, window, screen)
                if window and not self.window_drawn and drawn(window):
                    self.window_drawn = (at, window)
                if screen and not self.screen_drawn and drawn(screen):
                    self.screen_drawn = (at, screen)
                time.sleep(0.02)
        except Exception as e:
            print(f"   (watching for “{self.title}” stopped: {type(e).__name__}: {e})", flush=True)

    def report(self, step, text):
        """Call from the test itself: waits for the box and its text, saves the pictures, prints the times."""
        box = find_top(title=self.title, timeout=20)
        if not box:
            return
        has_text = wait_until(lambda: any(text in t.window_text() for t in ui(box).wrapper_object().descendants(control_type="Text")), 10, 0.05)
        text_at = time.monotonic()
        with_text = grab_window(box)
        end = time.monotonic() + 11
        while self.thread.is_alive() and time.monotonic() < end:
            time.sleep(0.05)
        self.stop = 0
        if self.first:
            at, window, screen = self.first
            shot(f"{self.title}-immediately", image=window)
            shot(f"{self.title}-immediately-on-screen", image=screen)
            print(f"   “{self.title}” timing: first picture {at} ms after the window appeared (drawn: window "
                  f"{bool(window) and drawn(window)}, screen {bool(screen) and drawn(screen)}); something drawn in the window picture after "
                  f"{self.window_drawn[0] if self.window_drawn else 'more than 10000'} ms, on the screen after "
                  f"{self.screen_drawn[0] if self.screen_drawn else 'more than 10000'} ms; the test saw the text "
                  f"{'no text' if not has_text else f'{(text_at - self.seen) * 1000:.0f} ms'} after it appeared", flush=True)
            if not self.screen_drawn:
                verdict = "the APP left the box blank on the screen for 10 s"
            elif self.screen_drawn[0] > 500:
                verdict = f"the APP is slow: the box was blank on the screen for {self.screen_drawn[0]} ms"
            elif not self.window_drawn or self.window_drawn[0] > self.screen_drawn[0] + 200:
                verdict = "the app draws in time; only the TEST's way of capturing a window was too early or can't see it"
            else:
                verdict = f"the box is drawn within {max(self.screen_drawn[0], self.window_drawn[0])} ms; a blank picture means the TEST captured earlier"
            print(f"   “{self.title}” verdict: {verdict}", flush=True)
            screen_notes.append(f"“{self.title}” box: {verdict}")
            step.warn(bool(self.screen_drawn) and self.screen_drawn[0] <= 500, f"the box shows its content quickly ({verdict})")
        shot(f"{self.title}-with-text", image=with_text)
        step.expect(bool(has_text), f"the box names the file ({text})")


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
    for i, folder in enumerate(data_dirs):
        log = os.path.join(folder, "errors.log")
        if os.path.exists(log):
            shutil.copy(log, os.path.join(OUT, f"errors{i or ''}.log"))
            with open(log, encoding="utf-8", errors="replace") as f:
                print(f"{log} (end):\n" + f.read()[-6000:], flush=True)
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
    began = time.time()
    print(f"\n==== {len(results) + 1}. {title}  (minute {(began - STARTED) / 60:.1f})", flush=True)
    if args.max_minutes and (began - STARTED) / 60 > args.max_minutes and title not in ("Exit Haul", "errors.log", "Uninstall"):
        results.append((len(results) + 1, title, "FAIL", f"not run: over the time limit of {args.max_minutes:g} minutes", True))
        print("FAIL not run: over the time limit", flush=True)
        return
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
        except StepFailed as e:
            if not step.failures:       # raised by a helper such as open_add, which has no step to write it down in
                step.expect(False, str(e) or "the step stopped")
            in_front()
            shot(f"fail-{title}")
        except Exception as e:
            step.expect(False, f"{type(e).__name__}: {e}")
            traceback.print_exc()
            in_front()
            shot(f"fail-{title}")
    if haul[0] is not None and haul[0].poll() is None:
        check_error_windows(step)
        close_extra_windows()
    elif needs_haul and haul[0] is not None and title != "Exit Haul":
        check_error_windows(step)
        error_dialog_seen.append(f"'{title}': Haul exited (code {haul[0].returncode})")
        step.expect(False, f"Haul is still running (it exited with code {haul[0].returncode})")
        crash_info(f"Haul exited during '{title}'")
    if step.layout and args.strict_layout:
        status = "FAIL"     # in a cosmetic step too
    elif step.failures:
        status = "FAIL" if functional else "WARN"
    elif step.skipped:
        status = "SKIP"
    elif step.layout or step.warnings:
        status = "WARN"
    else:
        status = "PASS"
    detail = "; ".join(([step.skipped] if step.skipped else []) + step.failures + ["warning: " + w for w in step.warnings]
                       + step.layout[:8] + ([f"… {len(step.layout) - 8} more layout problems in the log"] if len(step.layout) > 8 else [])) \
        or "; ".join(step.notes[-3:])
    results.append((len(results) + 1, title, status, detail, functional))
    print(f"{status} {title} [{time.time() - began:.0f} s]" + (f" ({detail})" if status != "PASS" else ""), flush=True)


# ---------------------------------------------------------------------------------------------------------------
# The walkthrough
# ---------------------------------------------------------------------------------------------------------------
def make_test_files():
    for name, size in [("big-file.bin", 30_000_000), ("batch1.bin", 300_000), ("batch2.bin", 300_000),
                       ("batch3.bin", 300_000), ("grab1.bin", 200_000), ("grab2.bin", 200_000), ("grab3.bin", 200_000),
                       ("import1.bin", 100_000), ("import2.bin", 100_000), ("command-line.bin", 1_000_000)]:
        with open(os.path.join(SERVED, name), "wb") as f:
            f.write(os.urandom(size))
    if args.steps != "default":
        for name, size in [("slow1.bin", 9_000_000), ("slow2.bin", 9_000_000), ("night.bin", 60_000_000), ("small1.bin", 150_000),
                           ("small2.bin", 150_000), ("song.mp3", 120_000), ("paper.pdf", 120_000)] + [(f"move{i}.bin", 50_000) for i in range(1, 6)]:
            with open(os.path.join(SERVED, name), "wb") as f:
                f.write(os.urandom(size))
        with zipfile.ZipFile(os.path.join(SERVED, "papers.zip"), "w") as z:
            z.writestr("letters/first letter.txt", "hello " * 500)
            z.writestr("photo.jpg", os.urandom(20_000))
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


def wait_for_setup_check(step, setup):
    """Haul checks its extension folder first; the browser and copy buttons (or "Try again") come after that."""
    def ready():
        names = [b.element_info.automation_id or "" for b in ui(setup).wrapper_object().descendants(control_type="Button")]
        return [n for n in names if n in ("ExtSetupCopyButton", "ExtSetupRetryButton") or n.startswith("ExtSetupOpen")]
    found = wait_until(ready, 30)
    step.warn(bool(found) and "ExtSetupRetryButton" not in found, f"the extension folder check finished; buttons: {found}")
    time.sleep(0.5)


def first_start(step):
    step.require(start_haul(first_start=True), "Haul starts and its main window appears")
    setup = step.require(find_top(title="Set up the browser extension", timeout=30),
                         "first start shows the browser-extension setup window")
    wait_for_setup_check(step, setup)
    shot("first-start-extension-setup", setup)
    shot("first-start-main-window", main_hwnd[0])
    click(child(setup, title="Done", control_type="Button"))
    step.expect(gone(setup), "Done closes it")
    time.sleep(0.5)
    shot("main-window-empty", main_hwnd[0])


def open_tray_menu(step):
    """Right-clicks Haul's tray icon. -> (menu window or None, icon rectangle). Skips the step if it can't be reached."""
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
    return menu, (r.left, r.top, r.right, r.bottom)


def tray(step):
    menu, r = open_tray_menu(step)
    if step.expect(bool(menu), "right-click opens the tray menu"):
        names = [m.window_text() for m in ui(menu).wrapper_object().descendants(control_type="MenuItem")]
        step.expect("Open Haul" in names and "Exit Haul" in names, f"tray menu items: {names}")
        shot_popups("tray-menu", pid(), extra=r)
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
    step.require(wait_until(lambda: usable(add, "NameBox") and start.is_enabled(), 30), "Check finds the file (name and size)")
    time.sleep(0.5)
    shot("add-dialog-file-checked", add)
    watcher = BoxWatcher("Download complete")
    click(start)
    step.expect(gone(add), "Download now closes the dialog")
    time.sleep(1.5)
    shot("main-window-downloading", main_hwnd[0])
    step.require(wait_until(lambda: finished(DOWNLOADS, "big-file.bin", os.path.join(SERVED, "big-file.bin")), 120),
                 "the file is downloaded byte-identical")
    # In the same step: between steps every window but the main one is closed, the box included.
    watcher.report(step, os.path.basename("big-file.bin"))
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


def usable(hwnd, auto_id):
    """The control exists, is shown and can be used."""
    spec = ui(hwnd).child_window(auto_id=auto_id)
    return spec.exists(timeout=0) and spec.is_visible() and spec.is_enabled()


def selected_choice(hwnd, auto_id):
    try:
        return ui(hwnd).child_window(auto_id=auto_id).wrapper_object().selected_text() or ""
    except Exception:   # nothing chosen (yet)
        return ""


def add_video(step):
    add = open_add()
    mode = None
    for url in (f"{PAGES}/video.html", f"{PAGES}/video-manifest.html"):
        child(add, auto_id="UrlBox").set_edit_text(url)
        if mode is None:
            shot("add-dialog-video-page", add)
        click(child(add, auto_id="CheckButton"))

        # The window may already show folder, queue and even the quality box while it is still looking the video up:
        # only a quality box that can be used and has something in it counts.
        def which():
            if usable(add, "QualityBox") and selected_choice(add, "QualityBox"):
                return "video"
            if usable(add, "NameBox") and usable(add, "StartButton"):
                return "file"
            return None
        asked = time.monotonic()
        mode = wait_until(which, 120)
        print(f"   {url}: {mode or 'nothing'} after {time.monotonic() - asked:.1f} s", flush=True)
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
    click(button(logins, "Close"))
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
    # One box per file, all open now: each must have a place of its own.
    boxes = wait_until(lambda: (lambda b: b if len(b) == 3 else None)([h for h, t, _ in top_windows(pid()) if t == "Download complete"]), 10) or []
    places = [rect_of(h) for h in boxes]
    covered = [(p, q) for i, p in enumerate(places) for q in places[i + 1:]
               if min(p[2], q[2]) > max(p[0], q[0]) and min(p[3], q[3]) > max(p[1], q[1])]
    if step.warn(len(boxes) == 3, f"three Download complete boxes are open ({len(boxes)})"):
        step.warn(not covered, f"they don't cover each other: {places}")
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
    wait_for_setup_check(step, win)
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
    for i, folder in enumerate(data_dirs):
        log = os.path.join(folder, "errors.log")
        if os.path.exists(log):
            with open(log, encoding="utf-8", errors="replace") as f:
                text = f.read()
            print(text[-6000:])
            shutil.copy(log, os.path.join(OUT, f"errors{i or ''}.log"))
            error_dialog_seen.append(f"errors.log was written ({os.path.basename(folder)})")
        step.expect(not os.path.exists(log), f"Haul wrote nothing to errors.log ({os.path.basename(folder)})")


def uninstall(step):
    if not installing or args.keep_installed:
        raise Skip("nothing installed by this run" if not installing else "--keep-installed")
    unins = os.path.join(INSTALL, "unins000.exe")
    code = subprocess.run(f'"{unins}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART', timeout=300).returncode
    step.expect(code == 0, f"silent uninstall (exit code {code})")
    step.expect(bool(wait_until(lambda: not os.path.exists(HAUL), 60)), "Haul.exe removed")


# ---------------------------------------------------------------------------------------------------------------
# Helpers for the layout and extended steps
# ---------------------------------------------------------------------------------------------------------------
QUEUE = "Night_shift_1"     # with "_": a menu shows it only if Haul writes it as "__"
QUEUES = [{"id": "main", "name": "Main queue"},
          {"id": "q-night", "name": QUEUE, "maxSimultaneous": 1},
          {"id": "q-done", "name": "Close Haul after", "whenDone": "Exit"}]


def forget(folder, name):
    """Deletes what an earlier step downloaded under this name, so Haul uses the plain name and doesn't ask."""
    for old in files_under(folder, "^" + re.escape(name) + r"(\.haul.*)?$"):
        try:
            os.remove(old)
        except OSError as e:
            print(f"   (couldn't delete {old}: {e})", flush=True)


def cli(*options):
    """Haul.exe with command line options: handed to the running Haul."""
    if "/d" in options and "/p" not in options:
        forget(DOWNLOADS, options[options.index("/d") + 1].split("/")[-1])
    return subprocess.run([HAUL, *options], env=dict(os.environ, HAUL_DATA_DIR=DATA), timeout=60).returncode


def items():
    return read_json("downloads.json").get("items", [])


def item(name):
    """The newest saved download of this file (by its link)."""
    return next((i for i in reversed(items()) if i.get("url", "").split("/")[-1] == name), None)


def state(name):
    return (item(name) or {}).get("state")


def served(name):
    return os.path.join(SERVED, name)


def bytes_sent(base):
    """Bytes of files the server sent since the last ask."""
    with urllib.request.urlopen(base + "/_bytes", timeout=10) as r:
        return int(r.read())


def wait_bytes(base, amount, timeout=40):
    total, end = 0, time.monotonic() + timeout
    while total < amount and time.monotonic() < end:
        time.sleep(0.3)
        total += bytes_sent(base)
    return total


def clipboard(clear=False):
    """The clipboard's text (then emptied if asked, so the Add dialog doesn't pick a link up from it)."""
    import win32clipboard
    for _ in range(20):
        try:
            win32clipboard.OpenClipboard()
            break
        except Exception:
            time.sleep(0.1)
    else:
        return None
    try:
        text = win32clipboard.GetClipboardData(13) if win32clipboard.IsClipboardFormatAvailable(13) else ""   # CF_UNICODETEXT
        if clear:
            win32clipboard.EmptyClipboard()
        return text
    finally:
        win32clipboard.CloseClipboard()


def other_window(title=None, title_re=None, timeout=15):
    """Like find_top, but one of Haul's own windows other than the main one (several are titled "Haul" too)."""
    def look():
        for hwnd, t, c in top_windows(pid()):
            if hwnd != main_hwnd[0] and c.startswith("HwndWrapper") and (t == title if title is not None else re.search(title_re, t)):
                return hwnd
    return wait_until(look, timeout)


def answer_box(step, contains, button, what, timeout=10):
    """A message box with this text: checks it, clicks the button."""
    box = step.require(find_top(cls_re=r"^#32770$", timeout=timeout), what)
    text = message_box_text(box)
    step.expect(contains.lower() in text.lower(), f"it says: {text!r}")
    shot(f"box-{contains}", box)
    click(child(box, title=button, control_type="Button"))
    step.expect(gone(box), f"{button} closes it")


def set_text(hwnd, auto_id, text):
    """Text of an Edit or an editable ComboBox."""
    child(hwnd, auto_id=auto_id).iface_value.SetValue(text)


def get_text(hwnd, auto_id):
    return child(hwnd, auto_id=auto_id).iface_value.CurrentValue or ""


def menu_click(step, title=None, auto_id=None, timeout=8):
    criteria = {"auto_id": auto_id} if auto_id else {"title": title, "control_type": "MenuItem"}
    found = step.require(find_anywhere(timeout=timeout, **criteria), f"menu item {auto_id or title}")
    if found.element_info.element.CurrentIsOffscreen or found.rectangle().bottom > work_area(main_hwnd[0])[3]:
        # A menu longer than the screen scrolls; a click where the item would be lands somewhere else.
        step.warn(False, f"menu item {auto_id or title} is below the edge of the screen: the menu has to be scrolled")
        found.set_focus()
        time.sleep(0.4)
        found = step.require(find_anywhere(timeout=timeout, **criteria), "it's still there after scrolling")
    click(found)


def list_rows():
    """Names of the rows on screen, top to bottom."""
    lst = child(main_hwnd[0], auto_id="List")
    rows = lst.descendants(control_type="DataItem") or lst.descendants(control_type="ListItem")
    return [r.window_text() for r in sorted(rows, key=lambda r: r.rectangle().top)]


def row_menu(step, name, menu_id=None, title=None):
    """Selects a download, right-clicks it and clicks a menu item."""
    front(main_hwnd[0])
    row = step.require(wait_until(lambda: row_of(name), 10), f"{name} is in the list")
    row.click_input()
    row.click_input(button="right")
    menu_click(step, title=title, auto_id=menu_id)


def empty_list(step):
    """Removes every download from the list (rows further down aren't there for UI Automation, so keep it short)."""
    sidebar(step, "All downloads")
    if items() or list_rows():
        click(main_menu("MenuDownloads", "MenuSelectAll"))
        time.sleep(0.3)
        send_keys("{DELETE}")
        box = find_top(cls_re=r"^#32770$", timeout=5)
        if box:
            click(child(box, title="OK", control_type="Button"))
            gone(box)
    step.require(wait_until(lambda: not items(), 10), "the list is empty to start with")


def sidebar(step, name):
    def look():
        for i in child(main_hwnd[0], auto_id="Sidebar").descendants(control_type="ListItem"):
            if i.window_text() == name:
                return i
    entry = step.require(wait_until(look, 5), f"“{name}” is in the sidebar")
    entry.select()
    time.sleep(0.5)


def headers():
    """Column titles of the download list, left to right."""
    found = child(main_hwnd[0], auto_id="List").descendants(control_type="HeaderItem")
    return sorted([h for h in found if h.window_text().strip() and h.rectangle().width() > 1], key=lambda h: h.rectangle().left)


def header(title):
    return next((h for h in headers() if re.sub(r" [▲▼]$", "", h.window_text()) == title), None)


def drag(x0, y0, x1, y1):
    from pywinauto import mouse
    mouse.move(coords=(x0, y0))
    mouse.press(coords=(x0, y0))
    for i in range(1, 13):
        mouse.move(coords=(x0 + (x1 - x0) * i // 12, y0 + (y1 - y0) * i // 12))
        time.sleep(0.03)
    time.sleep(0.2)
    mouse.release(coords=(x1, y1))
    time.sleep(0.5)


def check_link(step, add, url, timeout=30):
    """Pastes a link into the Add dialog, clicks Check and waits until it can be downloaded."""
    set_text(add, "UrlBox", url)
    click(child(add, auto_id="CheckButton"))
    step.require(wait_until(lambda: usable(add, "NameBox") and usable(add, "StartButton") and get_text(add, "NameBox"), timeout),
                 f"Check finds {url.split('/')[-1]}")


def add_link(step, url, folder=None, queue=None, later=False):
    """Adds a link with the Add dialog. -> the folder the dialog showed"""
    add = open_add()
    check_link(step, add, url)
    if folder:
        set_text(add, "FolderBox", folder)
    if queue:
        child(add, auto_id="QueueBox").select(queue)
    shown = get_text(add, "FolderBox")
    if os.path.isdir(shown):
        forget(shown, url.split("/")[-1])
    click(child(add, auto_id="LaterButton" if later else "StartButton"))
    step.require(gone(add), "the dialog closes")
    return shown


def restart(step):
    code = quit_haul()
    step.expect(code == 0, f"Haul exits (code {code})")
    step.require(start_haul(), "Haul starts again")
    time.sleep(1.5)


def message_free():
    """Closes leftovers so the next part of a step starts from the main window."""
    close_extra_windows()
    front(main_hwnd[0])


# ---------------------------------------------------------------------------------------------------------------
# --steps extended
# ---------------------------------------------------------------------------------------------------------------
def odd_first_start(step):
    """Like a PC whose user name has spaces and accents: settings and downloads both in such folders."""
    use_profile("Jörg Müller données", os.path.join(work, "Téléchargements été 下载"), extensionSetupShown=False,
                connections=1, adaptiveConnections=False, queues=QUEUES)
    step.require(start_haul(), "Haul starts with a settings folder with spaces, accents and Chinese letters around")
    setup = step.require(find_top(title="Set up the browser extension", timeout=30), "the setup window shows on the first start")
    wait_for_setup_check(step, setup)
    shot("odd-folders-extension-setup", setup)
    click(child(setup, title="Done", control_type="Button"))
    step.expect(gone(setup), "Done closes it")
    area = work_area()
    user32.SetWindowPos(main_hwnd[0], None, area[0] + 20, area[1] + 5, min(1400, area[2] - area[0] - 40),
                        min(1000, area[3] - area[1] - 10), 0x0004)   # tall: all sidebar entries and rows on screen
    clipboard(clear=True)
    shown = add_link(step, f"{BASE}/small1.bin")
    step.expect(os.path.normcase(shown) == os.path.normcase(DOWNLOADS), f"the Add dialog shows the download folder ({shown})")
    step.expect(wait_until(lambda: finished(DOWNLOADS, "small1.bin", served("small1.bin")), 30), "a file is downloaded there, byte-identical")
    shot("odd-folders-main-window", main_hwnd[0])


def folder_shown(step):
    empty_list(step)
    other = os.path.join(work, "Another folder")
    add_link(step, f"{BASE}/move1.bin", folder=other)
    step.expect(wait_until(lambda: finished(other, "move1.bin", served("move1.bin")), 30), "a typed folder is made and used")
    shown = add_link(step, f"{BASE}/move2.bin")   # the folder box isn't touched this time
    print(f"   the dialog now suggests {shown}", flush=True)
    step.expect(wait_until(lambda: finished(shown, "move2.bin", served("move2.bin")), 30), f"the next file lands in the folder the dialog showed ({shown})")
    # The list is written to disk a moment after the file is complete.
    saved = wait_until(lambda: (item("move2.bin") or {}).get("savedPath"), 10) or ""
    step.expect(os.path.normcase(os.path.dirname(saved)) == os.path.normcase(shown), f"and Haul's list says so too ({saved})")


def pause_resume(step):
    empty_list(step)
    bytes_sent(SLOW)
    step.expect(cli("/d", f"{SLOW}/slow1.bin", "/n") == 0, "a slow download starts from the command line")
    before = wait_bytes(SLOW, 1_800_000)
    row_menu(step, "slow1.bin", "MenuItemPause")
    step.require(wait_until(lambda: state("slow1.bin") == "Paused", 10), "Pause in the right-click menu pauses it")
    time.sleep(1)
    before += bytes_sent(SLOW)
    time.sleep(3)
    quiet = bytes_sent(SLOW)
    step.expect(quiet == 0, f"the server sends nothing while it's paused ({quiet} bytes in 3 s)")
    shot("paused", main_hwnd[0])
    row_menu(step, "slow1.bin", "MenuItemResume")
    step.require(wait_until(lambda: finished(DOWNLOADS, "slow1.bin", served("slow1.bin")), 60), "Resume finishes it byte-identical")
    after, size = bytes_sent(SLOW), os.path.getsize(served("slow1.bin"))
    step.expect(after < size - 1_000_000, f"it went on where it stopped ({before:,} bytes before the pause, {after:,} after, file {size:,})")


def copy_and_redownload(step):
    empty_list(step)
    url = f"{BASE}/small2.bin"
    cli("/d", url, "/n")
    path = step.require(wait_until(lambda: finished(DOWNLOADS, "small2.bin", served("small2.bin")), 30), "a small file is downloaded")
    step.require(wait_until(lambda: state("small2.bin") == "Done", 10), "it's finished in the list")
    row_menu(step, "small2.bin", "MenuItemCopyLink")
    step.expect(wait_until(lambda: clipboard() == url, 5), f"Copy link puts the link on the clipboard ({clipboard()!r})")
    clipboard(clear=True)
    with open(path, "wb") as f:
        f.write(b"damaged")
    row_menu(step, "small2.bin", "MenuItemRedownload")
    answer_box(step, "again from the start", "OK", "Redownload asks first")
    step.expect(wait_until(lambda: finished(DOWNLOADS, "small2.bin", served("small2.bin")) == path, 30), "Redownload replaces the damaged file with a good one")
    copies = files_under(DOWNLOADS, r"^small2.*\.bin$")
    step.expect(len(copies) == 1, f"no extra copy is left ({[os.path.basename(c) for c in copies]})")


def file_exists(step):
    empty_list(step)
    folder = os.path.join(work, "Exists")
    add_link(step, f"{BASE}/move3.bin", folder=folder)
    path = step.require(wait_until(lambda: finished(folder, "move3.bin", served("move3.bin")), 30), "the file is there once")
    wait_until(lambda: state("move3.bin") == "Done", 10)

    def again(button):
        add = open_add()
        check_link(step, add, f"{BASE}/move3.bin")
        set_text(add, "FolderBox", folder)
        click(child(add, auto_id="StartButton"))
        ask = step.require(other_window(title="Haul", timeout=10), f"Haul asks because the file exists (then: {button})")
        shot(f"file-exists-{button}", ask)
        click(child(ask, title=button, control_type="Button"))
        step.expect(gone(ask) and gone(add), f"{button} closes both windows")
    again("Skip")
    time.sleep(1)
    step.expect(len(items()) == 1 and len(files_under(folder, r"^move3")) == 1, "Skip adds nothing")
    again("Save with a new name")
    step.expect(wait_until(lambda: finished(folder, "move3 (1).bin", served("move3.bin")), 30),
                f"“Save with a new name” makes move3 (1).bin ({[os.path.basename(p) for p in files_under(folder, 'move3')]})")
    with open(path, "wb") as f:
        f.write(b"old")
    again("Overwrite")
    step.expect(wait_until(lambda: finished(folder, "move3.bin", served("move3.bin")), 30), "Overwrite replaces the old file")
    step.expect(len(files_under(folder, r"^move3")) == 2, "and makes no third file")


def missing_file(step):
    empty_list(step)
    add = open_add()
    set_text(add, "UrlBox", f"{BASE}/no-such-file.bin")
    click(child(add, auto_id="CheckButton"))

    def message():
        text = child(add, auto_id="StatusText").window_text()
        return text if "Couldn't" in text or "not found" in text.lower() else None
    text = wait_until(message, 30)
    step.expect(text and "not found" in text.lower(), f"the Add dialog says the file isn't there: {text!r}")
    step.expect(not child(add, auto_id="StartButton").is_enabled(), "Download now can't be clicked")
    shot("add-dialog-not-found", add)
    click(child(add, auto_id="CancelButton"))
    cli("/d", f"{BASE}/no-such-file.bin", "/n")
    step.require(wait_until(lambda: state("no-such-file.bin") == "Failed", 40), "without a dialog it's in the list as failed")
    error = item("no-such-file.bin").get("error") or ""
    step.expect("not found" in error.lower(), f"with a clear reason: {error!r}")
    texts = [t.window_text() for t in child(main_hwnd[0], auto_id="List").descendants(control_type="Text")]
    step.expect(any(t.startswith("Failed") for t in texts), "the row shows Failed")
    shot("failed-download", main_hwnd[0])


def bad_folders(step):
    empty_list(step)
    locked = os.path.join(work, "Locked")
    os.makedirs(locked)
    # Everyone (S-1-1-0) may not make files or folders in it.
    r = subprocess.run(["icacls", locked, "/deny", "*S-1-1-0:(OI)(CI)(WD,AD)"], capture_output=True, text=True, errors="replace")
    print(f"   icacls: {r.returncode} {r.stdout.strip()[:200]}", flush=True)
    try:
        free = next((d for d in "QXYVW" if not os.path.exists(d + ":\\")), "Q")
        for folder, what in ((free + ":\\Downloads", "a drive that isn't there"), ("only-a-name", "a folder without its place")):
            add = open_add()
            check_link(step, add, f"{BASE}/move4.bin")
            set_text(add, "FolderBox", folder)
            click(child(add, auto_id="StartButton"))
            answer_box(step, "can't save to that folder", "OK", f"Haul refuses {what} ({folder})")
            step.expect(user32.IsWindowVisible(add), "the Add dialog stays open to choose another one")
            click(child(add, auto_id="CancelButton"))
            gone(add)
        step.expect(not items(), "nothing was added")
        # An existing folder without write permission: refused at once (Haul tries it with a temporary file).
        add = open_add()
        check_link(step, add, f"{BASE}/move4.bin")
        set_text(add, "FolderBox", locked)
        click(child(add, auto_id="StartButton"))
        outcome = wait_until(lambda: "box" if find_top(cls_re=r"^#32770$", timeout=0) else "row" if state("move4.bin") == "Failed" else None, 60)
        if step.expect(outcome == "box", f"the Add dialog refuses a folder without write permission (instead: {outcome})"):
            answer_box(step, "can't save to that folder", "OK", "Haul's message")
            click(child(add, auto_id="CancelButton"))
        else:
            error = (item("move4.bin") or {}).get("error") or ""
            shot("folder-not-writable", main_hwnd[0])
            step.expect(outcome == "row" and re.search(r"(?i)folder|permission|denied|write|save", error),
                        f"the download fails with a reason about the folder: {error!r} ({state('move4.bin')})")
    finally:
        subprocess.run(["icacls", locked, "/remove:d", "*S-1-1-0"], capture_output=True)


def zip_preview(step):
    add = open_add()
    check_link(step, add, f"{BASE}/papers.zip")
    click(child(add, auto_id="ZipPreviewButton"))
    win = step.require(other_window(title_re=r"^Inside "), "Preview contents… opens a window")

    def names():
        found = ui(win).wrapper_object().descendants(control_type="DataItem") + ui(win).wrapper_object().descendants(control_type="ListItem")
        return [n.window_text() for n in found]
    listed = wait_until(lambda: [n for n in names() if n], 20) or []
    step.expect(any("first letter.txt" in n for n in listed) and any("photo.jpg" in n for n in listed), f"it lists the files: {listed}")
    shot("zip-preview", win)
    send_keys("{ESC}")
    step.expect(gone(win), "Esc closes it")


def open_import(step, path):
    click(main_menu("MenuTasks", "MenuImportList"))
    dialog = step.require(find_top(title="Import a list of links", timeout=20), "Import list… asks for a file")
    time.sleep(0.7)
    type_file_name(dialog, path)
    press_dialog_button(dialog)
    return step.require(find_top(title="Add many downloads"), "the batch window opens")


def damaged_list(step):
    for name, text in (("damaged.json", '{"app": "Haul", "links": [{"url": "http://127.0'), ("other.json", '{"recipes": [1, 2, 3]}')):
        path = os.path.join(LISTS, name)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
        win = open_import(step, path)

        def said():
            box = find_top(cls_re=r"^#32770$", timeout=0)
            if box:
                return "box: " + message_box_text(box)
            text = child(win, auto_id="PreviewText", timeout=1).window_text()
            return text if re.search(r"(?i)isn't|couldn't|damaged|no links", text) else None
        message = wait_until(said, 10)
        step.expect(message, f"{name}: Haul says what's wrong: {message!r}")
        shot(f"import-{name}", win)
        box = find_top(cls_re=r"^#32770$", timeout=0)
        if box:
            click(child(box, title="OK", control_type="Button"))
            gone(box)
        step.expect(not child(win, auto_id="StartButton").is_enabled(), "nothing can be added from it")
        user32.PostMessageW(win, WM_CLOSE, 0, 0)
        gone(win)


def batch_filter(step):
    """A link unticked by the user stays unticked when the filter changes, and isn't downloaded."""
    empty_list(step)
    folder = os.path.join(work, "Batch")
    click(main_menu("MenuTasks", "MenuBatch"))
    win = step.require(find_top(title="Add many downloads"), "the batch window opens")
    set_text(win, "PatternBox", f"{BASE}/batch[1-3].bin")

    def boxes():
        return {b.window_text().split("/")[-1]: b for b in child(win, auto_id="PreviewList").descendants(control_type="CheckBox")}
    step.require(wait_until(lambda: len(boxes()) == 3, 10), f"three links with a tick box each: {list(boxes())}")
    boxes()["batch2.bin"].toggle()
    step.require(boxes()["batch2.bin"].get_toggle_state() == 0, "batch2.bin is unticked")
    set_text(win, "FilterTextBox", "batch1")
    step.expect(wait_until(lambda: list(boxes()) == ["batch1.bin"], 5), f"the filter shows only batch1.bin: {list(boxes())}")
    shot("batch-filtered", win)
    set_text(win, "FilterTextBox", "")
    step.require(wait_until(lambda: len(boxes()) == 3, 5), "an empty filter shows all three again")
    ticks = {n: b.get_toggle_state() for n, b in boxes().items()}
    step.expect(ticks == {"batch1.bin": 1, "batch2.bin": 0, "batch3.bin": 1}, f"batch2.bin is still unticked: {ticks}")
    set_text(win, "FolderBox", folder)
    click(child(win, auto_id="StartButton"))
    step.expect(gone(win), "Add and start closes the window")
    for i in (1, 3):
        step.expect(wait_until(lambda: finished(folder, f"batch{i}.bin", served(f"batch{i}.bin")), 30), f"batch{i}.bin is downloaded")
    step.expect(not files_under(folder, "batch2") and not item("batch2.bin"), "batch2.bin isn't")


def categories(step):
    empty_list(step)
    for name in ("song.mp3", "paper.pdf", "move5.bin"):
        cli("/d", f"{BASE}/{name}", "/n")
    step.require(wait_until(lambda: len([i for i in items() if i["state"] == "Done"]) == 3, 40), "three files of different types are downloaded")
    for entry, expected in (("Music", ["song.mp3"]), ("Documents", ["paper.pdf"]), ("Finished", ["move5.bin", "paper.pdf", "song.mp3"]),
                            ("Unfinished", []), ("All downloads", ["move5.bin", "paper.pdf", "song.mp3"])):
        sidebar(step, entry)
        step.expect(wait_until(lambda: sorted(list_rows()) == expected, 5) is not None and sorted(list_rows()) == expected, f"{entry} shows {list_rows()}")
        if entry == "Music":
            shot("category-music", main_hwnd[0])


def named_queue(step):
    """Starting and stopping the queue only touches its own downloads; its "_" shows in menus."""
    empty_list(step)
    add_link(step, f"{SLOW}/slow1.bin", queue=QUEUE, later=True)
    cli("/d", f"{SLOW}/slow2.bin", "/a", "/n")
    step.require(wait_until(lambda: len(items()) == 2, 10), "one waiting download in each queue")
    step.expect((item("slow1.bin") or {}).get("queueId") == "q-night", f"slow1.bin is in {QUEUE}")
    states = (state("slow1.bin"), state("slow2.bin"))
    step.expect(states == ("Scheduled", "Scheduled"), f"both wait: {states}")
    main_menu("MenuQueues", None)
    entry = find_anywhere(timeout=6, title=QUEUE, control_type="MenuItem")
    shot_popups("queues-menu-with-named-queue", pid())
    step.expect(entry, f"the Queues menu shows the whole name {QUEUE}")
    send_keys("{ESC}{ESC}")
    sidebar(step, QUEUE)
    step.expect(list_rows() == ["slow1.bin"], f"the sidebar entry shows its own downloads only: {list_rows()}")
    shot("named-queue", main_hwnd[0])
    click(child(main_hwnd[0], auto_id="StartQueueButton"))
    step.require(wait_until(lambda: state("slow1.bin") == "Running", 15), f"Start {QUEUE} starts its download")
    time.sleep(2)
    step.expect(state("slow2.bin") == "Scheduled", f"the main queue's download still waits ({state('slow2.bin')})")
    click(child(main_hwnd[0], auto_id="StopQueueButton"))
    step.expect(wait_until(lambda: state("slow1.bin") in ("Scheduled", "Paused", "Queued"), 15), f"Stop {QUEUE} stops it ({state('slow1.bin')})")
    time.sleep(1.5)
    bytes_sent(SLOW)
    time.sleep(2)
    step.expect(bytes_sent(SLOW) == 0, "nothing downloads any more")
    sidebar(step, "All downloads")


def scheduler_runs(step):
    """Settings: start the queue in the next minute and stop it one minute later; then really wait for both."""
    empty_list(step)
    add_link(step, f"{SLOW}/night.bin", queue=QUEUE, later=True)
    settings = open_settings()
    settings_tab(settings, "queues")
    entry = next((i for i in child(settings, auto_id="QueueList").descendants(control_type="ListItem") if i.window_text() == QUEUE), None)
    step.require(entry, f"{QUEUE} is in the list of queues").select()
    time.sleep(0.4)
    begin = time.time() + 75    # at least 15 s after Save
    start, stop = (time.strftime("%H:%M", time.localtime(t)) for t in (begin, begin + 60))
    box = child(settings, title="Start this queue by itself at a set time", control_type="CheckBox")
    if box.get_toggle_state() != 1:
        box.toggle()
    edit_named(settings, "Start at (e.g. 02:00)").iface_value.SetValue(start)
    edit_named(settings, "Stop at (empty = run until done)").iface_value.SetValue(stop)
    shot("queue-schedule-set", settings)
    click(child(settings, title="Save", control_type="Button"))
    step.require(gone(settings), f"start {start}, stop {stop} is saved")
    due = begin - begin % 60
    step.expect(state("night.bin") == "Scheduled", "it still waits")
    step.require(wait_until(lambda: state("night.bin") == "Running", due + 45 - time.time(), 1), f"it starts by itself at {start}")
    early = time.time() - due
    step.expect(-2 <= early <= 45, f"it started {early:.0f} s after {start}")
    shot("queue-schedule-running", main_hwnd[0])
    stopped = wait_until(lambda: state("night.bin") != "Running", due + 60 + 45 - time.time(), 1)
    step.expect(stopped and state("night.bin") in ("Scheduled", "Paused", "Queued"),
                f"it stops by itself at {stop} ({time.time() - due - 60:.0f} s after; now {state('night.bin')})")
    # Off again, so it can't start in a later step.
    settings = open_settings()
    settings_tab(settings, "queues")
    next(i for i in child(settings, auto_id="QueueList").descendants(control_type="ListItem") if i.window_text() == QUEUE).select()
    time.sleep(0.4)
    child(settings, title="Start this queue by itself at a set time", control_type="CheckBox").toggle()
    click(child(settings, title="Save", control_type="Button"))
    gone(settings)


def move_several(step):
    empty_list(step)
    for i in range(1, 6):
        cli("/d", f"{BASE}/move{i}.bin", "/a", "/n")
        step.require(wait_until(lambda: len(items()) == i, 10), f"move{i}.bin waits")

    def order():
        return [re.sub(r"\D", "", i["url"].split("/")[-1]) for i in items()]
    front(main_hwnd[0])
    step.require(wait_until(lambda: row_of("move2.bin") and row_of("move1.bin"), 10), "the rows are on screen")
    row_of("move2.bin").click_input()                       # the lower one first: the order of clicking must not matter
    row_of("move1.bin").click_input(pressed="control")
    row_of("move1.bin").click_input(button="right")
    menu_click(step, title="Move down")
    step.expect(wait_until(lambda: order() == ["3", "1", "2", "4", "5"], 8), f"Move down moves 1 and 2 together, in order: {order()}")
    shot("moved-together", main_hwnd[0])
    row_of("move1.bin").click_input(button="right")
    menu_click(step, title="Move up")
    step.expect(wait_until(lambda: order() == ["1", "2", "3", "4", "5"], 8), f"Move up puts them back: {order()}")


def sort_and_columns(step):
    """Sorting, a hidden, a moved and a widened column, and the window's size: all still there after a restart."""
    empty_list(step)
    for name in ("move2.bin", "small1.bin", "move1.bin"):
        cli("/d", f"{BASE}/{name}", "/a", "/n")
    step.require(wait_until(lambda: len(list_rows()) == 3, 10), "three downloads in the list")
    front(main_hwnd[0])
    header("Name").click_input()
    step.expect(wait_until(lambda: list_rows() == ["move1.bin", "move2.bin", "small1.bin"], 5), f"clicking Name sorts A to Z: {list_rows()}")
    header("Name").click_input()
    step.expect(wait_until(lambda: list_rows() == ["small1.bin", "move2.bin", "move1.bin"], 5), f"again: Z to A: {list_rows()}")
    header("Speed").click_input(button="right")
    menu_click(step, title="Speed")
    step.expect(wait_until(lambda: not header("Speed"), 5), "right-click on the titles hides a column (Speed)")
    a, b = header("Status").rectangle(), header("Size").rectangle()
    drag((a.left + a.right) // 2, (a.top + a.bottom) // 2, b.left + 12, (b.top + b.bottom) // 2)

    def titles():
        return [re.sub(r" [▲▼]$", "", h.window_text()) for h in headers()]
    step.expect(wait_until(lambda: "Status" in titles() and titles().index("Status") < titles().index("Size"), 5), f"Status can be dragged before Size: {titles()}")
    r = header("Size").rectangle()
    drag(r.right - 2, (r.top + r.bottom) // 2, r.right + 58, (r.top + r.bottom) // 2)
    wide = header("Size").rectangle().width()
    step.expect(wide >= r.width() + 40, f"Size can be made wider ({r.width()} -> {wide})")
    x, y, _, _ = rect_of(main_hwnd[0])
    user32.SetWindowPos(main_hwnd[0], None, x + 30, y, 1250, 940, 0x0004)
    time.sleep(1)
    before = titles(), wide, rect_of(main_hwnd[0]), list_rows(), [h.window_text() for h in headers()][0]
    shot("columns-before-restart", main_hwnd[0])
    restart(step)
    wait_until(lambda: len(list_rows()) == 3, 10)
    after = titles(), header("Size").rectangle().width(), rect_of(main_hwnd[0]), list_rows(), [h.window_text() for h in headers()][0]
    shot("columns-after-restart", main_hwnd[0])
    step.expect(after[0] == before[0], f"columns and their order are kept: {after[0]}")
    step.expect(abs(after[1] - before[1]) <= 2, f"the column's width is kept: {before[1]} -> {after[1]}")
    step.expect(all(abs(p - q) <= 3 for p, q in zip(before[2], after[2])), f"the window's place and size are kept: {before[2]} -> {after[2]}")
    step.expect(after[3] == before[3] and after[4] == before[4], f"sorting is kept: {after[4]} {after[3]}")
    saved = saved_settings()
    print("   saved: " + str({k: saved.get(k) for k in ("sortColumn", "sortDescending", "hiddenColumns", "columnOrder")}), flush=True)
    header("Name").click_input()    # third click: off
    header("Name").click_input(button="right")
    menu_click(step, title="Show all columns")
    step.expect(wait_until(lambda: header("Speed"), 5), "Show all columns brings it back")


def limiter_menu(step):
    empty_list(step)
    main_menu("MenuDownloads", "MenuSpeedLimiter").click_input()
    choice = step.require(find_anywhere(title_re=r"^Limit all downloads to 500", control_type="MenuItem"), "Downloads › Speed limiter has 500 KB/s")
    click(choice)
    step.expect(wait_until(lambda: saved_settings().get("totalSpeedLimitKB") == 500, 5), "choosing it is saved")
    text = wait_until(lambda: child(main_hwnd[0], auto_id="LimitText").window_text(), 5) or ""
    step.expect("500" in text, f"the status bar says {text!r}")
    bytes_sent(BASE)
    cli("/d", f"{BASE}/big-file.bin", "/n")          # this server gives 1 MB/s
    wait_bytes(BASE, 700_000)
    time.sleep(2)
    bytes_sent(BASE)
    time.sleep(6)
    rate = bytes_sent(BASE) / 6
    step.expect(200_000 < rate < 650_000, f"a download really runs at about 500 KB/s: {rate / 1000:.0f} KB/s")
    main_menu("MenuDownloads", "MenuSpeedLimiter").click_input()
    menu_click(step, title="Off (no limit)")
    step.expect(wait_until(lambda: saved_settings().get("totalSpeedLimitKB") == 0, 5), "Off is saved")
    time.sleep(1.5)
    bytes_sent(BASE)
    time.sleep(4)
    rate = bytes_sent(BASE) / 4
    step.expect(rate > 700_000, f"and the running download is faster at once: {rate / 1000:.0f} KB/s")


def limiter_tray(step):
    for on in (True, False):
        menu, _ = open_tray_menu(step)
        step.require(menu, "the tray menu opens")
        entry = next((m for m in ui(menu).wrapper_object().descendants(control_type="MenuItem") if m.window_text().startswith("Speed limiter")), None)
        print(f"   tray menu: {entry.window_text() if entry else None}", flush=True)
        step.require(entry, "it has Speed limiter").click_input()
        step.expect(wait_until(lambda: (saved_settings().get("totalSpeedLimitKB", 0) > 0) == on, 5), f"clicking it switches the limiter {'on' if on else 'off'}")
        time.sleep(0.7)


def exit_and_resume(step):
    """Exit while one download runs and another was paused a moment ago; after the restart only the first goes on."""
    empty_list(step)
    bytes_sent(SLOW)
    for name in ("slow1.bin", "slow2.bin"):
        cli("/d", f"{SLOW}/{name}", "/n")
    wait_bytes(SLOW, 3_000_000)
    step.require(state("slow1.bin") == "Running" and state("slow2.bin") == "Running", "two downloads run")
    row_menu(step, "slow2.bin", "MenuItemPause")
    process = haul[0]
    click(main_menu("MenuTasks", "MenuExit"))
    ask = step.require(find_top(title="Exit Haul", timeout=8), "Exit asks because a download is running")
    print(f"   {message_box_text(ask)}", flush=True)
    shot("exit-question", ask)
    click(child(ask, title="Yes", control_type="Button"))
    step.require(wait_until(lambda: process.poll() is not None, 30), "Yes closes Haul")
    haul[0] = None
    step.expect(process.returncode == 0, f"exit code {process.returncode}")
    before = bytes_sent(SLOW)
    paused = item("slow2.bin") or {}
    step.expect(paused.get("state") == "Paused", f"the paused one is saved as paused ({paused.get('state')})")
    step.require(start_haul(), "Haul starts again")
    step.require(wait_until(lambda: finished(DOWNLOADS, "slow1.bin", served("slow1.bin")), 60), "the interrupted download finishes by itself, byte-identical")
    after, size = bytes_sent(SLOW), os.path.getsize(served("slow1.bin"))
    step.expect(after < size - 500_000, f"it went on where it stopped ({after:,} bytes after the restart, file {size:,}; {before:,} just before)")
    step.expect(state("slow2.bin") == "Paused", f"the paused one is still paused ({state('slow2.bin')})")


def second_launch(step):
    user32.PostMessageW(main_hwnd[0], WM_CLOSE, 0, 0)
    step.require(wait_until(lambda: not user32.IsWindowVisible(main_hwnd[0]), 5), "closing the main window hides it (Haul stays in the tray)")
    step.require(haul[0].poll() is None, "Haul is still running")
    step.expect(cli() == 0, "starting Haul a second time exits at once")
    step.require(wait_until(lambda: user32.IsWindowVisible(main_hwnd[0]), 10), "and shows the window of the first")
    # In front of another program? A stand-in window that belongs to this test.
    program = os.path.join(os.environ["SystemRoot"], "System32", "charmap.exe")
    if not os.path.exists(program):
        step.warn(False, "in front of another program: not tried (no charmap.exe here)")
        return
    other = subprocess.Popen([program])
    try:
        w = wait_until(lambda: next((h for h, _, _ in top_windows(other.pid)), None), 10)
        if w:
            front(w)
            time.sleep(1)
            print(f"   in front now: {window_text(user32.GetForegroundWindow())!r}", flush=True)
            cli()
            ok = wait_until(lambda: user32.GetForegroundWindow() == main_hwnd[0], 8)
            step.warn(bool(ok), f"the second start brings Haul in front of another program (in front: {window_text(user32.GetForegroundWindow())!r}; "
                                "Windows may refuse this to programs a script starts)")
            shot("after-second-launch")
    finally:
        other.kill()


def focused():
    """(kind, name) of the element with the keyboard focus."""
    return focus()[1:]


def focus():
    """(an id of its own, kind, name): two controls can have the same name, for example "Browse…"."""
    from pywinauto.uia_defines import IUIA
    e = IUIA().iuia.GetFocusedElement()
    return tuple(e.GetRuntimeId()), UIA_TYPES.get(e.CurrentControlType, "?"), (e.CurrentName or e.CurrentAutomationId or e.CurrentClassName or "?")[:50]


def tab_order(limit=70):
    """Presses Tab until the focus comes to a control it was on before."""
    seen = [focus()]
    for _ in range(limit):
        send_keys("{TAB}")
        time.sleep(0.06)
        now = focus()
        if now[0] in [s[0] for s in seen]:
            break
        seen.append(now)
    return [s[1:] for s in seen]


def check_tabbing(step, what, buttons):
    """Tab goes through the fields first and reaches the window's buttons after them, in order."""
    order = tab_order()
    print(f"   {what}, Tab order: " + " > ".join(f"{k} {n}" for k, n in order), flush=True)
    at = [next((i for i, (k, n) in enumerate(order) if k == "Button" and n == b), None) for b in buttons]
    fields = [i for i, (k, _) in enumerate(order) if k in ("Edit", "CheckBox", "ComboBox", "RadioButton")]
    step.expect(None not in at, f"{what}: Tab reaches {buttons} (at {at})")
    if None not in at:
        step.expect(at == sorted(at) and fields and at[0] > max(fields), f"{what}: after the last field")
    unnamed = [k for k, n in order if n in ("?", "TextBox", "ComboBox", "CheckBox", "Button")]
    step.warn(not unnamed, f"{what}: every control has a name for screen readers {unnamed or ''}")


def keyboard(step):
    clipboard(clear=True)
    message_free()

    def opened(what, title=None, title_re=None):
        w = other_window(title=title, title_re=title_re, timeout=10)
        if step.expect(w, f"{what} opens"):
            front(w)
            time.sleep(0.6)
        return w

    def esc(w, what):
        send_keys("{ESC}")
        if not step.expect(gone(w, 5), f"Esc closes {what}"):
            user32.PostMessageW(w, WM_CLOSE, 0, 0)
            gone(w, 3)
    send_keys("^n")
    w = opened("Ctrl+N: the Add dialog", "Add a download")
    if w:
        kind, name = focused()
        step.expect(name == "Link", f"the cursor is in the link box at once ({kind} {name})")
        send_keys(f"{BASE}/move5.bin", with_spaces=True)
        send_keys("{ENTER}")
        step.expect(wait_until(lambda: usable(w, "NameBox") and usable(w, "StartButton"), 30), "Enter checks the link")
        front(w)
        child(w, auto_id="UrlBox").set_focus()
        check_tabbing(step, "Add dialog", ["Download later", "Download now", "Cancel"])
        esc(w, "the Add dialog")
    folder = os.path.join(work, "With the keyboard")
    send_keys("^n")
    w = opened("the Add dialog again", "Add a download")
    if w:
        send_keys(f"{BASE}/move4.bin{{ENTER}}", with_spaces=True)
        wait_until(lambda: usable(w, "NameBox") and usable(w, "StartButton"), 30)
        set_text(w, "FolderBox", folder)
        child(w, auto_id="UrlBox").set_focus()
        send_keys("{ENTER}")
        step.expect(gone(w, 8) and wait_until(lambda: finished(folder, "move4.bin", served("move4.bin")), 30), "a second Enter downloads it")
        message_free()
    settings = open_settings()
    front(settings)
    settings_tab(settings, "general").set_focus()      # the first control: buttons before the fields would show
    check_tabbing(step, "Settings", ["Save", "Cancel"])
    esc(settings, "Settings")
    click(main_menu("MenuTasks", "MenuBatch"))
    w = opened("the batch window", "Add many downloads")
    if w:
        set_text(w, "PatternBox", f"{BASE}/batch[1-3].bin")
        wait_until(lambda: usable(w, "StartButton"), 10)
        child(w, title="Numbered files (pattern)", control_type="TabItem").set_focus()     # the window's first control
        check_tabbing(step, "Batch window", ["Add to queue", "Add and start", "Cancel"])
        esc(w, "the batch window")
    click(main_menu("MenuTasks", "MenuGrabber"))
    w = opened("the site grabber", "Grab files from a site")
    if w:
        child(w, auto_id="UrlBox").set_focus()
        esc(w, "the site grabber")
    click(main_menu("MenuTasks", "MenuExtensionSetup"))
    w = opened("the extension setup", "Set up the browser extension")
    if w:
        esc(w, "the extension setup")
    row = wait_until(lambda: row_of("move4.bin"), 10)
    if step.expect(row, "a finished download is in the list"):
        row.click_input()
        send_keys("%{ENTER}")
        w = opened("Alt+Enter: Properties", title_re=r"^Properties")
        if w:
            check_tabbing(step, "Properties", ["OK", "Cancel"])
            esc(w, "Properties")
        row.click_input()
        send_keys("{DELETE}")
        box = find_top(cls_re=r"^#32770$", timeout=5)
        if step.expect(box, "Delete asks before removing a download"):
            send_keys("{ESC}")
            step.expect(gone(box, 5) and row_of("move4.bin") is not None, "Esc keeps it")


def grabber_project(step):
    name = "Walk_through project"
    click(main_menu("MenuTasks", "MenuGrabber"))
    win = step.require(find_top(title="Grab files from a site"), "the site grabber opens")
    set_text(win, "UrlBox", f"{PAGES}/files.html")
    click(child(win, title="Save as…", control_type="Button"))
    ask = step.require(other_window(title="Save grabber project"), "Save as… asks for a name")
    box = next(iter(ui(ask).wrapper_object().descendants(control_type="Edit")), None)
    step.require(box, "with a name box").iface_value.SetValue(name)
    shot("grabber-save-project", ask)
    send_keys("{ENTER}")
    step.expect(gone(ask), "Enter saves it")
    folder = os.path.join(DATA, "Grabber projects")
    step.expect(wait_until(lambda: files_under(folder, r"\.json$"), 5), f"the project is saved ({[os.path.basename(p) for p in files_under(folder, 'json')]})")
    click(child(win, auto_id="CloseButton"))
    gone(win)
    message_free()
    restart(step)
    main_menu("MenuTasks", "MenuBatch")
    step.require(find_anywhere(auto_id="GrabberProjectsMenu"), "Tasks › Grabber projects").click_input()
    entry = step.require(find_anywhere(title=name, control_type="MenuItem"), f"after a restart the menu has “{name}”")
    shot_popups("grabber-projects-menu", pid())
    click(entry)
    win = step.require(find_top(title_re=r"^Grab files from a site"), "clicking it opens the grabber")
    step.expect(wait_until(lambda: get_text(win, "UrlBox") == f"{PAGES}/files.html", 5), f"with the project's start page ({get_text(win, 'UrlBox')})")


# Every settings control: name -> what to do. Anything not listed: check boxes are toggled, lists take their next choice,
# text boxes must be listed in SETTING_TEXTS.
SETTING_CHOICES = {"Colours": "Dark", "When this queue is done": "Close Haul", "Download complete": "No sound", "Download failed": "No sound",
                   "Download added": "Windows sound", "All downloads finished": "Windows sound"}
SETTING_TEXTS = {"Amount": "321", "Minutes": "45", "Files smaller than (KB)": "77", "File types (e.g. jpg, gif)": "jpg, gif",
                 "Sites Haul never catches from": "example.com", "Name": "Renamed_queue", "Start at (e.g. 02:00)": "04:05",
                 "Stop at (empty = run until done)": "06:07", "Time (e.g. 03:00)": "05:06", "Its arguments": "[File] /quiet",
                 "Address": "127.0.0.1", "Port": "8099", "User name (if needed)": "someone", "Don't use the proxy for": "example.org",
                 "User agent": "Haul walkthrough"}
SETTINGS_BY_HAND = {"Use this program instead (optional)": "needs a real antivirus program", "Password": "secrets aren't shown again",
                    "Password (saved)": "secrets aren't shown again", "Program": "only for “Run a program”", "Arguments (optional)": "only for “Run a program”"}


def settings_controls(settings):
    """{(kind, name, nth): element} of the open tab, tables left out."""
    window = ui(settings).wrapper_object()
    skip = {tuple(e.element_info.runtime_id) for grid in window.descendants(control_type="DataGrid") for e in grid.descendants()}
    found = {}
    for kind in ("CheckBox", "RadioButton", "ComboBox", "Edit"):
        for e in window.descendants(control_type=kind):
            if tuple(e.element_info.runtime_id) in skip:
                continue
            if kind == "Edit" and e.element_info.class_name == "TextBox" and (e.element_info.automation_id or "").startswith("PART_"):
                continue
            n = 0
            while (kind, e.element_info.name, n) in found:
                n += 1
            found[(kind, e.element_info.name, n)] = e
    return found


def setting_value(key, e):
    try:
        if key[0] == "CheckBox":
            return e.get_toggle_state()
        if key[0] == "RadioButton":
            return bool(e.iface_selection_item.CurrentIsSelected)
        return e.selected_text() if key[0] == "ComboBox" else (e.iface_value.CurrentValue or "").replace("\r\n", "\n").strip()
    except Exception as ex:
        return f"({type(ex).__name__})"


def every_setting(step):
    """Changes every control of every tab, saves, restarts Haul and compares what Settings then shows."""
    use_profile("settings", os.path.join(work, "Settings downloads"))
    step.require(start_haul(), "Haul starts with fresh settings")
    second = os.path.join(work, "Settings downloads 2")
    os.makedirs(second, exist_ok=True)
    texts = dict(SETTING_TEXTS, **{"Download folder": second, "Temporary folder (optional)": os.path.join(work, "Unfinished here")})
    os.makedirs(texts["Temporary folder (optional)"], exist_ok=True)
    before_file = saved_settings()
    settings = open_settings()
    tabs = [t.element_info.automation_id[len("SettingsTab_"):] for t in ui(settings).wrapper_object().descendants(control_type="TabItem")]
    wanted, changed, by_hand = {}, 0, []

    def values(tab):
        settings_tab(settings, tab)
        return {k: setting_value(k, e) for k, e in settings_controls(settings).items()}
    for tab in tabs:
        was = values(tab)
        for key in was:
            kind, name, _ = key
            e = settings_controls(settings).get(key)
            if e is None:
                continue
            try:
                if name in SETTINGS_BY_HAND or (kind == "Edit" and name not in texts):
                    by_hand.append(f"{tab}: {name or kind} ({SETTINGS_BY_HAND.get(name, 'not known to this test')})")
                elif not e.is_enabled() and not (kind == "Edit" and tab == "network"):
                    by_hand.append(f"{tab}: {name} (switched off)")
                elif kind == "CheckBox":
                    e.toggle()
                elif kind == "RadioButton":
                    if name in ("Use this proxy:", "At a set time"):
                        e.iface_selection_item.Select()
                elif kind == "ComboBox":
                    options, now = e.texts(), e.selected_text()
                    pick = SETTING_CHOICES.get(name) or next((o for o in options if o != now and "…" not in o), None)
                    if pick:
                        e.select(pick)
                else:
                    e.iface_value.SetValue(texts[name])
            except Exception as ex:
                step.expect(False, f"{tab}: couldn't change {kind} “{name}”: {type(ex).__name__}: {ex}")
        time.sleep(0.3)
        wanted[tab] = values(tab)
        same = [f"{k[0]} {k[1]}" for k in was if wanted[tab].get(k) == was[k] and k[0] in ("CheckBox", "ComboBox", "Edit")]
        changed += len([k for k in was if wanted[tab].get(k) != was[k]])
        print(f"   {tab}: {len(was)} controls; unchanged: {same}", flush=True)
        shot(f"settings-changed-{tab}", settings)
    print("   not changed by this test: " + "; ".join(by_hand), flush=True)
    step.expect(changed >= 45, f"{changed} controls changed")
    click(child(settings, title="Save", control_type="Button"))
    box = find_top(cls_re=r"^#32770$", timeout=2)
    if box:
        step.require(False, f"Save works (Haul said: {message_box_text(box)})")
    step.require(gone(settings), "Save closes Settings")
    after_file = saved_settings()
    print("   settings.json: changed keys: " + ", ".join(sorted(k for k in after_file if after_file.get(k) != before_file.get(k))), flush=True)

    def run_key():
        r = subprocess.run(["reg", "query", r"HKCU\Software\Microsoft\Windows\CurrentVersion\Run"], capture_output=True, text=True, errors="replace")
        return [line.strip() for line in r.stdout.splitlines() if "haul" in line.lower()]
    step.expect(wait_until(run_key, 5), f"Start with Windows is registered: {run_key()}")
    restart(step)
    settings = open_settings()
    for tab in tabs:
        now = values(tab)
        different = [f"{k[1]}: set {v!r}, now {now.get(k)!r}" for k, v in wanted[tab].items() if now.get(k) != v]
        step.expect(not different, f"{tab}: everything is kept after a restart {different or ''}")
    settings_tab(settings, "general")
    key = next((e for (kind, name, _), e in settings_controls(settings).items() if name.startswith("Start Haul when Windows starts")), None)
    step.require(key, "the start-with-Windows box").toggle()
    click(child(settings, title="Save", control_type="Button"))
    step.expect(gone(settings) and wait_until(lambda: not run_key(), 5), "switching it off removes it from Windows again")


def extended_steps():
    run("First start with spaces and other alphabets in every folder", odd_first_start, needs_haul=False)
    run("The folder the Add dialog shows is the folder used", folder_shown)
    run("Pause and resume", pause_resume)
    run("Copy link and Redownload", copy_and_redownload)
    run("“File already exists”: skip, new name, overwrite", file_exists)
    run("A file that isn't there (404)", missing_file)
    run("Folders Haul can't save to", bad_folders)
    run("ZIP preview in the Add dialog", zip_preview)
    run("Importing a damaged list", damaged_list)
    run("Batch: the filter keeps unticked links unticked", batch_filter)
    run("Categories in the sidebar", categories)
    run("Named queue: start and stop only its own downloads", named_queue)
    run("Moving several downloads keeps their order", move_several)
    run("Sorting, columns and window size after a restart", sort_and_columns)
    run("Speed limiter from the menu", limiter_menu)
    run("Speed limiter from the tray", limiter_tray, functional=False)
    run("Exit while downloading, pause then exit, restart", exit_and_resume)
    run("Second launch shows the first Haul", second_launch)
    run("Keyboard: Tab order, Enter and Esc", keyboard)
    run("Grabber project saved and there after a restart", grabber_project)
    run("Scheduler starts and stops a queue on time", scheduler_runs)
    run("Every setting changed, saved and kept", every_setting)


# ---------------------------------------------------------------------------------------------------------------
# --steps layout: every window once, in light and in dark
# ---------------------------------------------------------------------------------------------------------------
def look_start(colours):
    def start(step):
        use_profile(f"look-{colours}", os.path.join(work, f"Look {colours}"), theme=colours, connections=1, adaptiveConnections=False, queues=QUEUES,
                    showCompleteDialog=True, extensionSetupShown=False)
        step.require(start_haul(), f"Haul starts in {colours} colours")
        setup = step.require(find_top(title="Set up the browser extension", timeout=30), "the extension setup window shows")
        wait_for_setup_check(step, setup)
        shot(f"{colours}-extension-setup", setup)
        shot(f"{colours}-main-empty", main_hwnd[0])
        click(child(setup, title="Done", control_type="Button"))
        gone(setup)
        clipboard(clear=True)
        cli("/d", f"{BASE}/small1.bin", "/n")
        box = step.require(find_top(title="Download complete", timeout=30), "the Download complete box shows")
        time.sleep(1)
        shot(f"{colours}-download-complete", box)
        click(button(box, "Close"))
        gone(box)
        cli("/d", f"{BASE}/no-such-file.bin", "/n")
        cli("/d", f"{SLOW}/slow1.bin", "/a", "/n")
        wait_until(lambda: state("no-such-file.bin") == "Failed", 30)
        time.sleep(0.5)
        shot(f"{colours}-main-with-downloads", main_hwnd[0])
    return start


def look_download_windows(colours):
    def look(step):
        clipboard(clear=True)
        add = open_add()
        time.sleep(0.5)
        shot(f"{colours}-add-empty", add)
        check_link(step, add, f"{BASE}/papers.zip")
        time.sleep(0.4)
        shot(f"{colours}-add-file", add)
        click(child(add, auto_id="ZipPreviewButton"))
        win = other_window(title_re=r"^Inside ")
        if step.expect(win, "ZIP preview opens"):
            time.sleep(1)
            shot(f"{colours}-zip-preview", win)
            user32.PostMessageW(win, WM_CLOSE, 0, 0)
            gone(win)
        set_text(add, "UrlBox", f"{BASE}/small1.bin")
        check_link(step, add, f"{BASE}/small1.bin")
        click(child(add, auto_id="StartButton"))
        ask = other_window(title="Haul", timeout=10)
        if step.expect(ask, "the “file already exists” box opens"):
            time.sleep(0.4)
            shot(f"{colours}-file-exists", ask)
            click(child(ask, title="Skip", control_type="Button"))
            gone(ask)
        message_free()
        add = open_add()
        set_text(add, "UrlBox", f"{PAGES}/video-manifest.html")
        click(child(add, auto_id="CheckButton"))
        if step.warn(wait_until(lambda: usable(add, "QualityBox") and selected_choice(add, "QualityBox"), 90), "the Add dialog with a video"):
            shot(f"{colours}-add-video", add)
        message_free()
        for name in ("small1.bin", "slow1.bin"):
            row_menu(step, name, "MenuItemProperties")
            props = other_window(title_re=r"^Properties")
            if step.expect(props, f"Properties of {name} opens"):
                time.sleep(0.5)
                shot(f"{colours}-properties-{name}", props)
                click(child(props, title="Cancel", control_type="Button"))
                gone(props)
        row_menu(step, "slow1.bin", "MenuRefresh")
        prompt = other_window(title="Refresh download address")
        if step.expect(prompt, "Refresh download address opens"):
            time.sleep(0.4)
            shot(f"{colours}-refresh-address", prompt)
            send_keys("{ESC}")
    return look


def look_task_windows(colours):
    def look(step):
        click(main_menu("MenuTasks", "MenuBatch"))
        win = step.require(find_top(title="Add many downloads"), "the batch window opens")
        set_text(win, "PatternBox", f"{BASE}/batch[1-3].bin")
        wait_until(lambda: usable(win, "StartButton"), 10)
        time.sleep(0.4)
        shot(f"{colours}-batch-pattern", win)
        click(child(win, title="Replace * with numbers or letters", control_type="RadioButton"))
        time.sleep(0.5)
        shot(f"{colours}-batch-wildcard", win)
        click(child(win, title="List of links", control_type="TabItem"))
        time.sleep(0.5)
        shot(f"{colours}-batch-list", win)
        message_free()
        click(main_menu("MenuTasks", "MenuGrabber"))
        win = step.require(find_top(title="Grab files from a site"), "the site grabber opens")
        set_text(win, "UrlBox", f"{PAGES}/files.html")
        time.sleep(0.4)
        shot(f"{colours}-grabber-1", win)
        click(child(win, title="Save as…", control_type="Button"))
        ask = other_window(title="Save grabber project")
        if step.expect(ask, "Save as… opens"):
            time.sleep(0.4)
            shot(f"{colours}-grabber-save", ask)
            send_keys("{ESC}")
            gone(ask)
        click(child(win, auto_id="NextButton"))
        child(win, auto_id="CustomExtBox").set_edit_text("bin")
        shot(f"{colours}-grabber-2", win)
        click(child(win, auto_id="NextButton"))
        if step.expect(wait_until(lambda: child(win, auto_id="NextButton", timeout=1).window_text() == "Add and start", 40), "the search finishes"):
            time.sleep(0.4)
            shot(f"{colours}-grabber-4", win)
        message_free()
        click(main_menu("MenuTasks", "MenuDropBox"))
        box = find_top(title="Haul drop box")
        if step.expect(box, "the drop box shows"):
            time.sleep(0.4)
            r = rect_of(box)
            shot(f"{colours}-drop-box", rect=(r[0] - 40, r[1] - 40, r[2] + 40, r[3] + 40))
            click(main_menu("MenuTasks", "MenuDropBox"))
            gone(box)
    return look


def look_settings(colours):
    def look(step):
        settings = open_settings()
        for tab in ui(settings).wrapper_object().descendants(control_type="TabItem"):
            name = tab.window_text()
            click(tab)
            time.sleep(0.5)
            shot(f"{colours}-settings-{name}", settings)
        settings_tab(settings, "logins")
        click(child(settings, title="Manage site logins…", control_type="Button"))
        logins = step.require(find_top(title="Site logins"), "Site logins opens")
        time.sleep(0.4)
        shot(f"{colours}-site-logins", logins)
        click(child(logins, title="Add…", control_type="Button"))
        editor = step.require(find_top(title="Add login"), "Add login opens")
        time.sleep(0.4)
        shot(f"{colours}-add-login", editor)
    return look


def look_when_done(colours):
    def look(step):
        add_link(step, f"{BASE}/move1.bin", queue="Close Haul after")
        win = wait_until(lambda: next((h for h, t, c in top_windows(pid()) if t == "Haul" and h != main_hwnd[0] and c.startswith("HwndWrapper")), None), 30)
        step.require(win, "when the queue is done, the 60-second countdown shows")
        time.sleep(0.5)
        shot(f"{colours}-when-done", win)
        click(child(win, title="Cancel", control_type="Button"))
        step.expect(gone(win), "Cancel closes it")
        time.sleep(1)
        step.expect(haul[0].poll() is None, "and Haul keeps running")
    return look


def layout_steps():
    for colours in ("light", "dark"):
        run(f"{colours.capitalize()}: start, main window, Download complete", look_start(colours), needs_haul=False)
        run(f"{colours.capitalize()}: Add, ZIP preview, file exists, Properties, refresh address", look_download_windows(colours))
        run(f"{colours.capitalize()}: batch, site grabber, drop box", look_task_windows(colours))
        run(f"{colours.capitalize()}: every Settings tab, site logins", look_settings(colours))
        run(f"{colours.capitalize()}: “queue is done” countdown", look_when_done(colours))


# ---------------------------------------------------------------------------------------------------------------
servers = []
try:
    print(f"Haul UI walkthrough: {args.setup}\nscreenshots: {OUT}", flush=True)
    if args.scale or args.steps != "default":
        run("Screen size and scaling", set_up_screen, needs_haul=False)
    else:
        try:
            set_up_screen(Step("screen", False))   # best effort, as always
        except (StepFailed, OSError) as e:
            print(f"   couldn't change the screen: {e}", flush=True)
    make_test_files()
    port = free_port()
    servers.append(subprocess.Popen([sys.executable, "-I", RANGESERVER, SERVED, "--port", str(port), "--per-conn", "1M"],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
    BASE = f"http://127.0.0.1:{port}"
    SLOW = BASE
    if args.steps != "default":
        slow_port = free_port()
        servers.append(subprocess.Popen([sys.executable, "-I", RANGESERVER, SERVED, "--port", str(slow_port), "--per-conn", "300K"],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
        SLOW = f"http://127.0.0.1:{slow_port}"
        if not wait_until(lambda: port_open(slow_port), 15):
            sys.exit("the slow test server did not start")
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
        if args.steps == "layout":
            layout_steps()
        elif args.steps == "extended":
            extended_steps()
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
    for put_back in restore_display:
        try:
            put_back()
        except Exception as e:
            print(f"(couldn't put the screen back: {e})")

failed = [r for r in results if r[2] == "FAIL"]
if failed or error_dialog_seen:
    crash_info("end of the walkthrough: " + ", ".join([r[1] for r in failed] + error_dialog_seen)[:300])

lines = ["# Haul UI walkthrough", "", f"Setup: `{os.path.basename(args.setup)}`; steps: {args.steps}; layout problems: "
         + ("fail" if args.strict_layout else "warn only"), ""] + [f"- {n}" for n in screen_notes] + ["",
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
