// Tells the extension what the user does on the page, so it knows which downloads to take or leave:
//  - modifier keys held, and clicks made with them (the bypass key, Alt by default: the browser keeps the download;
//    the force key, Ctrl / ⌘: Haul takes it even if a rule would leave it), and plain clicks on links (so a download
//    can be traced to the tab it came from);
//  - forms sent with POST (Haul can't send the form again, so their downloads stay in the browser).
// Only real key presses and clicks count (event.isTrusted): a page can't fake them to steer the extension.
// Also lists links for "Download all links in the selection / on this page with Haul". Runs in every frame.
(() => {
  if (window.__haulCatchInjected) return;
  window.__haulCatchInjected = true;

  const send = (msg) => {
    try {
      const p = chrome.runtime.sendMessage(msg);
      if (p && p.catch) p.catch(() => {});
    } catch {}   // extension reloaded: this old copy of the script can't talk to it any more
  };

  const modsOf = (e) => ({ alt: e.altKey, shift: e.shiftKey, ctrl: e.ctrlKey, meta: e.metaKey });
  const anyMod = (m) => m.alt || m.shift || m.ctrl || m.meta;
  let last = { alt: false, shift: false, ctrl: false, meta: false };
  function report(mods) {
    if (mods.alt === last.alt && mods.shift === last.shift && mods.ctrl === last.ctrl && mods.meta === last.meta) return;
    last = mods;
    send({ type: "keys", mods });
  }
  const MOD_KEYS = ["Alt", "Shift", "Control", "Meta"];
  function onKey(e) {
    if (!e.isTrusted || !MOD_KEYS.includes(e.key)) return;
    const mods = modsOf(e);
    // On keyup the released key may still be reported as held.
    if (e.type === "keyup") mods[{ Alt: "alt", Shift: "shift", Control: "ctrl", Meta: "meta" }[e.key]] = false;
    report(mods);
  }
  addEventListener("keydown", onKey, true);
  addEventListener("keyup", onKey, true);
  const released = () => report({ alt: false, shift: false, ctrl: false, meta: false });
  addEventListener("blur", released);   // Alt-Tab: the key-up goes to another window
  document.addEventListener("visibilitychange", () => { if (document.hidden) released(); });

  function linkUrl(target) {
    const a = target?.closest?.("a[href], area[href]");
    return a && /^https?:/i.test(a.href) ? a.href : "";
  }
  function onPointer(e) {
    if (!e.isTrusted) return;
    const mods = modsOf(e);
    const url = linkUrl(e.target);
    if (!anyMod(mods)) {
      if (anyMod(last)) released();
      // A plain click on a link: only to know which tab a download comes from.
      if (e.type === "click" && url) send({ type: "click", url, mods });
      return;
    }
    if (e.type === "mousedown" || (e.type === "click" && !url)) report(mods);
    send({ type: "click", url, mods, button: e.button });
    // An Alt-click with the left button on a link: Firefox does nothing with it, so the extension downloads the link
    // there. Only if the page didn't handle the click itself: that is known once the click has gone through every
    // listener (this one runs first, in the capture phase), so look after it.
    if (e.type === "click" && e.button === 0 && url && mods.alt && isFirefox) {
      setTimeout(() => { if (!e.defaultPrevented) send({ type: "alt-link", url, mods }); }, 0);
    }
  }
  const isFirefox = chrome.runtime.getURL("").startsWith("moz-extension:");
  addEventListener("mousedown", onPointer, true);
  addEventListener("click", onPointer, true);
  addEventListener("auxclick", onPointer, true);

  // Forms sent with POST. Also untrusted ones (script-sent forms): that only ever leaves a download to the browser.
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

  // --- Links for "Download all links …" ----------------------------------------------------------------------
  const MAX_LINKS = 5000;
  const clean = (t) => String(t || "").replace(/\s+/g, " ").trim().slice(0, 300);

  // Links (a/area), plus images, videos and sounds; http(s) only, no repeats, not "#section" jumps on this page.
  function collect(filter) {
    const here = location.href.split("#")[0];
    const seen = new Map();
    const add = (url, text) => {
      if (!url || !/^https?:/i.test(url) || seen.size >= MAX_LINKS) return;
      if (url.includes("#") && url.split("#")[0] === here) return;
      if (!seen.has(url)) seen.set(url, clean(text));
      else if (!seen.get(url) && text) seen.set(url, clean(text));
    };
    for (const el of document.querySelectorAll("a[href], area[href], img, video, audio, source[src]")) {
      if (filter && !filter(el)) continue;
      switch (el.tagName) {
        case "A": case "AREA": add(el.href, el.textContent || el.getAttribute("title") || el.getAttribute("alt")); break;
        case "IMG": add(el.currentSrc || el.src, el.alt || el.title); break;
        case "SOURCE": add(el.src, el.parentElement?.title); break;
        default: add(el.currentSrc || el.src, el.title); break;   // VIDEO, AUDIO
      }
    }
    return [...seen].map(([url, text]) => (text ? { url, text } : { url }));
  }

  function selectionLinks() {
    const sel = getSelection();
    if (!sel || sel.isCollapsed || !sel.rangeCount) return [];
    const ranges = Array.from({ length: sel.rangeCount }, (_, i) => sel.getRangeAt(i));
    return collect((el) => (el.tagName === "A" || el.tagName === "AREA") && ranges.some((r) => r.intersectsNode(el)))
      .map((l) => l.url);
  }

  chrome.runtime.onMessage.addListener((msg, sender, reply) => {
    if (msg.type === "page-links") {
      reply({ links: collect(), pageUrl: location.href, pageTitle: document.title });
      return;
    }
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
