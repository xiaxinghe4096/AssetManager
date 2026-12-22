// 注入到页面：提供拖动框选截图区域的高亮遮罩
(() => {
  const existing = document.getElementById("__am_region_overlay__");
  if (existing) existing.remove();

  const overlay = document.createElement("div");
  overlay.id = "__am_region_overlay__";
  Object.assign(overlay.style, {
    position: "fixed",
    inset: "0",
    zIndex: "2147483647",
    cursor: "crosshair",
    background: "rgba(15, 23, 42, 0.32)",
    userSelect: "none"
  });

  const hint = document.createElement("div");
  hint.textContent = "拖动鼠标框选要采集的区域 · 按 Esc 取消";
  Object.assign(hint.style, {
    position: "fixed",
    top: "18px",
    left: "50%",
    transform: "translateX(-50%)",
    padding: "8px 14px",
    borderRadius: "8px",
    background: "rgba(15, 23, 42, 0.92)",
    color: "#fff",
    fontSize: "13px",
    fontFamily: '"Microsoft YaHei UI", "Segoe UI", sans-serif',
    boxShadow: "0 6px 24px rgba(0, 0, 0, 0.35)",
    pointerEvents: "none",
    whiteSpace: "nowrap"
  });

  const box = document.createElement("div");
  Object.assign(box.style, {
    position: "fixed",
    display: "none",
    border: "2px solid #6366f1",
    background: "rgba(99, 102, 241, 0.18)",
    boxShadow: "0 0 0 9999px rgba(15, 23, 42, 0.25)",
    pointerEvents: "none",
    zIndex: "1"
  });

  overlay.appendChild(hint);
  overlay.appendChild(box);
  document.documentElement.appendChild(overlay);

  let startX = 0;
  let startY = 0;
  let active = false;
  let rect = null;

  const cleanup = () => {
    window.removeEventListener("keydown", onKey, true);
    overlay.remove();
  };

  const sendCancel = () => {
    try {
      chrome.runtime.sendMessage({ type: "captureRegionCancelled" });
    } catch { }
  };

  function onKey(e) {
    if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      cleanup();
      sendCancel();
    }
  }

  function update(x, y) {
    const left = Math.min(startX, x);
    const top = Math.min(startY, y);
    const width = Math.abs(x - startX);
    const height = Math.abs(y - startY);
    rect = { x: left, y: top, width, height };
    box.style.display = "block";
    box.style.left = `${left}px`;
    box.style.top = `${top}px`;
    box.style.width = `${width}px`;
    box.style.height = `${height}px`;
  }

  overlay.addEventListener("contextmenu", (e) => {
    e.preventDefault();
    e.stopPropagation();
  }, true);

  overlay.addEventListener("mousedown", (e) => {
    if (e.button !== 0) return;
    active = true;
    startX = e.clientX;
    startY = e.clientY;
    update(startX, startY);
    e.preventDefault();
    e.stopPropagation();
  }, true);

  overlay.addEventListener("mousemove", (e) => {
    if (!active) return;
    update(e.clientX, e.clientY);
    e.preventDefault();
    e.stopPropagation();
  }, true);

  overlay.addEventListener("mouseup", (e) => {
    if (!active) return;
    active = false;
    update(e.clientX, e.clientY);
    e.preventDefault();
    e.stopPropagation();
    const selected = rect;
    cleanup();
    if (selected && selected.width >= 4 && selected.height >= 4) {
      try {
        chrome.runtime.sendMessage({
          type: "captureRegionSelected",
          rect: selected,
          viewportWidth: window.innerWidth,
          viewportHeight: window.innerHeight,
          devicePixelRatio: window.devicePixelRatio || 1,
          pageUrl: location.href,
          pageTitle: document.title || ""
        });
      } catch { }
    } else {
      sendCancel();
    }
  }, true);

  window.addEventListener("keydown", onKey, true);
})();
