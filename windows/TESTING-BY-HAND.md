# Trying Haul for Windows by hand

GitHub's Windows machines already test downloads, video, the browser link, install, upgrade and uninstall on
64-bit, 32-bit and ARM Windows. They can't click through windows or use a real account, so these checks need a
person on a real Windows 10 or 11 PC. Tick each box; note anything confusing, slow or broken.

## 1. Install (5 min)
- [ ] Download `Haul-Setup-….exe` (from the latest GitHub run's "haul-setup" artifact, or a release).
- [ ] Run it. On the blue "Windows protected your PC" box: **More info › Run anyway**. Note if Smart App Control
      blocks it completely (then signing is needed).
- [ ] Install finishes without asking for an admin password; Haul appears in the Start menu.
- [ ] Haul opens; the tray icon appears; the "Catch downloads in your browser" window shows.

## 2. Browser (10 min)
- [ ] Chrome or Edge: follow the setup window, doing exactly what it says:
  1. Click your browser. Haul copies the location of the extension folder and opens the browser.
  2. Go to the browser's extensions page: click the address bar, type `chrome://extensions` and press Enter (in
     Edge: `edge://extensions`). Skip this if the page is already open.
  3. Turn on "Developer mode". In Chrome the switch is at the top right; in Edge it's on the left, near the bottom (maximize the Edge window if you don't see it).
  4. Click "Load unpacked". In the window that opens, click the "Folder:" box at the bottom, press Ctrl+A, then Ctrl+V,
     and click "Select Folder".

  Haul's window shows **✓ Copied** after step 1 and **Connected** at the end. Note anything that looked different from
  the words or the small drawing, and whether the extensions page opened by itself in step 1.
- [ ] Click any download link (a large file): Haul takes it; the browser doesn't also download it.
- [ ] Alt-click a link: the browser downloads it instead. Ctrl-click a link on a site in your exceptions: Haul takes it.
- [ ] YouTube (e.g. Big Buck Bunny): hover the video › **↓ Download** › 1080p, then MP3. Both play.
- [ ] Right-click a page › "Download all links on this page with Haul": the pick-links window opens; add a few.
- [ ] Popup: pause catching 5 min, "Never catch on this site", undo.

## 3. The main window (15 min)
- [ ] Add dialog: paste a link, change folder (recent folders remembered), category, connections; ZIP link › Preview contents.
- [ ] Per-connection bars move; pause, resume, Redownload, Properties, Copy link, Open with…, drag a finished file to the desktop.
- [ ] Right-click column headers: hide/show a column; restart Haul: widths, columns, window size kept.
- [ ] Tasks › Batch… (`https://example.com/file[1-3].zip` preview), Import/Export list, Site grabber (a small site), Grabber projects.
- [ ] Queues: new queue, move items, start/stop that queue only, scheduler start time, "when done" › close Haul.
- [ ] Tray: speed limiter on/off and presets; "Download complete" box; sounds.
- [ ] Settings › Network: manual proxy (if you have one), user agent; Site logins: add one (it should appear in
      Windows' Credential Manager as `Haul:…`), remove it.
- [ ] Settings: start with Windows (restart the PC: Haul starts hidden in the tray), dark mode, update check "Check now".

## 4. Command line (2 min)
- [ ] `"%LOCALAPPDATA%\Programs\Haul\Haul.exe" /d https://… /n` adds a download without a dialog
      (adjust the path to where Haul was installed).

## 5. Uninstall (2 min)
- [ ] Settings › Apps › Haul › Uninstall while Haul is running. Choose **No** to keep settings: Haul closes,
      the Start menu entry and the start-with-Windows entry are gone, downloaded files are untouched.

Report back: which boxes failed, screenshots of anything odd, and how long each part took.
