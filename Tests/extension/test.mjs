import { chromium } from "playwright";
const [ext, page_url] = process.argv.slice(2);
const ctx = await chromium.launchPersistentContext("", {
  channel: "chromium", headless: true, acceptDownloads: true,
  args: [`--disable-extensions-except=${ext}`, `--load-extension=${ext}`],
});
let [sw] = ctx.serviceWorkers();
if (!sw) sw = await ctx.waitForEvent("serviceworker");
console.log("extension loaded:", sw.url().split("/")[2]);
const page = await ctx.newPage();
await page.goto(page_url);
let browserDownloaded = false;
page.on("download", () => { browserDownloaded = true; });
await page.click("#file");
await page.waitForTimeout(2500);
console.log("browser kept the download itself:", browserDownloaded);
// Hover the video and press the overlay button.
await page.hover("#vid");
await page.waitForTimeout(500);
const btn = page.locator(".haul-video-button");
console.log("video button visible:", await btn.isVisible());
await btn.click();
await page.waitForTimeout(1500);
console.log("toast:", await page.locator(".haul-toast").textContent().catch(() => "none"));
await ctx.close();
