// Tells the extension what the user is doing on the page, so it knows which downloads to leave to the browser:
//  - Alt (Option on a Mac) held while clicking a link: the browser downloads it itself (like IDM's Alt-click).
//  - A form sent with POST: Haul can't send the form again, so its download stays in the browser.
// Also lists the links in the selection for "Download all links in the selection with Haul".
// Runs in every frame; sends nothing else and reads nothing from the page.
(() => {
  if (window.__haulCatchInjected) return;
  window.__haulCatchInjected = true;

  const send = (msg) => {
    try {
      const p = chrome.runtime.sendMessage(msg);
      if (p && p.catch) p.catch(() => {});
    } catch {}   // extension reloaded: this old copy of the script can't talk to it any more
  };

  let altDown = false;
  function setAlt(down) {
    if (down === altDown) return;
    altDown = down;
    send({ type: "alt", down });
  }
  addEventListener("keydown", (e) => { if (e.key === "Alt" && !e.repeat) setAlt(true); }, true);
  addEventListener("keyup", (e) => { if (e.key === "Alt" || !e.altKey) setAlt(false); }, true);
  addEventListener("blur", () => setAlt(false));   // Alt-Tab: the key-up goes to another window
  document.addEventListener("visibilitychange", () => { if (document.hidden) setAlt(false); });

  function linkUrl(target) {
    const a = target?.closest?.("a[href], area[href]");
    return a ? a.href : "";
  }
  function onPointer(e) {
    if (e.altKey) {
      const url = linkUrl(e.target);
      // A plain Alt-click on a link: Chrome/Edge download the link themselves; Firefox does nothing, so there the
      // extension asks Firefox to download it (background.js), which gives the same result.
      send({ type: "bypass", url, download: e.type === "click" && e.button === 0 && !!url && !e.defaultPrevented });
    } else if (altDown) setAlt(false);
  }
  addEventListener("mousedown", onPointer, true);
  addEventListener("click", onPointer, true);
  addEventListener("auxclick", onPointer, true);

  addEventListener("submit", (e) => {
    const form = e.target;
    if (!(form instanceof HTMLFormElement)) return;
    const by = e.submitter;
    // getAttribute, not form.method / form.action: a field named "method" or "action" would shadow those.
    const method = (by?.getAttribute("formmethod") || form.getAttribute("method") || "get").toLowerCase();
    if (method !== "post") return;
    const action = by?.getAttribute("formaction") ?? form.getAttribute("action") ?? "";
    let url = location.href;
    try { url = new URL(action, document.baseURI).href; } catch {}
    send({ type: "form-post", url });
  }, true);

  // Links (http/https, no repeats, not just "#section" of this page) touched by the current selection.
  function selectionLinks() {
    const sel = getSelection();
    if (!sel || sel.isCollapsed || !sel.rangeCount) return [];
    const here = location.href.split("#")[0];
    const seen = new Set();
    for (const a of document.querySelectorAll("a[href], area[href]")) {
      let hit = false;
      for (let i = 0; i < sel.rangeCount && !hit; i++) hit = sel.getRangeAt(i).intersectsNode(a);
      if (!hit || !/^https?:/i.test(a.href)) continue;
      const url = a.href;
      if (url.split("#")[0] === here && url.includes("#")) continue;
      seen.add(url);
    }
    return [...seen];
  }

  chrome.runtime.onMessage.addListener((msg, sender, reply) => {
    if (msg.type !== "selection-links") return;
    const links = selectionLinks();
    const max = 200;
    if (!links.length) {
      reply({ links: [], none: true });
      return;
    }
    const some = links.slice(0, max);
    const more = links.length > max ? ` (the first ${max} of ${links.length})` : "";
    const ok = confirm(`Download ${some.length} link${some.length === 1 ? "" : "s"}${more} with Haul?\n\n` +
      some.slice(0, 8).join("\n") + (some.length > 8 ? "\n…" : ""));
    reply({ links: ok ? some : [] });
  });
})();
