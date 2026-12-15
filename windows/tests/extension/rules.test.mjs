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
const ctx = (over = {}) => ({ now, pausedUntil: 0, altHeldSince: 0, bypass: [], posts: [], ...over });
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

test("Alt: held, or a recent Alt-click on that link or just now", () => {
  assert.equal(skip({}, {}, { altHeldSince: now - 500 }), "Alt key held");
  assert.equal(skip({}, {}, { altHeldSince: now - 60000 }), "");   // stale (key-up lost)
  const url = item().url;
  assert.equal(skip({}, {}, { bypass: [{ url, at: now - 10000 }] }), "Alt-click");
  assert.equal(skip({}, {}, { bypass: [{ url: "https://x/other", at: now - 1000 }] }), "Alt-click");   // any, within 3 s
  assert.equal(skip({}, {}, { bypass: [{ url: "https://x/other", at: now - 5000 }] }), "");
  assert.equal(skip({}, {}, { bypass: [{ url, at: now - 30000 }] }), "");
  // matched on the address after redirects too
  assert.equal(skip({ finalUrl: "https://cdn.example.net/big.zip" }, {}, { bypass: [{ url: "https://cdn.example.net/big.zip#x", at: now - 9000 }] }), "Alt-click");
});

test("forms sent with POST", () => {
  const url = item().url;
  assert.equal(skip({}, {}, { posts: [{ url, at: now - 8000 }] }), "form sent with POST");
  assert.equal(skip({}, {}, { posts: [{ url: "https://x/form", at: now - 8000 }] }), "");
});

test("site exceptions: download host, redirect host, page (referrer) host, active tab without referrer", () => {
  assert.equal(skip({}, { siteExceptions: "example.com" }), "site exception example.com");
  assert.equal(skip({}, { siteExceptions: "other.org\nfiles.example.com" }), "site exception files.example.com");
  assert.equal(skip({ url: "https://cdn.net/a.zip" }, { siteExceptions: "www.example.com" }), "site exception www.example.com");
  assert.equal(skip({ url: "https://cdn.net/a.zip", finalUrl: "https://dl.mirror.org/a.zip", referrer: "" }, { siteExceptions: "mirror.org" }), "site exception mirror.org");
  assert.equal(skip({ url: "https://cdn.net/a.zip", referrer: "", tabUrl: "https://shop.test/x" }, { siteExceptions: "shop.test" }), "site exception shop.test");
  assert.equal(skip({ url: "https://cdn.net/a.zip", tabUrl: "https://shop.test/x" }, { siteExceptions: "shop.test" }), "");   // referrer wins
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
