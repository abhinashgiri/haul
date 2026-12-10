const DEFAULTS = { enabled: true, minSizeMB: 0, skipExtensions: "" };
(async () => {
  const s = { ...DEFAULTS, ...(await chrome.storage.sync.get(Object.keys(DEFAULTS))) };
  for (const [key, value] of Object.entries(s)) {
    const el = document.getElementById(key);
    if (el.type === "checkbox") el.checked = value; else el.value = value;
    el.addEventListener("change", () => {
      const v = el.type === "checkbox" ? el.checked : el.type === "number" ? Number(el.value) || 0 : el.value;
      chrome.storage.sync.set({ [key]: v });
    });
  }
  chrome.runtime.sendMessage({ type: "status" }, (res) => {
    document.getElementById("dot").className = "dot " + (res?.ok ? "ok" : "bad");
    document.getElementById("status").textContent = res?.ok ? "Connected to the Haul app" : "Haul app is not running";
  });
})();
