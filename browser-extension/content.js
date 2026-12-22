// 资产管理器 · 页面内采集增强：Alt + 右键直接采集 / 穿透遮罩与背景图 / 右键菜单穿透探测
(() => {
  if (window.__amContentCaptureInstalled) return;
  window.__amContentCaptureInstalled = true;

  let altCaptureEnabled = true;
  let lastContextPoint = null;
  let toastTimer = null;

  try {
    chrome.storage.local.get({ altCapture: true }).then((stored) => {
      altCaptureEnabled = stored.altCapture !== false;
    }).catch(() => { });
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area === "local" && changes.altCapture) {
        altCaptureEnabled = changes.altCapture.newValue !== false;
      }
    });
  } catch { }

  function showToast(text, isError) {
    let toast = document.getElementById("__am_capture_toast__");
    if (!toast) {
      toast = document.createElement("div");
      toast.id = "__am_capture_toast__";
      Object.assign(toast.style, {
        position: "fixed",
        right: "18px",
        bottom: "18px",
        zIndex: "2147483647",
        padding: "9px 14px",
        borderRadius: "8px",
        background: "rgba(15, 23, 42, 0.94)",
        color: "#fff",
        fontSize: "13px",
        fontFamily: '"Microsoft YaHei UI", "Segoe UI", sans-serif',
        boxShadow: "0 6px 24px rgba(0, 0, 0, 0.35)",
        pointerEvents: "none",
        maxWidth: "360px",
        lineHeight: "1.45"
      });
      document.documentElement.appendChild(toast);
    }
    toast.style.border = isError ? "1px solid #ef4444" : "1px solid #10b981";
    toast.textContent = text;
    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
      try { toast.remove(); } catch { }
      toast = null;
    }, 2400);
  }

  function isElementVisible(el) {
    try {
      const style = getComputedStyle(el);
      if (!style || style.display === "none" || style.visibility === "hidden") return false;
      if (parseFloat(style.opacity || "1") <= 0.01) return false;
      const rect = el.getBoundingClientRect();
      return rect.width > 0 && rect.height > 0;
    } catch {
      return false;
    }
  }

  function absoluteUrl(raw) {
    if (!raw) return "";
    const value = String(raw).trim();
    if (!value || value === "none" || value.startsWith("javascript:")) return "";
    try {
      const url = new URL(value, location.href).href;
      if (!/^(https?:|data:|blob:)/i.test(url)) return "";
      return url;
    } catch {
      return "";
    }
  }

  function extractBackgroundUrls(bg) {
    const urls = [];
    if (!bg || bg === "none") return urls;
    const re = /url\(\s*(['"]?)(.*?)\1\s*\)/g;
    let match;
    while ((match = re.exec(bg)) !== null) {
      const url = absoluteUrl(match[2]);
      if (url) urls.push(url);
    }
    return urls;
  }

  async function bytesToDataUrlInPage(bytes, contentType) {
    let binary = "";
    const chunk = 0x8000;
    for (let i = 0; i < bytes.length; i += chunk) {
      binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
    }
    return `data:${contentType || "application/octet-stream"};base64,${btoa(binary)}`;
  }

  async function makeItemFromUrl(url, filename) {
    const resolved = absoluteUrl(url);
    if (!resolved) return null;
    if (resolved.startsWith("data:")) {
      const m = resolved.match(/^data:([^;,]+)/i);
      return {
        url: "",
        filename: filename || "image",
        contentType: m ? m[1] : "",
        dataUrl: resolved
      };
    }
    if (resolved.startsWith("blob:")) {
      try {
        const response = await fetch(resolved);
        const blob = await response.blob();
        if (!blob || blob.size === 0 || blob.size > 30 * 1024 * 1024) return null;
        const buffer = await blob.arrayBuffer();
        return {
          url: "",
          filename: filename || "blob_image",
          contentType: blob.type || "",
          dataUrl: await bytesToDataUrlInPage(new Uint8Array(buffer), blob.type || "image/png")
        };
      } catch {
        return null;
      }
    }
    return { url: resolved, filename: filename || "" };
  }

  function getImageSourceFromImg(img) {
    const candidates = [
      img.currentSrc,
      img.getAttribute("src"),
      img.getAttribute("data-src"),
      img.getAttribute("data-original"),
      img.getAttribute("data-lazy-src"),
      img.getAttribute("data-actualsrc"),
      img.getAttribute("data-echo"),
      img.getAttribute("data-url")
    ];
    for (const candidate of candidates) {
      if (candidate && candidate.trim()) return candidate.trim();
    }
    const srcset = img.getAttribute("srcset") || "";
    if (srcset) {
      const first = srcset.split(",")[0]?.trim().split(/\s+/)[0];
      if (first) return first;
    }
    return "";
  }

  function collectOrderedElementsAt(x, y) {
    const ordered = [];
    const seen = new Set();
    const push = (el) => {
      if (el && !seen.has(el)) {
        seen.add(el);
        ordered.push(el);
      }
    };
    const expand = (host, depth) => {
      if (depth > 4) return;
      try {
        const root = host.shadowRoot;
        if (!root || typeof root.elementsFromPoint !== "function") return;
        for (const inner of root.elementsFromPoint(x, y) || []) {
          push(inner);
          expand(inner, depth + 1);
        }
      } catch { }
    };

    let rootElements = [];
    try { rootElements = document.elementsFromPoint(x, y) || []; } catch { }
    for (const el of rootElements) {
      push(el);
      expand(el, 0);
    }
    return ordered.filter((el) => el && el.nodeType === 1 && isElementVisible(el));
  }

  function computeFallbackRect(ordered) {
    const isTopFrame = (() => { try { return window === window.top; } catch { return false; } })();
    if (!isTopFrame) return null;
    const el = ordered.find((item) => item !== document.documentElement && item !== document.body) || document.body;
    if (!el) return null;
    try {
      const r = el.getBoundingClientRect();
      const x = Math.max(0, Math.min(window.innerWidth - 1, r.left));
      const y = Math.max(0, Math.min(window.innerHeight - 1, r.top));
      const width = Math.max(1, Math.min(window.innerWidth - x, r.width));
      const height = Math.max(1, Math.min(window.innerHeight - y, r.height));
      if (width < 4 || height < 4) return null;
      return { x, y, width, height };
    } catch {
      return null;
    }
  }

  async function resolveHitAt(x, y) {
    const debugPoint = { x: Math.round(x), y: Math.round(y) };
    const ordered = collectOrderedElementsAt(x, y);
    const seenUrls = new Set();

    for (const el of ordered) {
      const tag = el.tagName ? el.tagName.toUpperCase() : "";

      if (tag === "IMG") {
        const src = getImageSourceFromImg(el);
        if (src) {
          const item = await makeItemFromUrl(src, el.getAttribute("alt") || el.getAttribute("title") || "");
          if (item && (item.url || item.dataUrl)) {
            return {
              items: [item],
              fallbackRect: computeFallbackRect(ordered),
              viewportWidth: window.innerWidth,
              viewportHeight: window.innerHeight,
              pageUrl: location.href,
              pageTitle: document.title || "",
              point: debugPoint
            };
          }
        }
      }

      if (tag === "CANVAS") {
        try {
          const dataUrl = el.toDataURL("image/png");
          if (dataUrl && dataUrl.length > 64) {
            const name = el.getAttribute("aria-label") || el.getAttribute("title") || "canvas";
            return {
              items: [{ url: "", filename: name + ".png", contentType: "image/png", dataUrl }],
              fallbackRect: computeFallbackRect(ordered),
              viewportWidth: window.innerWidth,
              viewportHeight: window.innerHeight,
              pageUrl: location.href,
              pageTitle: document.title || "",
              point: debugPoint
            };
          }
        } catch { }
      }

      if (tag === "IMAGE" && el.ownerSVGElement) {
        const href = el.getAttribute("href") || el.getAttribute("xlink:href") || "";
        if (href) {
          const item = await makeItemFromUrl(href, "svg_image");
          if (item && (item.url || item.dataUrl)) {
            return {
              items: [item],
              fallbackRect: computeFallbackRect(ordered),
              viewportWidth: window.innerWidth,
              viewportHeight: window.innerHeight,
              pageUrl: location.href,
              pageTitle: document.title || "",
              point: debugPoint
            };
          }
        }
      }

      // CSS 背景图（包括覆盖在图片上的透明 / 不透明遮罩元素本身）
      try {
        const style = getComputedStyle(el);
        const bgUrls = extractBackgroundUrls(style.backgroundImage || "");
        for (const raw of bgUrls) {
          if (seenUrls.has(raw)) continue;
          seenUrls.add(raw);
          const item = await makeItemFromUrl(raw, el.getAttribute("aria-label") || el.getAttribute("title") || "");
          if (item && (item.url || item.dataUrl)) {
            return {
              items: [item],
              fallbackRect: computeFallbackRect(ordered),
              viewportWidth: window.innerWidth,
              viewportHeight: window.innerHeight,
              pageUrl: location.href,
              pageTitle: document.title || "",
              point: debugPoint
            };
          }
        }
        for (const pseudo of ["::before", "::after"]) {
          const pseudoStyle = getComputedStyle(el, pseudo);
          const pseudoUrls = extractBackgroundUrls((pseudoStyle && pseudoStyle.backgroundImage) || "");
          for (const raw of pseudoUrls) {
            if (seenUrls.has(raw)) continue;
            seenUrls.add(raw);
            const item = await makeItemFromUrl(raw, "");
            if (item && (item.url || item.dataUrl)) {
              return {
                items: [item],
                fallbackRect: computeFallbackRect(ordered),
                viewportWidth: window.innerWidth,
                viewportHeight: window.innerHeight,
                pageUrl: location.href,
                pageTitle: document.title || "",
                point: debugPoint
              };
            }
          }
        }
      } catch { }

      if (tag === "VIDEO" && el.poster) {
        const item = await makeItemFromUrl(el.poster, "video_poster");
        if (item && (item.url || item.dataUrl)) {
          return {
            items: [item],
            fallbackRect: computeFallbackRect(ordered),
            viewportWidth: window.innerWidth,
            viewportHeight: window.innerHeight,
            pageUrl: location.href,
            pageTitle: document.title || "",
            point: debugPoint
          };
        }
      }

      if (tag === "SVG") {
        try {
          const image = el.querySelector("image");
          const href = image ? (image.getAttribute("href") || image.getAttribute("xlink:href") || "") : "";
          if (href) {
            const item = await makeItemFromUrl(href, "svg_image");
            if (item && (item.url || item.dataUrl)) {
              return {
                items: [item],
                fallbackRect: computeFallbackRect(ordered),
                viewportWidth: window.innerWidth,
                viewportHeight: window.innerHeight,
                pageUrl: location.href,
                pageTitle: document.title || "",
                point: debugPoint
              };
            }
          }
        } catch { }
      }
    }

    // 没有识别到直接图片地址（WebGL / 复杂遮罩 / 特殊渲染等）时，回退为截取指针处的可见元素区域
    const fallbackRect = computeFallbackRect(ordered);
    return {
      items: [],
      fallbackRect,
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      pageUrl: location.href,
      pageTitle: document.title || "",
      point: debugPoint
    };
  }

  function triggerCapture(hit) {
    try {
      showToast("正在采集图片到资产管理器…", false);
      chrome.runtime.sendMessage({ type: "captureHit", hit }).then((response) => {
        if (response && response.ok && response.summary && response.summary.saved > 0) {
          showToast("已采集到资产管理器", false);
        } else {
          const err = response && response.error ? response.error : "未找到可采集的图片";
          const errors = response && response.summary && response.summary.errors ? response.summary.errors[0] : "";
          showToast("采集失败：" + (errors || err), true);
        }
      }).catch((err) => {
        showToast("采集失败：" + (err && err.message ? err.message : "无法连接桌面端"), true);
      });
    } catch {
      showToast("采集失败：扩展后台不可用", true);
    }
  }

  window.addEventListener("contextmenu", (e) => {
    if (!e.isTrusted) return;
    lastContextPoint = { x: e.clientX, y: e.clientY };
    if (!altCaptureEnabled || !e.altKey) return;
    e.preventDefault();
    e.stopPropagation();
    if (typeof e.stopImmediatePropagation === "function") e.stopImmediatePropagation();
    const point = { x: e.clientX, y: e.clientY };
    resolveHitAt(point.x, point.y).then((hit) => triggerCapture(hit));
  }, true);

  try {
    chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
      if (!message || message.type !== "collectContextCandidates") return false;
      const point = lastContextPoint || { x: Math.round(window.innerWidth / 2), y: Math.round(window.innerHeight / 2) };
      resolveHitAt(point.x, point.y)
        .then((hit) => sendResponse(hit))
        .catch(() => sendResponse(null));
      return true;
    });
  } catch { }
})();
