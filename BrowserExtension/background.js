// Haul browser extension: hands downloads and video pages to the Haul app on this computer.
// Runs as a service worker in Chrome/Edge/Brave (rules.js loaded below) and as an event page in Firefox
// (manifest lists rules.js before this file). Uses the `chrome` namespace, which Firefox also provides (MV3, promises).
if (typeof HaulRules === "undefined" && typeof importScripts === "function") importScripts("rules.js");

const HAUL = "http://127.0.0.1:17823";
const { DEFAULTS } = HaulRules;
const isFirefox = chrome.runtime.getURL("").startsWith("moz-extension:");
let appUp = { ok: false, at: 0, why: "not asked yet" };

// Settings and the pause, kept in memory: read once when the background starts and updated on every change, so a
// new download never waits for storage (Firefox's storage can take seconds on first use on a busy PC, and Firefox
// can't pause a download while we wait). null = not read yet.
let settingsNow = null;
let pausedNow = null;
// storage.sync can be slow to answer the first time (Firefox opens its sync database then): a copy in storage.local
// answers if sync hasn't within a second. No copy yet means the settings were never read in this profile: defaults.
function keepSettingsCopy() { chrome.storage.local.set({ settingsCopy: settingsNow }).catch(() => {}); }
function settingsFromCopy() {
  return chrome.storage.local.get("settingsCopy")
    .then((v) => { settingsNow ||= { ...DEFAULTS, ...(v.settingsCopy || {}) }; })
    .catch(() => {});
}
const settingsReady = new Promise((resolve) => {
  const fromSync = chrome.storage.sync.get(Object.keys(DEFAULTS))
    .then((v) => { settingsNow = { ...DEFAULTS, ...v }; keepSettingsCopy(); });
  fromSync.then(resolve, () => settingsFromCopy().then(resolve));
  setTimeout(() => { if (!settingsNow) settingsFromCopy().then(() => { if (settingsNow) resolve(); }); }, 1000);
});
const pausedReady = chrome.storage.local.get("pausedUntil")
  .then((v) => { pausedNow ??= v.pausedUntil || 0; })
  .catch(() => { pausedNow ??= 0; });
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === "sync") {
    const changed = {};
    for (const key of Object.keys(DEFAULTS)) if (key in changes) changed[key] = changes[key].newValue ?? DEFAULTS[key];
    if (settingsNow) { Object.assign(settingsNow, changed); keepSettingsCopy(); }
  }
  if (area === "local" && "pausedUntil" in changes) pausedNow = changes.pausedUntil.newValue || 0;
});

async function settings() {
  if (!settingsNow) await settingsReady;
  return { ...DEFAULTS, ...settingsNow };
}

// Waits at most `ms` for `promise`; then gives `fallback` instead.
function within(promise, ms, fallback) {
  let timer;
  return Promise.race([promise, new Promise((resolve) => { timer = setTimeout(() => resolve(fallback), ms); })])
    .finally(() => clearTimeout(timer));
}
const LATE = Symbol("too slow");

// Is the Haul app running? Kept warm (a ping at start-up and every 30 s by an alarm, which also wakes Firefox's
// event page), so a new download almost never waits for a check: Firefox can't pause downloads, and a small file
// on a fast line is done within a second. "Running" is trusted for 60 s (if Haul has gone meanwhile, /add fails and
// the browser downloads after all); "not running" only for 5 s, so a Haul started just now is used at once.
// When Haul is closed the connection is refused at once; the timeout only matters for a busy Haul (a slow answer on
// a loaded PC must not count as "closed"). appUp.why says what the last check saw.
const UP_FOR_MS = 60000, DOWN_FOR_MS = 5000;
let pinging = null;
function haulStatusKnown() {
  return Date.now() - appUp.at < (appUp.ok ? UP_FOR_MS : DOWN_FOR_MS);
}
async function haulRunning() {
  if (haulStatusKnown()) return appUp.ok;
  pinging ||= (async () => {
    const started = Date.now();
    try {
      const r = await fetch(HAUL + "/ping", { method: "POST", signal: AbortSignal.timeout(3000) });
      appUp = { ok: r.ok, at: Date.now(), why: `ping answered ${r.status} in ${Date.now() - started} ms` };
    } catch (e) {
      appUp = { ok: false, at: Date.now(), why: `ping failed after ${Date.now() - started} ms (${e?.name || e})` };
    } finally {
      pinging = null;
    }
    return appUp.ok;
  })();
  return pinging;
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
// Only real key presses and clicks reach here (catch.js ignores events a page script makes up). Everything is kept
// per tab, so a key held in one tab never changes what happens to a download from another, and a busy tab can't
// push out another tab's notes. In memory; saved to storage.session (at most once a second) and read back once
// when the service worker / event page starts, so a restart in between loses nothing.
const HINT_TTL = 30000;     // notes older than this no longer matter
const PER_TAB = 40;         // newest notes kept per tab and kind
const NO_TAB = "none";      // clicks from frames the browser gives no tab for
const session = chrome.storage.session;
const mac = /Mac/i.test(navigator.userAgent);
let hintTabs = {};          // {[tabId]: {keys?: {mods, at}, clicks: [], posts: [], requests: []}}

const hintsReady = (async () => {
  let saved = {};
  try { saved = (await session?.get("hintTabs"))?.hintTabs || {}; } catch {}
  // Notes that arrived while loading are newer: keep both, saved ones first.
  for (const [tabId, old] of Object.entries(saved)) {
    const now = hintTabs[tabId] || {};
    hintTabs[tabId] = {
      keys: now.keys || old.keys,
      clicks: [...(old.clicks || []), ...(now.clicks || [])],
      posts: [...(old.posts || []), ...(now.posts || [])],
      requests: [...(old.requests || []), ...(now.requests || [])],
    };
  }
})();

let saveTimer = 0;
function saveHintsSoon() {
  if (saveTimer) return;
  saveTimer = setTimeout(async () => {
    saveTimer = 0;
    await hintsReady;
    pruneHints();
    session?.set({ hintTabs }).catch(() => {});
  }, 1000);
}

function pruneHints() {
  const now = Date.now();
  for (const [tabId, t] of Object.entries(hintTabs)) {
    for (const kind of ["clicks", "posts", "requests"]) t[kind] = (t[kind] || []).filter((m) => now - m.at < HINT_TTL).slice(-PER_TAB);
    if (t.keys && now - t.keys.at > HINT_TTL) delete t.keys;
    if (!t.keys && !t.clicks.length && !t.posts.length && !t.requests.length) delete hintTabs[tabId];
  }
}

function note(tabId, kind, entry) {
  const key = tabId ?? NO_TAB;
  const t = (hintTabs[key] ||= { clicks: [], posts: [], requests: [] });
  if (kind === "keys") {
    if (entry) t.keys = entry; else delete t.keys;
  } else {
    t[kind] = [...(t[kind] || []), { tabId: tabId ?? null, ...entry }].slice(-PER_TAB);
  }
  saveHintsSoon();
}

// The notes as rules.js wants them (flat lists).
let hintsLoaded = false;
hintsReady.then(() => { hintsLoaded = true; });
function hintsNow() {
  pruneHints();
  const flat = { keys: {}, clicks: [], posts: [], requests: [] };
  for (const [tabId, t] of Object.entries(hintTabs)) {
    if (t.keys) flat.keys[tabId] = t.keys;
    flat.clicks.push(...t.clicks);
    flat.posts.push(...t.posts);
    flat.requests.push(...t.requests);
  }
  return flat;
}

// Pages and frames loading: a download that starts as a navigation shows up here with its tab. Requests that aren't
// GET (forms sent with POST, also by script) are noted as such: Haul could only repeat them as a GET.
chrome.webRequest.onBeforeRequest.addListener((details) => {
  if (details.tabId < 0) return;
  const entry = { url: details.url, at: Date.now() };
  note(details.tabId, "requests", entry);
  if (details.method && details.method !== "GET") note(details.tabId, "posts", entry);
}, { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "sub_frame"] });

chrome.tabs.onRemoved.addListener((tabId) => {
  delete hintTabs[tabId];
  saveHintsSoon();
});

// The tab a download came from: the newest page load or link click for its address. Unknown → null, and then
// nothing tab-based (keys held, the tab's site) is used for it.
async function tabOf(item, h) {
  const urls = [item.url, item.finalUrl].filter(Boolean);
  const seen = [...h.requests, ...h.clicks].filter((m) => m.tabId != null && urls.some((u) => HaulRules.sameUrl(u, m.url)));
  if (!seen.length) return { tabId: null, tabUrl: "" };
  const tabId = seen.sort((a, b) => b.at - a.at)[0].tabId;
  let tabUrl = null;   // null: couldn't be read in time
  try {
    const tab = await within(chrome.tabs.get(tabId), 500, LATE);
    tabUrl = tab === LATE ? null : tab?.url || "";
  } catch { tabUrl = ""; }
  return { tabId, tabUrl };
}

// Why the download stays in the browser ("" = Haul takes it). Every step is bounded; whatever can't be known in
// time gives the safe answer (the browser keeps the download). `stages` collects how long each step took.
async function reasonToSkip(item, stages) {
  const timed = async (name, promise, ms) => {
    const t = Date.now();
    const value = await within(promise, ms, LATE);
    stages.push(`${name} ${Date.now() - t}ms${value === LATE ? " (too slow)" : ""}`);
    return value;
  };
  const s = settingsNow ? { ...settingsNow } : await timed("settings", settingsReady.then(() => ({ ...settingsNow })), 1500);
  if (s === LATE) return "the settings couldn't be read in time";
  const paused = pausedNow ?? await timed("pause", pausedReady.then(() => pausedNow), 1000);
  if (paused === LATE) return "the pause setting couldn't be read in time";
  // Notes from pages arrive in memory at once; storage only adds the ones from before a restart of the background.
  if (!hintsLoaded) await timed("saved notes", hintsReady, 1000);   // too slow: go on with the notes in memory
  const h = hintsNow();
  const tab = await timed("tab", tabOf(item, h), 800);
  if (tab === LATE || tab.tabUrl === null) {
    if (String(s.siteExceptions || "").trim()) return "the download's tab couldn't be read in time (site exceptions)";
  }
  const where = tab === LATE ? { tabId: null, tabUrl: "" } : { tabId: tab.tabId, tabUrl: tab.tabUrl || "" };
  return HaulRules.skipReason(item, s, { now: Date.now(), pausedUntil: paused, mac, ...h, ...where });
}

// --- Catch downloads the moment the browser starts them and give them to Haul instead. ----------------------
// Chrome/Edge: the browser's download is only paused while Haul is asked; it is removed once Haul has accepted it
// and resumed if Haul can't take it, so it keeps its cookies, referrer and incognito profile.
// Firefox: pausing a download the server can't resume cancels it, so there the download is cancelled once the rules
// and Haul's /ping (cached 15 s, asked in parallel with the rules) say yes, and only if Haul then refuses is it
// started again in Firefox with its cookie store, private flag and referrer. (Downloads that answer a POST are never
// taken, so nothing needs a request body repeated.) Every step is quick: a small file on a fast line can finish
// before the extension acts, and then the browser simply keeps it.
//
// Each decision goes to `haulLog` (the newest 200, with milliseconds since the download appeared), so a test or a
// curious user (the extension's console: `haulLog`) can see why a download went where it went.
const haulLog = [];
function logDecision(item, started, text) {
  haulLog.push(`${new Date().toISOString().slice(11, 23)} +${Date.now() - started}ms #${item.id} ${item.finalUrl || item.url}: ${text}`);
  if (haulLog.length > 200) haulLog.splice(0, haulLog.length - 200);
  console.debug("Haul:", haulLog[haulLog.length - 1]);
}

chrome.downloads.onCreated.addListener(async (item) => {
  const started = Date.now();
  const log = (text) => logDecision(item, started, text);
  const url = item.finalUrl || item.url;
  log(`new download (${item.state}${item.byExtensionId ? ", by an extension" : ""})`);
  const known = haulStatusKnown();
  const running = haulRunning();   // answered from the warm status, or a ping in parallel with the rules
  // Every wait before the browser lets go of the download is bounded; `stages` names the slow one if any.
  const stages = [];
  const took = () => (stages.length ? ` [${stages.join(", ")}]` : "");
  let why = await reasonToSkip(item, stages);
  if (why) return log("left to the browser: " + why + took());
  const t = Date.now();
  const up = await within(running, 3500, false);
  stages.push(`Haul ${Date.now() - t}ms`);
  if (!up) return log(`left to the browser: Haul isn't running (${appUp.why})` + took());
  // The click note from the page may arrive just after the download starts: look once more.
  why = await reasonToSkip(item, stages);
  if (why) return log("left to the browser: " + why + took());

  const t2 = Date.now();
  try {
    await (isFirefox ? chrome.downloads.cancel(item.id) : chrome.downloads.pause(item.id));
  } catch (e) {
    stages.push(`${isFirefox ? "cancel" : "pause"} ${Date.now() - t2}ms (failed)`);
    return log(`left to the browser: couldn't ${isFirefox ? "cancel" : "pause"} it (${e?.message || e})` + took());
  }
  stages.push(`${isFirefox ? "cancel" : "pause"} ${Date.now() - t2}ms`);
  const [held] = await chrome.downloads.search({ id: item.id }).catch(() => []);
  if (held?.state === "complete") return log("left to the browser: it finished before Haul could take it");
  log(`${isFirefox ? "cancelled in Firefox" : "paused"}, asking Haul (Haul status ${known ? "known" : "checked now"}: ${appUp.why})${took()}`);

  // Only Chromium's name is final when the download appears: Firefox's is a temporary GUID or a guess made before the
  // server answered, so in Firefox Haul names the file itself (Content-Disposition, then the URL).
  const name = isFirefox ? "" : HaulRules.browserName(item);
  try {
    await sendToHaul({
      url, filename: name || undefined, referrer: item.referrer,
      storeId: await cookieStoreFor(item),
    });
  } catch (e) {
    log(`Haul refused (${e?.message || e}): the browser does it`);
    giveBack(item);
    return;
  }
  log("sent to Haul");
  await chrome.downloads.cancel(item.id).catch(() => {});
  chrome.downloads.erase({ id: item.id }).catch(() => {});
});

// Haul couldn't take it: let the browser carry on with its own download (same request, same profile). Only if
// that is impossible (Firefox: it was cancelled), start it again in the browser with as much of the original
// context as the API allows.
async function giveBack(item) {
  if (!isFirefox) {
    try {
      await chrome.downloads.resume(item.id);
      return;
    } catch {}
    const [now] = await chrome.downloads.search({ id: item.id }).catch(() => []);
    if (now && (now.state === "in_progress" || now.state === "complete")) return;
  }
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
// Keep the status warm (see haulRunning). 30 s is the shortest period Chrome allows; Firefox accepts it too.
chrome.alarms.create("haul-ping", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name !== "haul-ping") return;
  appUp.at = 0;
  haulRunning();
});
haulRunning();   // every time the background starts (also when woken by a download or a message)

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
async function sendPageLinks(info, tab, storeId) {
  if (!tab?.id) return;
  if (!(await haulRunning())) return notifyNotRunning(tab);
  let page;
  try {
    page = await chrome.tabs.sendMessage(tab.id, { type: "page-links" }, { frameId: info.frameId ?? 0 });
  } catch {
    return toast(tab, "Haul can't read this page. Reload it and try again.");
  }
  if (!page?.links?.length) return toast(tab, "There are no links on this page.");
  const pageUrl = page.pageUrl || info.pageUrl || tab.url;
  const fit = HaulRules.fitLinks({
    links: page.links, pageUrl, pageTitle: page.pageTitle || tab.title, referrer: pageUrl,
    // The page's own cookies: Haul sends them only to links on the page's site (BridgeLinksRequest.CookiesFor).
    cookies: (await cookieHeader(pageUrl, storeId)) || undefined,
    userAgent: navigator.userAgent,
  });
  let status = 0;
  try {
    const r = await fetch(HAUL + "/links", { method: "POST", headers: { "Content-Type": "application/json" }, body: fit.json });
    status = r.status;
  } catch {}
  if (status === 0) {
    appUp.at = 0;
    if (!(await haulRunning())) {
      notifyNotRunning(tab);
      return status;
    }
  }
  toast(tab, HaulRules.linksMessage(status, fit.sent, fit.total));
  return status;
}

// --- Messages from the pages and the popup. ---------------------------------------------------------------
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  switch (msg.type) {
    case "keys": {   // modifier keys pressed or released (real key presses only)
      const tabId = sender.tab?.id;
      if (tabId == null) return;
      const mods = msg.mods || {};
      note(tabId, "keys", mods.alt || mods.shift || mods.ctrl || mods.meta ? { mods, at: Date.now() } : null);
      return;
    }
    case "click":   // a real click on a link, or with a modifier key
      note(sender.tab?.id, "clicks", { url: msg.url || "", mods: msg.mods || {}, at: Date.now() });
      return;
    case "alt-link":   // a real Alt-click on a link that the page didn't handle itself (Firefox only sends it)
      // Firefox ignores Alt-click on links (Chrome and Edge download the link): do what they do.
      if (isFirefox && msg.mods?.alt && /^https?:/i.test(msg.url || "")) {
        settings().then((s) => {
          if (s.bypassKey === "alt" && HaulRules.bypassHeld(msg.mods, s)) {
            restartInBrowser(msg.url, { cookieStoreId: sender.tab?.cookieStoreId, incognito: sender.tab?.incognito, referrer: sender.url });
          }
        });
      }
      return;
    case "form-post":
      note(sender.tab?.id, "posts", { url: msg.url || "", at: Date.now() });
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
