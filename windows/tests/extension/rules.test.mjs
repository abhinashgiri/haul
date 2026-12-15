// Unit tests for BrowserExtension/rules.js (which downloads the extension hands to Haul). No browser, no deps:
//   node --test windows/tests/extension/rules.test.mjs
import test from "node:test";
import assert from "node:assert/strict";
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const R = require("../../../BrowserExtension/rules.js");

const now = 1_000_000_000;
const item = (over = {}) => ({
  url: "https://files.example.com/big.zip", referrer: "https://www.example.com/page", filename: "",
  totalBytes: 50e6, state: "in_progress", incognito: false, ...over,
});
const ctx = (over = {}) => ({ now, pausedUntil: 0, mac: false, tabId: null, tabUrl: "", keys: {}, clicks: [], posts: [], ...over });
const ALT = { alt: true }, SHIFT = { shift: true }, CTRL = { ctrl: true }, META = { meta: true };
const skip = (i = {}, s = {}, c = {}) => R.skipReason(item(i), s, ctx(c));

test("an ordinary download is caught", () => {
  assert.equal(skip(), "");
});

test("settings: off, paused, size, type", () => {
  assert.equal(skip({}, { enabled: false }), "turned off");
  assert.equal(skip({}, {}, { pausedUntil: now + 1000 }), "paused");
  assert.equal(skip({}, {}, { pausedUntil: now - 1 }), "");
  assert.equal(skip({ totalBytes: 2e6 }, { minSizeMB: 5 }), "smaller than the minimum size");
  assert.equal(skip({ totalBytes: 0, fileSize: 0 }, { minSizeMB: 5 }), "");   // unknown size: catch
  assert.equal(skip({}, { skipExtensions: ".ZIP, exe" }), "file type");
  assert.equal(skip({ filename: "C:\\Users\\me\\Downloads\\setup.EXE" }, { skipExtensions: "exe" }), "file type");
});

test("blob:, data:, finished, extension-made and private downloads stay in the browser", () => {
  assert.equal(skip({ url: "blob:https://example.com/1234" }), "not a web address");
  assert.equal(skip({ url: "data:text/plain,hi" }), "not a web address");
  assert.equal(skip({ url: "ftp://example.com/a" }), "not a web address");
  assert.equal(skip({ state: "complete" }), "not in progress");
  assert.equal(skip({ byExtensionId: "abc" }), "started by an extension");
  assert.equal(skip({ incognito: true }), "private window");
  assert.equal(skip({ incognito: true }, { catchPrivate: true }), "");
});

test("bypass key: held in the download's own tab, or a click on that link (or in that tab just now)", () => {
  const url = item().url;
  assert.equal(skip({}, {}, { tabId: 7, keys: { 7: { mods: ALT, at: now - 500 } } }), "bypass key held");
  assert.equal(skip({}, {}, { tabId: 8, keys: { 7: { mods: ALT, at: now - 500 } } }), "");          // another tab
  assert.equal(skip({}, {}, { tabId: null, keys: { 7: { mods: ALT, at: now - 500 } } }), "");       // tab unknown
  assert.equal(skip({}, {}, { tabId: 7, keys: { 7: { mods: ALT, at: now - 60000 } } }), "");       // stale (key-up lost)
  assert.equal(skip({}, {}, { clicks: [{ tabId: 3, url, mods: ALT, at: now - 10000 }] }), "bypass-key click");
  assert.equal(skip({}, {}, { tabId: 3, clicks: [{ tabId: 3, url: "https://x/other", mods: ALT, at: now - 1000 }] }), "bypass-key click");
  assert.equal(skip({}, {}, { tabId: 4, clicks: [{ tabId: 3, url: "https://x/other", mods: ALT, at: now - 1000 }] }), "");
  assert.equal(skip({}, {}, { tabId: null, clicks: [{ tabId: 3, url: "https://x/other", mods: ALT, at: now - 1000 }] }), "");
  assert.equal(skip({}, {}, { clicks: [{ tabId: 3, url, mods: ALT, at: now - 30000 }] }), "");
  assert.equal(skip({}, {}, { clicks: [{ tabId: 3, url, mods: {}, at: now - 100 }] }), "");          // plain click
  // matched on the address after redirects too
  assert.equal(skip({ finalUrl: "https://cdn.example.net/big.zip" }, {}, { clicks: [{ url: "https://cdn.example.net/big.zip#x", mods: ALT, at: now - 9000 }] }), "bypass-key click");
  // the key is a setting
  assert.equal(skip({}, { bypassKey: "shift" }, { clicks: [{ url, mods: ALT, at: now - 100 }] }), "");
  assert.equal(skip({}, { bypassKey: "shift" }, { clicks: [{ url, mods: SHIFT, at: now - 100 }] }), "bypass-key click");
  assert.equal(skip({}, { bypassKey: "none" }, { clicks: [{ url, mods: ALT, at: now - 100 }] }), "");
  assert.equal(skip({}, { bypassKey: "bogus" }, { clicks: [{ url, mods: ALT, at: now - 100 }] }), "bypass-key click");
});

test("force key (Ctrl, ⌘ on a Mac) on that link beats pause, sites, type and size — not POST, private or off", () => {
  const url = item().url;
  const forced = { clicks: [{ tabId: 1, url, mods: CTRL, at: now - 2000 }] };
  const rules = { siteExceptions: "example.com", skipExtensions: "zip", minSizeMB: 100 };
  assert.equal(skip({}, rules, { ...forced, pausedUntil: now + 1000 }), "");
  assert.equal(skip({}, rules, { ...forced, tabId: 1, keys: { 1: { mods: ALT, at: now } } }), "");
  assert.equal(skip({}, rules, { clicks: [{ url: "https://x/other", mods: CTRL, at: now - 100 }] }), "site exception example.com");
  assert.equal(skip({}, rules, { clicks: [{ url, mods: CTRL, at: now - 20000 }] }), "site exception example.com");
  assert.equal(skip({}, { ...rules, forceKey: "none" }, forced), "site exception example.com");
  assert.equal(skip({}, rules, { ...forced, mac: true }), "site exception example.com");                  // Mac: ⌘, not Ctrl
  assert.equal(skip({}, rules, { clicks: [{ url, mods: META, at: now - 100 }], mac: true }), "");
  assert.equal(skip({}, rules, { clicks: [{ url, mods: { ctrl: true, alt: true }, at: now - 100 }] }), "bypass-key click"); // both: bypass wins
  assert.equal(skip({}, {}, { ...forced, posts: [{ url, at: now - 100 }] }), "form sent with POST");
  assert.equal(skip({ incognito: true }, {}, forced), "private window");
  assert.equal(skip({}, { enabled: false }, forced), "turned off");
});

test("forms sent with POST", () => {
  const url = item().url;
  assert.equal(skip({}, {}, { posts: [{ url, at: now - 8000 }] }), "form sent with POST");
  assert.equal(skip({}, {}, { posts: [{ url: "https://x/form", at: now - 8000 }] }), "");
  assert.equal(skip({}, {}, { tabId: 2, posts: [{ tabId: 2, url: "https://x/form", at: now - 1000 }] }), "");   // another address
  assert.equal(skip({ finalUrl: "https://cdn.example.com/after-redirect.zip" }, {}, { posts: [{ url, at: now - 1000 }] }), "form sent with POST");
});

test("site exceptions: download host, redirect host, page (referrer) host, the download's own tab", () => {
  assert.equal(skip({}, { siteExceptions: "example.com" }), "site exception example.com");
  assert.equal(skip({}, { siteExceptions: "other.org\nfiles.example.com" }), "site exception files.example.com");
  assert.equal(skip({ url: "https://cdn.net/a.zip" }, { siteExceptions: "www.example.com" }), "site exception www.example.com");
  assert.equal(skip({ url: "https://cdn.net/a.zip", finalUrl: "https://dl.mirror.org/a.zip", referrer: "" }, { siteExceptions: "mirror.org" }), "site exception mirror.org");
  assert.equal(skip({ url: "https://cdn.net/a.zip", referrer: "" }, { siteExceptions: "shop.test" }, { tabId: 4, tabUrl: "https://shop.test/x" }), "site exception shop.test");
  assert.equal(skip({ url: "https://cdn.net/a.zip", referrer: "" }, { siteExceptions: "shop.test" }), "");   // tab unknown
  assert.equal(skip({}, { siteExceptions: "ample.com" }), "");   // not a suffix match on a partial label
});

test("site patterns", () => {
  assert.deepEqual(R.parseSites("Example.com, *.foo.org\nhttps://user@www.Bar.net:8080/path?q#f\n# note\n  \n*\n[::1]:80"),
    ["example.com", "*.foo.org", "www.bar.net", "[::1]"]);
  assert.ok(R.siteMatches("a.b.foo.org", "*.foo.org"));
  assert.ok(R.siteMatches("foo.org", "*.foo.org"));
  assert.ok(!R.siteMatches("barfoo.org", "*.foo.org"));
  assert.ok(R.siteMatches("dl3.mirror.net", "dl*.mirror.net"));
  assert.ok(!R.siteMatches("www.mirror.net", "dl*.mirror.net"));
  assert.ok(R.siteMatches("127.0.0.1", "127.0.0.1"));
  assert.equal(R.siteForUrl("https://www.example.com/a"), "example.com");
  assert.equal(R.siteForUrl("chrome://extensions"), "");
  assert.equal(R.removeSites("example.com, a.com # note\nb.com\n# hi\n*.x.org", ["a.com", "b.com"]), "example.com # note\n# hi\n*.x.org");
});

test("page links: the /links body fits the bridge's 2 MiB of UTF-8 (texts dropped first, then the last links)", () => {
  const page = { pageUrl: "https://example.com/", pageTitle: "東京", referrer: "https://example.com/", userAgent: "UA" };
  const small = R.fitLinks({ ...page, links: [{ url: "https://example.com/a", text: "東京" }] });
  assert.deepEqual([small.sent, small.total, small.textsDropped], [1, 1, false]);
  assert.deepEqual(JSON.parse(small.json).links, [{ url: "https://example.com/a", text: "東京" }]);

  // 5,000 links with 300 CJK characters each: ~4.5 MB of UTF-8 although JSON.stringify(...).length is only ~1.7 M.
  const cjk = "東".repeat(300);
  const links = Array.from({ length: 5000 }, (_, i) => ({ url: `https://example.com/files/${i}.zip`, text: cjk }));
  assert.ok(JSON.stringify(links).length < 2 * 1024 * 1024);
  const texts = R.fitLinks({ ...page, links });
  assert.equal(texts.textsDropped, true);
  assert.equal(texts.sent, 5000);
  assert.ok(R.utf8Length(texts.json) <= R.LINKS_MAX_BYTES);

  // Long addresses: only the first links that fit, in page order.
  const long = Array.from({ length: 5000 }, (_, i) => ({ url: `https://example.com/${i}/${"東".repeat(200)}` }));
  const cut = R.fitLinks({ ...page, links: long });
  assert.ok(cut.sent > 1000 && cut.sent < 5000, String(cut.sent));
  assert.ok(R.utf8Length(cut.json) <= R.LINKS_MAX_BYTES);
  assert.ok(R.utf8Length(R.fitLinks({ ...page, links: long.slice(0, cut.sent + 1) }).json) <= R.LINKS_MAX_BYTES);
  assert.deepEqual(JSON.parse(cut.json).links.map((l) => l.url), long.slice(0, cut.sent).map((l) => l.url));

  // More than 5,000: the first 5,000.
  const many = R.fitLinks({ ...page, links: Array.from({ length: 6000 }, (_, i) => ({ url: `https://e.com/${i}` })) });
  assert.deepEqual([many.sent, many.total], [5000, 6000]);
});

test("page links: what the user is told for each answer", () => {
  assert.match(R.linksMessage(200, 12, 12), /^Sent 12 links to Haul/);
  assert.match(R.linksMessage(200, 1, 1), /^Sent 1 link to Haul/);
  assert.match(R.linksMessage(200, 4000, 5000), /first 4000 of 5000/);
  for (const status of [0, 404, 501]) assert.match(R.linksMessage(status, 3, 3), /can't pick from page links yet/);
  assert.match(R.linksMessage(413, 3, 3), /too many links/);
  assert.match(R.linksMessage(400, 3, 3), /couldn't read the links/);
  assert.match(R.linksMessage(500, 3, 3), /error 500/);
  for (const status of [400, 413, 500]) assert.doesNotMatch(R.linksMessage(status, 3, 3), /can't pick from page links yet/);
});

test("Firefox's temporary GUID name is no name: the URL names the file", () => {
  const guid = "82947ad6-eca0-4cbe-89fe-9f20f0a05a74";
  for (const filename of [
    `C:\\Users\\me\\Downloads\\${guid}`, `C:\\Users\\me\\Downloads\\${guid}.part`, `/home/me/Downloads/${guid.toUpperCase()}.tmp`,
    `/tmp/{${guid}}`, `/tmp/${guid}.bin.part`, "", "C:\\Users\\me\\Downloads\\ ",
  ]) {
    const it = item({ url: "http://127.0.0.1:8765/odd.bin", filename });
    assert.equal(R.browserName(it), "", filename);
    assert.equal(R.fileName(it), "odd.bin", filename);
  }
  assert.equal(R.browserName(item({ filename: "/Users/me/Downloads/report.pdf" })), "report.pdf");
  assert.equal(R.browserName(item({ filename: `/x/${guid}-notes.txt` })), `${guid}-notes.txt`);   // a real name that starts with a GUID
  // The type rule looks at the real name, not the placeholder.
  const it = item({ url: "https://x.example/a.iso", filename: `C:\\d\\${guid}.part` });
  assert.equal(R.skipReason(it, { ...R.DEFAULTS, skipExtensions: "iso" }, { now }), "file type");
});
