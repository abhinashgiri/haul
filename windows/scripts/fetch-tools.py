"""Downloads the helper programs Haul for Windows bundles, refusing any file whose sha256 doesn't match.

usage: python -I windows/scripts/fetch-tools.py [--built DIR] [x64|arm64|x86 ...]     (default: all three)

Fills windows/vendor/win-ARCH/ with yt-dlp/ (yt-dlp.exe + _internal, unpacked: the one-file yt-dlp.exe unpacks itself
on every start, which is slow), qjs.exe, ffmpeg.exe and ffprobe.exe (+ licence texts).
--built DIR: take ffmpeg/ffprobe (all) and qjs (ARM64, which has no official build) from our own builds,
DIR/win-ARCH/ (or DIR/tools-win-ARCH/) as made by build-tools.sh (checked against its SHA256SUMS). That is what ships. Without it,
the pinned BtbN ffmpeg below is used (development only; the 32-bit package then gets the x64 ffmpeg).
Downloads are kept in windows/vendor/downloads/ so a second run needs no network.
Every pin below was checked on 2026-12-10/11 (yt-dlp: 2026-12-31) against the publisher's own checksums.
"""
import hashlib, os, shutil, sys, urllib.request, zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
VENDOR = os.path.join(ROOT, "vendor")
CACHE = os.path.join(VENDOR, "downloads")

YTDLP_VERSION = "2026.12.12"
YTDLP = f"https://github.com/yt-dlp/yt-dlp/releases/download/{YTDLP_VERSION}/"
QJS = "https://github.com/quickjs-ng/quickjs/releases/download/v0.18.0/"
# Prototype ffmpeg (BtbN, pinned autobuild, LGPL). To be replaced by our own minimal build, which will also
# give the 32-bit package its own ffmpeg. Never use BtbN's "latest": its files change daily.
BTBN = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-09-12-43/"

FILES = {
    f"yt-dlp_win-{YTDLP_VERSION}.zip": (YTDLP + "yt-dlp_win.zip", "838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7"),
    f"yt-dlp_win_arm64-{YTDLP_VERSION}.zip": (YTDLP + "yt-dlp_win_arm64.zip", "90c1380673d50cf1e5d864328e04036c2199d08ea4205a165ddb386fa9364e1f"),
    f"yt-dlp_win_x86-{YTDLP_VERSION}.zip": (YTDLP + "yt-dlp_win_x86.zip", "20159f662f2f3b7a3d5571df665a67bb3364aef3a356874d83cb218e93671c2d"),
    "qjs-windows-x86_64.exe": (QJS + "qjs-windows-x86_64.exe", "ff03398d74ea6e6bd3a8e58058f7003225abcac229d7d57775b7aaae812a49c7"),
    "qjs-windows-x86.exe": (QJS + "qjs-windows-x86.exe", "79aa85a8208596dc04333e99726c254d43b9e814803f2100ea593341f2c95b0e"),
    "ffmpeg-win64.zip": (BTBN + "ffmpeg-n8.1.4-6-gb017be31ff-win64-lgpl-8.1.zip",
                         "4969ec834ae09d175e339f8fa08c8a22ef789016a949c05dfaee7182d4d286e7"),
    "ffmpeg-winarm64.zip": (BTBN + "ffmpeg-n8.1.4-6-gb017be31ff-winarm64-lgpl-8.1.zip",
                            "ab2760a8ec51d96cc008cd5caaaae9b109e6c8a812db4db33a25efc5d8025b40"),
}

# What goes into each package. QuickJS has no Windows ARM64 build: the x64 one runs through Windows' emulation.
ARCHES = {
    "x64": {"yt-dlp": f"yt-dlp_win-{YTDLP_VERSION}.zip", "qjs.exe": "qjs-windows-x86_64.exe", "ffmpeg": "ffmpeg-win64.zip"},
    "arm64": {"yt-dlp": f"yt-dlp_win_arm64-{YTDLP_VERSION}.zip", "qjs.exe": "qjs-windows-x86_64.exe", "ffmpeg": "ffmpeg-winarm64.zip"},
    # TEMPORARY: x64 ffmpeg until our own build has a 32-bit one (tests run on 64-bit Windows, so it works there).
    "x86": {"yt-dlp": f"yt-dlp_win_x86-{YTDLP_VERSION}.zip", "qjs.exe": "qjs-windows-x86.exe", "ffmpeg": "ffmpeg-win64.zip"},
}

def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()

def fetch(name):
    url, expected = FILES[name]
    path = os.path.join(CACHE, name)
    if os.path.exists(path) and sha256(path) == expected:
        return path
    os.makedirs(CACHE, exist_ok=True)
    print(f"downloading {url}", flush=True)
    tmp = path + ".tmp"
    request = urllib.request.Request(url, headers={"User-Agent": "haul-fetch-tools"})
    with urllib.request.urlopen(request, timeout=120) as response, open(tmp, "wb") as f:
        shutil.copyfileobj(response, f, 1 << 20)
    actual = sha256(tmp)
    if actual != expected:
        os.remove(tmp)
        sys.exit(f"REFUSED {name}: sha256 {actual}, expected {expected}")
    os.replace(tmp, path)
    return path

def extract_ffmpeg(zip_path, target):
    wanted = {"/bin/ffmpeg.exe": "ffmpeg.exe", "/bin/ffprobe.exe": "ffprobe.exe", "/LICENSE.txt": "ffmpeg-LICENSE.txt"}
    found = set()
    with zipfile.ZipFile(zip_path) as z:
        for member in z.namelist():
            for suffix, out in wanted.items():
                if member.endswith(suffix) and member.count("/") <= 2:
                    with z.open(member) as src, open(os.path.join(target, out), "wb") as dst:
                        shutil.copyfileobj(src, dst)
                    found.add(out)
    missing = set(wanted.values()) - found
    if missing:
        sys.exit(f"{os.path.basename(zip_path)} has no {', '.join(sorted(missing))}")

def extract_ytdlp(zip_path, target):
    """The whole folder, with the program called yt-dlp.exe in every package (yt-dlp_x86.exe and so on in the zips)."""
    folder = os.path.join(target, "yt-dlp")
    programs = 0
    with zipfile.ZipFile(zip_path) as z:
        for member in z.infolist():
            parts = member.filename.replace("\\", "/").rstrip("/").split("/")
            if ":" in member.filename or any(not p.strip(" .") for p in parts):
                sys.exit(f"REFUSED {os.path.basename(zip_path)}: unsafe path {member.filename!r}")
            if member.is_dir() or member.filename.endswith("\\"):
                continue
            if len(parts) == 1 and parts[0].startswith("yt-dlp") and parts[0].endswith(".exe"):
                parts, programs = ["yt-dlp.exe"], programs + 1
            out = os.path.join(folder, *parts)
            os.makedirs(os.path.dirname(out), exist_ok=True)
            with z.open(member) as src, open(out, "wb") as dst:
                shutil.copyfileobj(src, dst)
    if programs != 1 or not os.path.isdir(os.path.join(folder, "_internal")):
        sys.exit(f"{os.path.basename(zip_path)} doesn't look like an unpacked yt-dlp")
    # Haul compares this with the version it updated to (src/Haul.Core/YtdlpInstall.cs).
    with open(os.path.join(folder, "VERSION.txt"), "w") as f:
        f.write(YTDLP_VERSION + "\n")

def size(path):
    if os.path.isfile(path):
        return os.path.getsize(path)
    return sum(os.path.getsize(os.path.join(d, f)) for d, _, files in os.walk(path) for f in files)

def copy_built(built, arch, target):
    src = os.path.join(built, f"win-{arch}")
    if not os.path.isdir(src):  # as GitHub's download-artifact names it
        src = os.path.join(built, f"tools-win-{arch}")
    sums = {}
    with open(os.path.join(src, "SHA256SUMS")) as f:
        for line in f:
            if line.strip():
                h, name = line.split(maxsplit=1)
                sums[name.strip().lstrip("*")] = h
    names = ["ffmpeg.exe", "ffprobe.exe"] + (["qjs.exe"] if arch == "arm64" else [])
    for name in names:
        path = os.path.join(src, name)
        if sha256(path) != sums.get(name):
            sys.exit(f"REFUSED built {arch}/{name}: does not match its SHA256SUMS")
        shutil.copyfile(path, os.path.join(target, name))
    for name in os.listdir(src):
        if name.startswith("LICENSE") or name == "BUILDINFO.txt":
            shutil.copyfile(os.path.join(src, name), os.path.join(target, name))
    return names

def main(arches, built=None):
    for arch in arches:
        target = os.path.join(VENDOR, f"win-{arch}")
        if os.path.isdir(target):
            shutil.rmtree(target)
        os.makedirs(target)
        from_built = copy_built(built, arch, target) if built else []
        for out, source in ARCHES[arch].items():
            if out in from_built or (out == "ffmpeg" and from_built):
                continue
            path = fetch(source)
            if out == "ffmpeg":
                extract_ffmpeg(path, target)
            elif out == "yt-dlp":
                extract_ytdlp(path, target)
            else:
                shutil.copyfile(path, os.path.join(target, out))
        sizes = ", ".join(f"{n} {size(os.path.join(target, n)) / 1e6:.1f} MB" for n in sorted(os.listdir(target)))
        print(f"win-{arch}: {sizes}", flush=True)

if __name__ == "__main__":
    argv = sys.argv[1:]
    built = None
    if argv[:1] == ["--built"]:
        built, argv = os.path.abspath(argv[1]), argv[2:]
    chosen = argv or list(ARCHES)
    unknown = [a for a in chosen if a not in ARCHES]
    if unknown:
        sys.exit(f"unknown architecture {unknown[0]}; use x64, arm64 or x86")
    main(chosen, built)
