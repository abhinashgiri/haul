#!/usr/bin/env node
// Packs the browser extension for each browser family. Node 18+, no dependencies.
//
//   node BrowserExtension/tools/package.mjs [--out DIR] [--unpacked]
//
// Writes (default DIR: <repo>/dist):
//   haul-chromium.zip   Chrome, Edge, Brave, Opera, Vivaldi, Arc: manifest.json as it is in BrowserExtension/
//                       (MV3 background.service_worker). Same files Haul ships for "Load unpacked".
//   haul-firefox.xpi    Firefox 128+: background.scripts (Firefox runs MV3 backgrounds as event pages, not service
//                       workers) + browser_specific_settings.gecko (add-on id). UNSIGNED: Firefox only installs it
//                       for good after Mozilla signs it — see BrowserExtension/FIREFOX.md.
// --unpacked also leaves the two folders (DIR/haul-chromium, DIR/haul-firefox) for about:debugging / web-ext.
import fs from "node:fs";
import path from "node:path";
import zlib from "node:zlib";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const source = path.resolve(here, "..");
const repo = path.resolve(source, "..");

const args = process.argv.slice(2);
const outIndex = args.indexOf("--out");
const out = path.resolve(outIndex >= 0 ? args[outIndex + 1] : path.join(repo, "dist"));
const unpacked = args.includes("--unpacked");

export const GECKO_ID = "haul@haul.app";
export const FIREFOX_MIN = "140.0";   // ESR 140: MV3, host permissions granted at install (127+), data_collection_permissions (140+)

// Every file of the extension except the packaging tools, notes and hidden files.
function extensionFiles(dir = source, base = "") {
  const files = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
    const rel = base ? `${base}/${entry.name}` : entry.name;
    if (entry.name.startsWith(".") || entry.name.startsWith("_")) continue;
    if (!base && (entry.name === "tools" || entry.name === "dist" || entry.name === "node_modules")) continue;
    if (entry.name.endsWith(".md")) continue;
    if (entry.isDirectory()) files.push(...extensionFiles(path.join(dir, entry.name), rel));
    else if (entry.isFile()) files.push(rel);
  }
  return files;
}

export function chromiumManifest(manifest) {
  const m = structuredClone(manifest);
  if (!m.background?.service_worker) throw new Error("manifest.json needs background.service_worker");
  delete m.background.scripts;
  delete m.browser_specific_settings;
  return m;
}

// The icons are drawn at twice their nominal size (sharp on Retina). Firefox's linter wants each icon listed
// under its real width, so its manifest names them by the PNG's own width.
function pngWidth(file) {
  const head = fs.readFileSync(path.join(source, file)).subarray(0, 24);
  return head.toString("latin1", 12, 16) === "IHDR" ? head.readUInt32BE(16) : 0;
}
function iconsByRealSize(icons) {
  if (!icons || typeof icons !== "object") return icons;
  const out = {};
  for (const [size, file] of Object.entries(icons)) out[String(pngWidth(file) || size)] ??= file;
  return out;
}

export function firefoxManifest(manifest) {
  const m = structuredClone(manifest);
  m.icons = iconsByRealSize(m.icons);
  if (m.action?.default_icon) m.action.default_icon = iconsByRealSize(m.action.default_icon);
  const worker = m.background?.service_worker;
  if (!worker) throw new Error("manifest.json needs background.service_worker");
  // background.js loads rules.js with importScripts() in Chrome; an event page gets it listed first instead.
  m.background = { scripts: ["rules.js", worker] };
  m.browser_specific_settings = {
    gecko: {
      id: GECKO_ID,
      strict_min_version: FIREFOX_MIN,
      // Required by addons.mozilla.org for new add-ons: Haul's extension collects and sends nothing to anyone
      // (it only talks to the Haul app on 127.0.0.1).
      data_collection_permissions: { required: ["none"] },
    },
  };
  return m;
}

// --- A minimal ZIP writer (deflate, fixed timestamps so the same sources give the same bytes). ---------------
const crcTable = Array.from({ length: 256 }, (_, n) => {
  let c = n;
  for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
  return c >>> 0;
});
function crc32(buf) {
  let c = 0xffffffff;
  for (const byte of buf) c = crcTable[(c ^ byte) & 0xff] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

export function zip(entries) {
  const DOS_TIME = 0, DOS_DATE = ((2026 - 1980) << 9) | (1 << 5) | 1;   // 2026-01-01 00:00
  const local = [], central = [];
  let offset = 0;
  for (const { name, data } of entries) {
    const nameBuf = Buffer.from(name, "utf8");
    const deflated = zlib.deflateRawSync(data, { level: 9 });
    const stored = deflated.length >= data.length;
    const body = stored ? data : deflated;
    const crc = crc32(data);
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(0x0800, 6);            // UTF-8 names
    header.writeUInt16LE(stored ? 0 : 8, 8);
    header.writeUInt16LE(DOS_TIME, 10);
    header.writeUInt16LE(DOS_DATE, 12);
    header.writeUInt32LE(crc, 14);
    header.writeUInt32LE(body.length, 18);
    header.writeUInt32LE(data.length, 22);
    header.writeUInt16LE(nameBuf.length, 26);
    header.writeUInt16LE(0, 28);
    local.push(header, nameBuf, body);

    const dir = Buffer.alloc(46);
    dir.writeUInt32LE(0x02014b50, 0);
    dir.writeUInt16LE(0x0314, 4);                // made by: Unix, 2.0
    dir.writeUInt16LE(20, 6);
    dir.writeUInt16LE(0x0800, 8);
    dir.writeUInt16LE(stored ? 0 : 8, 10);
    dir.writeUInt16LE(DOS_TIME, 12);
    dir.writeUInt16LE(DOS_DATE, 14);
    dir.writeUInt32LE(crc, 16);
    dir.writeUInt32LE(body.length, 20);
    dir.writeUInt32LE(data.length, 24);
    dir.writeUInt16LE(nameBuf.length, 28);
    dir.writeUInt32LE((0o100644 << 16) >>> 0, 38);   // -rw-r--r--
    dir.writeUInt32LE(offset, 42);
    central.push(dir, nameBuf);
    offset += header.length + nameBuf.length + body.length;
  }
  const centralSize = central.reduce((n, b) => n + b.length, 0);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(centralSize, 12);
  end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, ...central, end]);
}

function build(kind, manifest, files) {
  const entries = files.map((name) => ({
    name,
    data: name === "manifest.json"
      ? Buffer.from(JSON.stringify(manifest, null, 2) + "\n")
      : fs.readFileSync(path.join(source, name)),
  }));
  const file = path.join(out, kind === "firefox" ? "haul-firefox.xpi" : "haul-chromium.zip");
  fs.writeFileSync(file, zip(entries));
  if (unpacked) {
    const folder = path.join(out, `haul-${kind}`);
    fs.rmSync(folder, { recursive: true, force: true });
    for (const { name, data } of entries) {
      fs.mkdirSync(path.dirname(path.join(folder, name)), { recursive: true });
      fs.writeFileSync(path.join(folder, name), data);
    }
  }
  return file;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const manifest = JSON.parse(fs.readFileSync(path.join(source, "manifest.json"), "utf8"));
  const files = extensionFiles();
  for (const needed of ["manifest.json", "background.js", "rules.js"]) {
    if (!files.includes(needed)) throw new Error(`missing ${needed}`);
  }
  fs.mkdirSync(out, { recursive: true });
  for (const [kind, m] of [["chromium", chromiumManifest(manifest)], ["firefox", firefoxManifest(manifest)]]) {
    const file = build(kind, m, files);
    console.log(`${path.relative(process.cwd(), file) || file}  ${fs.statSync(file).size} bytes, ${files.length} files, version ${m.version}`);
  }
}
