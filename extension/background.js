// WebDownloader extension — service worker (Manifest V3, built for Brave; also runs in Chrome and Edge).
// Hands browser downloads to the WebDownloader app through native messaging (host: WebDownloader.exe).

import { DEFAULTS } from "./defaults.js";

const HOST = "com.webdownloader.host";
const HANDOFF_TIMEOUT_MS = 25_000;          // then the browser keeps the download itself
const MAX_PAGE_HTML = 16 * 1024 * 1024;


// File types taken over even when the server doesn't say how big the file is.
const FILE_EXT = new Set(("zip rar 7z tar gz tgz bz2 xz zst cab iso img vhd vhdx vmdk ova qcow2 wim esd dmg " +
  "exe msi msix msixbundle appx appxbundle apk deb rpm pkg appimage jar bin run " +
  "mp4 mkv avi mov webm wmv flv m4v mpg mpeg mp3 flac wav m4a ogg opus aac " +
  "pdf epub djvu safetensors gguf ckpt pth onnx torrent psd").split(" "));

async function settings() {
  return { ...DEFAULTS, ...(await chrome.storage.local.get(DEFAULTS)) };
}

function send(message) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve({ ok: false, error: "WebDownloader did not answer in time" }), HANDOFF_TIMEOUT_MS);
    chrome.runtime.sendNativeMessage(HOST, message, (reply) => {
      clearTimeout(timer);
      if (chrome.runtime.lastError) resolve({ ok: false, error: chrome.runtime.lastError.message, missing: true });
      else resolve(reply ?? { ok: false, error: "No reply" });
    });
  });
}

/** Cookie header for a URL, from the browser's own cookie jar (same rules the browser would apply). */
async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

async function reportFailure(error) {
  await chrome.storage.session.set({ lastError: `${new Date().toLocaleTimeString()} — ${error}` });
  chrome.action.setBadgeBackgroundColor({ color: "#F85149" });
  chrome.action.setBadgeText({ text: "!" });
}

async function reportSuccess() {
  chrome.action.setBadgeText({ text: "" });
  await chrome.storage.session.remove("lastError");
}

async function addToApp(items, ask) {
  const reply = await send({ type: "add", items, ask, userAgent: navigator.userAgent });
  if (reply.ok) await reportSuccess();
  else await reportFailure(reply.missing ? "WebDownloader app not found — run its installer again" : reply.error);
  return reply.ok;
}

function hostOf(url) {
  try { return new URL(url).hostname.toLowerCase(); } catch { return ""; }
}

function extensionOf(name) {
  const m = /\.([a-z0-9]{1,12})$/i.exec(name || "");
  return m ? m[1].toLowerCase() : "";
}

function onSkipList(host, list) {
  return list.split(/\s+/).map((s) => s.trim().toLowerCase()).filter(Boolean)
    .some((site) => host === site || host.endsWith("." + site));
}

function shouldIntercept(item, s) {
  if (!s.intercept || item.incognito || item.byExtensionId) return false;
  const url = item.finalUrl || item.url;
  if (!/^https?:/i.test(url)) return false;
  if (onSkipList(hostOf(item.referrer || url), s.skipSites) || onSkipList(hostOf(url), s.skipSites)) return false;
  if ((item.mime || "").startsWith("text/html")) return false;
  const size = item.totalBytes > 0 ? item.totalBytes : item.fileSize > 0 ? item.fileSize : 0;
  if (size > 0) return size >= s.minSizeMB * 1024 * 1024;
  return FILE_EXT.has(extensionOf(item.filename)) || FILE_EXT.has(extensionOf(new URL(url).pathname));
}

// onDeterminingFilename runs after the response headers (size, name known) and before any "Save as" dialog, and the
// browser waits for our decision — so a handed-off download never flashes a dialog or writes a partial file.
chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  (async () => {
    const s = await settings();
    if (!shouldIntercept(item, s)) { suggest(); return; }

    const url = item.finalUrl || item.url;
    const ok = await addToApp([{ url, referer: item.referrer || "", cookie: await cookieHeader(url) }], s.ask);
    if (!ok) { suggest(); return; }                         // app unavailable: the browser carries on normally
    try {
      await chrome.downloads.cancel(item.id);
      await chrome.downloads.erase({ id: item.id });
    } catch { /* already gone */ }
  })().catch((e) => { console.error(e); try { suggest(); } catch { } });
  return true;   // we answer asynchronously
});

// ---------------------------------------------------------------- context menus

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({ id: "link", title: "Download with WebDownloader", contexts: ["link", "image", "video", "audio"] });
    chrome.contextMenus.create({ id: "selection", title: "Download selected links with WebDownloader", contexts: ["selection"] });
    chrome.contextMenus.create({ id: "page", title: "Find all downloads on this page (WebDownloader)", contexts: ["page", "frame"] });
  });
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const s = await settings();
  if (info.menuItemId === "link") {
    const url = info.linkUrl || info.srcUrl;
    if (!url || !/^https?:/i.test(url)) { await reportFailure("That link can't be downloaded outside the browser"); return; }
    await addToApp([{ url, referer: info.frameUrl || info.pageUrl || "", cookie: await cookieHeader(url) }], s.ask);
    return;
  }
  if (!tab?.id) return;
  await scanPage(tab.id, info.frameId ?? 0, info.menuItemId === "selection");
});

/** Collects the rendered page (links built by scripts included) and lets the app list its downloads. */
async function scanPage(tabId, frameId, selectionOnly) {
  let result;
  try {
    [{ result }] = await chrome.scripting.executeScript({
      target: { tabId, frameIds: [frameId] },
      args: [selectionOnly],
      func: (selectionOnly) => {
        let root = document.documentElement;
        if (selectionOnly) {
          const box = document.createElement("div");
          const sel = getSelection();
          for (let i = 0; i < sel.rangeCount; i++) box.appendChild(sel.getRangeAt(i).cloneContents());
          // Include the anchors a selection only partly covers.
          for (let i = 0; i < sel.rangeCount; i++) {
            const a = sel.getRangeAt(i).commonAncestorContainer;
            const link = (a.nodeType === 1 ? a : a.parentElement)?.closest("a[href]");
            if (link) box.appendChild(link.cloneNode(true));
          }
          root = box;
        }
        const origins = new Set();
        for (const el of root.querySelectorAll("a[href], [src], source[srcset]")) {
          try { const u = new URL(el.href || el.src || el.getAttribute("src"), location.href); if (/^https?:$/.test(u.protocol)) origins.add(u.origin); } catch { }
        }
        const base = document.querySelector("base[href]");
        return {
          pageUrl: location.href,
          html: (base && root !== document.documentElement ? base.outerHTML : "") + root.outerHTML,
          origins: [...origins].slice(0, 100),
        };
      },
    });
  } catch (e) {
    await reportFailure("This page can't be read (browser pages and the Web Store are off-limits to extensions)");
    return;
  }
  if (!result) return;

  const cookies = {};
  await Promise.all(result.origins.map(async (origin) => {
    const header = await cookieHeader(origin + "/");
    if (header) cookies[new URL(origin).hostname] = header;
  }));

  const reply = await send({
    type: "scan",
    pageUrl: result.pageUrl,
    html: result.html.length > MAX_PAGE_HTML ? result.html.slice(0, MAX_PAGE_HTML) : result.html,
    cookies,
    userAgent: navigator.userAgent,
  });
  if (reply.ok) await reportSuccess();
  else await reportFailure(reply.missing ? "WebDownloader app not found — run its installer again" : reply.error);
}

// ---------------------------------------------------------------- popup API

chrome.runtime.onMessage.addListener((msg, _sender, respond) => {
  if (msg?.type === "status") {
    send({ type: "ping" }).then(async (reply) => {
      const { lastError } = await chrome.storage.session.get("lastError");
      respond({ ...reply, lastError });
    });
    return true;
  }
  if (msg?.type === "clearError") {
    reportSuccess().then(() => respond({}));
    return true;
  }
});
