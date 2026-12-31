# Haul for Windows: install and first download

Haul is a free download manager, like Internet Download Manager (IDM). It downloads files faster by using
several connections at once, lets you pause and resume, and can save YouTube videos up to 4K or as MP3.

**Takes about 10 minutes. Works on any Windows 10 or 11 PC. You don't need to install anything else, and you don't need
an admin password.**

---

## 1. Download the installer

1. Open this page: **https://github.com/abhinashgiri/haul/releases/tag/windows-v0.1.1**
2. Under **Assets**, click **Haul-Setup-0.1.1.exe** (about 205 MB).
3. If your browser asks whether to keep it, choose **Keep**.

## 2. Install Haul

1. Open the downloaded **Haul-Setup-0.1.1.exe**.
2. Windows will probably show a blue box saying **"Windows protected your PC"**. This is normal: Haul is new and
   isn't signed with a paid certificate yet. Click **More info**, then **Run anyway**.
3. Click **Next** through the installer, then **Install**, then **Finish**. Haul starts by itself.

> **If Windows blocks it completely** and only offers "OK", with a message about *Smart App Control*, you can't
> install Haul on that PC yet. Please tell the person who sent you this guide.

When Haul is running you'll see its icon in the bottom-right corner of the screen, near the clock. You may need to
click the **^** arrow to see it.

## 3. Connect your browser (Edge or Chrome)

This step lets Haul catch the downloads you click in your browser. You only do it once per browser.

The first time Haul starts, a window called **"Catch downloads from your browser"** opens. If you closed it, open
Haul, go to **Settings › Browser** and click **Set up browser extension…**.

1. Click your browser. Haul copies the location of the extension folder and opens the browser.
2. Go to the browser's extensions page: click the address bar, type `chrome://extensions` and press **Enter** (in
   Edge: `edge://extensions`). Skip this if the page is already open.
3. Turn on **"Developer mode"**. In Chrome the switch is at the top right; in Edge it's on the left, near the bottom (maximize the Edge window if you don't see it).
4. Click **"Load unpacked"**. In the window that opens, click the **"Folder:"** box at the bottom, press **Ctrl+A**,
   then **Ctrl+V**, and click **"Select Folder"**.

**Haul Download Manager** now appears in the list of extensions. Back in Haul's window, the status turns green and says
**Connected**.

Good to know:
- When the browser starts, it may show a note about **"developer mode extensions"**. That's expected. Close the
  note, but **don't** turn the extension off.
- **Firefox** isn't supported yet. You can still copy a link in Firefox and Haul will offer to download it.

## 4. Try it

- **A normal download.** Click any download link in Edge or Chrome. Haul takes it over and shows it in its list,
  with a bar for each connection. You can pause it and resume it later, even after restarting the PC.
- **A YouTube video.** Open a video, for example
  https://www.youtube.com/watch?v=aqz-KE-bpKQ (*Big Buck Bunny*, a free short film). Move the mouse over the video,
  click **↓ Download**, then choose a quality such as **1080p**, or **MP3** for just the sound. The file goes to your
  **Downloads** folder.
- **Copy a link.** Copy any download link (Ctrl+C), and Haul offers to download it.
- **Let the browser download something instead.** Hold **Alt** while you click the link.

Please only download videos you're allowed to, such as public videos. Haul doesn't work with paid or protected
content (Netflix, purchased films and so on).

## 5. Useful settings (optional)

Open Haul, then **Settings**:
- **General:** where files are saved, how many files download at once, connections per download, and speed limits.
  You can limit each download, or all of them together.
- **Browser:** turn catching on or off.
- **General › Start Haul when Windows starts:** Haul then waits in the corner near the clock, ready to catch downloads.

## 6. Uninstalling

Go to **Windows Settings › Apps › Installed apps › Haul › Uninstall**. Your downloaded files are not touched.

---

## Something not working?

| Problem | Try this |
|---|---|
| The browser still downloads files itself | Check that Haul is running (the icon near the clock) and that the Haul extension is turned on in the extensions page. |
| No **↓ Download** button on YouTube | Reload the YouTube page. The button appears when you move the mouse over the video. |
| "No items match your search" | The location went into the Search box at the top right. Click **Cancel**, click **"Load unpacked"** again, and use the **"Folder:"** box at the bottom. |
| "Manifest file is missing or unreadable" | A different folder was picked. Click **"Copy location"** in Haul, then do step 4 again. |
| The folder window looks empty | That's normal: it lists only folders, not files. |
| Haul says "The extension isn't ready yet" | The window says why. Fix that, then click **Try again**. |
| "Connected" never turns green | Restart the browser, then open the setup window again (**Settings › Browser › Set up browser extension…**). |
| A download is slow | Some websites limit speed. Haul adds connections only when they actually make it faster. |

**Please tell the person who sent you this guide** what worked, what was confusing, and anything that broke.
A screenshot helps a lot.
