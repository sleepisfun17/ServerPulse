// Agentless Wake-on-LAN devices on the overview ("#wol-panel"): live On/Off status and admin-only Wake button.
import { t } from "./i18n.js";
import { syncKeyed } from "./ui.js";

const byId = (id) => document.getElementById(id);
const slowMs = 10000;
const fastMs = 3000;
const wakeWindowMs = 60000;

let devices = [];
let timer = 0;
let isAdmin = () => false;
let wakeDevice = async () => {};
const localWoke = new Map();

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function isWaking(device) {
  if (device.up === true) {
    localWoke.delete(device.id);
    return false;
  }
  const since = Math.max(device.wokeUtc ? Date.parse(device.wokeUtc) : 0, localWoke.get(device.id) ?? 0);
  if (!since || Date.now() - since > wakeWindowMs) {
    localWoke.delete(device.id);
    return false;
  }
  return true;
}

function createRow(id) {
  const item = element("li", "wol-row");
  const info = element("div", "wol-info");
  const head = element("div", "wol-head");
  const name = element("strong", "wol-name");
  const badge = element("span", "badge");
  head.append(name, badge);
  const meta = element("span", "muted quiet-detail wol-meta");
  info.append(head, meta);
  const button = element("button", "header-button wol-wake", t("wol.wake"));
  button.type = "button";
  button.addEventListener("click", async () => {
    localWoke.set(id, Date.now());
    render();
    schedule();
    await wakeDevice(id);
    refresh();
  });
  item.append(info, button);
  return item;
}

function render() {
  const panel = byId("wol-panel");
  if (!panel) return;
  panel.hidden = devices.length === 0;
  if (panel.hidden) return;
  const tracked = devices.filter((device) => device.address);
  const onCount = tracked.filter((device) => device.up === true).length;
  byId("wol-summary").textContent = tracked.length
    ? t("wol.summaryOn", { on: onCount, total: tracked.length })
    : t(devices.length === 1 ? "wol.summaryOne" : "wol.summaryMany", { count: devices.length });

  const admin = isAdmin();
  syncKeyed(byId("wol-list"), devices, (device) => device.id, createRow, (item, device) => {
    item.querySelector(".wol-name").textContent = device.name;
    const badge = item.querySelector(".badge");
    if (device.address) {
      badge.hidden = false;
      badge.dataset.status = device.up === null ? "unknown" : device.up ? "ONLINE" : "OFFLINE";
      badge.textContent = device.up === null ? t("ping.checking") : device.up ? t("wol.on") : t("wol.off");
    } else {
      badge.hidden = true;
    }
    item.querySelector(".wol-meta").textContent = [device.address, device.mac].filter(Boolean).join(" · ");
    const button = item.querySelector(".wol-wake");
    const waking = isWaking(device);
    button.hidden = !admin || device.up === true;
    button.disabled = waking;
    button.textContent = waking ? t("wol.waking") : t("wol.wake");
    button.setAttribute("aria-label", t("wol.wakeFor", { name: device.name }));
  });
}

function schedule() {
  clearTimeout(timer);
  const delay = devices.some(isWaking) ? fastMs : slowMs;
  timer = setTimeout(refresh, delay);
}

async function refresh() {
  clearTimeout(timer);
  if (document.hidden) return;
  try {
    const response = await fetch("/api/wol", { cache: "no-store" });
    if (response.ok) {
      devices = await response.json();
      render();
    }
  } catch {
    // Keep the last list on screen.
  }
  schedule();
}

export function startWol(options) {
  isAdmin = options.isAdmin;
  wakeDevice = options.wake;
  refresh();
  document.addEventListener("visibilitychange", refresh);
  window.addEventListener("wol-changed", refresh);
  return { refresh };
}
