// Haul extension: the rules that decide whether a download the browser starts is handed to Haul.
// A plain script with no browser APIs, shared by background.js (Chrome loads it with importScripts, Firefox lists
// it in background.scripts), popup.js, and the Node unit test (windows/tests/extension/rules.test.mjs).
(function (root) {
  "use strict";

  // Settings kept in storage.sync (so they follow the browser profile). pausedUntil lives in storage.local.
  const DEFAULTS = {
    enabled: true,
    minSizeMB: 0,
    skipExtensions: "",
    siteExceptions: "",   // one site per line (or comma separated): example.com, *.example.org, …
    catchPrivate: false,  // private / incognito windows: leave their downloads to the browser unless turned on
    bypassKey: "alt",     // held while clicking: the browser keeps the download ("alt" | "shift" | "none")
    forceKey: "ctrl",     // held while clicking: Haul takes it despite the rules above ("ctrl" = ⌘ on a Mac | "none")
  };
  const BYPASS_KEYS = ["alt", "shift", "none"];
  const FORCE_KEYS = ["ctrl", "none"];

  const PAUSE_MS = 5 * 60 * 1000;   // "Pause catching for 5 minutes"
  const BYPASS_URL_MS = 15000;      // bypass-click on a link: that address is left to the browser for this long,
  const BYPASS_ANY_MS = 3000;       // and so is any download from the same tab this soon after (redirects, scripts)
  const KEY_HELD_MAX_MS = 10000;    // a key held down (no key-up seen) counts for at most this long
  const FORCE_URL_MS = 15000;       // force-click on a link: Haul takes that address for this long
  const POST_URL_MS = 15000;        // a form sent with POST: its answer can't be fetched again with GET
  const POST_ANY_MS = 3000;

  function hostOf(url) {
    try {
      const u = new URL(url);
      if (!/^https?:$/.test(u.protocol)) return "";
      return u.hostname.toLowerCase().replace(/\.$/, "");
    } catch {
      return "";
    }
  }

  // "https://www.Example.com:8080/path" → "www.example.com"; keeps "*" wildcards; "" for blanks and #comments.
  function normalizeSite(entry) {
    let s = String(entry || "").trim().toLowerCase();
    if (!s || s.startsWith("#")) return "";   // a comment
    s = s.replace(/^[a-z][a-z0-9+.-]*:\/\//, "");
    s = s.split(/[/?#]/)[0];
    s = s.replace(/^[^@]*@/, "");
    if (s.startsWith("[")) s = s.slice(0, s.indexOf("]") + 1);   // [IPv6]
    else s = s.replace(/:\d*$/, "");
    return s.replace(/\.+$/, "");
  }

  // One site per line or separated by commas/spaces; "#" starts a comment that runs to the end of the line.
  function parseSites(text) {
    const seen = new Set();
    for (const line of String(text || "").split(/\r?\n/)) {
      for (const part of line.replace(/#.*/, "").split(/[\s,;]+/)) {
        const site = normalizeSite(part);
        if (site && site !== "*") seen.add(site);
      }
    }
    return [...seen];
  }

  // The list text without the given sites (comments and the other entries stay as they were).
  function removeSites(text, sites) {
    const out = [];
    for (const line of String(text || "").split(/\r?\n/)) {
      const comment = (line.match(/#.*/) || [""])[0];
      const kept = line.replace(/#.*/, "").split(/[\s,;]+/).filter((p) => p && !sites.includes(normalizeSite(p)));
      const rebuilt = [kept.join(", "), comment].filter(Boolean).join(" ");
      if (rebuilt || !line.trim()) out.push(rebuilt);
    }
    return out.join("\n").replace(/\n{3,}/g, "\n\n").trim();
  }

  // "example.com" covers example.com and every subdomain; "*" matches any run of characters,
  // and "*.example.com" covers example.com itself too.
  function siteMatches(host, site) {
    if (!host || !site) return false;
    if (site.includes("*")) {
      const escape = (t) => t.replace(/[.+?^${}()|[\]\\]/g, "\\$&").replace(/\*/g, ".*");
      if (new RegExp("^" + escape(site) + "$").test(host)) return true;
      return site.startsWith("*.") && !site.slice(2).includes("*") && host === site.slice(2);
    }
    return host === site || host.endsWith("." + site);
  }

  function matchingSite(hosts, sitesText) {
    const sites = parseSites(sitesText);
    for (const host of hosts) for (const site of sites) if (siteMatches(host, site)) return site;
    return "";
  }

  // The name of the site to add for "Never catch on this site": its host without "www.".
  function siteForUrl(url) {
    const host = hostOf(url);
    return host.replace(/^www\./, "");
  }

  function fileName(item) {
    const fromBrowser = String(item.filename || "").split(/[\\/]/).pop();
    if (fromBrowser) return fromBrowser;
    try {
      return decodeURIComponent(new URL(item.finalUrl || item.url).pathname.split("/").pop() || "");
    } catch {
      return "";
    }
  }

  function extensionOf(name) {
    return name.includes(".") ? name.split(".").pop().toLowerCase() : "";
  }

  const sameUrl = (a, b) => !!a && !!b && a.split("#")[0] === b.split("#")[0];

  // Which modifier keys count, for the user's settings. mods: {alt, shift, ctrl, meta}; mac: ⌘ stands in for Ctrl
  // (Ctrl-click is the right-click on a Mac).
  function bypassHeld(mods, s) {
    const key = BYPASS_KEYS.includes(s.bypassKey) ? s.bypassKey : DEFAULTS.bypassKey;
    return !!mods && key !== "none" && !!mods[key];
  }
  function forceHeld(mods, s, mac) {
    const key = FORCE_KEYS.includes(s.forceKey) ? s.forceKey : DEFAULTS.forceKey;
    return !!mods && key === "ctrl" && !!(mac ? mods.meta : mods.ctrl) && !bypassHeld(mods, s);
  }

  /**
   * Should Haul take over this download? Returns "" to catch it, or the reason it is left to the browser.
   * item: the browser's DownloadItem (url, finalUrl, referrer, filename, totalBytes, fileSize, incognito, state,
   *       byExtensionId).
   * settings: DEFAULTS merged with storage.
   * ctx: { now, pausedUntil, mac,
   *        tabId, tabUrl: the tab the download came from, when known (null / "" when not: then nothing tab-based counts),
   *        keys: {[tabId]: {mods, at}}: modifier keys held in each tab (real key presses only),
   *        clicks: [{tabId, url, mods, at}]: real clicks with a modifier, url = the link ("" if none),
   *        posts: [{tabId, url, at}]: forms sent with POST }.
   */
  function skipReason(item, settings, ctx) {
    const s = { ...DEFAULTS, ...settings };
    const now = ctx.now ?? Date.now();
    const url = item.finalUrl || item.url || "";
    if (!s.enabled) return "turned off";
    // blob: and data: downloads are made inside the page (or by script) and only exist in this browser.
    if (!/^https?:/i.test(item.url || "") || !/^https?:/i.test(url)) return "not a web address";
    if (item.state && item.state !== "in_progress") return "not in progress";
    if (item.byExtensionId) return "started by an extension";
    if (item.incognito && !s.catchPrivate) return "private window";

    const urls = [item.url, item.finalUrl].filter(Boolean);
    const tabId = ctx.tabId ?? null;
    const age = (m) => now - m.at;
    const forUrl = (m, ms) => age(m) >= -1000 && age(m) < ms && urls.some((u) => sameUrl(u, m.url));
    const fromTab = (m, ms) => tabId !== null && m.tabId === tabId && age(m) >= -1000 && age(m) < ms;

    // A form sent with POST: Haul could only send a GET, which isn't the same request.
    if ((ctx.posts || []).some((m) => forUrl(m, POST_URL_MS) || fromTab(m, POST_ANY_MS))) return "form sent with POST";
    // Force key (Ctrl / ⌘) on this very link: Haul takes it whatever the rules below say.
    if ((ctx.clicks || []).some((c) => forceHeld(c.mods, s, ctx.mac) && forUrl(c, FORCE_URL_MS))) return "";

    if (ctx.pausedUntil && ctx.pausedUntil > now) return "paused";
    const held = tabId !== null ? ctx.keys?.[tabId] : null;
    if (held && age(held) < KEY_HELD_MAX_MS && bypassHeld(held.mods, s)) return "bypass key held";
    if ((ctx.clicks || []).some((c) => bypassHeld(c.mods, s) && (forUrl(c, BYPASS_URL_MS) || fromTab(c, BYPASS_ANY_MS))))
      return "bypass-key click";

    const hosts = [hostOf(item.url), hostOf(item.finalUrl), hostOf(item.referrer), hostOf(ctx.tabUrl || "")];
    const site = matchingSite(hosts.filter(Boolean), s.siteExceptions);
    if (site) return "site exception " + site;
    const skip = String(s.skipExtensions).split(/[\s,]+/).filter(Boolean).map((e) => e.replace(/^\./, "").toLowerCase());
    if (skip.includes(extensionOf(fileName(item)))) return "file type";
    const size = item.totalBytes > 0 ? item.totalBytes : item.fileSize;
    if (size > 0 && size < Number(s.minSizeMB || 0) * 1e6) return "smaller than the minimum size";
    return "";
  }

  const api = {
    DEFAULTS, PAUSE_MS, hostOf, normalizeSite, parseSites, removeSites, siteMatches, matchingSite, siteForUrl,
    fileName, extensionOf, skipReason, bypassHeld, forceHeld, sameUrl, BYPASS_KEYS, FORCE_KEYS,
  };
  root.HaulRules = api;
  if (typeof module === "object" && module.exports) module.exports = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
