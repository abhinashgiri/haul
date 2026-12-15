// End-to-end test of the browser extension (BrowserExtension/, shared with the Mac app) against Windows Haul,
// the Windows counterpart of Tests/extension/run.sh + test.mjs (same page, same files, same checks, plus the
// web-page check). Runs `haul --bridge` instead of the app, so it needs no prefs and no window.
//
//   cd windows/tests/extension && npm ci && npx playwright install chromium
//   node run.mjs <path to haul.exe>          (HAUL_PYTHON picks Python; default python on Windows, python3 elsewhere)
//
// Checks: the extension pings Haul; a link the browser starts downloading is caught and arrives byte-identical;
// the video overlay button hands the video to Haul; a web page cannot use the bridge (403, nothing downloaded);
// what is left to the browser (Tests/extension/page/rules.html): Alt-click, Alt held, site exceptions (page site
// and file site), "Pause catching"; fake (script-made) Alt events change nothing; Ctrl/⌘-click forces Haul;
// "Download all links on this page" (list + "not supported" answer) and "… in the selection"; the popup.
// The rules themselves have unit tests: node --test rules.test.mjs
// Exit code 0 only if every check passes. Ports 17823 (bridge), 8765 and 8780 must be free.
import { chromium } from "playwright";
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, "../../..");
const haul = process.argv[2];
if (!haul) {
  console.error("usage: node run.mjs <haul.exe>");
  process.exit(2);
}
const python = process.env.HAUL_PYTHON || (process.platform === "win32" ? "python" : "python3");
// HAUL_EXTENSION: test another unpacked copy (e.g. the Chromium package from BrowserExtension/tools/package.mjs).
const extension = path.resolve(process.env.HAUL_EXTENSION || path.join(root, "BrowserExtension"));
const page = path.join(root, "Tests", "extension", "page");

const work = fs.mkdtempSync(path.join(os.tmpdir(), "haul-ext-"));
const files = path.join(work, "files");
const out = path.join(work, "out");
fs.mkdirSync(files);
fs.mkdirSync(out);
const odd = randomBytes(3_333_333);
fs.writeFileSync(path.join(files, "odd.bin"), odd);
fs.writeFileSync(path.join(files, "evil.bin"), Buffer.alloc(1000, 1));
const small = ["alt", "held", "except1", "except2", "paused", "after", "sel1", "sel2", "synthetic", "forced", "refused"];
// A server that answers forms sent with POST with a file (rangeserver.py only does GET/HEAD); port 8790.
const postAnswers = { "/post1.bin": randomBytes(200_000), "/post2.bin": randomBytes(200_000) };
const postServer = http.createServer((req, res) => {
  const data = req.method === "POST" && postAnswers[req.url];
  req.resume();
  if (!data) return res.writeHead(405).end();
  res.writeHead(200, { "Content-Type": "application/octet-stream", "Content-Length": data.length,
    "Content-Disposition": `attachment; filename="${req.url.slice(1)}"` });
  // Slowly (about 1.5 s), so the download is still running when the extension decides what to do with it.
  let sent = 0;
  const step = () => {
    if (res.destroyed) return;
    const end = Math.min(sent + 20_000, data.length);
    res.write(data.subarray(sent, end));
    sent = end;
    if (sent < data.length) setTimeout(step, 150); else res.end();
  };
  step();
});
for (const name of small) fs.writeFileSync(path.join(files, name + ".bin"), randomBytes(200_000));

const children = [];
let bridgeLog = "";
function start(command, args, name) {
  const child = spawn(command, args, { stdio: ["ignore", "pipe", "pipe"] });
  child.stdout.setEncoding("utf8");
  child.stderr.setEncoding("utf8");
  child.on("error", (e) => console.error(`${name}: ${e.message}`));
  children.push(child);
  return child;
}
function stopAll() {
  for (const c of children) if (c.exitCode === null) c.kill();
}
process.on("exit", stopAll);

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
// Size of a file, or -1 if it isn't there (or vanished between looking and reading).
function sizeOf(f) { try { return fs.statSync(f).size; } catch { return -1; } }

async function until(check, ms) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(250)) if (await check()) return true;
  return check();
}
async function portOpen(port) {
  try {
    await fetch(`http://127.0.0.1:${port}/`, { signal: AbortSignal.timeout(500) });
    return true;
  } catch {
    return false;
  }
}

// Downloads the browser kept for itself must finish there (Playwright saves them) and never reach Haul.
async function keptByBrowser(tab, name, action) {
  const download = tab.waitForEvent("download", { timeout: 15000 });
  await action();
  const d = await download;
  const failure = await d.failure();
  const file = failure ? null : await d.path();
  await sleep(1500);   // give a wrongly caught download time to show up in Haul
  const size = file ? sizeOf(file) : -1;
  return !failure && size === 200_000 && !bridgeLog.includes(`/${name}.bin`) && !fs.existsSync(path.join(out, name + ".bin"));
}
async function caughtByHaul(name) {
  const file = path.join(out, name + ".bin");
  return until(() => sizeOf(file) === 200_000 &&
    Buffer.compare(fs.readFileSync(file), fs.readFileSync(path.join(files, name + ".bin"))) === 0, 20000);
}

async function rulesChecks(ctx, sw) {
  const page = "http://localhost:8780/rules.html";   // another site than the files' 127.0.0.1
  const setSync = (v) => sw.evaluate((v) => chrome.storage.sync.set(v), v);
  const setLocal = (v) => sw.evaluate((v) => chrome.storage.local.set(v), v);
  const tab = await ctx.newPage();

  // 4. Alt-click on a link: the browser downloads it (IDM's bypass key).
  await tab.goto(page);
  check(await keptByBrowser(tab, "alt", () => tab.click("#alt", { modifiers: ["Alt"] })), "Alt-click leaves the download to the browser");

  // 5. Alt held while the page itself starts a download (no click).
  await tab.goto(page);
  await tab.keyboard.down("Alt");
  await sleep(300);
  const held = await keptByBrowser(tab, "held", () => tab.evaluate(() => { location.href = "http://127.0.0.1:8765/held.bin"; }));
  await tab.keyboard.up("Alt");
  check(held, "Alt held leaves the download to the browser");
  await sleep(300);

  await sleep(3500);   // a bypass-key click leaves the next 3 s of downloads from its tab to the browser
  // 6. Site exceptions: the page's site (localhost, from the referrer) and the file's site.
  await setSync({ siteExceptions: "example.org\nlocalhost" });
  await tab.goto(page);
  check(await keptByBrowser(tab, "except1", () => tab.click("#except1")), "site exception (page site) leaves the download to the browser");
  await setSync({ siteExceptions: "# files\n*.0.0.1, 127.0.0.1" });
  await tab.goto(page);
  check(await keptByBrowser(tab, "except2", () => tab.click("#except2")), "site exception (file site) leaves the download to the browser");
  await setSync({ siteExceptions: "" });

  // 7. "Pause catching for 5 minutes".
  await setLocal({ pausedUntil: Date.now() + 5 * 60 * 1000 });
  await tab.goto(page);
  check(await keptByBrowser(tab, "paused", () => tab.click("#paused")), "paused: the browser downloads");
  await setLocal({ pausedUntil: 0 });

  // 8. Catching works again once nothing is excepted (and Alt was released).
  await tab.goto(page);
  await tab.click("#after");
  check(await caughtByHaul("after"), "after the exceptions are removed, downloads go to Haul again");
  // The notes about tabs survive a service-worker restart: saved (within ~1 s) per tab in storage.session.
  await sleep(1500);
  const saved = await sw.evaluate(async () => (await chrome.storage.session.get("hintTabs")).hintTabs || {});
  const savedTab = Object.values(saved).find((t) => (t.requests || []).some((r) => r.url === "http://127.0.0.1:8765/after.bin"));
  check(!!savedTab && (savedTab.clicks || []).some((c) => c.url === "http://127.0.0.1:8765/after.bin"),
    "tab notes (page loads, link clicks) are saved per tab for a restarted service worker");

  // 8a. Haul answers the ping but refuses the download: the browser's own download (only paused meanwhile) carries on.
  await sw.evaluate(() => { self.__send = sendToHaul; sendToHaul = async () => { throw new Error("test: Haul refused"); }; });
  await tab.goto(page);
  await tab.evaluate(() => { const a = document.getElementById("after"); a.id = "refused"; a.href = "http://127.0.0.1:8765/refused.bin"; });
  const refusedKept = await keptByBrowser(tab, "refused", () => tab.click("#refused"));
  await sw.evaluate(() => { sendToHaul = self.__send; });
  check(refusedKept, "Haul refuses the download: the browser finishes it itself (nothing lost)");

  // 8a'. Forms sent with POST stay in the browser (Haul could only send a GET): a button, and a script's
  // form.submit() (no submit event: noticed from the request itself).
  await tab.goto(page);
  check(await keptByBrowser(tab, "post1", () => tab.click("#post1")), "form sent with POST (button): the browser downloads");
  await tab.goto(page);
  check(await keptByBrowser(tab, "post2", () => tab.evaluate(() => document.getElementById("form2").submit())),
    "form sent with POST (script): the browser downloads");

  // 8b. A page can't fake the bypass key: a script-made Alt keydown and Alt-click change nothing (Haul still catches).
  await tab.goto(page);
  await tab.evaluate(() => {
    for (const target of [window, document]) target.dispatchEvent(new KeyboardEvent("keydown", { key: "Alt", altKey: true, bubbles: true }));
    const a = document.getElementById("synthetic");
    a.dispatchEvent(new MouseEvent("mousedown", { altKey: true, bubbles: true, cancelable: true }));
    a.dispatchEvent(new MouseEvent("click", { altKey: true, bubbles: true, cancelable: true }));   // follows the link
  });
  check(await caughtByHaul("synthetic"), "a page's fake Alt key / Alt-click doesn't stop Haul catching");

  // 8c. Force key (Ctrl, ⌘ on a Mac) on a link: Haul takes it although the site is excepted and catching is paused.
  await setSync({ siteExceptions: "localhost" });
  await setLocal({ pausedUntil: Date.now() + 5 * 60 * 1000 });
  await tab.goto(page);
  const opened = ctx.waitForEvent("page", { timeout: 5000 }).catch(() => null);   // Ctrl-click opens a new tab
  await tab.click("#forced", { modifiers: ["ControlOrMeta"] });
  check(await caughtByHaul("forced"), "Ctrl/⌘-click makes Haul take the download despite pause and site exception");
  (await opened)?.close().catch(() => {});
  await setSync({ siteExceptions: "" });
  await setLocal({ pausedUntil: 0 });

  // 8d. "Download all links on this page with Haul": the links the page reports, then the list sent to Haul. haul
  // --bridge has no list window, so it answers 501 and the user is told to use the selection instead.
  await tab.goto(page);
  const listed = await sw.evaluate(async (pageUrl) => {
    const [t] = await chrome.tabs.query({ url: pageUrl });
    return chrome.tabs.sendMessage(t.id, { type: "page-links" }, { frameId: 0 });
  }, page);
  const urls = listed.links.map((l) => l.url);
  const pic = listed.links.find((l) => l.url.endsWith("/none.png"));
  check(urls.includes("http://127.0.0.1:8765/alt.bin") && urls.includes("http://127.0.0.1:8780/clip.mp4") && pic?.text === "A picture" &&
    urls.filter((u) => u.endsWith("/sel1.bin")).length === 1 && !urls.some((u) => /^(mailto|javascript):|#top$/.test(u)),
    `page links listed: links, images, media; no repeats, mail or script links (${urls.length})`);
  const status = await sw.evaluate(async (pageUrl) => {
    const [t] = await chrome.tabs.query({ url: pageUrl });
    return onMenuClicked({ menuItemId: "haul-page-links", frameId: 0, pageUrl }, t);
  }, page);
  const toastText = await tab.locator(".haul-toast").last().textContent({ timeout: 3000 }).catch(() => "");
  check([404, 501].includes(status) && /can't pick from page links yet/.test(toastText), `page links: Haul without the list window → the user is told (${status})`);

  // 8e. A Haul with the list window (POST /links answered 200; the request is captured here instead of sent).
  await tab.goto(page);
  const sent = await sw.evaluate(async (pageUrl) => {
    const real = self.fetch;
    let captured = null;
    self.fetch = async (url, init) => {
      if (String(url).endsWith("/links")) { captured = { url: String(url), body: JSON.parse(init.body), type: init.headers["Content-Type"] }; return new Response('{"ok":true}', { status: 200 }); }
      return real(url, init);
    };
    try {
      const [t] = await chrome.tabs.query({ url: pageUrl });
      const status = await onMenuClicked({ menuItemId: "haul-page-links", frameId: 0, pageUrl }, t);
      return { status, captured };
    } finally { self.fetch = real; }
  }, page);
  const b = sent.captured?.body;
  const okToast = await tab.locator(".haul-toast").last().textContent({ timeout: 3000 }).catch(() => "");
  check(sent.status === 200 && b && b.pageUrl === page && b.referrer === page && Array.isArray(b.links) && b.links.length === urls.length &&
    b.links.every((l) => typeof l.url === "string") && typeof b.userAgent === "string" && /Sent \d+ links to Haul/.test(okToast),
    "page links: the list Haul receives (url/text, pageUrl, referrer, userAgent) and the user is told");

  // 9. "Download all links in the selection with Haul" (the menu click itself can't be automated: call its handler).
  await tab.goto(page);
  tab.once("dialog", (d) => d.accept());
  await tab.evaluate(() => {
    const range = document.createRange();
    range.selectNodeContents(document.getElementById("sel"));
    getSelection().removeAllRanges();
    getSelection().addRange(range);
  });
  await sw.evaluate(async (pageUrl) => {
    const [t] = await chrome.tabs.query({ url: pageUrl });
    await onMenuClicked({ menuItemId: "haul-links", frameId: 0, pageUrl }, t);
  }, page);
  const both = (await caughtByHaul("sel1")) && (await caughtByHaul("sel2"));
  const once = bridgeLog.split("added http://127.0.0.1:8765/sel1.bin").length - 1 === 1;
  check(both && once, "download all links in the selection (each link once)");

  // 10. The popup: pause / resume, "Never catch on this site" for the tab, the site list, the private setting.
  const id = sw.url().split("/")[2];
  const tabId = await sw.evaluate(async (pageUrl) => (await chrome.tabs.query({ url: pageUrl }))[0].id, page);
  const popup = await ctx.newPage();
  const errors = [];
  popup.on("pageerror", (e) => errors.push(e.message));
  await popup.goto(`chrome-extension://${id}/popup.html?tab=${tabId}`);
  const sync = () => sw.evaluate(() => chrome.storage.sync.get(null));
  const local = () => sw.evaluate(() => chrome.storage.local.get(null));
  await popup.click("#pause");
  const pausedOk = (await local()).pausedUntil > Date.now() + 4 * 60 * 1000 && /Resume/.test(await popup.textContent("#pause"));
  await popup.click("#pause");
  const resumedOk = !((await local()).pausedUntil > Date.now());
  check(pausedOk && resumedOk, "popup: pause for 5 minutes and resume");
  const siteButton = popup.locator("#site");
  const label = await siteButton.textContent();
  await siteButton.click();
  await sleep(300);
  const added = (await sync()).siteExceptions === "localhost" && /doesn't catch/.test(await popup.textContent("#siteNote")) &&
    (await popup.inputValue("#siteExceptions")) === "localhost";
  await siteButton.click();   // "Catch downloads on this site again"
  await sleep(300);
  const removed = (await sync()).siteExceptions === "";
  check(label === "Never catch on localhost" && added && removed, "popup: never catch on this site, and undo");
  await popup.fill("#siteExceptions", "example.org\n*.example.net");
  await popup.click("#minSizeMB");   // leave the box: saves at once
  await popup.click("#leavePrivate");
  await popup.selectOption("#bypassKey", "shift");
  await popup.selectOption("#forceKey", "none");
  await sleep(300);
  const st = await sync();
  check(st.siteExceptions === "example.org\n*.example.net" && st.catchPrivate === true && st.bypassKey === "shift" &&
    st.forceKey === "none" && errors.length === 0,
    "popup: site list, private-window setting and keys saved" + (errors.length ? " (" + errors.join("; ") + ")" : ""));
  await sw.evaluate(() => chrome.storage.sync.clear());
  await popup.close();
  await tab.close();
}

let failed = 0;
function check(ok, what) {
  console.log(`${ok ? "PASS" : "FAIL"} ${what}`);
  if (!ok) failed++;
}

try {
  start(python, ["-I", path.join(root, "Tests", "rangeserver.py"), "--port", "8765", files], "rangeserver");
  await new Promise((resolve) => postServer.listen(8790, "127.0.0.1", resolve));
  start(python, ["-I", "-m", "http.server", "8780", "--bind", "127.0.0.1", "--directory", page], "page server");
  const bridge = start(haul, ["--bridge", "-d", out], "haul");
  bridge.stdout.on("data", (d) => { bridgeLog += d; process.stdout.write("  haul: " + d); });
  bridge.stderr.on("data", (d) => { bridgeLog += d; process.stdout.write("  haul: " + d); });
  // Haul must answer before the extension's first ping: it remembers "not running" for 15 s.
  if (!(await until(() => bridgeLog.includes("bridge listening"), 30000))) throw new Error("haul --bridge did not start");
  if (!(await until(async () => (await portOpen(8765)) && (await portOpen(8780)), 15000))) throw new Error("test servers did not start");

  const ctx = await chromium.launchPersistentContext("", {
    channel: "chromium", headless: true, acceptDownloads: true,
    args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`],
  });
  let sw;
  try {
    [sw] = ctx.serviceWorkers();
    if (!sw) sw = await ctx.waitForEvent("serviceworker");
    console.log("extension loaded:", sw.url().split("/")[2]);
    check(await until(() => bridgeLog.includes("ping from the extension"), 10000), "extension pinged Haul");

    const tab = await ctx.newPage();
    await tab.goto("http://127.0.0.1:8780/index.html");

    // 1. A link the browser starts downloading goes to Haul instead.
    await tab.click("#file");
    const oddPath = path.join(out, "odd.bin");
    const arrived = await until(() => sizeOf(oddPath) === odd.length, 30000);
    check(arrived && Buffer.compare(fs.readFileSync(oddPath), odd) === 0, "link download caught, file identical");

    // 2. The Download button over the video.
    await tab.hover("#vid");
    await tab.waitForTimeout(500);
    const button = tab.locator(".haul-video-button");
    if (await button.isVisible()) {
      await button.click();
      const clip = path.join(out, "clip.mp4");
      const want = fs.statSync(path.join(page, "clip.mp4")).size;
      check(await until(() => sizeOf(clip) === want, 30000), "video button download");
    } else check(false, "video button visible");

    // 3. The web page itself tries the bridge: a JSON request (preflighted) and a no-cors "simple" one.
    const results = await tab.evaluate(async () => {
      const bridge = "http://127.0.0.1:17823";
      const body = JSON.stringify({ url: "http://127.0.0.1:8765/evil.bin", direct: true });
      const tries = {};
      try {
        const r = await fetch(bridge + "/add", { method: "POST", headers: { "Content-Type": "application/json" }, body });
        tries.json = "status " + r.status;
      } catch (e) { tries.json = "blocked"; }
      try {
        const r = await fetch(bridge + "/ping", { method: "POST" });
        tries.ping = "status " + r.status;
      } catch (e) { tries.ping = "blocked"; }
      try {
        await fetch(bridge + "/add", { method: "POST", mode: "no-cors", body });
        tries.noCors = "sent";
      } catch (e) { tries.noCors = "blocked"; }
      return tries;
    });
    console.log("page tried the bridge:", JSON.stringify(results));
    check(results.json === "blocked" && results.ping === "blocked", "web page cannot read from the bridge");
    await sleep(2000);
    check(!fs.existsSync(path.join(out, "evil.bin")) && !bridgeLog.includes("evil.bin"), "web page cannot add downloads");

    await rulesChecks(ctx, sw);
  } finally {
    // What the extension decided for every download, and why (BrowserExtension/background.js, haulLog).
    const decisions = await sw?.evaluate(() => haulLog).catch(() => null);
    console.log("extension's decisions:\n" + (decisions?.length ? decisions.map((d) => "  " + d).join("\n") : "  (none)"));
    await ctx.close();
  }
} catch (e) {
  console.error("ERROR", e?.stack ?? e);
  failed++;
} finally {
  stopAll();
  postServer.close();
  await sleep(500);
  fs.rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 500 });
}
console.log(failed ? `${failed} check(s) failed` : "all extension checks passed");
process.exit(failed ? 1 : 0);
