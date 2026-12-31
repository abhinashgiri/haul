"""End-to-end test of haul's video pipeline (yt-dlp + Haul's engine + ffmpeg), without YouTube.

usage: python -I windows/tests/media_e2e.py PATH_TO_HAUL PATH_TO_RANGESERVER_PY [TOOLS_DIR]

Serves small synthetic videos from windows/tests/media through Tests/rangeserver.py:
  test.mpd     DASH page with two direct video streams (360p, 180p) and one audio stream -> Haul's engine
  master.m3u8  HLS page -> yt-dlp downloads it itself (the fallback path)
and checks --list, every quality kind (video, M4A, MP3), crash + resume of a video, the speed limit and,
on Windows, that helpers die with haul.exe. Files are checked with ffprobe.
TOOLS_DIR (yt-dlp, ffmpeg, ffprobe, qjs) is passed to haul as HAUL_TOOLS_DIR with HAUL_BUNDLED_ONLY=1,
as on a PC that has only Haul installed. Without it, the helpers come from PATH.
Prints PASS/FAIL lines and exits non-zero if anything failed.
"""
import json, os, shutil, socket, subprocess, sys, tempfile, time

haul, rangeserver = sys.argv[1], sys.argv[2]
tools = sys.argv[3] if len(sys.argv) > 3 else None
media = os.path.join(os.path.dirname(os.path.abspath(__file__)), "media")
exe = ".exe" if os.name == "nt" else ""
work = tempfile.mkdtemp(prefix="haul-media-")
served, out = os.path.join(work, "served"), os.path.join(work, "out")
shutil.copytree(media, served)
os.makedirs(out)
failures = 0

env = dict(os.environ)
if tools:
    env["HAUL_TOOLS_DIR"] = tools
    env["HAUL_BUNDLED_ONLY"] = "1"

def tool(name):
    if tools:
        return os.path.join(tools, name + exe)
    return shutil.which(name) or sys.exit(f"{name} not found on PATH")

ffmpeg, ffprobe = tool("ffmpeg"), tool("ffprobe")

def check(ok, what):
    global failures
    print(("PASS " if ok else "FAIL ") + what, flush=True)
    if not ok:
        failures += 1

def probe(path):
    """[(codec, width, height)], duration in seconds"""
    r = subprocess.run([ffprobe, "-v", "error", "-show_entries", "stream=codec_name,width,height:format=duration",
                        "-of", "json", path], capture_output=True, text=True)
    if r.returncode != 0:
        return [], 0.0
    d = json.loads(r.stdout)
    return ([(s.get("codec_name"), s.get("width"), s.get("height")) for s in d.get("streams", [])],
            float(d.get("format", {}).get("duration", 0)))

def run(*args, timeout=180):
    return subprocess.run([haul, *args], capture_output=True, text=True, encoding="utf-8", errors="replace",
                          timeout=timeout, env=env)

def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]

def serve(*extra):
    port = free_port()
    proc = subprocess.Popen([sys.executable, "-I", rangeserver, served, "--port", str(port), *extra],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for _ in range(150):
        try:
            socket.create_connection(("127.0.0.1", port), timeout=0.2).close()
            return proc, f"http://127.0.0.1:{port}"
        except OSError:
            time.sleep(0.1)
    raise SystemExit("test server did not start")

def show(r):
    if r.returncode != 0:
        print("   exit", r.returncode, "|", (r.stderr or "").strip().splitlines()[-3:], flush=True)

# A long version of the DASH page (40 loops = 160 s, ~4.6 MB), for crash/resume and to see several connections.
for src, dst in (("v360.mp4", "long360.mp4"), ("a.m4a", "longa.m4a")):
    subprocess.run([ffmpeg, "-v", "error", "-y", "-stream_loop", "39", "-i", os.path.join(served, src), "-c", "copy",
                    "-movflags", "+faststart", os.path.join(served, dst)], check=True)
with open(os.path.join(served, "test.mpd"), encoding="utf-8") as f:
    mpd = f.read()
mpd = (mpd.replace("PT4S", "PT160S").replace("<BaseURL>v360.mp4", "<BaseURL>long360.mp4")
          .replace("<BaseURL>a.m4a", "<BaseURL>longa.m4a"))
with open(os.path.join(served, "long.mpd"), "w", encoding="utf-8") as f:
    f.write(mpd)

server, base = serve("--per-conn", "4M")
try:
    # 1. The quality list.
    r = run("--list", f"{base}/test.mpd")
    show(r)
    check(r.returncode == 0 and "360p" in r.stdout and "180p" in r.stdout and "Audio only · M4A" in r.stdout
          and "Audio only · MP3" in r.stdout, "--list shows 360p, 180p, M4A and MP3")

    # 2. Video: two direct streams downloaded by Haul's engine, joined by ffmpeg.
    r = run("-q", "-f", "360", "-d", out, f"{base}/test.mpd")
    show(r)
    streams, duration = probe(os.path.join(out, "test [360p].mp4"))
    check(r.returncode == 0 and ("h264", 640, 360) in streams and any(s[0] == "aac" for s in streams)
          and 3.5 < duration < 4.5, f"360p video + audio joined: {streams}, {duration:.1f} s")

    r = run("-q", "-f", "180p", "-d", out, f"{base}/test.mpd")
    show(r)
    streams, _ = probe(os.path.join(out, "test [180p].mp4"))
    check(r.returncode == 0 and ("h264", 320, 180) in streams, "-f 180p picks the 180p stream")

    # 3. Audio only, as M4A (no re-encoding) and MP3 (LAME).
    r = run("-q", "-f", "audio", "-d", out, f"{base}/test.mpd")
    show(r)
    streams, duration = probe(os.path.join(out, "test.m4a"))
    check(r.returncode == 0 and [s[0] for s in streams] == ["aac"] and 3.5 < duration < 4.5, f"M4A audio: {streams}")

    r = run("-q", "-f", "mp3", "-d", out, f"{base}/test.mpd")
    show(r)
    streams, duration = probe(os.path.join(out, "test.mp3"))
    check(r.returncode == 0 and [s[0] for s in streams] == ["mp3"] and 3.5 < duration < 4.5, f"MP3 audio: {streams}")

    # 4. HLS: yt-dlp downloads it itself.
    r = run("-q", "-f", "360", "-d", out, f"{base}/master.m3u8")
    show(r)
    streams, duration = probe(os.path.join(out, "master [360p].mp4"))
    check(r.returncode == 0 and ("h264", 640, 360) in streams and any(s[0] == "aac" for s in streams),
          f"HLS page through yt-dlp: {streams}")

    # 5. Nothing left behind in the download folder.
    check(not os.path.exists(os.path.join(out, ".haul-media")), "work folder removed after finishing")
finally:
    server.kill()

# 6. Crash in the middle of a video (process killed), then resume.
server, base = serve("--per-conn", "200K")
try:
    # Reference: the same download without interruption.
    full = os.path.join(work, "full")
    def bytes_sent():
        import urllib.request
        return int(urllib.request.urlopen(f"{base}/_bytes", timeout=10).read())
    bytes_sent()
    r = run("-q", "-c", "2", "--fixed", "-f", "360", "-d", full, f"{base}/long.mpd")
    full_bytes = bytes_sent()
    show(r)

    crash = os.path.join(work, "crash")
    os.makedirs(crash)
    cmd = [haul, "-q", "-c", "2", "--fixed", "-f", "360", "-d", crash, f"{base}/long.mpd"]
    proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
    # Wait for the video stream to start (the yt-dlp lookup comes first), then let it run a while.
    states = os.path.join(crash, ".haul-media", "long-360p")
    video_state = os.path.join(states, "stream0.mp4.haul-state")
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline and not os.path.exists(video_state):
        time.sleep(0.2)
    time.sleep(3.5)
    proc.kill(); proc.wait()
    try:
        received = sum(s["received"] for s in json.load(open(video_state))["segments"])
    except (OSError, ValueError, KeyError):
        received = 0
    check(received > 500_000, f"video progress survives a crash ({received:,} bytes saved)")
    bytes_sent()
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", env=env, timeout=180)
    resumed_bytes = bytes_sent()
    show(r)
    streams, duration = probe(os.path.join(crash, "long [360p].mp4"))
    check(r.returncode == 0 and ("h264", 640, 360) in streams and 155 < duration < 165,
          f"resumed video is complete: {streams}, {duration:.0f} s")
    # Counted in bytes, not seconds: the yt-dlp lookup's time varies too much on shared CI machines.
    check(resumed_bytes < full_bytes - received // 2,
          f"resume continued instead of starting over ({resumed_bytes:,} bytes vs {full_bytes:,} in one go)")
    check(not os.path.exists(os.path.join(crash, ".haul-media")), "work folder removed after resuming")

    # 7. The speed limit, as bytes per second at the server. (Total time says little: it includes yt-dlp's start, and the
    # last read of a stream isn't waited for, which is half of a tiny file.)
    # HLS versions of the long video for yt-dlp: one big piece, and many small ones (--limit-rate counts per piece).
    # Fragmented MP4, not MPEG-TS: Haul's own small ffmpeg can't write MPEG-TS.
    fmp4 = os.path.join(served, "long-frag.mp4")
    subprocess.run([ffmpeg, "-v", "error", "-y", "-i", os.path.join(served, "long360.mp4"), "-i", os.path.join(served, "longa.m4a"),
                    "-c", "copy", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", fmp4], check=True)
    with open(fmp4, "rb") as f:
        head = f.read(1_000_000)
    start = head.index(b"moof") - 4   # everything before the first fragment is the header (EXT-X-MAP)
    size = os.path.getsize(fmp4)
    for name, piece in (("one", size), ("many", 20_000)):
        lines = ["#EXTM3U", "#EXT-X-VERSION:7", "#EXT-X-TARGETDURATION:160", "#EXT-X-MEDIA-SEQUENCE:0",
                 f'#EXT-X-MAP:URI="long-frag.mp4",BYTERANGE="{start}@0"']
        for at in range(start, size, piece):
            n = min(piece, size - at)
            lines += [f"#EXTINF:{160 * n / size:.3f},", f"#EXT-X-BYTERANGE:{n}@{at}", "long-frag.mp4"]
        with open(os.path.join(served, f"{name}-media.m3u8"), "w", encoding="utf-8") as f:
            f.write("\n".join(lines + ["#EXT-X-ENDLIST", ""]))
        with open(os.path.join(served, f"{name}.m3u8"), "w", encoding="utf-8") as f:
            f.write('#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=300000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"\n' + f"{name}-media.m3u8\n")
    limit = 300_000
    fast, base = serve()
    try:
        for page, what in (("long.mpd", "Haul's engine, video + audio"), ("one.m3u8", "yt-dlp, one big piece"), ("many.m3u8", "yt-dlp, many small pieces")):
            target = os.path.join(out, f"limited-{page}.mp4")
            bytes_sent()
            proc = subprocess.Popen([haul, "-q", "-c", "2", "--fixed", "-l", "300K", "-f", "360", "-o", target, f"{base}/{page}"],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
            total, first, deadline = 0, None, time.monotonic() + 180
            while proc.poll() is None and time.monotonic() < deadline:
                sent = bytes_sent()
                total += sent
                if first is None and sent > 10_000:   # not the page and the playlists
                    first = time.monotonic()
                time.sleep(0.2)
            ended = time.monotonic()
            if proc.poll() is None:
                proc.kill()
            proc.wait()
            total += bytes_sent()
            # The whole transfer: yt-dlp reads a big piece in bursts, so a part of it can look too fast or too slow.
            # A bit over the limit is normal: the last read isn't waited for, and it can be large.
            rate = total / (ended - first) if first else 0
            check(proc.returncode == 0 and os.path.exists(target) and total > 4_000_000 and 0.4 * limit < rate < 1.4 * limit,
                  f"speed limit 300 KB/s ({what}): {rate / 1000:.0f} KB/s at the server, {total:,} bytes")
    finally:
        fast.kill()

    # 8. Windows: helpers die with haul.exe (job object), even when haul.exe is killed.
    if os.name == "nt":
        slow, slow_base = serve("--per-conn", "10K")
        try:
            proc = subprocess.Popen([haul, "-q", "-f", "360", "-d", os.path.join(work, "orphan"), f"{slow_base}/master.m3u8"],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
            def ytdlp_running():
                r = subprocess.run(["tasklist", "/FI", "IMAGENAME eq yt-dlp.exe", "/NH"], capture_output=True, text=True)
                return "yt-dlp.exe" in r.stdout
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline and not ytdlp_running():
                time.sleep(0.2)
            time.sleep(4)  # well into the HLS download (yt-dlp is the downloader here)
            was_running = ytdlp_running()
            proc.kill(); proc.wait()
            time.sleep(1.5)
            check(was_running and not ytdlp_running(), "yt-dlp stops when haul.exe is killed")
        finally:
            slow.kill()
finally:
    server.kill()

print(f"{failures} failure(s)")
sys.exit(1 if failures else 0)
