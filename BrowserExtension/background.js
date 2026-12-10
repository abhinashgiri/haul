// Haul browser extension: hands downloads and video pages to the Haul app on this Mac.
const HAUL = "http://127.0.0.1:17823";
const DEFAULTS = { enabled: true, minSizeMB: 0, skipExtensions: "" };
let appUp = { ok: false, at: 0 };

async function settings() {
  return { ...DEFAULTS, ...(await chrome.storage.sync.get(Object.keys(DEFAULTS))) };
}

// Is the Haul app running? Cached briefly so each download does not wait on a check.
async function haulRunning() {
  if (Date.now() - appUp.at < 15000) return appUp.ok;
  try {
    const r = await fetch(HAUL + "/ping", { method: "POST", signal: AbortSignal.timeout(800) });
    appUp = { ok: r.ok, at: Date.now() };
  } catch {
    appUp = { ok: false, at: Date.now() };
  }
  return appUp.ok;
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

async function sendToHaul({ url, filename, referrer, pageTitle, direct = false }) {
  const body = {
    url,
    filename: filename || undefined,
    referrer: referrer || undefined,
    cookies: await cookieHeader(url),
    userAgent: navigator.userAgent,
    pageTitle,
    direct,
  };
  const r = await fetch(HAUL + "/add", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
  });
  if (!r.ok) throw new Error("Haul refused the download (" + r.status + ")");
}

// Catch downloads the moment the browser starts them and give them to Haul instead.
const ignoreOnce = new Set();   // URLs Haul handed back to the browser, so we don't catch them again

chrome.downloads.onCreated.addListener(async (item) => {
  const s = await settings();
  const url = item.finalUrl || item.url;
  if (!s.enabled || !/^https?:/i.test(url) || item.incognito || item.state !== "in_progress") return;
  if (ignoreOnce.delete(url)) return;
  const name = (item.filename || "").split(/[\\/]/).pop() || decodeURIComponent(new URL(url).pathname.split("/").pop() || "");
  const ext = name.includes(".") ? name.split(".").pop().toLowerCase() : "";
  const skip = s.skipExtensions.split(/[\s,]+/).filter(Boolean).map((e) => e.replace(/^\./, "").toLowerCase());
  const size = item.totalBytes > 0 ? item.totalBytes : item.fileSize;
  if (skip.includes(ext) || (size > 0 && size < s.minSizeMB * 1e6)) return;
  if (!(await haulRunning())) return;   // Haul closed: the browser downloads as usual

  try {
    await chrome.downloads.cancel(item.id);
    await sendToHaul({ url, filename: item.filename ? name : undefined, referrer: item.referrer });
    await chrome.downloads.erase({ id: item.id });
  } catch (e) {
    console.warn("Haul: could not hand over the download, letting the browser do it", e);
    ignoreOnce.add(url);
    chrome.downloads.download({ url });
  }
});

// Right-click menus.
chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({ id: "haul-link", title: "Download with Haul", contexts: ["link"] });
  chrome.contextMenus.create({ id: "haul-media", title: "Download with Haul", contexts: ["video", "audio", "image"] });
  chrome.contextMenus.create({ id: "haul-page", title: "Download video on this page with Haul", contexts: ["page"] });
});

// Say hello as soon as the extension is installed or the browser starts, so Haul can show that setup worked.
chrome.runtime.onInstalled.addListener(() => haulRunning());
chrome.runtime.onStartup.addListener(() => haulRunning());

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const url = info.menuItemId === "haul-page" ? info.pageUrl : info.linkUrl || info.srcUrl;
  if (!url || !/^https?:/i.test(url)) return;
  try {
    await sendToHaul({ url, referrer: info.pageUrl, pageTitle: tab?.title });
  } catch (e) {
    notifyNotRunning(tab);
  }
});

// The "Download" button shown on videos (content.js).
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (msg.type === "download-page") {
    sendToHaul({ url: msg.url, referrer: msg.url, pageTitle: sender.tab?.title })
      .then(() => reply({ ok: true }))
      .catch((e) => reply({ ok: false, error: String(e) }));
    return true;
  }
  if (msg.type === "status") {
    appUp.at = 0;
    haulRunning().then((ok) => reply({ ok }));
    return true;
  }
});

function notifyNotRunning(tab) {
  if (!tab?.id) return;
  chrome.tabs.sendMessage(tab.id, { type: "toast", text: "Haul isn't running. Open the Haul app and try again." }).catch(() => {});
}
