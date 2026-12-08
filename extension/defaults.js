// Settings shared by the service worker and the popup (chrome.storage.local).
export const DEFAULTS = {
  intercept: true,       // take over browser downloads
  ask: true,             // show the app's add dialog (folder, connections) instead of starting at once
  minSizeMB: 1,          // smaller downloads stay in the browser
  skipSites: "",         // one host per line; downloads started there stay in the browser
};
