// Haul browser extension: hands downloads and video pages to the Haul app on this computer.
// Runs as a service worker in Chrome/Edge/Brave (rules.js loaded below) and as an event page in Firefox
// (manifest lists rules.js before this file). Uses the `chrome` namespace, which Firefox also provides (MV3, promises).
if (typeof HaulRules === "undefined" && typeof importScripts === "function") importScripts("rules.js");

const HAUL = "http://127.0.0.1:17823";
const { DEFAULTS } = HaulRules;
const isFirefox = chrome.runtime.getURL("").startsWith("moz-extension:");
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

// --- What happens on the pages (catch.js): modifier keys, clicks, forms sent with POST; and which tab loads what.
// Only real key presses and clicks reach here (catch.js ignores events a page script makes up). Key state is kept
// per tab, so a key held in one tab never changes what happens to a download from another.
// Kept in memory and mirrored to storage.session so a service worker that restarts in between still knows them.
const MARK_TTL = 30000;
const MAX_MARKS = 300;
const hints = { keys: {}, clicks: [], posts: [], requests: [] };
const session = chrome.storage.session;
const mac = /Mac/i.test(navigator.userAgent);

function trim(list) {
  const now = Date.now();
  return list.filter((m) => now - m.at < MARK_TTL).slice(-MAX_MARKS);
}

function saveHints() {
  hints.clicks = trim(hints.clicks);
  hints.posts = trim(hints.posts);
  hints.requests = trim(hints.requests);
  session?.set({ hints }).catch(() => {});
}

async function loadHints() {
  let saved = {};
  try { saved = (await session?.get("hints"))?.hints || {}; } catch {}
  const merge = (a = [], b = []) => trim([...new Map([...b, ...a].map((m) => [m.at + "|" + m.url + "|" + m.tabId, m])).values()]);
  return {
    keys: { ...(saved.keys || {}), ...hints.keys },
    clicks: merge(hints.clicks, saved.clicks),
    posts: merge(hints.posts, saved.posts),
    requests: merge(hints.requests, saved.requests),
  };
}

// Pages and frames loading, per tab: a download that starts as a navigation shows up here with its tab.
chrome.webRequest.onBeforeRequest.addListener((details) => {
  if (details.tabId < 0) return;
  hints.requests.push({ tabId: details.tabId, url: details.url, at: Date.now() });
  saveHints();
}, { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "sub_frame", "other"] });

chrome.tabs.onRemoved.addListener((tabId) => {
  delete hints.keys[tabId];
  saveHints();
});

// The tab a download came from: the newest page load or link click for its address. Unknown → null, and then
// nothing tab-based (keys held, the tab's site) is used for it.
async function tabOf(item, h) {
  const urls = [item.url, item.finalUrl].filter(Boolean);
  const seen = [...h.requests, ...h.clicks].filter((m) => m.tabId != null && urls.some((u) => HaulRules.sameUrl(u, m.url)));
  if (!seen.length) return { tabId: null, tabUrl: "" };
  const tabId = seen.sort((a, b) => b.at - a.at)[0].tabId;
  let tabUrl = "";
  try { tabUrl = (await chrome.tabs.get(tabId))?.url || ""; } catch {}
  return { tabId, tabUrl };
}

async function reasonToSkip(item, s) {
  const h = await loadHints();
  const ctx = { now: Date.now(), pausedUntil: await pausedUntil(), mac, ...h, ...(await tabOf(item, h)) };
  return HaulRules.skipReason(item, s, ctx);
}

// --- Catch downloads the moment the browser starts them and give them to Haul instead. ----------------------
// The browser's download is only paused while Haul is asked; it is removed once Haul has accepted it, and resumed
// if Haul can't take it, so no download is ever lost and it keeps its cookies, referrer and private/container profile.
chrome.downloads.onCreated.addListener(async (item) => {
  const url = item.finalUrl || item.url;
  const s = await settings();
  let why = await reasonToSkip(item, s);
  if (why) return console.debug("Haul: left to the browser (" + why + "):", url);
  appUp.at = 0;   // ask afresh: a stale "running" would pause downloads for nothing
  if (!(await haulRunning())) return;   // Haul closed: the browser downloads as usual
  // The click note from the page may arrive just after the download starts: look once more.
  why = await reasonToSkip(item, s);
  if (why) return console.debug("Haul: left to the browser (" + why + "):", url);

  try {
    await chrome.downloads.pause(item.id);
  } catch {
    return;   // couldn't hold it (finished already, or not pausable): the browser keeps it
  }
  const [held] = await chrome.downloads.search({ id: item.id }).catch(() => []);
  if (held?.state === "complete") return;   // finished before we could hold it: keep the browser's copy

  const name = HaulRules.fileName(item);
  try {
    await sendToHaul({
      url, filename: item.filename ? name : undefined, referrer: item.referrer,
      storeId: await cookieStoreFor(item),
    });
  } catch (e) {
    console.warn("Haul: could not hand over the download, the browser continues it", e);
    giveBack(item);
    return;
  }
  await chrome.downloads.cancel(item.id).catch(() => {});
  chrome.downloads.erase({ id: item.id }).catch(() => {});
});

// Haul couldn't take it: let the browser carry on with its own download (same request, same profile). Only if
// that is impossible, start it again in the browser with as much of the original context as the API allows.
async function giveBack(item) {
  try {
    await chrome.downloads.resume(item.id);
    return;
  } catch {}
  const [now] = await chrome.downloads.search({ id: item.id }).catch(() => []);
  if (now && (now.state === "in_progress" || now.state === "complete")) return;
  restartInBrowser(item.finalUrl || item.url, { cookieStoreId: item.cookieStoreId, incognito: item.incognito, referrer: item.referrer });
}

// A download made by the extension (onCreated leaves those alone). Firefox takes the cookie store and private
// flag; Chrome refuses a Referer header (then it goes without) and has no way to aim at an incognito window.
function restartInBrowser(url, { cookieStoreId, incognito, referrer } = {}) {
  const options = { url };
  if (isFirefox && cookieStoreId) options.cookieStoreId = cookieStoreId;
  if (isFirefox && incognito) options.incognito = true;
  const withReferrer = referrer && /^https?:/i.test(referrer)
    ? { ...options, headers: [{ name: "Referer", value: referrer }] } : options;
  return chrome.downloads.download(withReferrer)
    .catch(() => chrome.downloads.download(options))
    .catch((e) => console.warn("Haul: the browser could not download", url, e));
}

// --- Right-click menus. ----------------------------------------------------------------------------------
function createMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "haul-link", title: "Download with Haul", contexts: ["link"] });
    chrome.contextMenus.create({ id: "haul-media", title: "Download with Haul", contexts: ["video", "audio", "image"] });
    chrome.contextMenus.create({ id: "haul-links", title: "Download all links in the selection with Haul", contexts: ["selection"] });
    chrome.contextMenus.create({ id: "haul-page-links", title: "Download all links on this page with Haul", contexts: ["page"] });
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
  if (info.menuItemId === "haul-page-links") return sendPageLinks(info, tab, storeId);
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

// "Download all links on this page": the page (catch.js) lists its links, images, videos and sounds; Haul shows them
// as a list to pick from (POST /links). Haul versions without that list answer 404/501 (or drop the large request).
const NOT_YET = "Your Haul version can't pick from page links yet. Select part of the page, then right-click › " +
  "“Download all links in the selection with Haul”.";
const MAX_LINKS_BYTES = 2 * 1024 * 1024 - 64 * 1024;

async function sendPageLinks(info, tab, storeId) {
  if (!tab?.id) return;
  if (!(await haulRunning())) return notifyNotRunning(tab);
  let page;
  try {
    page = await chrome.tabs.sendMessage(tab.id, { type: "page-links" }, { frameId: info.frameId ?? 0 });
  } catch {
    return toast(tab, "Haul can't read this page. Reload it and try again.");
  }
  let links = (page?.links || []).slice(0, 5000);
  if (!links.length) return toast(tab, "There are no links on this page.");
  const pageUrl = page.pageUrl || info.pageUrl || tab.url;
  const body = {
    links, pageUrl, pageTitle: page.pageTitle || tab.title, referrer: pageUrl,
    // The page's own cookies: Haul sends them only to links on the page's site.
    cookies: (await cookieHeader(pageUrl, storeId)) || undefined,
    userAgent: navigator.userAgent,
  };
  let json = JSON.stringify(body);
  if (json.length > MAX_LINKS_BYTES) {   // too much text: keep the addresses
    body.links = links = links.map(({ url }) => ({ url }));
    while ((json = JSON.stringify(body)).length > MAX_LINKS_BYTES) body.links = links = links.slice(0, Math.floor(links.length * 0.9));
  }
  let status = 0;
  try {
    const r = await fetch(HAUL + "/links", { method: "POST", headers: { "Content-Type": "application/json" }, body: json });
    status = r.status;
  } catch {}
  if (status >= 200 && status < 300) {
    toast(tab, `Sent ${links.length} link${links.length === 1 ? "" : "s"} to Haul: pick the ones to download there.`);
  } else if (status === 0 && !(await haulRunning())) {
    notifyNotRunning(tab);
  } else {
    toast(tab, NOT_YET);   // 404 (older Haul), 501 (no list window), 413, or the request was dropped
  }
  return status;
}

// --- Messages from the pages and the popup. ---------------------------------------------------------------
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  switch (msg.type) {
    case "keys": {   // modifier keys pressed or released (real key presses only)
      const tabId = sender.tab?.id;
      if (tabId == null) return;
      const mods = msg.mods || {};
      if (mods.alt || mods.shift || mods.ctrl || mods.meta) hints.keys[tabId] = { mods, at: Date.now() };
      else delete hints.keys[tabId];
      saveHints();
      return;
    }
    case "click": {   // a real click on a link, or with a modifier key
      const tabId = sender.tab?.id ?? null;
      hints.clicks.push({ tabId, url: msg.url || "", mods: msg.mods || {}, at: Date.now() });
      saveHints();
      // Firefox ignores Alt-click on links (Chrome and Edge download the link): do what they do.
      if (isFirefox && msg.link && msg.mods?.alt && /^https?:/i.test(msg.url || "")) {
        settings().then((s) => {
          if (s.bypassKey === "alt" && HaulRules.bypassHeld(msg.mods, s)) {
            restartInBrowser(msg.url, { cookieStoreId: sender.tab?.cookieStoreId, incognito: sender.tab?.incognito, referrer: sender.url });
          }
        });
      }
      return;
    }
    case "form-post":
      hints.posts.push({ tabId: sender.tab?.id ?? null, url: msg.url || "", at: Date.now() });
      saveHints();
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

function toast(tab, text) {
  if (!tab?.id) return;
  chrome.tabs.sendMessage(tab.id, { type: "toast", text }, { frameId: 0 }).catch(() => {});
}

function notifyNotRunning(tab) {
  toast(tab, "Haul isn't running. Open the Haul app and try again.");
}
