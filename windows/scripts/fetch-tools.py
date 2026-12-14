"""Downloads the helper programs Haul for Windows bundles, refusing any file whose sha256 doesn't match.

usage: python -I windows/scripts/fetch-tools.py [x64|arm64|x86 ...]     (default: all three)

Fills windows/vendor/win-ARCH/ with yt-dlp.exe, qjs.exe, ffmpeg.exe and ffprobe.exe (+ licence texts).
Downloads are kept in windows/vendor/downloads/ so a second run needs no network.
Every pin below was checked on 2026-12-10/11 against the publisher's own checksums.
"""
import hashlib, os, shutil, sys, urllib.request, zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
VENDOR = os.path.join(ROOT, "vendor")
CACHE = os.path.join(VENDOR, "downloads")

YTDLP = "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.06/"
QJS = "https://github.com/quickjs-ng/quickjs/releases/download/v0.18.0/"
# Prototype ffmpeg (BtbN, pinned autobuild, LGPL). To be replaced by our own minimal build, which will also
# give the 32-bit package its own ffmpeg. Never use BtbN's "latest": its files change daily.
BTBN = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-09-12-43/"

FILES = {
    "yt-dlp.exe": (YTDLP + "yt-dlp.exe", "ac8abef21e2c2a6a341cff7969b05497aad40390b22beb5ab1bd1cdcf8792df5"),
    "yt-dlp_arm64.exe": (YTDLP + "yt-dlp_arm64.exe", "c573b573e0a12d6889ab9c39a96377026cfb31b50503499f9793cca69c0f6c82"),
    "yt-dlp_x86.exe": (YTDLP + "yt-dlp_x86.exe", "eae7e97fad7e3041291d30601452ce855e5de33ae8c3ff01e3d06bdd30232c57"),
    "qjs-windows-x86_64.exe": (QJS + "qjs-windows-x86_64.exe", "ff03398d74ea6e6bd3a8e58058f7003225abcac229d7d57775b7aaae812a49c7"),
    "qjs-windows-x86.exe": (QJS + "qjs-windows-x86.exe", "79aa85a8208596dc04333e99726c254d43b9e814803f2100ea593341f2c95b0e"),
    "ffmpeg-win64.zip": (BTBN + "ffmpeg-n8.1.4-6-gb017be31ff-win64-lgpl-8.1.zip",
                         "4969ec834ae09d175e339f8fa08c8a22ef789016a949c05dfaee7182d4d286e7"),
    "ffmpeg-winarm64.zip": (BTBN + "ffmpeg-n8.1.4-6-gb017be31ff-winarm64-lgpl-8.1.zip",
                            "ab2760a8ec51d96cc008cd5caaaae9b109e6c8a812db4db33a25efc5d8025b40"),
}

# What goes into each package. QuickJS has no Windows ARM64 build: the x64 one runs through Windows' emulation.
ARCHES = {
    "x64": {"yt-dlp.exe": "yt-dlp.exe", "qjs.exe": "qjs-windows-x86_64.exe", "ffmpeg": "ffmpeg-win64.zip"},
    "arm64": {"yt-dlp.exe": "yt-dlp_arm64.exe", "qjs.exe": "qjs-windows-x86_64.exe", "ffmpeg": "ffmpeg-winarm64.zip"},
    # TEMPORARY: x64 ffmpeg until our own build has a 32-bit one (tests run on 64-bit Windows, so it works there).
    "x86": {"yt-dlp.exe": "yt-dlp_x86.exe", "qjs.exe": "qjs-windows-x86.exe", "ffmpeg": "ffmpeg-win64.zip"},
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

def main(arches):
    for arch in arches:
        target = os.path.join(VENDOR, f"win-{arch}")
        if os.path.isdir(target):
            shutil.rmtree(target)
        os.makedirs(target)
        for out, source in ARCHES[arch].items():
            path = fetch(source)
            if out == "ffmpeg":
                extract_ffmpeg(path, target)
            else:
                shutil.copyfile(path, os.path.join(target, out))
        sizes = ", ".join(f"{n} {os.path.getsize(os.path.join(target, n)) / 1e6:.1f} MB" for n in sorted(os.listdir(target)))
        print(f"win-{arch}: {sizes}", flush=True)

if __name__ == "__main__":
    chosen = sys.argv[1:] or list(ARCHES)
    unknown = [a for a in chosen if a not in ARCHES]
    if unknown:
        sys.exit(f"unknown architecture {unknown[0]}; use x64, arm64 or x86")
    main(chosen)
