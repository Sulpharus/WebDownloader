import { DEFAULTS } from "./defaults.js";

const $ = (id) => document.getElementById(id);

async function load() {
  const s = { ...DEFAULTS, ...(await chrome.storage.local.get(DEFAULTS)) };
  $("intercept").checked = s.intercept;
  $("ask").checked = s.ask;
  $("minSizeMB").value = s.minSizeMB;
  $("skipSites").value = s.skipSites;
}

function save() {
  const min = Number($("minSizeMB").value);
  chrome.storage.local.set({
    intercept: $("intercept").checked,
    ask: $("ask").checked,
    minSizeMB: Number.isFinite(min) && min >= 0 ? min : DEFAULTS.minSizeMB,
    skipSites: $("skipSites").value,
  });
}

async function status() {
  const el = $("status");
  const reply = await chrome.runtime.sendMessage({ type: "status" });
  if (reply?.ok) {
    el.textContent = `App ${reply.version} ${reply.running ? "running" : "ready"}`;
    el.className = "status ok";
  } else {
    el.textContent = "App not found";
    el.className = "status bad";
    el.title = reply?.error ?? "";
  }
  if (reply?.lastError) {
    const err = $("error");
    err.textContent = reply.lastError;
    err.title = "Click to dismiss";
    err.hidden = false;
    err.onclick = async () => { await chrome.runtime.sendMessage({ type: "clearError" }); err.hidden = true; };
  }
}

for (const id of ["intercept", "ask"]) $(id).addEventListener("change", save);
$("minSizeMB").addEventListener("change", save);
$("skipSites").addEventListener("input", save);

load();
status();
