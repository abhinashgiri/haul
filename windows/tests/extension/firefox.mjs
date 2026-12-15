// End-to-end test of the Firefox build of the extension (BrowserExtension/tools/package.mjs → haul-firefox)
// against `haul --bridge`, in Playwright's Firefox. Playwright can't load extensions into Firefox by itself, so this
// installs it as a temporary add-on over Firefox's remote debugging protocol (what about:debugging and web-ext do;
// temporary add-ons need no Mozilla signature).
//
//   cd windows/tests/extension && npm ci && npx playwright install firefox
//   node firefox.mjs <path to haul(.exe)>        (HAUL_PYTHON as in run.mjs)
//
// Checks: the add-on pings Haul (moz-extension:// Origin accepted); a link download is caught and arrives
// byte-identical; the video button works; Alt-click and a site exception leave downloads to Firefox.
// Ports 17823, 8765, 8780 and 6011 must be free.
import { firefox } from "playwright";
import { spawn, execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, "../../..");
const haul = process.argv[2];
if (!haul) {
  console.error("usage: node firefox.mjs <haul.exe>");
  process.exit(2);
}
const python = process.env.HAUL_PYTHON || (process.platform === "win32" ? "python" : "python3");
const page = path.join(root, "Tests", "extension", "page");
const RDP_PORT = 6011;

const work = fs.mkdtempSync(path.join(os.tmpdir(), "haul-ff-"));
const files = path.join(work, "files");
const out = path.join(work, "out");
fs.mkdirSync(files);
fs.mkdirSync(out);
const odd = randomBytes(3_333_333);
fs.writeFileSync(path.join(files, "odd.bin"), odd);
for (const name of ["alt", "except1", "synthetic", "handled", "refused"]) fs.writeFileSync(path.join(files, name + ".bin"), randomBytes(200_000));

// The Firefox package, unpacked.
execFileSync(process.execPath, [path.join(root, "BrowserExtension", "tools", "package.mjs"), "--out", path.join(work, "pkg"), "--unpacked"]);
const addon = path.join(work, "pkg", "haul-firefox");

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
// Firefox can hang in ways Playwright's own timeouts don't cover: never let the run outlive 4 minutes.
setTimeout(() => { console.error("ERROR the Firefox test took too long"); stopAll(); process.exit(1); }, 240000).unref();

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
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

let failed = 0;
function check(ok, what) {
  console.log(`${ok ? "PASS" : "FAIL"} ${what}`);
  if (!ok) failed++;
}

// Firefox remote debugging protocol ("<length>:<json>" packets): install the add-on as a temporary add-on, then
// run code in its background page (storage, downloads) the way the browser console would.
class Rdp {
  static async connect(port) {
    const connect = () => new Promise((resolve) => {
      const s = net.connect(port, "127.0.0.1", () => resolve(s));
      s.on("error", () => resolve(null));
    });
    let socket = null;
    for (const end = Date.now() + 20000; !socket && Date.now() < end; ) if (!(socket = await connect())) await sleep(250);
    if (!socket) throw new Error("Firefox's debugger server did not start");
    const rdp = new Rdp(socket);
    await rdp.next((p) => p.from === "root");   // greeting
    return rdp;
  }
  constructor(socket) {
    this.socket = socket;
    this.buffer = Buffer.alloc(0);
    this.packets = [];
    this.waiting = [];
    socket.on("data", (chunk) => {
      this.buffer = Buffer.concat([this.buffer, chunk]);
      for (;;) {
        const colon = this.buffer.indexOf(":");
        if (colon < 0) break;
        const length = Number(this.buffer.subarray(0, colon).toString());
        if (this.buffer.length < colon + 1 + length) break;
        this.packets.push(JSON.parse(this.buffer.subarray(colon + 1, colon + 1 + length).toString()));
        this.buffer = this.buffer.subarray(colon + 1 + length);
      }
      this.wake();
    });
  }
  wake() {
    for (const w of [...this.waiting]) {
      const i = this.packets.findIndex(w.match);
      if (i >= 0) {
        this.waiting.splice(this.waiting.indexOf(w), 1);
        w.resolve(this.packets.splice(i, 1)[0]);
      }
    }
  }
  next(match, ms = 20000) {
    return new Promise((resolve, reject) => {
      const w = { match, resolve };
      this.waiting.push(w);
      this.wake();
      setTimeout(() => { if (this.waiting.includes(w)) reject(new Error("no answer from Firefox")); }, ms).unref();
    });
  }
  async request(packet) {
    const text = Buffer.from(JSON.stringify(packet));
    this.socket.write(`${text.length}:`);
    this.socket.write(text);
    const reply = await this.next((p) => p.from === packet.to && !p.type);
    if (reply.error) throw new Error(`${packet.type}: ${reply.error} ${reply.message ?? ""}`);
    return reply;
  }
  async installTemporaryAddon(addonPath) {
    const root = await this.request({ to: "root", type: "getRoot" });
    return (await this.request({ to: root.addonsActor, type: "installTemporaryAddon", addonPath, openDevTools: false })).addon.id;
  }
  // Evaluates `code` (an async function body) in the add-on's background page; returns its JSON result.
  async inAddon(id, code) {
    if (!this.console) {
      const { addons } = await this.request({ to: "root", type: "listAddons" });
      const descriptor = addons.find((a) => a.id === id);
      // Firefox 1xx: descriptor → watcher → "frame" targets; the add-on's background page is one of them.
      const watcher = await this.request({ to: descriptor.actor, type: "getWatcher" });
      const available = this.next((p) => p.type === "target-available-form" && /background/.test(p.target?.url ?? ""));
      await this.request({ to: watcher.actor, type: "watchTargets", targetType: "frame" });
      this.console = (await available).target.consoleActor;
    }
    const text = `(async () => JSON.stringify(await (async () => { ${code} })()))()`;
    const { resultID } = await this.request({ to: this.console, type: "evaluateJSAsync", text, mapped: { await: true } });
    const result = await this.next((p) => p.type === "evaluationResult" && p.resultID === resultID);
    if (result.exception) throw new Error("in the add-on: " + (result.exceptionMessage ?? JSON.stringify(result.exception)));
    const value = result.result;
    return typeof value === "string" ? JSON.parse(value) : undefined;
  }
  close() {
    this.socket.end();
  }
}

async function keptByBrowser(tab, name, action) {
  const download = tab.waitForEvent("download", { timeout: 15000 }).catch(() => null);
  await action();
  const d = await download;
  const failure = d ? await d.failure() : "no download event";
  await sleep(1500);
  if (failure) console.log(`  (${name}: ${failure})`);
  return !failure && !bridgeLog.includes(`/${name}.bin`) && !fs.existsSync(path.join(out, name + ".bin"));
}

try {
  // 1 MB/s per connection: the 3.3 MB link download runs for ~3 s in Firefox, so an extension that decides in time
  // (printed below; normally well under 100 ms) always gets to cancel it. Firefox can't pause, so a slower decision
  // than that would lose the download to Firefox, as a real fast line would.
  start(python, ["-I", path.join(root, "Tests", "rangeserver.py"), "--port", "8765", "--per-conn", "1M", files], "rangeserver");
  start(python, ["-I", "-m", "http.server", "8780", "--bind", "127.0.0.1", "--directory", page], "page server");
  const bridge = start(haul, ["--bridge", "-d", out], "haul");
  bridge.stdout.on("data", (d) => { bridgeLog += d; process.stdout.write("  haul: " + d); });
  bridge.stderr.on("data", (d) => { bridgeLog += d; process.stdout.write("  haul: " + d); });
  if (!(await until(() => bridgeLog.includes("bridge listening"), 30000))) throw new Error("haul --bridge did not start");
  if (!(await until(async () => (await portOpen(8765)) && (await portOpen(8780)), 15000))) throw new Error("test servers did not start");

  const ctx = await firefox.launchPersistentContext(path.join(work, "profile"), {
    headless: true, acceptDownloads: true,
    args: ["-start-debugger-server", String(RDP_PORT)],
    firefoxUserPrefs: {
      "devtools.debugger.remote-enabled": true,
      "devtools.debugger.prompt-connection": false,
      "devtools.chrome.enabled": true,
    },
  });
  ctx.setDefaultTimeout(20000);
  let rdp = null, addonId = null;
  // Haul's folder changes while we look (temporary state files come and go): a file gone meanwhile is just skipped.
  const sizeOf = (f) => { try { return fs.statSync(f).size; } catch { return -1; } };
  const savedAs = (bytes) => {
    let names = [];
    try { names = fs.readdirSync(out); } catch { return ""; }
    for (const n of names) {
      const f = path.join(out, n);
      if (sizeOf(f) !== bytes.length) continue;
      try { if (Buffer.compare(fs.readFileSync(f), bytes) === 0) return n; } catch {}
    }
    return "";
  };
  try {
    rdp = await Rdp.connect(RDP_PORT);
    const id = addonId = await rdp.installTemporaryAddon(addon);
    console.log("add-on installed:", id);
    check(await until(() => bridgeLog.includes("ping from the extension"), 10000), "add-on pinged Haul (moz-extension Origin)");

    const tab = await ctx.newPage();
    await tab.goto("http://127.0.0.1:8780/index.html");
    await tab.click("#file");
    // Haul names the file from the URL (the extension never passes on Firefox's temporary GUID name).
    check(await until(() => savedAs(odd), 30000), "link download caught, file identical");
    check(savedAs(odd) === "odd.bin", `link download saved as odd.bin (${savedAs(odd)})`);
    const firstDecision = (await rdp.inAddon(id, "return haulLog;")).filter((l) => l.includes("/odd.bin: ")).pop() || "(no decision logged)";
    console.log(`  link download: extension decided at ${firstDecision.match(/\+\d+ms/)?.[0] ?? "?"} after it appeared: ${firstDecision}`);

    await tab.hover("#vid");
    await tab.waitForTimeout(500);
    const button = tab.locator(".haul-video-button");
    if (await button.isVisible()) {
      await button.click();
      const clip = path.join(out, "clip.mp4");
      const want = fs.statSync(path.join(page, "clip.mp4")).size;
      check(await until(() => sizeOf(clip) === want, 30000), "video button download");
    } else check(false, "video button visible");

    const rules = "http://localhost:8780/rules.html";
    // Firefox ignores Alt-click on links, so the extension asks Firefox to download the link (an extension-made
    // download Playwright doesn't report as a page download): look for it in Firefox's own download list.
    await tab.goto(rules);
    await tab.click("#alt", { modifiers: ["Alt"] });
    const altDone = await until(async () => (await rdp.inAddon(id,
      `return (await chrome.downloads.search({ url: "http://127.0.0.1:8765/alt.bin" })).map((d) => d.state);`)).includes("complete"), 15000);
    await sleep(1000);
    check(altDone && !bridgeLog.includes("/alt.bin"), "Alt-click: Firefox downloads the link itself");

    await sleep(3500);   // an Alt-click leaves the next 3 s of downloads from its tab to the browser
    // Settings work in Firefox (storage.sync without a Firefox account) and a site exception is honoured.
    await rdp.inAddon(id, `await chrome.storage.sync.set({ siteExceptions: "localhost" }); return true;`);
    await tab.goto(rules);
    check(await keptByBrowser(tab, "except1", () => tab.click("#except1")), "site exception leaves the download to Firefox");
    await rdp.inAddon(id, `await chrome.storage.sync.clear(); return true;`);

    // A page can't fake an Alt-click: no Firefox download is started for it (Firefox itself doesn't follow a link
    // clicked with Alt), and the fake Alt key doesn't stick: a real click on the link afterwards goes to Haul.
    await tab.goto(rules);
    await tab.evaluate(() => {
      window.dispatchEvent(new KeyboardEvent("keydown", { key: "Alt", altKey: true, bubbles: true }));
      document.getElementById("synthetic").dispatchEvent(new MouseEvent("click", { altKey: true, bubbles: true, cancelable: true }));
    });
    await sleep(1500);
    await tab.click("#synthetic");
    const synthetic = fs.readFileSync(path.join(files, "synthetic.bin"));
    const caught = await until(() => savedAs(synthetic), 20000);
    const byAddon = await rdp.inAddon(id,
      `return (await chrome.downloads.search({ url: "http://127.0.0.1:8765/synthetic.bin" })).filter((d) => d.byExtensionId).length;`);
    check(caught && byAddon === 0, `a page's fake Alt-click neither starts a Firefox download nor stops Haul catching (${caught}, ${byAddon})`);

    // The page handles Alt-click on this link itself: the extension leaves it alone.
    await tab.goto(rules);
    await tab.click("#handled", { modifiers: ["Alt"] });
    await sleep(2000);
    const handled = await rdp.inAddon(id, `return (await chrome.downloads.search({ url: "http://127.0.0.1:8765/handled.bin" })).length;`);
    check(handled === 0 && !bridgeLog.includes("/handled.bin"), "Alt-click the page handles itself: no download");

    await sleep(3500);
    // Haul answers the ping but refuses the download (after Firefox's was cancelled): Firefox downloads it again,
    // in the same container/private window, so nothing is lost.
    await rdp.inAddon(id, `window.__send = sendToHaul; sendToHaul = async () => { throw new Error("test: Haul refused"); }; return true;`);
    await tab.goto(rules);
    await tab.evaluate(() => { const a = document.getElementById("after"); a.id = "refused"; a.href = "http://127.0.0.1:8765/refused.bin"; });
    await tab.click("#refused");
    const refused = await until(async () => (await rdp.inAddon(id,
      `return (await chrome.downloads.search({ url: "http://127.0.0.1:8765/refused.bin" })).some((d) => d.state === "complete");`)), 15000);
    await rdp.inAddon(id, `sendToHaul = window.__send; return true;`);
    check(refused && !bridgeLog.includes("/refused.bin"), "Haul refuses the download: Firefox downloads it after all");

    // "Download all links on this page": haul --bridge has no list window → the user is told.
    await tab.goto(rules);
    const status = await rdp.inAddon(id,
      `const t = (await chrome.tabs.query({})).find((x) => x.url === "${rules}"); return onMenuClicked({ menuItemId: "haul-page-links", frameId: 0, pageUrl: "${rules}" }, t);`);
    const toastText = await tab.locator(".haul-toast").last().textContent({ timeout: 3000 }).catch(() => "");
    check([404, 501].includes(status) && /can't pick from page links yet/.test(toastText), `page links: the user is told this Haul can't pick yet (${status}: ${toastText})`);
  } finally {
    // What the extension decided for every download, and why (BrowserExtension/background.js, haulLog).
    const decisions = rdp && addonId ? await rdp.inAddon(addonId, "return haulLog;").catch((e) => [String(e)]) : null;
    console.log("extension's decisions:\n" + (decisions?.length ? decisions.map((d) => "  " + d).join("\n") : "  (none)"));
    rdp?.close();
    await ctx.close();
  }
} catch (e) {
  console.error("ERROR", e?.stack ?? e);
  failed++;
} finally {
  stopAll();
  await sleep(500);
  fs.rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 500 });
}
console.log(failed ? `${failed} check(s) failed` : "all Firefox extension checks passed");
process.exit(failed ? 1 : 0);
