"""Install Haul-Setup-*.exe on a real Windows PC (silently, per user), test the installed Haul, upgrade, uninstall.

usage: python -I installer_smoke.py PATH\\TO\\Haul-Setup-X.exe PATH\\TO\\rangeserver.py [--version 0.1.0] [--arch x86]

  --arch x86|x64|arm64   install that build (setup's /HAULARCH= test switch) instead of the PC's own; CI uses it to
                         test the 32-bit build on a 64-bit machine
  --version V            expected version (uninstall entry and the app's /ping)

Checks:
  1. silent install into a folder with a space in its name; the build matches the PC (PE machine of Haul.exe,
     haul-cli.exe and every helper), files, Start menu shortcut, haul:// link, uninstall entry
  2. tests/app_smoke.py against the installed Haul.exe
  3. the installed haul-cli.exe: tests/media_e2e.py with the installed tools folder, and a video page lookup with
     nothing but the install folder (no HAUL_TOOLS_DIR, no %LOCALAPPDATA%\\Haul\\bin, no PATH)
  4. upgrade: installing again while Haul runs closes it and succeeds; Haul starts again afterwards
  5. silent uninstall while Haul runs: files, shortcut, haul://, start-with-Windows and uninstall entry removed;
     settings in %LOCALAPPDATA%\\Haul kept
  6. (CI only, it deletes %LOCALAPPDATA%\\Haul) install + uninstall /REMOVEUSERDATA removes the settings too
Prints PASS/FAIL lines and exits non-zero if anything failed.
"""
import argparse, ctypes, json, os, shutil, socket, subprocess, sys, tempfile, time, urllib.error, urllib.request
import winreg
from ctypes import wintypes

ap = argparse.ArgumentParser()
ap.add_argument("setup")
ap.add_argument("rangeserver")
ap.add_argument("--version", default=None)
ap.add_argument("--arch", choices=["x86", "x64", "arm64"], default=None)
args = ap.parse_args()

SETUP = os.path.abspath(args.setup)
RANGESERVER = os.path.abspath(args.rangeserver)
TESTS = os.path.dirname(os.path.abspath(__file__))
LOCAL = os.environ["LOCALAPPDATA"]
DATA = os.path.join(LOCAL, "Haul")
SHORTCUT = os.path.join(os.environ["APPDATA"], r"Microsoft\Windows\Start Menu\Programs\Haul.lnk")
RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
UNINSTALL_KEY = r"Software\Microsoft\Windows\CurrentVersion\Uninstall"
MACHINES = {0x8664: "x64", 0xAA64: "arm64", 0x014C: "x86"}
failures = 0


def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1
    return ok


def native_arch():
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.GetCurrentProcess.restype = wintypes.HANDLE
    fn = getattr(k32, "IsWow64Process2", None)
    if fn is not None:
        fn.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.USHORT), ctypes.POINTER(wintypes.USHORT)]
        process, native = wintypes.USHORT(), wintypes.USHORT()
        if fn(k32.GetCurrentProcess(), ctypes.byref(process), ctypes.byref(native)):
            return MACHINES.get(native.value, hex(native.value))
    return {"AMD64": "x64", "ARM64": "arm64", "X86": "x86"}.get(
        os.environ.get("PROCESSOR_ARCHITEW6432") or os.environ.get("PROCESSOR_ARCHITECTURE", ""), "?")


def pe_arch(path):
    with open(path, "rb") as f:
        head = f.read(4096)
    if head[:2] != b"MZ":
        return "not a program"
    off = int.from_bytes(head[0x3C:0x40], "little")
    with open(path, "rb") as f:
        f.seek(off)
        sig = f.read(6)
    if sig[:4] != b"PE\0\0":
        return "not a program"
    m = int.from_bytes(sig[4:6], "little")
    return MACHINES.get(m, hex(m))


def reg_value(path, name=""):
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, path) as k:
            return winreg.QueryValueEx(k, name)[0]
    except OSError:
        return None


def uninstall_entry():
    """(key name, DisplayVersion) of Haul's per-user uninstall entry, or None."""
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, UNINSTALL_KEY) as k:
            i = 0
            while True:
                try:
                    name = winreg.EnumKey(k, i)
                except OSError:
                    return None
                i += 1
                if reg_value(rf"{UNINSTALL_KEY}\{name}", "DisplayName") == "Haul":
                    return name, reg_value(rf"{UNINSTALL_KEY}\{name}", "DisplayVersion")
    except OSError:
        return None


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


def key_exists(path):
    try:
        winreg.CloseKey(winreg.OpenKey(winreg.HKEY_CURRENT_USER, path))
        return True
    except OSError:
        return False


def wait_for(cond, seconds):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        v = cond()
        if v:
            return v
        time.sleep(0.5)
    return None


def ping():
    req = urllib.request.Request("http://127.0.0.1:17823/ping", method="POST", data=b"{}",
                                 headers={"Content-Type": "application/json", "Origin": "chrome-extension://haul-test"})
    try:
        with urllib.request.urlopen(req, timeout=3) as r:
            return r.read().decode() if r.status == 200 else None
    except (OSError, urllib.error.HTTPError):
        return None


def show_log(log):
    if os.path.exists(log):
        with open(log, encoding="utf-8", errors="replace") as f:
            print("---- " + os.path.basename(log) + " (end) ----\n" + f.read()[-5000:], flush=True)


def run_setup(target, log, extra=""):
    # One command line string: Inno Setup expects /DIR="C:\a b" (Python would quote the whole switch).
    cmd = f'"{SETUP}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR="{target}" /LOG="{log}"'
    if args.arch:
        cmd += f" /HAULARCH={args.arch}"
    if extra:
        cmd += " " + extra
    t0 = time.monotonic()
    code = subprocess.run(cmd, timeout=600).returncode
    print(f"   setup exit code {code} after {time.monotonic() - t0:.1f} s", flush=True)
    if code != 0:
        show_log(log)
    return code


def show_processes():
    # Which Haul-related programs are still running, and from where.
    out = subprocess.run(["powershell", "-NoProfile", "-Command",
                          "Get-CimInstance Win32_Process | Where-Object { $_.Name -match 'haul|yt-dlp|ffmpeg|ffprobe|qjs|unins' } | "
                          "Format-Table ProcessId,Name,ExecutablePath -AutoSize | Out-String -Width 300"],
                         capture_output=True, text=True).stdout
    print("   running now:\n" + "\n".join("     " + l for l in out.splitlines() if l.strip()), flush=True)


def run_uninstall(target, log, extra=""):
    unins = os.path.join(target, "unins000.exe")
    if not os.path.exists(unins):
        return check(False, "uninstaller unins000.exe exists")
    code = subprocess.run(f'"{unins}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="{log}" {extra}',
                          timeout=600).returncode
    # The uninstaller hands over to a copy of itself in %TEMP% and removes unins000.exe *before* its last cleanup
    # steps, so wait until its log says it is completely finished.
    def finished():
        try:
            with open(log, encoding="utf-8", errors="replace") as f:
                return "Log closed." in f.read()
        except OSError:
            return False
    gone = wait_for(lambda: not os.path.exists(unins) and finished(), 120)
    check(code == 0 and bool(gone), f"silent uninstall finished (exit code {code})")
    if code != 0 or not gone:
        show_log(log)


def start_haul(exe, data, start_with_windows=False):
    os.makedirs(data, exist_ok=True)
    with open(os.path.join(data, "settings.json"), "w", encoding="utf-8") as f:
        json.dump({"downloadFolder": data, "askBeforeBrowserDownloads": False, "watchClipboard": False,
                   "extensionSetupShown": True, "startWithWindows": start_with_windows}, f)
    proc = subprocess.Popen([exe], env=dict(os.environ, HAUL_DATA_DIR=data, DOTNET_ROOT=r"C:\does-not-exist"))
    pong = wait_for(ping, 60)
    return proc, pong


def stop(proc):
    if proc.poll() is None:
        subprocess.run(["taskkill", "/PID", str(proc.pid), "/T", "/F"], capture_output=True)
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass


native = native_arch()
expected = args.arch or ("x86" if native not in ("x64", "arm64") else native)
print(f"PC: {native}; expecting the {expected} build; setup {SETUP} ({os.path.getsize(SETUP) / 1e6:.1f} MB)", flush=True)

work = tempfile.mkdtemp(prefix="haul-setup-")
target = os.path.join(work, "Haul Install")
logs = os.path.join(work, "logs")
os.makedirs(logs)
haul_exe, cli_exe = os.path.join(target, "Haul.exe"), os.path.join(target, "haul-cli.exe")
tools = os.path.join(target, "tools")
clean_env = dict(os.environ, DOTNET_ROOT=r"C:\does-not-exist")

# 1. Install -----------------------------------------------------------------------------------------------------
check(run_setup(target, os.path.join(logs, "install.log")) == 0, "silent per-user install succeeded")
helpers = [r"yt-dlp\yt-dlp.exe", "qjs.exe", "ffmpeg.exe", "ffprobe.exe"]
for rel in ["Haul.exe", "haul-cli.exe", "unins000.exe", "LICENSES.txt", r"BrowserExtension\manifest.json",
            r"tools\yt-dlp\VERSION.txt", r"tools\yt-dlp\_internal\base_library.zip", r"tools\LICENSE-ffmpeg.txt", r"tools\LICENSE-lame.txt", r"tools\LICENSE-quickjs.txt", r"tools\BUILDINFO.txt"] \
        + [rf"tools\{h}" for h in helpers]:
    check(os.path.isfile(os.path.join(target, rel)), f"installed {rel}")
for rel in ["Haul.exe", "haul-cli.exe"] + [rf"tools\{h}" for h in helpers]:
    path = os.path.join(target, rel)
    if os.path.isfile(path):
        got = pe_arch(path)
        check(got == expected, f"{rel} is the {got} build (want {expected})")
check(os.path.isfile(SHORTCUT), "Start menu shortcut")
check(not os.path.exists(os.path.join(os.environ["USERPROFILE"], "Desktop", "Haul.lnk")), "no desktop icon unless asked")
command = reg_value(r"Software\Classes\haul\shell\open\command") or ""
check(haul_exe.lower() in command.lower(), f"haul:// links open the installed Haul ({command})")
entry = uninstall_entry()
check(entry is not None and (args.version is None or entry[1] == args.version), f"uninstall entry in Settings > Apps {entry}")

# 2. The installed app -------------------------------------------------------------------------------------------
r = subprocess.run([sys.executable, "-I", os.path.join(TESTS, "app_smoke.py"), haul_exe, RANGESERVER], env=clean_env)
check(r.returncode == 0, "app_smoke.py passes with the installed Haul.exe")

# 3. The installed command-line tool and helpers -----------------------------------------------------------------
r = subprocess.run([sys.executable, "-I", os.path.join(TESTS, "media_e2e.py"), cli_exe, RANGESERVER, tools], env=clean_env)
check(r.returncode == 0, "media_e2e.py passes with the installed haul-cli.exe and tools folder")

# Only the install folder: haul-cli.exe must find tools\ next to itself.
shutil.rmtree(os.path.join(DATA, "bin"), ignore_errors=True)   # Haul's own copy of the helpers (recreated on start)
port = free_port()
server = subprocess.Popen([sys.executable, "-I", RANGESERVER, os.path.join(TESTS, "media"), "--port", str(port)],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
try:
    check(bool(wait_for(lambda: port_open(port), 15)), "test server for the video page started")
    env = dict(clean_env, HAUL_BUNDLED_ONLY="1")
    env.pop("HAUL_TOOLS_DIR", None)
    env["PATH"] = os.environ.get("SystemRoot", r"C:\Windows") + r"\System32"
    r = subprocess.run([cli_exe, "--list", f"http://127.0.0.1:{port}/test.mpd"], capture_output=True, text=True,
                       encoding="utf-8", errors="replace", env=env, timeout=180)
    check(r.returncode == 0 and "360p" in r.stdout, "haul-cli.exe --list works with only the installed helpers")
    if r.returncode != 0:
        print(r.stdout[-2000:], r.stderr[-2000:])
finally:
    server.kill()

# 4. Upgrade while Haul runs -------------------------------------------------------------------------------------
app, pong = start_haul(haul_exe, os.path.join(work, "data-upgrade"))
check(pong is not None, f"installed Haul runs before the upgrade ({pong})")
if args.version:
    check(pong is not None and args.version in pong, f"it reports version {args.version}")
# What Haul 0.1.1 had: a slow one-file yt-dlp.exe in tools and a copy in bin. The upgrade must remove both.
old_files = [os.path.join(tools, "yt-dlp.exe"), os.path.join(DATA, "bin", "yt-dlp.exe")]
for path in old_files:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(b"MZ old one-file yt-dlp")
check(run_setup(target, os.path.join(logs, "upgrade.log")) == 0, "upgrade over a running Haul succeeded")
check(not any(os.path.exists(p) for p in old_files), "the old one-file yt-dlp.exe is gone after the upgrade")
check(wait_for(lambda: app.poll() is not None, 30) is not None, "the running Haul was closed for the upgrade")
stop(app)
check(os.path.isfile(haul_exe) and pe_arch(haul_exe) == expected, "Haul.exe still installed after the upgrade")
check(os.path.isfile(os.path.join(tools, "yt-dlp", "yt-dlp.exe")), "helpers still installed after the upgrade")
app, pong = start_haul(haul_exe, os.path.join(work, "data-after"))
check(pong is not None, "Haul starts after the upgrade")
stop(app)

# 5. Uninstall while Haul runs; user data kept -------------------------------------------------------------------
os.makedirs(DATA, exist_ok=True)
keep = os.path.join(DATA, "installer-smoke-keep.txt")
with open(keep, "w") as f:
    f.write("pretend settings")
app, pong = start_haul(haul_exe, os.path.join(work, "data-uninstall"), start_with_windows=True)
check(pong is not None, "Haul runs before uninstall")
run_key = wait_for(lambda: reg_value(RUN_KEY, "Haul"), 15)
check(bool(run_key) and haul_exe.lower() in run_key.lower(), f"Haul wrote its start-with-Windows entry ({run_key})")
run_uninstall(target, os.path.join(logs, "uninstall.log"))
check(wait_for(lambda: app.poll() is not None, 30) is not None, "uninstall closed the running Haul")
stop(app)
left = [os.path.join(d, f) for d, _, fs in os.walk(target) for f in fs] if os.path.exists(target) else []
check(not os.path.exists(target), f"install folder removed (left: {left[:10]})")
check(not os.path.exists(SHORTCUT), "Start menu shortcut removed")
check(not key_exists(r"Software\Classes\haul"), "haul:// link registration removed")
if not check(reg_value(RUN_KEY, "Haul") is None, "start-with-Windows entry removed"):
    print(f"   Run entry now: {reg_value(RUN_KEY, 'Haul')}", flush=True)
    time.sleep(5)
    print(f"   Run entry 5 s later: {reg_value(RUN_KEY, 'Haul')}", flush=True)
    show_processes()
    show_log(os.path.join(logs, "uninstall.log"))
check(uninstall_entry() is None, "uninstall entry removed")
check(os.path.isfile(keep), r"settings in %LOCALAPPDATA%\Haul kept")
print(f"   (%LOCALAPPDATA%\\Haul here is {DATA})", flush=True)
if not check(not os.path.exists(os.path.join(DATA, "bin")), r"helper copies in %LOCALAPPDATA%\Haul\bin removed"):
    bin_dir = os.path.join(DATA, "bin")
    print(f"   now {time.strftime('%H:%M:%S')}; left in {bin_dir}:", flush=True)
    for name in sorted(os.listdir(bin_dir)):
        st = os.stat(os.path.join(bin_dir, name))
        print(f"     {name}: created {time.strftime('%H:%M:%S', time.localtime(st.st_ctime))}, "
              f"modified {time.strftime('%H:%M:%S', time.localtime(st.st_mtime))}, {st.st_size} bytes", flush=True)
    show_processes()
    show_log(os.path.join(logs, "uninstall.log"))

# 6. Uninstall with "also remove my settings" (CI only: it deletes the real %LOCALAPPDATA%\Haul) -------------------
if os.environ.get("GITHUB_ACTIONS") == "true":
    check(run_setup(target, os.path.join(logs, "install2.log")) == 0, "second install succeeded")
    run_uninstall(target, os.path.join(logs, "uninstall2.log"), "/REMOVEUSERDATA")
    check(not os.path.exists(DATA), r"/REMOVEUSERDATA also removed %LOCALAPPDATA%\Haul")
else:
    try:
        os.remove(keep)
    except OSError:
        pass
    print("SKIP remove-settings uninstall (only on CI, it would delete this PC's Haul settings)")

print(f"{failures} failure(s)")
sys.exit(1 if failures else 0)
