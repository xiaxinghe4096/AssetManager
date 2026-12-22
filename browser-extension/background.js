// 资产管理器 · 浏览器图片采集扩展后台服务
const DEFAULT_PORT = 52719;
const MAX_IMAGE_BYTES = 30 * 1024 * 1024;

function normalizePort(value) {
  const port = Number(value);
  return Number.isInteger(port) && port > 0 && port <= 65535 ? port : DEFAULT_PORT;
}

async function getSettings() {
  try {
    const stored = await chrome.storage.local.get({ port: DEFAULT_PORT, folder: "" });
    return { port: normalizePort(stored.port), folder: String(stored.folder || "").trim() };
  } catch {
    return { port: DEFAULT_PORT, folder: "" };
  }
}

function setBadge(text, color) {
  try {
    chrome.action.setBadgeBackgroundColor({ color: color || "#4F46E5" });
    chrome.action.setBadgeText({ text: text || "" });
  } catch {
    // 忽略徽标错误
  }
}

function clearBadgeLater() {
  setTimeout(() => {
    try { chrome.action.setBadgeText({ text: "" }); } catch { }
  }, 3000);
}

function bytesToBase64(bytes) {
  let binary = "";
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

async function blobToDataUrl(blob) {
  const buffer = await blob.arrayBuffer();
  const bytes = new Uint8Array(buffer);
  const type = blob.type || "application/octet-stream";
  return `data:${type};base64,${bytesToBase64(bytes)}`;
}

function filenameFromUrl(url) {
  try {
    const u = new URL(url);
    const segment = decodeURIComponent((u.pathname.split("/").filter(Boolean).pop()) || "");
    return segment;
  } catch {
    return "";
  }
}

async function fetchImagePayload(item, pageUrl, pageTitle) {
  const url = item && item.url ? String(item.url) : "";
  let dataUrl = item && item.dataUrl ? String(item.dataUrl) : "";
  let contentType = item && item.contentType ? String(item.contentType) : "";
  const filename = (item && item.filename) || filenameFromUrl(url) || "browser_image";
  let sourceUrl = url;

  if (!dataUrl) {
    if (!/^https?:\/\//i.test(url)) {
      throw new Error("不支持的图片地址");
    }
    const response = await fetch(url, { credentials: "include" });
    if (!response.ok) throw new Error(`下载图片失败 HTTP ${response.status}`);
    const blob = await response.blob();
    if (blob.size > MAX_IMAGE_BYTES) throw new Error(`图片超过 ${Math.round(MAX_IMAGE_BYTES / 1024 / 1024)}MB 限制`);
    if (blob.size === 0) throw new Error("图片内容为空");
    contentType = blob.type || response.headers.get("content-type") || "";
    dataUrl = await blobToDataUrl(blob);
  } else if (dataUrl.startsWith("data:")) {
    if (!contentType) {
      const m = dataUrl.match(/^data:([^;,]+)/i);
      if (m) contentType = m[1];
    }
  }

  return {
    url: sourceUrl,
    filename,
    contentType,
    dataUrl,
    pageUrl: pageUrl || "",
    pageTitle: pageTitle || ""
  };
}

async function postCapture(payload, port, folder) {
  const response = await fetch(`http://127.0.0.1:${port}/capture`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ ...payload, folder: folder || "" })
  });
  let data = {};
  try { data = await response.json(); } catch { }
  if (!response.ok || !data.success) {
    throw new Error(data.error || `本地服务返回 HTTP ${response.status}`);
  }
  return data;
}

function buildShotName(prefix, title) {
  let safe = String(title || "page")
    .replace(/[\\/:*?"<>|\s]+/g, "_")
    .replace(/^_+|_+$/g, "")
    .slice(0, 40);
  if (!safe) safe = "page";
  const d = new Date();
  const p = (n) => String(n).padStart(2, "0");
  const stamp = `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}_${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`;
  return `${prefix}_${safe}_${stamp}.png`;
}

async function cropScreenshotDataUrl(dataUrl, rect, viewportWidth, viewportHeight) {
  const response = await fetch(dataUrl);
  const blob = await response.blob();
  const bitmap = await createImageBitmap(blob);
  try {
    const sx = viewportWidth > 0 ? bitmap.width / viewportWidth : 1;
    const sy = viewportHeight > 0 ? bitmap.height / viewportHeight : 1;
    const x = Math.max(0, Math.min(bitmap.width - 1, Math.round((rect.x || 0) * sx)));
    const y = Math.max(0, Math.min(bitmap.height - 1, Math.round((rect.y || 0) * sy)));
    const w = Math.max(1, Math.min(bitmap.width - x, Math.round((rect.width || 1) * sx)));
    const h = Math.max(1, Math.min(bitmap.height - y, Math.round((rect.height || 1) * sy)));
    const canvas = new OffscreenCanvas(w, h);
    const ctx = canvas.getContext("2d");
    ctx.drawImage(bitmap, x, y, w, h, 0, 0, w, h);
    const out = await canvas.convertToBlob({ type: "image/png" });
    return await blobToDataUrl(out);
  } finally {
    if (bitmap && typeof bitmap.close === "function") bitmap.close();
  }
}

async function captureHit(hit, tab) {
  if (!hit) throw new Error("未找到可采集的图片");
  const settings = await getSettings();
  const pageUrl = hit.pageUrl || (tab && tab.url) || "";
  const pageTitle = hit.pageTitle || (tab && tab.title) || "";
  const first = hit.items && hit.items.length > 0 ? hit.items[0] : null;

  if (first) {
    const summary = await captureItems([first], pageUrl, pageTitle, settings.port, settings.folder);
    if (summary.saved > 0) return summary;
    if (!hit.fallbackRect) return summary;
  }

  if (hit.fallbackRect && tab) {
    let fullTab = tab;
    if (fullTab.windowId === undefined && tab.id) {
      try { fullTab = await chrome.tabs.get(tab.id); } catch { }
    }
    if (fullTab && fullTab.windowId !== undefined) {
      const rawDataUrl = await chrome.tabs.captureVisibleTab(fullTab.windowId, { format: "png" });
      let cropped = rawDataUrl;
      try {
        cropped = await cropScreenshotDataUrl(rawDataUrl, hit.fallbackRect, hit.viewportWidth, hit.viewportHeight);
      } catch {
        cropped = rawDataUrl;
      }
      const filename = buildShotName("hit", pageTitle);
      return await captureItems(
        [{ url: pageUrl, filename, contentType: "image/png", dataUrl: cropped, pageUrl, pageTitle }],
        pageUrl,
        pageTitle,
        settings.port,
        settings.folder
      );
    }
  }
  throw new Error("未找到可采集的图片");
}

async function captureVisibleToApp(tabId, pageUrl, pageTitle, port, folder) {
  const tab = await chrome.tabs.get(tabId);
  const dataUrl = await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" });
  const settings = await getSettings();
  const usePort = normalizePort(port || settings.port);
  const useFolder = folder !== undefined && folder !== null ? folder : settings.folder;
  const page = pageUrl || tab.url || "";
  const title = pageTitle || tab.title || "";
  const filename = buildShotName("screenshot", title);
  return await captureItems(
    [{ url: page, filename, contentType: "image/png", dataUrl, pageUrl: page, pageTitle: title }],
    page,
    title,
    usePort,
    useFolder
  );
}

async function handleRegionSelected(tab, message) {
  const rawDataUrl = await chrome.tabs.captureVisibleTab(tab.windowId, { format: "png" });
  let cropped = rawDataUrl;
  try {
    cropped = await cropScreenshotDataUrl(rawDataUrl, message.rect || {}, message.viewportWidth, message.viewportHeight);
  } catch {
    cropped = rawDataUrl;
  }
  const settings = await getSettings();
  const page = message.pageUrl || tab.url || "";
  const title = message.pageTitle || tab.title || "";
  const filename = buildShotName("region", title);
  return await captureItems(
    [{ url: page, filename, contentType: "image/png", dataUrl: cropped, pageUrl: page, pageTitle: title }],
    page,
    title,
    settings.port,
    settings.folder
  );
}

async function captureItems(items, pageUrl, pageTitle, port, folder) {
  const summary = {
    total: items ? items.length : 0,
    saved: 0,
    skipped: 0,
    failed: 0,
    savedPaths: [],
    errors: []
  };
  const list = Array.isArray(items) ? items : [];
  const seen = new Set();
  for (let i = 0; i < list.length; i++) {
    const item = list[i];
    const key = item && item.url ? item.url : `index:${i}`;
    if (seen.has(item && item.url)) {
      summary.skipped++;
      continue;
    }
    if (item && item.url) seen.add(item.url);
    try {
      chrome.runtime.sendMessage({
        type: "captureProgress",
        index: i + 1,
        total: list.length,
        filename: (item && item.filename) || (item && item.url) || ""
      }).catch(() => { });
    } catch {
      // 弹窗可能已关闭
    }
    try {
      const payload = await fetchImagePayload(item, pageUrl, pageTitle);
      const result = await postCapture(payload, normalizePort(port), folder || "");
      summary.saved++;
      if (result.relativePath) summary.savedPaths.push(result.relativePath);
    } catch (err) {
      summary.failed++;
      summary.errors.push(`${(item && (item.filename || item.url)) || "图片"}: ${err && err.message ? err.message : err}`);
    }
  }
  return summary;
}

// 在页面中执行的图片收集函数（必须自包含，供 chrome.scripting.executeScript 注入）
async function collectPageImagesInPage() {
  const MAX_IMAGES = 300;
  const found = new Map();

  const add = (raw, alt) => {
    if (!raw || found.size >= MAX_IMAGES) return;
    let value = String(raw).trim();
    if (!value || value.startsWith("javascript:")) return;
    try {
      const absolute = new URL(value, location.href).href;
      if (!/^(https?:|data:|blob:)/i.test(absolute)) return;
      if (!found.has(absolute)) {
        found.set(absolute, {
          url: absolute,
          filename: (alt || "").trim().slice(0, 120)
        });
      }
    } catch {
      // 忽略非法 URL
    }
  };

  const addSrcset = (srcset, alt) => {
    if (!srcset) return;
    for (const part of String(srcset).split(",")) {
      const url = part.trim().split(/\s+/)[0];
      if (url) add(url, alt);
    }
  };

  document.querySelectorAll("img").forEach((img) => {
    const alt = img.getAttribute("alt") || img.getAttribute("title") || "";
    add(img.currentSrc || "", alt);
    add(img.getAttribute("src") || "", alt);
    addSrcset(img.getAttribute("srcset") || "", alt);
    ["data-src", "data-original", "data-lazy-src", "data-url", "data-actualsrc", "data-echo"].forEach((attr) => {
      add(img.getAttribute(attr) || "", alt);
    });
  });

  document.querySelectorAll("picture source").forEach((source) => {
    addSrcset(source.getAttribute("srcset") || "", "");
  });

  document.querySelectorAll("meta[property='og:image'], meta[name='twitter:image'], link[rel='image_src']").forEach((el) => {
    add(el.getAttribute("content") || el.getAttribute("href") || "", "");
  });

  let scanned = 0;
  document.querySelectorAll("*").forEach((el) => {
    if (found.size >= MAX_IMAGES || scanned >= 4000) return;
    scanned++;
    try {
      const bg = getComputedStyle(el).backgroundImage;
      if (!bg || bg === "none") return;
      const re = /url\((['"]?)(.*?)\1\)/g;
      let match;
      while ((match = re.exec(bg)) !== null) {
        if (match[2]) add(match[2], "");
        if (found.size >= MAX_IMAGES) break;
      }
    } catch {
      // 忽略个别元素样式读取失败
    }
  });

  async function blobToDataUrlInPage(blob) {
    const buffer = await blob.arrayBuffer();
    const bytes = new Uint8Array(buffer);
    let binary = "";
    const chunk = 0x8000;
    for (let i = 0; i < bytes.length; i += chunk) {
      binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
    }
    return `data:${blob.type || "application/octet-stream"};base64,${btoa(binary)}`;
  }

  const items = [];
  for (const [url, meta] of found) {
    if (url.startsWith("blob:")) {
      try {
        const response = await fetch(url);
        const blob = await response.blob();
        if (blob.size > 0 && blob.size <= 30 * 1024 * 1024) {
          items.push({
            url,
            filename: meta.filename || "blob_image",
            contentType: blob.type || "",
            dataUrl: await blobToDataUrlInPage(blob)
          });
        }
      } catch {
        // blob 已失效时跳过
      }
    } else if (url.startsWith("data:")) {
      const m = url.match(/^data:([^;,]+)/i);
      items.push({ url: "", filename: meta.filename || "data_image", contentType: m ? m[1] : "", dataUrl: url });
    } else {
      items.push({ url, filename: meta.filename || "" });
    }
  }

  return {
    items,
    pageUrl: location.href,
    pageTitle: document.title || ""
  };
}

// 右键菜单
function createMenus() {
  try {
    chrome.contextMenus.removeAll(() => {
      chrome.contextMenus.create({
        id: "am-capture-image",
        title: "采集图片到资产管理器",
        contexts: ["image"]
      });
      chrome.contextMenus.create({
        id: "am-capture-page",
        title: "筛选并采集当前页面图片…",
        contexts: ["page"]
      });
      chrome.contextMenus.create({
        id: "am-region-shot",
        title: "框选区域截图到资产管理器",
        contexts: ["page"]
      });
      chrome.contextMenus.create({
        id: "am-context-probe",
        title: "智能采集此处的图片（穿透遮罩）",
        contexts: ["page", "frame", "link", "video", "audio", "selection", "editable"]
      });
    });
  } catch {
    // 忽略菜单创建失败
  }
}

chrome.runtime.onInstalled.addListener(createMenus);
chrome.runtime.onStartup.addListener(createMenus);

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const settings = await getSettings();
  try {
    setBadge("…", "#4F46E5");
    if (info.menuItemId === "am-capture-image" && info.srcUrl) {
      const summary = await captureItems(
        [{ url: info.srcUrl, filename: "" }],
        info.pageUrl || (tab && tab.url) || "",
        (tab && tab.title) || "",
        settings.port,
        settings.folder
      );
      setBadge(summary.saved > 0 ? "✓" : "!", summary.saved > 0 ? "#10B981" : "#EF4444");
    } else if (info.menuItemId === "am-capture-page" && tab && tab.id) {
      // 打开独立的筛选采集面板，让用户勾选要采集的图片
      const url = chrome.runtime.getURL(`popup.html?tabId=${tab.id}`);
      await chrome.windows.create({ url, type: "popup", width: 820, height: 720 });
      setBadge("", "#4F46E5");
    } else if (info.menuItemId === "am-region-shot" && tab && tab.id) {
      await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ["region.js"] });
      setBadge("…", "#6366F1");
      clearBadgeLater();
    } else if (info.menuItemId === "am-context-probe" && tab && tab.id) {
      let hit = null;
      try {
        hit = await chrome.tabs.sendMessage(
          tab.id,
          { type: "collectContextCandidates" },
          { frameId: typeof info.frameId === "number" ? info.frameId : 0 }
        );
      } catch {
        hit = null;
      }
      if ((!hit || !hit.items || hit.items.length === 0) && info.srcUrl) {
        hit = { items: [{ url: info.srcUrl, filename: "" }], pageUrl: info.pageUrl || tab.url || "", pageTitle: tab.title || "" };
      }
      if (!hit || ((!hit.items || hit.items.length === 0) && !hit.fallbackRect)) {
        throw new Error("未找到可采集的图片，请刷新页面后重试");
      }
      const summary = await captureHit(hit, tab);
      setBadge(summary.saved > 0 ? "✓" : "!", summary.saved > 0 ? "#10B981" : "#EF4444");
    }
  } catch {
    setBadge("!", "#EF4444");
  } finally {
    clearBadgeLater();
  }
});

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || typeof message !== "object") return false;
  if (message.type === "captureItems") {
    captureItems(
      message.items || [],
      message.pageUrl || "",
      message.pageTitle || "",
      message.port,
      message.folder || ""
    ).then((summary) => sendResponse({ ok: true, summary }))
      .catch((err) => sendResponse({ ok: false, error: err && err.message ? err.message : String(err) }));
    return true;
  }
  if (message.type === "startRegionCapture") {
    const tabId = message.tabId;
    if (!tabId) {
      sendResponse({ ok: false, error: "无法获取当前标签页" });
      return false;
    }
    chrome.scripting.executeScript({ target: { tabId }, files: ["region.js"] })
      .then(() => sendResponse({ ok: true }))
      .catch((err) => sendResponse({ ok: false, error: err && err.message ? err.message : "当前页面不支持框选截图" }));
    return true;
  }
  if (message.type === "captureVisibleScreenshot") {
    captureVisibleToApp(message.tabId, message.pageUrl || "", message.pageTitle || "", message.port, message.folder)
      .then((summary) => sendResponse({ ok: true, summary }))
      .catch((err) => sendResponse({ ok: false, error: err && err.message ? err.message : "截图失败" }));
    return true;
  }
  if (message.type === "captureRegionSelected" && sender.tab) {
    handleRegionSelected(sender.tab, message)
      .then((summary) => {
        setBadge(summary.saved > 0 ? "✓" : "!", summary.saved > 0 ? "#10B981" : "#EF4444");
        clearBadgeLater();
        sendResponse({ ok: true, summary });
      })
      .catch((err) => {
        setBadge("!", "#EF4444");
        clearBadgeLater();
        sendResponse({ ok: false, error: err && err.message ? err.message : "截图采集失败" });
      });
    return true;
  }
  if (message.type === "captureRegionCancelled") {
    setBadge("", "#6366F1");
    return false;
  }
  if (message.type === "captureHit" && sender.tab) {
    captureHit(message.hit, sender.tab)
      .then((summary) => {
        setBadge(summary.saved > 0 ? "✓" : "!", summary.saved > 0 ? "#10B981" : "#EF4444");
        clearBadgeLater();
        sendResponse({ ok: true, summary });
      })
      .catch((err) => {
        setBadge("!", "#EF4444");
        clearBadgeLater();
        sendResponse({ ok: false, error: err && err.message ? err.message : "采集失败" });
      });
    return true;
  }
  return false;
});
