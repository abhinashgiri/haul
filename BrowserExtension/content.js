// Shows a small "Download" button over videos, like IDM's video panel.
(() => {
  if (window.__haulInjected) return;
  window.__haulInjected = true;

  const button = document.createElement("button");
  button.className = "haul-video-button";
  button.innerHTML = '<span class="haul-arrow">↓</span> Download';
  button.title = "Download this video with Haul";
  button.style.display = "none";
  document.documentElement.appendChild(button);

  let current = null;
  let hideTimer = null;

  function place(video) {
    const r = video.getBoundingClientRect();
    if (r.width < 240 || r.height < 135) return hide();
    current = video;
    button.style.display = "flex";
    button.style.top = `${Math.max(8, r.top + 12)}px`;
    button.style.left = `${Math.min(window.innerWidth - button.offsetWidth - 8, r.right - button.offsetWidth - 12)}px`;
  }

  function hide() {
    button.style.display = "none";
    current = null;
  }

  document.addEventListener("mouseover", (e) => {
    const video = e.target.closest?.("video") || findVideoUnder(e.clientX, e.clientY);
    if (video) {
      clearTimeout(hideTimer);
      place(video);
    } else if (e.target !== button && !button.contains(e.target)) {
      clearTimeout(hideTimer);
      hideTimer = setTimeout(hide, 1200);
    }
  }, true);

  // Players often cover the <video> with their own layers; look underneath.
  function findVideoUnder(x, y) {
    for (const el of document.elementsFromPoint(x, y)) {
      if (el.tagName === "VIDEO") return el;
    }
    return null;
  }

  window.addEventListener("scroll", () => current && place(current), { passive: true });

  button.addEventListener("click", (e) => {
    e.preventDefault();
    e.stopPropagation();
    const src = current?.currentSrc || "";
    // Direct video files go straight to Haul; streaming players (blob:) need the page address.
    const url = /^https?:/.test(src) && !/\.m3u8|\.mpd/.test(src) ? src : location.href;
    button.classList.add("haul-busy");
    chrome.runtime.sendMessage({ type: "download-page", url }, (res) => {
      button.classList.remove("haul-busy");
      toast(res?.ok ? "Sent to Haul — choose the quality there." : "Haul isn't running. Open the Haul app and try again.");
    });
  });

  function toast(text) {
    const t = document.createElement("div");
    t.className = "haul-toast";
    t.textContent = text;
    document.documentElement.appendChild(t);
    setTimeout(() => t.remove(), 3500);
  }

  chrome.runtime.onMessage.addListener((msg) => {
    if (msg.type === "toast") toast(msg.text);
  });
})();
