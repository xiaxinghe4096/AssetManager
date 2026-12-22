const DEFAULT_PORT = 52719;
const queryParams = new URLSearchParams(location.search);
const standaloneTabId = queryParams.get("tabId") ? Number(queryParams.get("tabId")) : null;
if (standaloneTabId) document.body.classList.add("standalone");

const els = {
  connDot: document.getElementById("connDot"),
  connText: document.getElementById("connText"),
  btnRefresh: document.getElementById("btnRefresh"),
  portInput: document.getElementById("portInput"),
  folderInput: document.getElementById("folderInput"),
  altCaptureInput: document.getElementById("altCaptureInput"),
  btnCapture: document.getElementById("btnCapture"),
  btnScreenshot: document.getElementById("btnScreenshot"),
  btnRegionShot: document.getElementById("btnRegionShot"),
  pickerCard: document.getElementById("pickerCard"),
  pickerCount: document.getElementById("pickerCount"),
  filterInput: document.getElementById("filterInput"),
  btnSelectAll: document.getElementById("btnSelectAll"),
  btnSelectNone: document.getElementById("btnSelectNone"),
  btnCaptureSelected: document.getElementById("btnCaptureSelected"),
  btnRescan: document.getElementById("btnRescan"),
  pickerList: document.getElementById("pickerList"),
  progress: document.getElementById("progress"),
  status: document.getElementById("status"),
  errors: document.getElementById("errors")
};

let connected = false;
let capturing = false;
let scanning = false;
let scannedItems = [];
let scannedPageUrl = "";
let scannedPageTitle = "";
let serverDefaultFolder = "浏览器采集";
let targetTabId = standaloneTabId;

function getPort() {
  const value = Number(els.portInput.value);
  return Number.isInteger(value) && value > 0 && value <= 65535 ? value : DEFAULT_PORT;
}

function getFolder() {
  return (els.folderInput.value || "").trim();
}

async function saveSettings() {
  try {
    await chrome.storage.local.set({
      port: getPort(),
      folder: getFolder(),
      altCapture: els.altCaptureInput ? els.altCaptureInput.checked : true
    });
  } catch {
    // 忽略存储失败
  }
}

function updateButtons() {
  els.btnCapture.disabled = !connected || scanning || capturing;
  if (els.btnScreenshot) els.btnScreenshot.disabled = !connected || scanning || capturing;
  if (els.btnRegionShot) els.btnRegionShot.disabled = !connected || scanning || capturing;
  const selected = scannedItems.filter((item) => item.selected).length;
  els.btnCaptureSelected.disabled = capturing || selected === 0;
  els.btnCaptureSelected.textContent = selected > 0 ? `采集选中的 ${selected} 张图片` : "采集选中的图片";
}

function showCaptureSummary(s) {
  const parts = [`已采集 ${s.saved} 张`];
  if (s.skipped > 0) parts.push(`跳过 ${s.skipped} 张`);
  if (s.failed > 0) parts.push(`失败 ${s.failed} 张`);
  els.status.className = "status " + (s.saved > 0 ? "success" : "error");
  els.status.textContent = `${parts.join("，")}。` + (s.saved > 0 ? "已保存到桌面端资产库。" : "");
  if (s.errors && s.errors.length > 0) {
    els.errors.textContent = s.errors.slice(0, 8).join("\n") + (s.errors.length > 8 ? `\n…其余 ${s.errors.length - 8} 张失败` : "");
  }
}

function isInternalPage(url) {
  return /^(chrome|edge|about|chrome-extension|moz-extension):/i.test(url || "");
}

async function resolveTargetTab() {
  if (targetTabId) {
    try { return await chrome.tabs.get(targetTabId); } catch { targetTabId = null; }
  }
  const tabs = await chrome.tabs.query({ active: true, currentWindow: true });
  const tab = tabs && tabs[0];
  if (tab && tab.id) targetTabId = tab.id;
  return tab;
}

function setConnection(ok, text) {
  connected = ok;
  els.connDot.className = "dot " + (ok ? "dot-on" : "dot-off");
  els.connText.textContent = text;
  updateButtons();
}

async function pingServer() {
  const port = getPort();
  setConnection(false, "正在检查桌面端连接…");
  els.connDot.className = "dot dot-wait";
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1800);
  try {
    const response = await fetch(`http://127.0.0.1:${port}/ping`, {
      cache: "no-store",
      signal: controller.signal
    });
    const data = await response.json();
    if (!response.ok || !data.ok) throw new Error(data.error || "响应异常");
    serverDefaultFolder = data.defaultFolder || "浏览器采集";
    els.folderInput.placeholder = serverDefaultFolder;
    setConnection(true, `已连接桌面端 · ${data.libraryName || "资产库"} · 端口 ${port} · 默认保存到「${serverDefaultFolder}」`);
    return true;
  } catch {
    setConnection(false, `未连接桌面端（127.0.0.1:${port}）。请先打开资产管理器，并在设置中启用“浏览器图片采集服务”。`);
    return false;
  } finally {
    clearTimeout(timer);
  }
}

// 在页面上下文中执行：收集图片地址（函数必须自包含）
async function collectPageImagesInPage() {
  const MAX_IMAGES = 300;
  const found = new Map();

  const add = (raw, alt) => {
    if (!raw || found.size >= MAX_IMAGES) return;
    const value = String(raw).trim();
    if (!value || value.startsWith("javascript:")) return;
    try {
      const absolute = new URL(value, location.href).href;
      if (!/^(https?:|data:|blob:)/i.test(absolute)) return;
      if (!found.has(absolute)) {
        found.set(absolute, { url: absolute, filename: (alt || "").trim().slice(0, 120) });
      }
    } catch { }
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
    } catch { }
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
      } catch { }
    } else if (url.startsWith("data:")) {
      const m = url.match(/^data:([^;,]+)/i);
      items.push({ url: "", filename: meta.filename || "data_image", contentType: m ? m[1] : "", dataUrl: url });
    } else {
      items.push({ url, filename: meta.filename || "" });
    }
  }

  return { items, pageUrl: location.href, pageTitle: document.title || "" };
}

function itemDisplayName(item, index) {
  if (item.filename && item.filename.trim()) return item.filename.trim();
  if (item.url) {
    try {
      const u = new URL(item.url);
      const name = decodeURIComponent((u.pathname.split("/").filter(Boolean).pop()) || "");
      if (name) return name;
      return u.hostname;
    } catch { }
  }
  return `图片 ${index + 1}`;
}

function itemSubText(item) {
  if (item.url) return item.url;
  if (item.dataUrl) return item.dataUrl.slice(0, 80) + "…";
  return "";
}

function getFilteredItems() {
  const keyword = (els.filterInput.value || "").trim().toLowerCase();
  if (!keyword) return scannedItems;
  return scannedItems.filter((item, index) => {
    const name = itemDisplayName(item, index).toLowerCase();
    const url = (item.url || "").toLowerCase();
    return name.includes(keyword) || url.includes(keyword);
  });
}

function updatePickerCount() {
  const total = scannedItems.length;
  const selected = scannedItems.filter((item) => item.selected).length;
  els.pickerCount.textContent = total === 0
    ? "没有可采集的图片"
    : `已选 ${selected} / 共 ${total} 张`;
  updateButtons();
}

function renderPicker() {
  els.pickerList.textContent = "";
  const filtered = getFilteredItems();
  if (scannedItems.length === 0) {
    const empty = document.createElement("div");
    empty.className = "picker-empty";
    empty.textContent = "当前页面没有找到可采集的图片";
    els.pickerList.appendChild(empty);
    updatePickerCount();
    return;
  }
  if (filtered.length === 0) {
    const empty = document.createElement("div");
    empty.className = "picker-empty";
    empty.textContent = "没有匹配筛选条件的图片";
    els.pickerList.appendChild(empty);
    updatePickerCount();
    return;
  }

  filtered.forEach((item) => {
    const row = document.createElement("label");
    row.className = "picker-item" + (item.selected ? " selected" : "");
    const checkbox = document.createElement("input");
    checkbox.type = "checkbox";
    checkbox.checked = item.selected;
    checkbox.addEventListener("change", () => {
      item.selected = checkbox.checked;
      row.classList.toggle("selected", checkbox.checked);
      updatePickerCount();
    });
    checkbox.addEventListener("click", (e) => e.stopPropagation());

    const img = document.createElement("img");
    img.className = "thumb";
    img.alt = "";
    img.loading = "lazy";
    const source = item.dataUrl || item.url;
    if (source) img.src = source;
    img.addEventListener("error", () => { img.style.visibility = "hidden"; });

    const meta = document.createElement("div");
    meta.className = "picker-meta";
    const name = document.createElement("div");
    name.className = "picker-name";
    name.textContent = itemDisplayName(item, scannedItems.indexOf(item));
    name.title = name.textContent;
    const sub = document.createElement("div");
    sub.className = "picker-url";
    sub.textContent = itemSubText(item);
    sub.title = sub.textContent;
    meta.appendChild(name);
    meta.appendChild(sub);

    row.appendChild(checkbox);
    row.appendChild(img);
    row.appendChild(meta);
    els.pickerList.appendChild(row);
  });
  updatePickerCount();
}

async function scanCurrentPage() {
  if (scanning || capturing) return;
  const port = getPort();
  if (!connected) {
    const ok = await pingServer();
    if (!ok) return;
  }
  await saveSettings();

  scanning = true;
  els.status.className = "status";
  els.status.textContent = "";
  els.errors.textContent = "";
  els.progress.textContent = "正在扫描当前页面图片…";
  updateButtons();

  try {
    const tab = await resolveTargetTab();
    if (!tab || !tab.id) throw new Error("无法获取当前标签页");
    if (isInternalPage(tab.url)) {
      throw new Error("当前页面不支持采集（浏览器内部页面）");
    }

    const results = await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      func: collectPageImagesInPage
    });
    const data = results && results[0] && results[0].result;
    const items = data && data.items ? data.items : [];
    scannedItems = items.map((item) => ({ ...item, selected: true }));
    scannedPageUrl = (data && data.pageUrl) || tab.url || "";
    scannedPageTitle = (data && data.pageTitle) || tab.title || "";
    els.filterInput.value = "";
    els.pickerCard.classList.remove("hidden");
    renderPicker();
    els.progress.textContent = "";
    if (scannedItems.length === 0) {
      els.status.className = "status";
      els.status.textContent = "当前页面没有找到可采集的图片。";
    } else {
      els.status.className = "status";
      els.status.textContent = `扫描到 ${scannedItems.length} 张图片，请勾选需要采集的内容后点击下方按钮。`;
    }
  } catch (err) {
    els.progress.textContent = "";
    els.status.className = "status error";
    els.status.textContent = "扫描失败：" + (err && err.message ? err.message : String(err));
  } finally {
    scanning = false;
    updateButtons();
  }
}

async function captureSelected() {
  if (capturing || scanning) return;
  const selected = scannedItems.filter((item) => item.selected);
  if (selected.length === 0) {
    els.status.className = "status error";
    els.status.textContent = "请先勾选至少一张要采集的图片。";
    return;
  }
  const port = getPort();
  const folder = getFolder();
  if (!connected) {
    const ok = await pingServer();
    if (!ok) return;
  }
  await saveSettings();

  capturing = true;
  updateButtons();
  els.status.className = "status";
  els.status.textContent = "";
  els.errors.textContent = "";
  els.progress.textContent = `正在采集 0/${selected.length}…`;

  try {
    const response = await chrome.runtime.sendMessage({
      type: "captureItems",
      items: selected,
      pageUrl: scannedPageUrl,
      pageTitle: scannedPageTitle,
      port,
      folder
    });
    els.progress.textContent = "";
    if (!response || !response.ok) {
      throw new Error(response && response.error ? response.error : "采集失败");
    }
    showCaptureSummary(response.summary);
  } catch (err) {
    els.progress.textContent = "";
    els.status.className = "status error";
    els.status.textContent = "采集失败：" + (err && err.message ? err.message : String(err));
  } finally {
    capturing = false;
    updateButtons();
  }
}

async function captureVisibleScreenshot() {
  if (capturing || scanning) return;
  if (!connected) {
    const ok = await pingServer();
    if (!ok) return;
  }
  await saveSettings();
  capturing = true;
  updateButtons();
  els.status.className = "status";
  els.status.textContent = "";
  els.errors.textContent = "";
  els.progress.textContent = "正在截取当前可见画面…";
  try {
    const tab = await resolveTargetTab();
    if (!tab || !tab.id) throw new Error("无法获取当前标签页");
    if (isInternalPage(tab.url)) throw new Error("当前页面不支持截图（浏览器内部页面）");
    const response = await chrome.runtime.sendMessage({
      type: "captureVisibleScreenshot",
      tabId: tab.id,
      pageUrl: tab.url || "",
      pageTitle: tab.title || "",
      port: getPort(),
      folder: getFolder()
    });
    els.progress.textContent = "";
    if (!response || !response.ok) throw new Error(response && response.error ? response.error : "截图采集失败");
    showCaptureSummary(response.summary);
  } catch (err) {
    els.progress.textContent = "";
    els.status.className = "status error";
    els.status.textContent = "截图采集失败：" + (err && err.message ? err.message : String(err));
  } finally {
    capturing = false;
    updateButtons();
  }
}

async function startRegionScreenshot() {
  if (capturing || scanning) return;
  if (!connected) {
    const ok = await pingServer();
    if (!ok) return;
  }
  await saveSettings();
  capturing = true;
  updateButtons();
  els.status.className = "status";
  els.status.textContent = "";
  els.errors.textContent = "";
  els.progress.textContent = "准备框选截图…";
  try {
    const tab = await resolveTargetTab();
    if (!tab || !tab.id) throw new Error("无法获取当前标签页");
    if (isInternalPage(tab.url)) throw new Error("当前页面不支持框选截图（浏览器内部页面）");
    const response = await chrome.runtime.sendMessage({ type: "startRegionCapture", tabId: tab.id });
    if (!response || !response.ok) throw new Error(response && response.error ? response.error : "无法启动框选截图");
    els.progress.textContent = "";
    els.status.textContent = "请在页面上拖动鼠标框选要采集的区域，按 Esc 取消。";
    window.close();
  } catch (err) {
    els.progress.textContent = "";
    els.status.className = "status error";
    els.status.textContent = "框选截图失败：" + (err && err.message ? err.message : String(err));
    capturing = false;
    updateButtons();
  }
}

chrome.runtime.onMessage.addListener((message) => {
  if (!message || message.type !== "captureProgress") return;
  els.progress.textContent = `正在采集 ${message.index}/${message.total}：${message.filename || ""}`;
});

async function init() {
  try {
    const stored = await chrome.storage.local.get({ port: DEFAULT_PORT, folder: "", altCapture: true });
    els.portInput.value = stored.port || DEFAULT_PORT;
    if (stored.folder) els.folderInput.value = stored.folder;
    els.altCaptureInput.checked = stored.altCapture !== false;
  } catch { }
  const ok = await pingServer();
  if (ok && targetTabId) {
    await scanCurrentPage();
  }
}

els.portInput.addEventListener("change", async () => {
  await saveSettings();
  await pingServer();
});
els.folderInput.addEventListener("change", async () => { await saveSettings(); });
els.altCaptureInput.addEventListener("change", async () => { await saveSettings(); });
els.btnRefresh.addEventListener("click", () => pingServer());
els.btnCapture.addEventListener("click", scanCurrentPage);
els.btnScreenshot.addEventListener("click", captureVisibleScreenshot);
els.btnRegionShot.addEventListener("click", startRegionScreenshot);
els.btnRescan.addEventListener("click", scanCurrentPage);
els.filterInput.addEventListener("input", () => renderPicker());
els.btnSelectAll.addEventListener("click", () => {
  scannedItems.forEach((item) => { item.selected = true; });
  renderPicker();
});
els.btnSelectNone.addEventListener("click", () => {
  scannedItems.forEach((item) => { item.selected = false; });
  renderPicker();
});
els.btnCaptureSelected.addEventListener("click", captureSelected);

init();
