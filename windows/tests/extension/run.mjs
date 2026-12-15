// End-to-end test of the unchanged browser extension (BrowserExtension/) against Windows Haul,
// the Windows counterpart of Tests/extension/run.sh + test.mjs (same page, same files, same checks, plus the
// web-page check). Runs `haul --bridge` instead of the app, so it needs no prefs and no window.
//
//   cd windows/tests/extension && npm ci && npx playwright install chromium
//   node run.mjs <path to haul.exe>          (HAUL_PYTHON picks Python; default python on Windows, python3 elsewhere)
//
// Checks: the extension pings Haul; a link the browser starts downloading is caught and arrives byte-identical;
// the video overlay button hands the video to Haul; a web page cannot use the bridge (403, nothing downloaded).
// Exit code 0 only if every check passes. Ports 17823 (bridge), 8765 and 8780 must be free.
import { chromium } from "playwright";
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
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
const extension = path.join(root, "BrowserExtension");
const page = path.join(root, "Tests", "extension", "page");

const work = fs.mkdtempSync(path.join(os.tmpdir(), "haul-ext-"));
const files = path.join(work, "files");
const out = path.join(work, "out");
fs.mkdirSync(files);
fs.mkdirSync(out);
const odd = randomBytes(3_333_333);
fs.writeFileSync(path.join(files, "odd.bin"), odd);
fs.writeFileSync(path.join(files, "evil.bin"), Buffer.alloc(1000, 1));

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

try {
  start(python, ["-I", path.join(root, "Tests", "rangeserver.py"), "--port", "8765", files], "rangeserver");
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
  try {
    let [sw] = ctx.serviceWorkers();
    if (!sw) sw = await ctx.waitForEvent("serviceworker");
    console.log("extension loaded:", sw.url().split("/")[2]);
    check(await until(() => bridgeLog.includes("ping from the extension"), 10000), "extension pinged Haul");

    const tab = await ctx.newPage();
    await tab.goto("http://127.0.0.1:8780/index.html");

    // 1. A link the browser starts downloading goes to Haul instead.
    await tab.click("#file");
    const oddPath = path.join(out, "odd.bin");
    const arrived = await until(() => fs.existsSync(oddPath) && fs.statSync(oddPath).size === odd.length, 30000);
    check(arrived && Buffer.compare(fs.readFileSync(oddPath), odd) === 0, "link download caught, file identical");

    // 2. The Download button over the video.
    await tab.hover("#vid");
    await tab.waitForTimeout(500);
    const button = tab.locator(".haul-video-button");
    if (await button.isVisible()) {
      await button.click();
      const clip = path.join(out, "clip.mp4");
      const want = fs.statSync(path.join(page, "clip.mp4")).size;
      check(await until(() => fs.existsSync(clip) && fs.statSync(clip).size === want, 30000), "video button download");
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
  } finally {
    await ctx.close();
  }
} catch (e) {
  console.error("ERROR", e?.message ?? e);
  failed++;
} finally {
  stopAll();
  await sleep(500);
  fs.rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 500 });
}
console.log(failed ? `${failed} check(s) failed` : "all extension checks passed");
process.exit(failed ? 1 : 0);
