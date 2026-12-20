// Time formats shared by every view. The hour cycle (browser default, 12-hour or 24-hour) is a per-browser choice.
import { getLocale } from "./i18n.js";
const storageKey = "serverpulse-hours";

export function getHourCycle() {
  try {
    const value = localStorage.getItem(storageKey);
    return value === "12" || value === "24" ? value : "auto";
  } catch {
    return "auto";
  }
}

export function setHourCycle(value) {
  try {
    if (value === "auto") localStorage.removeItem(storageKey);
    else localStorage.setItem(storageKey, value);
  } catch {
    // Without storage the choice lasts until the page is reloaded.
  }
}

// Same API as Intl.DateTimeFormat#format, but the options are re-read when the setting changes.
export function timeFormat(options) {
  let cachedFor;
  let formatter;
  const get = () => {
    const cycle = getHourCycle();
    const locale = getLocale();
    const cacheKey = `${cycle}|${locale ?? ""}`;
    if (cacheKey !== cachedFor) {
      cachedFor = cacheKey;
      formatter = new Intl.DateTimeFormat(locale, cycle === "auto" || !options.hour ? options : { ...options, hourCycle: cycle === "12" ? "h12" : "h23" });
    }
    return formatter;
  };
  return { format: (value) => get().format(value) };
}
