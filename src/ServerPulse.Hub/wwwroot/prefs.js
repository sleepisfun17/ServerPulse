// Remembers dashboard choices (selected computer, time range, drive and adapter pickers, tab, sort) in this browser.
const storageKey = "serverpulse-view";
let cache;

function read() {
  if (cache) return cache;
  try {
    const value = JSON.parse(localStorage.getItem(storageKey) ?? "{}");
    cache = value && typeof value === "object" && !Array.isArray(value) ? value : {};
  } catch {
    cache = {};
  }
  return cache;
}

export function getPref(name, fallback) {
  return read()[name] ?? fallback;
}

export function setPref(name, value) {
  read()[name] = value;
  try {
    localStorage.setItem(storageKey, JSON.stringify(cache));
  } catch {
    // Without storage the choice lasts until the page is reloaded.
  }
}