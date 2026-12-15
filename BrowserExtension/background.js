// Haul browser extension: hands downloads and video pages to the Haul app on this computer.
// Runs as a service worker in Chrome/Edge/Brave (rules.js loaded below) and as an event page in Firefox
// (manifest lists rules.js before this file). Uses the `chrome` namespace, which Firefox also provides (MV3, promises).
if (typeof HaulRules === "undefined" && typeof importScripts === "function") importScripts("rules.js");

const HAUL = "http://127.0.0.1:17823";
const { DEFAULTS } = HaulRules;
let appUp = { ok: false, at: 0 };

async function settings() {
  return { ...DEFAULTS, ...(await chrome.storage.sync.get(Object.keys(DEFAULTS))) };
}

async function pausedUntil() {
  const { pausedUntil = 0 } = await chrome.storage.local.get("pausedUntil");
  return pausedUntil;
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

// The cookie store a download or tab belongs to: Firefox names it (containers, private windows); Chrome's
// incognito store is the one that isn't "0".
async function cookieStoreFor({ cookieStoreId, incognito } = {}) {
  if (cookieStoreId) return cookieStoreId;
  if (!incognito) return undefined;
  try {
    const stores = await chrome.cookies.getAllCookieStores();
    return stores.find((s) => s.id !== "0" && s.id !== "firefox-default")?.id;
  } catch {
    return undefined;
  }
}

async function cookieHeader(url, storeId) {
  try {
    const cookies = await chrome.cookies.getAll(storeId ? { url, storeId } : { url });
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

async function sendToHaul({ url, filename, referrer, pageTitle, direct = false, storeId }) {
  const body = {
    url,
    filename: filename || undefined,
    referrer: referrer || undefined,
    cookies: await cookieHeader(url, storeId),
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

// --- Hints from the pages (catch.js): Alt held / Alt-click, forms sent with POST. ----------------------------
// Kept in memory and mirrored to storage.session so a service worker that restarts in between still knows them.
const marks = { bypass: [], posts: [], altHeldSince: 0 };
const MARK_TTL = 20000;
const session = chrome.storage.session;

async function loadMarks() {
  const now = Date.now();
  let saved = {};
  try { saved = (await session?.get("marks"))?.marks || {}; } catch {}
  const merge = (a = [], b = []) => [...a, ...b].filter((m) => now - m.at < MARK_TTL);
  return {
    bypass: merge(marks.bypass, saved.bypass),
    posts: merge(marks.posts, saved.posts),
    altHeldSince: marks.altHeldSince || saved.altHeldSince || 0,
  };
}

function saveMarks() {
  const now = Date.now();
  marks.bypass = marks.bypass.filter((m) => now - m.at < MARK_TTL);
  marks.posts = marks.posts.filter((m) => now - m.at < MARK_TTL);
  session?.set({ marks }).catch(() => {});
}

// --- Catch downloads the moment the browser starts them and give them to Haul instead. ----------------------
const ignoreOnce = new Set();   // URLs Haul handed back to the browser, so we don't catch them again

async function activeTabUrl() {
  try {
    const [tab] = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
    return tab?.url || "";
  } catch {
    return "";
  }
}

async function reasonToSkip(item, s) {
  const ctx = { now: Date.now(), pausedUntil: await pausedUntil(), ...(await loadMarks()) };
  const tabUrl = item.referrer ? "" : await activeTabUrl();
  return HaulRules.skipReason({ ...item, tabUrl }, s, ctx);
}

chrome.downloads.onCreated.addListener(async (item) => {
  const url = item.finalUrl || item.url;
  if (ignoreOnce.delete(url) || ignoreOnce.delete(item.url)) return;
  const s = await settings();
  let why = await reasonToSkip(item, s);
  if (why) return console.debug("Haul: left to the browser (" + why + "):", url);
  if (!(await haulRunning())) return;   // Haul closed: the browser downloads as usual
  // The Alt-click note from the page may arrive just after the download starts: look once more.
  why = await reasonToSkip(item, s);
  if (why) return console.debug("Haul: left to the browser (" + why + "):", url);

  try {
    await chrome.downloads.cancel(item.id);
  } catch {
    return;   // couldn't stop it: the browser keeps it
  }
  const [after] = await chrome.downloads.search({ id: item.id }).catch(() => []);
  if (after?.state === "complete") return;   // it finished before we could stop it: keep the browser's copy

  const name = HaulRules.fileName(item);
  try {
    await sendToHaul({
      url, filename: item.filename ? name : undefined, referrer: item.referrer,
      storeId: await cookieStoreFor(item),
    });
  } catch (e) {
    console.warn("Haul: could not hand over the download, letting the browser do it", e);
    ignoreOnce.add(url);
    chrome.downloads.download({ url }).catch(() => ignoreOnce.delete(url));
    return;
  }
  chrome.downloads.erase({ id: item.id }).catch(() => {});
});

// --- Right-click menus. ----------------------------------------------------------------------------------
function createMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "haul-link", title: "Download with Haul", contexts: ["link"] });
    chrome.contextMenus.create({ id: "haul-media", title: "Download with Haul", contexts: ["video", "audio", "image"] });
    chrome.contextMenus.create({ id: "haul-links", title: "Download all links in the selection with Haul", contexts: ["selection"] });
    chrome.contextMenus.create({ id: "haul-page", title: "Download video on this page with Haul", contexts: ["page"] });
  });
}

// Say hello as soon as the extension is installed or the browser starts, so Haul can show that setup worked.
chrome.runtime.onInstalled.addListener(() => {
  createMenus();
  haulRunning();
});
chrome.runtime.onStartup.addListener(() => haulRunning());

async function onMenuClicked(info, tab) {
  const storeId = await cookieStoreFor(tab);
  if (info.menuItemId === "haul-links") return downloadSelectionLinks(info, tab, storeId);
  const url = info.menuItemId === "haul-page" ? info.pageUrl : info.linkUrl || info.srcUrl;
  if (!url || !/^https?:/i.test(url)) return;
  try {
    await sendToHaul({ url, referrer: info.pageUrl, pageTitle: tab?.title, storeId });
  } catch (e) {
    notifyNotRunning(tab);
  }
}
chrome.contextMenus.onClicked.addListener((info, tab) => { onMenuClicked(info, tab); });

// "Download all links in the selection": the page (catch.js) lists the links, asks the user to confirm,
// and each one is started in Haul at once (one Add dialog per link would be unusable).
async function downloadSelectionLinks(info, tab, storeId) {
  if (!tab?.id) return;
  if (!(await haulRunning())) return notifyNotRunning(tab);
  let answer;
  try {
    answer = await chrome.tabs.sendMessage(tab.id, { type: "selection-links" }, { frameId: info.frameId ?? 0 });
  } catch {
    return;   // the page has no content script (e.g. opened before the extension was installed)
  }
  if (answer?.none) return toast(tab, "There are no links in the selection.");
  const links = answer?.links || [];
  let sent = 0;
  for (const url of links) {
    try {
      await sendToHaul({ url, referrer: info.pageUrl, pageTitle: tab.title, direct: true, storeId });
      sent++;
    } catch {}
  }
  if (links.length) toast(tab, sent ? `Sent ${sent} link${sent === 1 ? "" : "s"} to Haul.` : "Haul isn't running. Open the Haul app and try again.");
}

// --- Messages from the pages and the popup. ---------------------------------------------------------------
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  switch (msg.type) {
    case "alt":   // Alt pressed or released on a page
      marks.altHeldSince = msg.down ? Date.now() : 0;
      saveMarks();
      return;
    case "bypass":   // mouse down / click with Alt held
      marks.bypass.push({ url: msg.url || "", at: Date.now() });
      saveMarks();
      if (msg.download && isFirefox && /^https?:/i.test(msg.url)) browserDownload(msg.url, sender);
      return;
    case "form-post":
      marks.posts.push({ url: msg.url || "", at: Date.now() });
      saveMarks();
      return;
    case "download-page":
      cookieStoreFor(sender.tab)
        .then((storeId) => sendToHaul({ url: msg.url, referrer: msg.url, pageTitle: sender.tab?.title, storeId }))
        .then(() => reply({ ok: true }))
        .catch((e) => reply({ ok: false, error: String(e) }));
      return true;
    case "status":
      appUp.at = 0;
      haulRunning().then((ok) => reply({ ok }));
      return true;
  }
});

// Firefox ignores Alt-click on links (Chrome downloads the link). Do what Chrome does: a download by the extension,
// which onCreated leaves alone ("started by an extension"), in the tab's cookie store (containers, private windows).
const isFirefox = chrome.runtime.getURL("").startsWith("moz-extension:");
function browserDownload(url, sender) {
  const options = { url, saveAs: false };
  if (sender.tab?.cookieStoreId) options.cookieStoreId = sender.tab.cookieStoreId;
  if (sender.tab?.incognito) options.incognito = true;
  const referrer = sender.url && /^https?:/i.test(sender.url) ? sender.url : "";
  const withReferrer = referrer ? { ...options, headers: [{ name: "Referer", value: referrer }] } : options;
  chrome.downloads.download(withReferrer)
    .catch(() => chrome.downloads.download(options))
    .catch((e) => console.warn("Haul: Firefox could not download the Alt-clicked link", e));
}

function toast(tab, text) {
  if (!tab?.id) return;
  chrome.tabs.sendMessage(tab.id, { type: "toast", text }, { frameId: 0 }).catch(() => {});
}

function notifyNotRunning(tab) {
  toast(tab, "Haul isn't running. Open the Haul app and try again.");
}
