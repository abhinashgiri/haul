# Haul in Firefox

The same extension runs in Firefox 140 or newer (Mac and Windows). Only the manifest differs, and the packaging script
writes it for you:

```bash
node BrowserExtension/tools/package.mjs          # → dist/haul-chromium.zip and dist/haul-firefox.xpi
```

Differences from the Chrome build (all handled in `tools/package.mjs`, the code is the same):
- `background.scripts` (`rules.js`, `background.js`) instead of `background.service_worker`: Firefox runs MV3
  backgrounds as event pages, not service workers.
- `browser_specific_settings.gecko`: add-on id **`haul@haul.app`** (never change it: Firefox uses it to update the
  add-on and keep its settings), `strict_min_version` 140.0, and `data_collection_permissions: none` (required by
  addons.mozilla.org for new add-ons; the extension only talks to Haul on 127.0.0.1).
- Icons are listed under their real pixel sizes.

The bridges in Haul for Mac and Windows already accept Firefox's `moz-extension://` origin; nothing changes there.

## Why the .xpi has to be signed once

Release and Beta Firefox install only add-ons **signed by Mozilla**. The `haul-firefox.xpi` from the script is
unsigned. Signing is free, and "unlisted" (self-distributed) add-ons are not published on addons.mozilla.org and are
signed automatically within minutes — no review queue. Each new extension version must be signed again (with a
higher `version` in `manifest.json`).

### Option A: on the website (simplest)

1. Run `node BrowserExtension/tools/package.mjs` in the repo folder.
2. Open <https://addons.mozilla.org/developers/> and sign in with (or create) a Firefox account.
3. Click **Submit a New Add-on**.
4. Choose **On your own** ("I'll distribute it myself", i.e. unlisted), then **Continue**.
5. Upload `dist/haul-firefox.xpi`. Choose the platforms (Windows and macOS; *not* Android, the downloads API doesn't
   exist there). The automatic checks should show no errors.
6. When asked for source code: answer **No** (the extension is plain, unminified JavaScript).
7. Finish the submission. After a few minutes the version page shows the signed file: download it
   (`haul_download_manager-<version>.xpi`).
8. That signed file is what friends install: drag it into a Firefox window (or *Add-ons and themes › ⚙ › Install
   Add-on From File…*), then **Add**.

### Option B: from the command line with `web-ext sign`

1. On <https://addons.mozilla.org/developers/addon/api/key/> create API credentials (a "JWT issuer" and "JWT secret").
   Keep them secret; don't put them in the repo.
2. Then, from the repo folder:

```bash
node BrowserExtension/tools/package.mjs --unpacked
npx web-ext sign --channel=unlisted --source-dir dist/haul-firefox --artifacts-dir dist/firefox-signed \
  --api-key "$AMO_JWT_ISSUER" --api-secret "$AMO_JWT_SECRET"
```

The signed `.xpi` lands in `dist/firefox-signed/`.

## Trying it without signing

- **Any Firefox**: `about:debugging#/runtime/this-firefox` › **Load Temporary Add-on…** › pick
  `dist/haul-firefox/manifest.json` (from `package.mjs --unpacked`) or the `.xpi`. It stays until Firefox quits.
- **Firefox Developer Edition / Nightly / ESR**: `about:config` › `xpinstall.signatures.required` = `false`, then the
  unsigned `.xpi` installs for good.
- Automated: `windows/tests/extension/firefox.mjs` installs it as a temporary add-on in Playwright's Firefox and runs
  the end-to-end checks against `haul --bridge`.

## Things that behave differently in Firefox

- **Alt-click** (the default "let the browser download" key): Chrome and Edge download an Alt-clicked link
  themselves; Firefox normally ignores Alt-click. In Firefox the extension therefore asks Firefox to download the
  Alt-clicked link (an extension-made download, which Haul never takes over; Firefox's own "ask where to save"
  setting still applies). Only real clicks count: a page script can't fake one. Shift as the key, and Ctrl/⌘-click
  ("Haul takes it anyway"), work the same in both browsers.
- **Private windows**: Firefox runs add-ons in private windows only if allowed (*Add-ons › Haul › Run in Private
  Windows*). Even then Haul leaves private downloads to Firefox unless *Downloads in private windows* is unticked in
  the Haul popup.
- **Containers**: cookies are taken from the download's own container, so signed-in downloads work in containers.
- **File names**: Firefox has already picked a file name when the extension sees the download, and Haul is given
  that name (in Chrome the server's name is used). If Firefox renamed it to avoid a clash in its own download
  folder, Haul gets the renamed name.
- With "Always ask you where to save files" turned on, Firefox may show its Save dialog before the extension sees
  the download.
