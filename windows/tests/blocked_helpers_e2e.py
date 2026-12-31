"""Really block Haul's helper programs with Windows' app control, one at a time, and check that Haul says so.

usage (administrator, on a throwaway PC such as a GitHub runner):
  python -I blocked_helpers_e2e.py PATH\\TO\\Haul-Setup-X.exe PATH\\TO\\rangeserver.py [--disposable-pc] [--require-policy]

How it blocks: an App Control for Business policy made from Microsoft's AllowAll example plus "deny this file's hash",
switched on with CiTool (no restart; Windows 11 22H2+ or Server 2025) and removed at the end. Smart App Control is built
on the same Windows component, but this is NOT Smart App Control itself: its cloud verdicts can't be tested on a server.
If Windows doesn't enforce the policy, the test falls back to an NTFS "deny execute" permission, says so on every line
("ACL"), and then only proves the "access denied" message. --require-policy makes that fallback a failure.

Cases: yt-dlp, ffmpeg, ffprobe, qjs; yt-dlp's own python3xx.dll (unpacked to %TEMP% by the one-file yt-dlp.exe, or in
_internal next to the unpacked one); and helpers removed, as by an antivirus. For each:
  - haul-cli --check-helpers names the file and the cause, and only that one
  - a normal file download still works; a video gives the plain message (or still works, where the helper isn't needed)
  - the installed Haul.exe writes the problem to helpers.json, keeps running, and logs no error
Then, for information only, what happens if Haul.Core.dll itself is blocked.
Prints PASS/FAIL/INFO lines and exits non-zero if anything failed.
"""
import argparse, ctypes, glob, hashlib, json, os, re, shutil, socket, stat, subprocess, sys, tempfile, time

ap = argparse.ArgumentParser()
ap.add_argument("setup")
ap.add_argument("rangeserver")
ap.add_argument("--disposable-pc", action="store_true", help="needed outside GitHub Actions: this changes the PC's app control")
ap.add_argument("--require-policy", action="store_true")
args = ap.parse_args()
if os.name != "nt":
    sys.exit("Windows only")
if os.environ.get("GITHUB_ACTIONS") != "true" and not args.disposable_pc:
    sys.exit("This test installs an app control policy. Run it only on a throwaway PC, with --disposable-pc.")
if not ctypes.windll.shell32.IsUserAnAdmin():
    sys.exit("Administrator rights needed (app control policy)")

SETUP, RANGESERVER = os.path.abspath(args.setup), os.path.abspath(args.rangeserver)
MEDIA = os.path.join(os.path.dirname(os.path.abspath(__file__)), "media")
HELPERS = ["yt-dlp", "ffmpeg", "ffprobe", "qjs"]
WINDIR = os.environ.get("SystemRoot", r"C:\Windows")
CITOOL = os.path.join(WINDIR, "System32", "CiTool.exe")
ALLOW_ALL = os.path.join(WINDIR, r"schemas\CodeIntegrity\ExamplePolicies\AllowAll.xml")
POLICY_ERRORS = {1260, 4551} | set(range(4556, 4560)) | set(range(4580, 4583))
CAUSES = {"policy": "BlockedByPolicy", "ACL": "AccessDenied", "removed": "Missing"}
work = tempfile.mkdtemp(prefix="haul-blocked-")
target = os.path.join(work, "Haul Install")
installed_tools = os.path.join(target, "tools")
own_copies = os.path.join(os.environ["LOCALAPPDATA"], "Haul", "bin")
failures = 0
active_policies = []


def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1
    return ok


def info(what):
    print("INFO " + what, flush=True)


def wait_for(cond, seconds, every=0.5):
    end = time.monotonic() + seconds
    while True:
        v = cond()
        if v or time.monotonic() > end:
            return v
        time.sleep(every)


def kill(proc):
    if proc.poll() is None:
        subprocess.run(["taskkill", "/PID", str(proc.pid), "/T", "/F"], capture_output=True)
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            pass


def sha(path):
    with open(path, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()


def program(tools, helper):
    """The helper's exe, wherever in the tools folder it is."""
    found = glob.glob(os.path.join(glob.escape(tools), "**", helper + ".exe"), recursive=True)
    if not found:
        raise RuntimeError(f"{helper}.exe not in {tools}")
    return min(found, key=len)


# Blocking -------------------------------------------------------------------------------------------------------

def powershell(script, timeout=300):
    # Windows PowerShell 5.1: the ConfigCI module belongs to it.
    r = subprocess.run([os.path.join(WINDIR, r"System32\WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile", "-NonInteractive",
                        "-ExecutionPolicy", "Bypass", "-Command", "$ErrorActionPreference='Stop'; " + script],
                       capture_output=True, text=True, errors="replace", timeout=timeout,
                       env={k: v for k, v in os.environ.items() if k.upper() != "PSMODULEPATH"})
    if r.returncode != 0:
        raise RuntimeError("PowerShell: " + (r.stderr or r.stdout).strip()[-1500:])
    return r.stdout


def quote(s):
    return "'" + s.replace("'", "''") + "'"


def citool(*arguments):
    r = subprocess.run([CITOOL, *arguments, "-json"], capture_output=True, text=True, errors="replace", timeout=120,
                       stdin=subprocess.DEVNULL)
    print(f"   CiTool {arguments[0]}: exit {r.returncode} {' '.join(r.stdout.split())[:300]}", flush=True)
    return r.returncode == 0


def allow_all():
    """Our own writable copy of Microsoft's example: Merge-CIPolicy opens its input for writing, and the original is protected."""
    copy = os.path.join(work, "AllowAll.xml")
    if not os.path.exists(copy):
        shutil.copyfile(ALLOW_ALL, copy)   # the contents only: neither its permissions nor "read-only"
        os.chmod(copy, stat.S_IREAD | stat.S_IWRITE)
    return copy


def deny(name, path):
    """Switches on "everything may run, except this file"."""
    base = allow_all()
    xml = os.path.join(work, f"deny-{name}.xml")
    powershell(
        f"$r = New-CIPolicyRule -DriverFilePath {quote(path)} -Level Hash -Deny; "
        f"Merge-CIPolicy -PolicyPaths {quote(base)} -OutputFilePath {quote(xml)} -Rules $r | Out-Null; "
        f"Set-CIPolicyIdInfo -FilePath {quote(xml)} -PolicyName {quote('Haul test: deny ' + name)} -ResetPolicyID | Out-Null; "
        # 0 = also for ordinary programs, 6 = the policy itself is unsigned, 11 = leave scripts alone, 16 = no restart; not 3 = only audit
        f"foreach ($o in 0, 6, 11, 16) {{ Set-RuleOption -FilePath {quote(xml)} -Option $o }}; "
        f"Set-RuleOption -FilePath {quote(xml)} -Option 3 -Delete", timeout=900)   # the first use of these commands on a new PC can take minutes
    with open(xml, encoding="utf-8-sig") as f:
        policy = re.search(r"<PolicyID>(\{[0-9A-Fa-f-]+\})</PolicyID>", f.read())
    if policy is None:
        raise RuntimeError("the policy file has no PolicyID")
    policy = policy.group(1)
    cip = os.path.join(work, policy + ".cip")
    powershell(f"ConvertFrom-CIPolicy -XmlFilePath {quote(xml)} -BinaryFilePath {quote(cip)} | Out-Null")
    active_policies.append(policy)
    if not citool("--update-policy", cip):
        raise RuntimeError("CiTool refused the policy")


def allow_again():
    for policy in list(active_policies):
        try:
            if citool("--remove-policy", policy):
                active_policies.remove(policy)
        except (OSError, subprocess.TimeoutExpired) as e:
            print(f"   removing {policy}: {e}", flush=True)


def start_error(path, arguments):
    """Starts a program directly: Windows' error code, or None if it ran."""
    try:
        subprocess.run([path, *arguments], capture_output=True, stdin=subprocess.DEVNULL, timeout=120)
        return None
    except OSError as e:
        return e.winerror


HARMLESS = {"yt-dlp": ["--ignore-config", "--version"], "ffmpeg": ["-version"], "ffprobe": ["-version"], "qjs": ["-e", "0"]}


def fresh_tools(name):
    """A new copy for each case, so nothing Windows remembers about a file that ran before gets in the way."""
    folder = os.path.join(work, "tools-" + name)
    shutil.rmtree(folder, ignore_errors=True)
    shutil.copytree(installed_tools, folder)
    return folder


def block(helper):
    """Returns (tools folder, "policy" or "ACL"), after proving that Windows really refuses the program."""
    try:
        deny(helper, program(installed_tools, helper))
        for attempt in range(6):
            tools = fresh_tools(f"{helper}-{attempt}")
            code = start_error(program(tools, helper), HARMLESS[helper])
            if code in POLICY_ERRORS:
                info(f"{helper}: Windows refuses to start it, error {code} (App Control policy)")
                return tools, "policy"
            time.sleep(3)
        why = f"the policy is on but {helper} still starts (last error {code})"
    except (RuntimeError, OSError, subprocess.TimeoutExpired) as e:
        why = str(e)
    allow_again()
    print(f"WARNING app control didn't block {helper}: {why}\n        Using an NTFS deny-execute permission instead: "
          "this is NOT an app control block.", flush=True)
    if args.require_policy:
        check(False, f"{helper}: App Control policy enforced")
    tools = fresh_tools(helper + "-acl")
    path = program(tools, helper)
    subprocess.run(["icacls", path, "/deny", "*S-1-1-0:(X)"], check=True, capture_output=True)
    code = start_error(path, HARMLESS[helper])
    check(code == 5, f"{helper}: ACL block works (error {code})")
    return tools, "ACL"


def internal(tools):
    folder = os.path.join(os.path.dirname(program(tools, "yt-dlp")), "_internal")
    return folder if os.path.isdir(folder) else None


def python_dll():
    """yt-dlp's python3xx.dll: from _internal, or a copy of the one that the one-file yt-dlp unpacks. For that it runs
    against a server that never answers, with a private TEMP."""
    def pick(folder):
        found = [p for p in glob.glob(os.path.join(glob.escape(folder), "**", "python3*.dll"), recursive=True)
                 if re.fullmatch(r"python3\d+\.dll", os.path.basename(p))]
        return shutil.copy2(found[0], work) if found else None
    if folder := internal(installed_tools):
        info(f"yt-dlp is the unpacked kind ({sum(len(fs) for _, _, fs in os.walk(folder))} files in _internal)")
        return pick(folder)
    temp = os.path.join(work, "unpack")
    os.makedirs(temp)
    with socket.socket() as silent:
        silent.bind(("127.0.0.1", 0))
        silent.listen(5)
        silent.settimeout(120)
        proc = subprocess.Popen([program(installed_tools, "yt-dlp"), "--ignore-config", "--proxy", "", "--socket-timeout", "300",
                                 f"http://127.0.0.1:{silent.getsockname()[1]}/x"], env=dict(os.environ, TEMP=temp, TMP=temp),
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL)
        try:
            connection, _ = silent.accept()   # it asks for the page: everything is loaded
            info(f"yt-dlp is the one-file kind and unpacked {sum(len(fs) for _, _, fs in os.walk(temp))} files")
            dll = pick(temp)
            connection.close()
            return dll
        except TimeoutError:
            return None
        finally:
            kill(proc)


# Haul -----------------------------------------------------------------------------------------------------------

def haul_env(tools, data=None):
    env = dict(os.environ, HAUL_TOOLS_DIR=tools, HAUL_BUNDLED_ONLY="1", DOTNET_ROOT=r"C:\does-not-exist")
    if data:
        env["HAUL_DATA_DIR"] = data
    return env


def cli(tools, *arguments):
    return subprocess.run([os.path.join(target, "haul-cli.exe"), *arguments], capture_output=True, text=True, encoding="utf-8",
                          errors="replace", env=haul_env(tools), timeout=240, stdin=subprocess.DEVNULL)


def last(text):
    return " ".join(text.split())[-500:]


def test_case(case, helper, tools, how, base, part=None):
    cause = CAUSES[how]
    tag = f"{case} [{how}]"
    out = os.path.join(work, "out-" + case)
    os.makedirs(out)

    r = cli(tools, "--check-helpers")
    lines = {l.split()[0]: l for l in r.stdout.splitlines() if l.split() and l.split()[0] in HELPERS}
    print("   " + "\n   ".join(r.stdout.strip().splitlines()), flush=True)
    check(r.returncode == 1 and "PROBLEM" in lines.get(helper, "") and helper + ".exe" in lines.get(helper, ""),
          f"{tag}: --check-helpers names {helper}.exe")
    check(cause in lines.get(helper, ""), f"{tag}: cause is {cause}")
    if part:
        check(part in lines.get(helper, ""), f"{tag}: the message names {part}")
    check(all("works" in lines.get(h, "") for h in HELPERS if h != helper), f"{tag}: the other helpers work")

    r = cli(tools, "-q", "-d", out, f"{base}/normal.bin")
    saved = os.path.join(out, "normal.bin")
    check(r.returncode == 0 and os.path.exists(saved) and sha(saved) == sha(os.path.join(served, "normal.bin")),
          f"{tag}: a normal download still works")

    r = cli(tools, "-q", "-f", "360", "-d", out, f"{base}/test.mpd")
    if helper in ("yt-dlp", "ffmpeg"):
        check(r.returncode != 0 and helper + ".exe" in r.stderr and "Normal file downloads still work" in r.stderr,
              f"{tag}: a video says why it can't be downloaded: {last(r.stderr)}")
    else:
        check(r.returncode == 0 and os.path.exists(os.path.join(out, "test [360p].mp4")),
              f"{tag}: this video doesn't need {helper} and still downloads {last(r.stderr) if r.returncode else ''}")

    if how == "removed" and not part:
        return   # Haul.exe would copy the helper again from its tools folder, or can't: installer_smoke.py's business

    # The installed app: its own check at start-up writes helpers.json.
    data = os.path.join(work, "data-" + case)
    os.makedirs(data)
    with open(os.path.join(data, "settings.json"), "w", encoding="utf-8") as f:
        json.dump({"downloadFolder": out, "askBeforeBrowserDownloads": False, "watchClipboard": False,
                   "extensionSetupShown": True, "startWithWindows": False}, f)
    app = subprocess.Popen([os.path.join(target, "Haul.exe")], env=haul_env(tools, data))
    try:
        def state():
            try:
                with open(os.path.join(data, "helpers.json"), encoding="utf-8") as f:
                    s = {x["name"]: x for x in json.load(f)}
                return s if len(s) == len(HELPERS) else None
            except (OSError, ValueError, KeyError):
                return None
        s = wait_for(state, 120) or {}
        problem = s.get(helper, {}).get("problem") or {}
        check(problem.get("cause", "").lower() == cause.lower() and helper + ".exe" in problem.get("message", ""),
              f"{tag}: the app's helpers.json has it: {problem.get('message')}")
        check(bool(s) and all(s[h]["state"] == "working" for h in HELPERS if h != helper), f"{tag}: the app finds the other helpers working")
        check(app.poll() is None, f"{tag}: the app keeps running")
        errors = os.path.join(data, "errors.log")
        if not check(not os.path.exists(errors), f"{tag}: no errors.log"):
            with open(errors, encoding="utf-8", errors="replace") as f:
                print(f.read()[-3000:])
    finally:
        kill(app)


served = os.path.join(work, "served")
shutil.copytree(MEDIA, served)
with open(os.path.join(served, "normal.bin"), "wb") as f:
    f.write(os.urandom(3_000_000))
server = None
try:
    code = subprocess.run(f'"{SETUP}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR="{target}"', timeout=600).returncode
    if not check(code == 0 and os.path.exists(os.path.join(target, "haul-cli.exe")), f"Haul installed (exit code {code})"):
        sys.exit(1)
    info(f"Windows {sys.getwindowsversion().build}, CiTool {'found' if os.path.exists(CITOOL) else 'MISSING'}, "
         f"AllowAll.xml {'found' if os.path.exists(ALLOW_ALL) else 'MISSING'}")

    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    server = subprocess.Popen([sys.executable, "-I", RANGESERVER, served, "--port", str(port)],
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    base = f"http://127.0.0.1:{port}"

    def listening():
        try:
            socket.create_connection(("127.0.0.1", port), timeout=0.3).close()
            return True
        except OSError:
            return False
    check(bool(wait_for(listening, 20)), "test server started")

    r = cli(fresh_tools("before"), "--check-helpers")
    check(r.returncode == 0, f"nothing blocked: every helper works {last(r.stdout) if r.returncode else ''}")

    for h in HELPERS:
        tools, how = block(h)
        test_case(h, h, tools, how, base)
        allow_again()

    # A part of yt-dlp: the program starts, then can't load its own Python.
    dll = python_dll()
    if check(dll is not None, "found yt-dlp's python DLL"):
        name = os.path.basename(dll)
        try:
            deny("python", dll)

            def refused():
                global part_tools
                part_tools = fresh_tools("part")
                r = subprocess.run([program(part_tools, "yt-dlp"), *HARMLESS["yt-dlp"]], capture_output=True, text=True,
                                   errors="replace", stdin=subprocess.DEVNULL, timeout=120)
                return (r.returncode, r.stderr) if r.returncode != 0 else None
            real = wait_for(refused, 25, 3)
            if real:
                info(f"what yt-dlp itself says when {name} is blocked (exit {real[0]}): {last(real[1])}")
                test_case("yt-dlp-part", "yt-dlp", part_tools, "policy", base, part=name)
            else:
                check(not args.require_policy, f"app control didn't block {name}: case SKIPPED, nothing proven about it")
        except (RuntimeError, OSError, subprocess.TimeoutExpired) as e:
            check(not args.require_policy, f"app control not available: case {name} SKIPPED, nothing proven about it ({e})")
        allow_again()
        # The unpacked kind: the same file removed, as an antivirus does.
        tools = fresh_tools("part-removed")
        if folder := internal(tools):
            os.remove(glob.glob(os.path.join(glob.escape(folder), "**", name), recursive=True)[0])
            test_case("yt-dlp-part-removed", "yt-dlp", tools, "removed", base, part=name)

    # A whole helper removed: from the installation and from Haul's own copies, or Haul would rightly use those.
    aside = []
    try:
        tools = fresh_tools("removed")
        for folder in (tools, installed_tools, own_copies):
            for path in glob.glob(os.path.join(glob.escape(folder), "ffmpeg.exe")):
                os.rename(path, path + ".aside")
                aside.append(path)
        test_case("ffmpeg-removed", "ffmpeg", tools, "removed", base)
    finally:
        for path in aside:
            os.rename(path + ".aside", path)

    # For information: Haul's own library blocked. No code of ours can run then, so nothing is required of it.
    try:
        deny("core", os.path.join(target, "Haul.Core.dll"))
        copy = os.path.join(work, "Haul Copy")
        shutil.copytree(target, copy)
        r = subprocess.run([os.path.join(copy, "haul-cli.exe"), "--version"], capture_output=True, text=True, errors="replace",
                           timeout=120, stdin=subprocess.DEVNULL)
        info(f"Haul.Core.dll blocked: haul-cli.exe exit {r.returncode & 0xFFFFFFFF:#x}: {last(r.stdout + r.stderr)}")
        app = subprocess.Popen([os.path.join(copy, "Haul.exe")], env=haul_env(installed_tools, os.path.join(work, "data-core")))
        ended = wait_for(lambda: app.poll() is not None, 30)
        info("Haul.Core.dll blocked: Haul.exe " + (f"ends with {app.returncode & 0xFFFFFFFF:#x}" if ended else "is still running after 30 s"))
        kill(app)
    except (RuntimeError, OSError, subprocess.TimeoutExpired) as e:
        info(f"Haul.Core.dll case not run: {e}")
finally:
    allow_again()
    check(not active_policies, f"test policies removed {active_policies or ''}")
    try:
        if os.path.exists(os.path.join(target, "haul-cli.exe")):
            r = cli(fresh_tools("after"), "--check-helpers")
            check(r.returncode == 0, f"afterwards every helper works again {last(r.stdout) if r.returncode else ''}")
        if server is not None:
            server.kill()
        unins = os.path.join(target, "unins000.exe")
        if os.path.exists(unins):
            subprocess.run(f'"{unins}" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART', timeout=300)
    except (OSError, subprocess.TimeoutExpired) as e:
        check(False, f"clean-up: {e}")

print(f"{failures} failure(s)")
sys.exit(1 if failures else 0)
