// Time formats shared by every view. The hour cycle (browser default, 12-hour or 24-hour) is a per-browser choice.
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
    if (cycle !== cachedFor) {
      cachedFor = cycle;
      formatter = new Intl.DateTimeFormat(undefined, cycle === "auto" || !options.hour ? options : { ...options, hourCycle: cycle === "12" ? "h12" : "h23" });
    }
    return formatter;
  };
  return { format: (value) => get().format(value) };
}
