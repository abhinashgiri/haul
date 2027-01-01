# Haul for Mac: install and first download

Haul is a free download manager for Mac, like Internet Download Manager (IDM) on Windows. It downloads files faster
by using several connections at once, lets you pause and resume, and can save YouTube videos up to 4K or as MP3.

**Takes about 10 minutes. Works on any Mac with macOS 13 (Ventura) or later, Apple Silicon or Intel. You don't need
to install anything else.**

---

## 1. Download Haul

1. Open this page: **https://github.com/abhinashgiri/haul/releases/latest**
2. Under **Assets**, click **Haul-0.1.1.dmg** (about 49 MB).

## 2. Install Haul

1. Open the downloaded **Haul-0.1.1.dmg**. A window opens.
2. Drag the **Haul** icon onto the **Applications** folder in that window.

## 3. Open Haul the first time

Haul isn't from the App Store and isn't signed with a paid Apple certificate yet, so the first time, macOS won't
open it straight away. This is expected and you only do it once.

1. Open **Haul** from your **Applications** folder. macOS says **"Haul" Not Opened**. Click **Done**.
2. Open **System Settings › Privacy & Security**.
3. Scroll down to **Security**. Next to *"Haul" was blocked…*, click **Open Anyway**.
4. Click **Open Anyway** again and enter your Mac password.

From then on, Haul opens normally. Its arrow icon appears in the menu bar at the top of the screen.

## 4. Connect your browser (Chrome, Edge, Brave or Arc)

This step lets Haul catch the downloads you click in your browser. You only do it once per browser.

When Haul opens, a window called **"Catch downloads in your browser"** appears. To open it again later, use the
**Haul** menu › **Set Up Browser Extension…**

1. Click **Open in Chrome** (or your browser). Haul opens the browser's extensions page and a Finder window with
   the **Browser Extension** folder, and copies the folder's location for you.
2. On the extensions page, turn on **Developer mode**. It's the switch at the top right; in Edge it's on the left.
3. Click **Load unpacked**. In the window that opens, press **⌘ Command + ⇧ Shift + G**, then **⌘ Command + V**,
   press **Return**, and click **Select**.
   Or just drag the **Browser Extension** folder from Finder onto the extensions page.
4. When Haul's window says **Connected**, you're done.

Good to know:
- **Leave the Browser Extension folder where it is.** The browser loads Haul's extension from it every time it starts.
- The browser may remind you that a **"developer mode" extension** is on. That's fine: keep it on.
- **Firefox** works only until you quit Firefox for now, because Mozilla hasn't signed Haul's add-on yet. The same
  Haul window walks you through it if you want to try.
- **Safari** isn't supported. In Safari, or any other app, copy a link and Haul offers to download it.

## 5. Try it

- **A normal download.** Click any download link in your browser. Haul takes it over and shows it in its list,
  with a bar for each connection. You can pause it and resume it later, even after restarting the Mac.
- **A YouTube video.** Open a video, for example
  https://www.youtube.com/watch?v=aqz-KE-bpKQ (*Big Buck Bunny*, a free short film). Move the mouse over the video,
  click **↓ Download**, then choose a quality such as **1080p**, or **MP3** for just the sound. The file goes to your
  **Downloads** folder and plays in QuickTime.
- **Right-click a link › Download with Haul.**
- **Copy a link.** Copy any download or video link (⌘C), and Haul offers to download it.
- **Let the browser download something instead.** Hold **⌥ Option** while you click the link.

Please only download videos you're allowed to, such as public videos. Haul doesn't work with paid or protected
content (Netflix, purchased films and so on).

## 6. Useful settings (optional)

Open Haul, then **Haul › Settings…** (⌘,):
- **General:** where files are saved, how many files download at once, connections per download, and speed limits.
  You can limit each download, or all of them together.
- **Video:** the quality Haul picks first.
- **Browser:** turn catching on or off.
- **Schedule:** start downloads at a set time.

## 7. Updating and uninstalling

- **New versions:** Haul looks once a week and tells you when one is out (from 0.2.2 on). To look yourself: **Haul ›
  Check for Updates…**. Turn the weekly check off in Settings › General. Haul never installs anything by itself.
- **To update:** download the new DMG, quit Haul, drag Haul to Applications again and choose **Replace**. Your downloads and
  settings are kept. Then restart the browser so the extension updates too.
- **To uninstall:** quit Haul (Haul menu › Quit) and drag **Haul** from Applications to the Bin. Also remove the
  Haul extension from the browser's extensions page. Your downloaded files are not touched.

---

## Something not working?

| Problem | Try this |
|---|---|
| macOS says Haul "is damaged" or there's no **Open Anyway** button | Make sure you opened Haul once first (step 3.1), then look again in Privacy & Security. Tell the person who sent you this guide if it still doesn't work. |
| The browser still downloads files itself | Check that Haul is running (the arrow icon in the menu bar) and that the Haul extension is turned on in the extensions page. |
| No **↓ Download** button on YouTube | Reload the YouTube page. The button appears when you move the mouse over the video. |
| "Connected" never shows | Restart the browser, then open the setup window again (Haul menu › Set Up Browser Extension…). |
| A download is slow | Some websites limit speed. Haul adds connections only when they actually make it faster. |

**Please tell the person who sent you this guide** what worked, what was confusing, and anything that broke.
A screenshot helps a lot.
