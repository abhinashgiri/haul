// The toolbar popup (also the options page): settings, pause, site exceptions, connection status.
const { DEFAULTS, PAUSE_MS } = HaulRules;
const $ = (id) => document.getElementById(id);
let s = { ...DEFAULTS };
let paused = 0;
let pageTab = null;   // the tab the popup was opened over (none on the options page)

async function load() {
  s = { ...DEFAULTS, ...(await chrome.storage.sync.get(Object.keys(DEFAULTS))) };
  paused = (await chrome.storage.local.get("pausedUntil")).pausedUntil || 0;
}

function save(values) {
  Object.assign(s, values);
  return chrome.storage.sync.set(values);
}

// Text boxes save a moment after typing stops (storage.sync allows ~120 writes a minute), and at once on leaving.
function bindText(id, toValue) {
  const el = $(id);
  let timer = 0;
  const flush = () => {
    clearTimeout(timer);
    timer = 0;
    const value = toValue(el.value);
    if (s[id] !== value) save({ [id]: value }).then(render);
  };
  el.addEventListener("input", () => { clearTimeout(timer); timer = setTimeout(flush, 500); });
  el.addEventListener("change", flush);
  el.addEventListener("blur", flush);
  addEventListener("pagehide", () => timer && flush());
}

function fill() {
  $("enabled").checked = s.enabled;
  $("leavePrivate").checked = !s.catchPrivate;
  $("bypassKey").value = HaulRules.BYPASS_KEYS.includes(s.bypassKey) ? s.bypassKey : DEFAULTS.bypassKey;
  $("forceKey").value = HaulRules.FORCE_KEYS.includes(s.forceKey) ? s.forceKey : DEFAULTS.forceKey;
  for (const id of ["minSizeMB", "skipExtensions", "siteExceptions"]) {
    if (document.activeElement !== $(id)) $(id).value = s[id];
  }
}

function renderPause() {
  if (paused > Date.now()) {
    const until = new Date(paused).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
    $("pauseNote").textContent = `Paused until ${until}: your browser downloads everything itself.`;
    $("pause").textContent = "Resume catching now";
  } else {
    $("pauseNote").textContent = "";
    $("pause").textContent = "Pause catching for 5 minutes";
  }
}

function renderSite() {
  const host = pageTab ? HaulRules.hostOf(pageTab.url) : "";
  const button = $("site");
  const note = $("siteNote");
  button.hidden = !host;
  note.textContent = "";
  note.className = "note";
  if (!host) return;
  const rule = HaulRules.matchingSite([host], s.siteExceptions);
  if (!rule) {
    const site = HaulRules.siteForUrl(pageTab.url);
    button.textContent = `Never catch on ${site}`;
    button.onclick = () => {
      const list = String(s.siteExceptions || "").trim();
      save({ siteExceptions: (list ? list + "\n" : "") + site }).then(() => { fill(); render(); });
    };
    return;
  }
  note.className = "note off";
  note.textContent = `Haul doesn't catch downloads on ${host}` + (rule === host ? "." : ` (rule: ${rule}).`);
  // Plain entries are removed with one click; a wildcard rule has to be edited in the list below.
  const matching = HaulRules.parseSites(s.siteExceptions).filter((r) => HaulRules.siteMatches(host, r));
  const removable = matching.filter((r) => !r.includes("*"));
  button.hidden = removable.length !== matching.length;
  button.textContent = "Catch downloads on this site again";
  button.onclick = () => {
    save({ siteExceptions: HaulRules.removeSites(s.siteExceptions, removable) }).then(() => { fill(); render(); });
  };
}

function render() {
  renderPause();
  renderSite();
}

(async () => {
  await load();
  const own = await chrome.tabs.getCurrent?.().catch(() => undefined);
  const forTab = Number(new URLSearchParams(location.search).get("tab"));   // popup.html?tab=ID (tests)
  if (own) document.body.classList.add("page");   // opened as the options page, in a tab
  if (forTab) pageTab = await chrome.tabs.get(forTab).catch(() => null);
  else if (!own) {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true }).catch(() => []);
    pageTab = tab?.url ? tab : null;
  }
  fill();
  render();

  $("enabled").addEventListener("change", () => save({ enabled: $("enabled").checked }));
  $("leavePrivate").addEventListener("change", () => save({ catchPrivate: !$("leavePrivate").checked }));
  for (const id of ["bypassKey", "forceKey"]) $(id).addEventListener("change", () => save({ [id]: $(id).value }));
  if (/Mac/i.test(navigator.userAgent)) {
    $("forceCtrl").textContent = "⌘ Command";
    document.querySelector('#bypassKey option[value="alt"]').textContent = "Option (Alt)";
  }
  bindText("minSizeMB", (v) => Math.max(0, Number(v) || 0));
  bindText("skipExtensions", (v) => v);
  bindText("siteExceptions", (v) => v);
  $("pause").addEventListener("click", async () => {
    paused = paused > Date.now() ? 0 : Date.now() + PAUSE_MS;
    await chrome.storage.local.set({ pausedUntil: paused });
    render();
  });
  chrome.storage.onChanged.addListener(async () => { await load(); fill(); render(); });
  setInterval(renderPause, 15000);   // the pause runs out while the popup is open

  chrome.runtime.sendMessage({ type: "status" }, (res) => {
    $("dot").className = "dot " + (res?.ok ? "ok" : "bad");
    $("status").textContent = res?.ok ? "Connected to the Haul app" : "Haul app is not running";
  });
})();
