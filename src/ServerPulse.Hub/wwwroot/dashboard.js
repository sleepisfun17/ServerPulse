import { timeFormat, getHourCycle, setHourCycle } from "./clock.js";
import { applyDocumentLang, applyTranslations, getLanguageSetting, setLanguageSetting, t, translateError } from "./i18n.js";

applyDocumentLang();
applyTranslations();

// theme.js is a classic script and writes English; the button is relabelled after every theme change.
function syncThemeButton() {
  const button = document.getElementById("theme-toggle");
  if (!button) return;
  const active = document.documentElement.dataset.resolvedTheme
    ?? (matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark");
  const next = active === "light" ? "dark" : "light";
  button.textContent = t(`header.theme.${next}`);
  button.setAttribute("aria-label", t(`header.theme.${next}`));
}
document.addEventListener("themechange", syncThemeButton);
syncThemeButton();
import { createOperations } from "./operations.js";
import { createAlertHistory } from "./alerts.js";
import { createPower, watts } from "./power.js";
import { startAccess, sessionStillValid, isAdminSession, openManage, openAlertLevels, muteAlert, unmuteAlert, pauseAlerts, resumeAlerts, editAlertEntry, removeAlertEntry, wakeMachine, wakeDevice } from "./access.js";
import { getPref, setPref } from "./prefs.js";
import { startPing } from "./ping.js";
import { startConnect } from "./connect.js";
import { startWol } from "./wol.js";
import { syncKeyed } from "./ui.js";

const historyWindowMs = 60 * 60 * 1000;
const gapMs = 15 * 1000;
const roleStaleMs = 60 * 1000;
// Replaced by the Hub's Hub:Alerts values in each snapshot; these match the Hub defaults until it arrives.
let thresholds = { cpuPercent: 85, memoryPercent: 90, drivePercent: 85, cpuTemperature: 90, gpuTemperature: 90, hddTemperature: 55, ssdTemperature: 70 };
const thresholdKeys = { cpu: "cpuPercent", memory: "memoryPercent", disk: "drivePercent" };

const nodes = new Map();
const history = new Map();
const cards = new Map();
const wakingHosts = new Map();
const wakeWindowMs = 60 * 1000;
const deviceChoices = new Map(Object.entries(getPref("devices", {})));
let selectedHostname = null;
let view = "overview";
let lastOpenedHost = null;
let pendingScroll = null;
let pendingPanel = null;
let overviewScroll = 0;
const rangeMs = { "1h": 60 * 60 * 1000, "24h": 24 * 60 * 60 * 1000, "7d": 7 * 24 * 60 * 60 * 1000, "30d": 30 * 24 * 60 * 60 * 1000 };
let range = Object.hasOwn(rangeMs, getPref("range")) ? getPref("range") : "1h";
let seriesMode = ["both", "avg", "max"].includes(getPref("seriesMode")) ? getPref("seriesMode") : "both";
let memoryUnit = getPref("memoryUnit") === "gb" ? "gb" : "percent";
let memoryTotalGb = null;
let ping = null;
let connections = null;
let newestVersion = null;   // the newer of this Hub and the latest published release; Agents below it get an "Update" badge
let chartStartTime;
let chartStartTick;
let pendingRender = false;
let chartsNeedRender = true;
let snapshotReceived = false;
let lastRoleInputs;

const byId = (id) => document.getElementById(id);
const timeShort = timeFormat({ hour: "2-digit", minute: "2-digit" });
const timeLong = timeFormat({ hour: "2-digit", minute: "2-digit", second: "2-digit" });
const dayOnly = timeFormat({ month: "short", day: "numeric" });
const dateAndTime = timeFormat({ month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit" });
const decimal = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const precise = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const integer = new Intl.NumberFormat();

const roleNames = new Map(["general", "hyperv", "sql", "fileserver"].map((role) => [role, t(`role.${role}`)]));
const roleModules = new Map([["hyperv", "hyperV"], ["sql", "sql"], ["fileserver", "fileServer"]]);
const knownModules = new Map([["SERVER-VM", "hyperV"], ["SQL-VM", "sql"], ["SERVER-FL", "fileServer"]]);
const nodeOrder = [...roleModules.values()];

function primaryRole(node) {
  return roleModules.get(node.nodeRole.toLowerCase()) ?? knownModules.get(node.hostname.toUpperCase());
}

function nodeRank(node) {
  const position = nodeOrder.indexOf(primaryRole(node));
  return position === -1 ? nodeOrder.length : position;
}

function element(tag, className, content) {
  const result = document.createElement(tag);
  if (className) result.className = className;
  if (content !== undefined) result.textContent = content;
  return result;
}

function numberWith(value, unit, formatter = decimal) {
  return Number.isFinite(value) ? `${formatter.format(value)}${unit}` : "—";
}

const percent = (value) => numberWith(value, "%");
const gigabytes = (value) => numberWith(value, " GB", precise);
// Agents report memory and volumes in units of 1000³ bytes, but drives and GPU memory in 1024³ like Windows. Show all of them as Windows does.
const windowsGb = (value) => (Number.isFinite(value) ? value / 1.073741824 : null);
const throughput = (value) => numberWith(value, " MB/s", precise);
const count = (value) => numberWith(value, "", integer);

function localTimestamp(value) {
  const date = new Date(value);
  const sameDay = date.toDateString() === new Date(hubNow()).toDateString();
  return (sameDay ? timeLong : dateAndTime).format(date);
}

function uptime(seconds) {
  if (!Number.isFinite(seconds)) return t("overview.uptimeUnavailable");
  const days = Math.floor(seconds / 86400);
  const hours = Math.floor(seconds / 3600) % 24;
  const minutes = Math.floor(seconds / 60) % 60;
  if (days) return t("overview.uptimeDays", { d: days, h: hours });
  if (hours) return t("overview.uptimeHours", { h: hours, m: minutes });
  return t("overview.uptimeMinutes", { m: minutes });
}

function setClock(value) {
  const time = Date.parse(value);
  if (!Number.isFinite(time)) return;
  chartStartTime = time;
  chartStartTick = performance.now();
}

function hubNow() {
  if (chartStartTime === undefined) return Date.now();
  return chartStartTime + performance.now() - chartStartTick;
}

function setConnection(state, label) {
  byId("connection").dataset.state = state;
  byId("connection-label").textContent = label;
}

function setBadge(badge, status) {
  if (badge.dataset.status === status) return;
  badge.dataset.status = status;
  const labels = {
    ONLINE: t("status.online"),
    OFFLINE: t("status.offline"),
    unknown: t("status.unknown"),
    Running: t("status.running"),
    Stopped: t("status.stopped"),
    Paused: t("status.paused")
  };
  const label = labels[status] ?? (status.endsWith("Pending") ? t("status.pending", { name: status.slice(0, -"Pending".length) }) : status);
  const dot = element("span", "status-dot");
  dot.setAttribute("aria-hidden", "true");
  badge.replaceChildren(dot, document.createTextNode(label));
}

function lastSeen(node) {
  return node.lastSeenUtc ? t("overview.lastSeen", { time: localTimestamp(node.lastSeenUtc) }) : t("overview.awaitingReport");
}

// The address decides what is shown: "#/" is the overview, "#/node/<name>" one computer, "#/alerts" the alert history, "#/power" the energy used. Back and forward work as in any site.
function routeHost() {
  const match = /^#\/node\/(.+)$/.exec(location.hash);
  if (!match) return null;
  try { return decodeURIComponent(match[1]); } catch { return null; }
}

function selectNode(hostname) {
  if (!nodes.has(hostname)) return;
  location.hash = `#/node/${encodeURIComponent(hostname)}`;
}

function applyRoute() {
  const host = routeHost();
  const page = { "#/alerts": "alerts", "#/power": "power" }[location.hash];
  if (view === "overview" && (host || page)) overviewScroll = window.scrollY;
  if (page) {
    view = page;
    lastOpenedHost = null;
    pendingScroll = 0;
  } else if (host) {
    view = "node";
    selectedHostname = host;
    lastOpenedHost = host;
    pendingScroll = 0;
  } else {
    view = "overview";
    pendingScroll = overviewScroll;
  }
  queueRender(true);
}
window.addEventListener("hashchange", applyRoute);

// The network checks are on the overview, which can be hidden at this moment.
function showCheck(panel) {
  if (view === "overview") {
    byId(panel).scrollIntoView({ block: "start" });
    return;
  }
  pendingPanel = panel;
  location.hash = "#/";
}

// A display name set by an administrator wins, then the full computer name, then what Windows reports (15 characters at most).
const labelOf = (node) => node.displayName || node.fullName || node.hostname;

// "Local Area Connection* 6" (the asterisk is the same in every language) is a hidden Windows adapter; a VPN's traffic also passes a physical adapter.
const virtualAdapter = /vethernet|vswitch|default switch|virtual|loopback|bluetooth|vmware|vpn|tap|wsl|hyper-v|pseudo|tailscale|zerotier|wireguard|\*\s*\d+$/i;
const cardBars = [["cpu", "CPU"], ["memory", "RAM"], ["disk", t("overview.bar.disk")], ["gpu", "GPU"]];

function isHostWaking(node) {
  if (node.status === "ONLINE") {
    wakingHosts.delete(node.hostname);
    return false;
  }
  const since = wakingHosts.get(node.hostname);
  if (!since || Date.now() - since > wakeWindowMs) {
    wakingHosts.delete(node.hostname);
    return false;
  }
  return true;
}

async function triggerWakeHost(hostname) {
  wakingHosts.set(hostname, Date.now());
  queueRender(false);
  await wakeMachine(hostname);
}

function makeCard(hostname) {
  const card = byId("node-card-template").content.firstElementChild.cloneNode(true);
  card.querySelector(".hostname").textContent = hostname;
  card.querySelector(".card-open").addEventListener("click", () => selectNode(hostname));
  const wake = card.querySelector(".card-wake");
  wake.addEventListener("click", () => triggerWakeHost(hostname));
  const bell = card.querySelector(".card-bell");
  bell.addEventListener("click", () => openAlertLevels(hostname));
  const bars = card.querySelector(".card-bars");
  for (const [metric, label] of cardBars) {
    const row = element("span", "card-bar");
    row.dataset.metric = metric;
    const track = element("span", "bar-track");
    track.setAttribute("aria-hidden", "true");
    track.append(element("span"));
    row.append(element("span", "bar-label", label), track, element("span", "bar-value", "—"), element("span", "bar-temp", ""));
    bars.append(row);
  }
  byId("node-cards").append(card);
  cards.set(hostname, card);
  return card;
}

function sortedNodes() {
  return [...nodes.values()].sort((a, b) =>
    (a.sortOrder ?? Number.MAX_SAFE_INTEGER) - (b.sortOrder ?? Number.MAX_SAFE_INTEGER)
    || a.hostname.localeCompare(b.hostname));
}

let lastCardLayoutKey = "";
let nodeFilter = "";
let nodeLayout = getPref("nodeLayout") === "list" ? "list" : "cards";

// Hides cards (and group headings left empty) that do not match the filter box.
function applyNodeFilter() {
  const words = nodeFilter.toLowerCase().split(/\s+/).filter(Boolean);
  let shown = 0;
  let heading = null;
  let headingHasCards = false;
  const closeHeading = () => { if (heading) heading.hidden = !headingHasCards; };
  for (const child of byId("node-cards").children) {
    if (child.classList.contains("node-group-heading")) {
      closeHeading();
      heading = child;
      headingHasCards = false;
      continue;
    }
    const match = words.every((word) => (child.dataset.search ?? "").includes(word));
    child.hidden = !match;
    if (match) { shown++; headingHasCards = true; }
  }
  closeHeading();
  // With one or two computers there is nothing to filter, but an administrator still needs the pause button.
  const few = nodes.size < 3 && !nodeFilter;
  byId("overview-tools").hidden = few && !isAdminSession();
  byId("node-filter").hidden = few;
  byId("layout-toggle").hidden = few;
  byId("filter-status").textContent = nodeFilter ? t("overview.filterCount", { shown, total: nodes.size }) : "";
}

function applyNodeLayout() {
  byId("node-cards").dataset.layout = nodeLayout;
  const toggle = byId("layout-toggle");
  toggle.textContent = nodeLayout === "list" ? t("overview.layout.cards") : t("overview.layout.list");
  toggle.setAttribute("aria-pressed", String(nodeLayout === "list"));
}

byId("node-filter").addEventListener("input", (event) => {
  nodeFilter = event.target.value;
  applyNodeFilter();
});
byId("node-filter").addEventListener("keydown", (event) => {
  if (event.key === "Escape" && event.target.value) {
    event.target.value = "";
    nodeFilter = "";
    applyNodeFilter();
  }
});
byId("layout-toggle").addEventListener("click", () => {
  nodeLayout = nodeLayout === "list" ? "cards" : "list";
  setPref("nodeLayout", nodeLayout);
  applyNodeLayout();
});
document.addEventListener("keydown", (event) => {
  if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === "k" && view === "overview" && !byId("overview-tools").hidden && !byId("node-filter").hidden) {
    event.preventDefault();
    byId("node-filter").focus();
    byId("node-filter").select();
  }
});
applyNodeLayout();

function layoutNodeCards(ordered) {
  const hasGroups = ordered.some((n) => n.group);
  const key = ordered.map((n) => `${n.hostname}:${n.group ?? ""}`).join("|");
  if (key === lastCardLayoutKey) return;
  lastCardLayoutKey = key;
  const container = byId("node-cards");
  if (!hasGroups) {
    container.replaceChildren(...ordered.map((n) => cards.get(n.hostname)).filter(Boolean));
    return;
  }
  const groups = new Map();
  const ungrouped = [];
  for (const node of ordered) {
    if (node.group) {
      if (!groups.has(node.group)) groups.set(node.group, []);
      groups.get(node.group).push(node);
    } else {
      ungrouped.push(node);
    }
  }
  const children = [];
  for (const [name, list] of groups) {
    const h = document.createElement("h3");
    h.className = "node-group-heading";
    h.textContent = name;
    children.push(h, ...list.map((n) => cards.get(n.hostname)).filter(Boolean));
  }
  if (ungrouped.length) {
    const h = document.createElement("h3");
    h.className = "node-group-heading";
    h.textContent = t("overview.group.other");
    children.push(h, ...ungrouped.map((n) => cards.get(n.hostname)).filter(Boolean));
  }
  container.replaceChildren(...children);
}

// A bar turns amber within 10 points of the machine's own alert level and red above it.
function compareVersions(a, b) {
  const left = String(a).split(".").map(Number);
  const right = String(b).split(".").map(Number);
  for (let i = 0; i < Math.max(left.length, right.length); i++) {
    const difference = (left[i] ?? 0) - (right[i] ?? 0);
    if (difference) return Math.sign(difference);
  }
  return 0;
}

const agentOutdated = (latest) => Boolean(newestVersion && latest?.system?.agentVersion && compareVersions(latest.system.agentVersion, newestVersion) < 0);

async function refreshVersions() {
  try {
    const response = await fetch("/api/version", { cache: "no-store" });
    if (!response.ok) return;
    const info = await response.json();
    const candidates = [info.hubVersion, info.latestVersion].filter(Boolean);
    newestVersion = candidates.reduce((best, version) => (!best || compareVersions(version, best) > 0 ? version : best), null);
    queueRender(true);
  } catch {
    // The badge simply stays off when the Hub cannot be asked.
  }
}

function barLevel(value, limit) {
  if (!Number.isFinite(value)) return "none";
  return value > limit ? "over" : value >= limit - 10 ? "near" : "ok";
}

// Network traffic of the physical adapters (virtual switches would count the same bytes twice).
function networkTotals(latest) {
  const real = (latest?.network ?? []).filter((nic) => !virtualAdapter.test(nic.name));
  if (!real.length) return null;
  const sum = (key) => real.reduce((total, nic) => total + (nic[key] ?? 0), 0);
  return { down: sum("downloadMbPerSecond"), up: sum("uploadMbPerSecond") };
}

function renderCard(node) {
  const card = cards.get(node.hostname) ?? makeCard(node.hostname);
  card.dataset.status = node.status;
  card.dataset.search = [labelOf(node), node.hostname, node.group, node.nodeRole].filter(Boolean).join(" ").toLowerCase();
  card.querySelector(".hostname").textContent = labelOf(node);
  card.querySelector(".role").textContent = roleNames.get(node.nodeRole.toLowerCase()) ?? node.nodeRole;
  setBadge(card.querySelector(".badge"), node.status);
  card.querySelector(".card-footer").textContent = lastSeen(node);

  const levels = node.alertLevels ?? thresholds;
  const latest = node.latest;
  const fullestDisk = (latest?.disks ?? []).reduce((best, disk) => (Number.isFinite(disk.usedPercent) && (!best || disk.usedPercent > best.usedPercent) ? disk : best), null);
  const bestGpu = (latest?.gpus ?? []).reduce((best, gpu) => (!best || (gpu.usagePercent ?? -1) > (best.usagePercent ?? -1) ? gpu : best), null);
  const cpuTemp = cpuTemperature(latest);
  const gpuTemp = bestGpu && Number.isFinite(bestGpu.temperatureCelsius) ? { celsius: bestGpu.temperatureCelsius, hot: levels.gpuTemperature } : null;
  const readings = {
    cpu: [latest?.cpu.usagePercent, levels.cpuPercent, cpuTemp],
    memory: [latest?.memory.usedPercent, levels.memoryPercent, null],
    disk: [fullestDisk ? fullestDisk.usedPercent : null, levels.drivePercent, null],
    gpu: [latest?.gpus?.length ? (Number.isFinite(bestGpu?.usagePercent) ? bestGpu.usagePercent : 0) : null, 90, gpuTemp]
  };
  for (const [metric, [value, limit, temp]] of Object.entries(readings)) {
    const row = card.querySelector(`.card-bar[data-metric="${metric}"]`);
    row.hidden = metric === "gpu" && value === null;
    if (metric === "disk") row.querySelector(".bar-label").textContent = fullestDisk ? fullestDisk.drive : t("overview.bar.disk");
    const level = barLevel(value, limit);
    row.dataset.level = level;
    const text = row.querySelector(".bar-value");
    text.textContent = percent(value);
    if (level === "over") text.append(element("span", "visually-hidden", ` ${t("overview.aboveLimit", { pct: limit })}`));
    row.querySelector(".bar-track > span").style.width = `${Math.min(100, Math.max(0, value ?? 0))}%`;
    const tempEl = row.querySelector(".bar-temp");
    if (temp && Number.isFinite(temp.celsius)) {
      tempEl.textContent = `${decimal.format(temp.celsius)} °C`;
      tempEl.dataset.hot = String(temp.celsius > (metric === "cpu" ? levels.cpuTemperature : temp.hot));
    } else {
      tempEl.textContent = "";
      tempEl.dataset.hot = "false";
    }
  }

  const facts = [];
  const net = networkTotals(latest);
  if (net) facts.push(`↓ ${precise.format(net.down)} ↑ ${precise.format(net.up)} MB/s`);
  if (latest && Number.isFinite(latest.uptimeSeconds)) facts.push(uptime(latest.uptimeSeconds));
  if (latest?.system?.battery && Number.isFinite(latest.system.battery.percent)) facts.push(t(latest.system.battery.charging ? "overview.batteryCharging" : "overview.battery", { pct: percent(latest.system.battery.percent) }));
  if (latest?.system?.agentVersion) facts.push(`v${latest.system.agentVersion}`);
  card.querySelector(".card-facts").textContent = facts.join(" · ");
  const outdated = agentOutdated(latest);
  const badge = card.querySelector(".update-badge");
  badge.hidden = !outdated;
  if (outdated) badge.title = t("overview.agentOutdated", { current: latest.system.agentVersion, latest: newestVersion });

  const wake = card.querySelector(".card-wake");
  const canWake = isAdminSession() && Boolean(node.canWake) && node.status === "OFFLINE";
  const waking = canWake && isHostWaking(node);
  wake.hidden = !canWake;
  wake.disabled = waking;
  wake.textContent = waking ? t("wol.waking") : t("wol.wake");
  wake.setAttribute("aria-label", t("wol.wakeFor", { name: labelOf(node) }));

  const bell = card.querySelector(".card-bell");
  bell.hidden = !isAdminSession();
  bell.setAttribute("aria-label", t("overview.alertLevelsFor", { name: labelOf(node) }));
  bell.title = t("overview.alertLevels");
}

function elementReading(id, primary, supporting) {
  const reading = byId(id);
  reading.replaceChildren(element("strong", null, primary));
  if (supporting) reading.append(document.createTextNode(` · ${supporting}`));
}

function table(headers, rows) {
  const shell = element("div", "table-shell");
  const result = element("table");
  const headRow = result.createTHead().insertRow();
  for (const [label, className] of headers) {
    const cell = element("th", className, label);
    cell.scope = "col";
    headRow.append(cell);
  }
  const body = result.createTBody();
  for (const row of rows) {
    const tableRow = body.insertRow();
    for (const [index, [value, className]] of row.entries()) {
      const cell = element(index === 0 ? "th" : "td", className, value);
      if (index === 0) cell.scope = "row";
      tableRow.append(cell);
    }
  }
  shell.append(result);
  return shell;
}

function statistics(rows) {
  const list = element("dl", "kv-list");
  for (const [name, value] of rows) {
    const row = element("div", "kv-row");
    row.append(element("dt", null, name), element("dd", null, value));
    list.append(row);
  }
  return list;
}

function rolesFor(node) {
  const primary = primaryRole(node);
  return Object.keys(rolePanels).filter((key) => primary === key || node.latest?.[key]);
}

function modulePanel(title, module, node) {
  const panel = element("section", "panel side-panel");
  panel.append(element("h3", null, title));
  if (!module) {
    panel.append(element("p", "empty-message", node.latest ? t("side.collectionDisabled") : t("side.awaitingReport")));
    return panel;
  }

  const status = {
    warmingUp: t("module.warmingUp"),
    ok: t("module.ok"),
    partial: t("module.partial"),
    unavailable: t("module.unavailable")
  }[module.status];
  const stale = module.sampledAtUtc && hubNow() - Date.parse(module.sampledAtUtc) > roleStaleMs;
  const time = module.sampledAtUtc ? localTimestamp(module.sampledAtUtc) : null;
  const meta = element("p", "side-meta", [status, time, stale ? t("module.stale") : null].filter(Boolean).join(" · "));
  meta.dataset.warning = String(Boolean(stale) || module.status === "unavailable" || module.status === "partial");
  panel.append(meta);
  return panel;
}

const rolePanels = {
  hyperV(module, node) {
    const panel = modulePanel(t("side.hyperv"), module, node);
    if (module?.vms?.length) {
      const rows = module.vms.map((vm) => [
        [vm.name], [vm.state === "Running" ? t("status.running") : vm.state === "Off" ? t("side.vmOff") : vm.state, vm.state === "Running" ? "vm-running" : vm.state === "Off" ? "vm-off" : null],
        [gigabytes(windowsGb(vm.assignedRamGb)), "number"], [percent(vm.cpuPercent), "number"]
      ]);
      panel.append(table([[t("side.vm")], [t("side.state")], [t("side.assigned"), "number"], [t("side.cpu"), "number"]], rows));
    } else if (module?.vms) {
      panel.append(element("p", "empty-message", t("side.noVmsFound")));
    }
    return panel;
  },
  sql(module, node) {
    const panel = modulePanel(t("role.sql"), module, node);
    if (module) {
      panel.append(statistics([
        [t("side.instance"), module.instanceName],
        [t("side.userConnections"), count(module.userConnections)],
        [t("side.serverMemory"), numberWith(module.totalServerMemoryKb, " KB", integer)],
        [t("side.bufferCache"), percent(module.bufferCacheHitRatioPercent)]
      ]));
    }
    return panel;
  },
  fileServer(module, node) {
    const panel = modulePanel(t("role.fileserver"), module, node);
    if (module) panel.append(statistics([[t("side.activeSmb"), count(module.smbSessions)]]));
    if (node.latest?.disks?.length) {
      panel.append(element("h4", "disk-title", t("side.driveCapacity")));
      const rows = node.latest.disks.map((disk) => [
        [disk.drive], [gigabytes(windowsGb(disk.freeGb)), "number"], [gigabytes(windowsGb(disk.totalGb)), "number"],
        [percent(disk.usedPercent), disk.usedPercent > (node.alertLevels ?? thresholds).drivePercent ? "number drive-warning" : "number"]
      ]);
      panel.append(table([[t("side.drive")], [t("side.free"), "number"], [t("side.total"), "number"], [t("side.used"), "number"]], rows));
    } else if (node.latest) {
      panel.append(element("p", "empty-message", t("side.driveUnavailable")));
    }
    return panel;
  }
};

function thermalPanel(thermal, node) {
  const panel = modulePanel(t("side.thermal"), thermal, node);
  const reasons = { none: t("side.limit.none"), thermal: t("side.limit.thermal"), electrical: t("side.limit.electrical") };
  if (thermal.zones?.length) {
    const rows = thermal.zones.map((zone) => [
      [zone.name], [numberWith(zone.temperatureCelsius, " °C"), "number"],
      [percent(zone.passiveLimitPercent), "number"],
      [reasons[zone.throttleReason] ?? "—", zone.throttleReason === "thermal" ? "drive-warning" : null]
    ]);
    panel.append(table([[t("side.zone")], [t("side.temp"), "number"], [t("side.passiveLimit"), "number"], [t("side.limiting")]], rows));
  }
  return panel;
}

const diagnosticReasons = {
  warmingUp: t("diagnostics.warmingUp"),
  providerMissing: t("diagnostics.providerMissing"),
  accessDenied: t("diagnostics.accessDenied"),
  readFailed: t("diagnostics.readFailed")
};

let diagnosticsOpen = false;

function diagnosticsPanel(diagnostics) {
  const panel = element("section", "panel side-panel");
  // Readings that could not be taken; folded away because they explain gaps rather than show data.
  const details = element("details", "diagnostics-details");
  details.open = diagnosticsOpen;
  details.addEventListener("toggle", () => { diagnosticsOpen = details.open; });
  details.append(element("summary", null, t("side.diagnosticsTitle", { count: count(diagnostics.length) })));
  const list = element("ul", "diagnostics-list");
  for (const diagnostic of diagnostics) {
    const row = element("li");
    const metric = diagnostic.metric.replace(/([a-z])([A-Z])/g, "$1 $2").replaceAll(".", " · ");
    const name = diagnostic.subject ? `${metric} · ${diagnostic.subject}` : metric;
    const reason = diagnosticReasons[diagnostic.reason] ?? t("diagnostics.unknown");
    const time = diagnostic.observedAtUtc ? localTimestamp(diagnostic.observedAtUtc) : null;
    row.append(element("strong", null, name), element("span", "muted quiet-detail", [reason, time].filter(Boolean).join(" · ")));
    list.append(row);
  }
  details.append(list);
  panel.append(details);
  return panel;
}

function renderRoles(node, roles) {
  const staleStatuses = [...roles, "thermal"].map((key) => hubNow() - Date.parse(node.latest?.[key]?.sampledAtUtc) > roleStaleMs);
  const roleInputs = [node, ...staleStatuses];
  if (lastRoleInputs?.length === roleInputs.length && roleInputs.every((value, i) => value === lastRoleInputs[i])) return;
  lastRoleInputs = roleInputs;
  byId("role-panels").replaceChildren(...roles.map((key) => rolePanels[key](node.latest?.[key], node)));
  const panels = [];
  if (node.latest?.thermal) panels.push(thermalPanel(node.latest.thermal, node));
  if (node.latest?.diagnostics?.length) panels.push(diagnosticsPanel(node.latest.diagnostics));
  byId("collector-details").replaceChildren(...panels);

  const services = byId("services");
  if (!node.latest?.services.length) {
    services.replaceChildren(element("p", "empty-message", t("side.awaitingReport")));
    byId("services-panel").hidden = Boolean(node.latest);
    return;
  }
  byId("services-panel").hidden = false;
  const list = element("ul", "service-list");
  for (const service of node.latest.services) {
    const row = element("li", "service-row");
    const badge = element("span", "badge");
    setBadge(badge, service.status ?? "unknown");
    row.append(element("span", null, service.name), badge);
    list.append(row);
  }
  services.replaceChildren(list);
}

// Panels that show every drive, GPU and temperature at once (the charts above show one drive or adapter at a time).
let lastHardwareKey;

function usageBar(value, limit) {
  const bar = element("span", "usage-bar");
  bar.dataset.level = barLevel(value, limit);
  const fill = element("span");
  fill.style.width = `${Math.min(100, Math.max(0, value ?? 0))}%`;
  bar.append(fill);
  return bar;
}

function hardwareRow(title, valueText, bar, details) {
  const row = element("div", "hardware-row");
  const head = element("div", "hardware-head");
  head.append(element("strong", null, title), element("span", null, valueText));
  row.append(head);
  if (bar) row.append(bar);
  for (const text of details.filter(Boolean)) row.append(element("span", "hardware-sub", text));
  return row;
}

/** The current value behind an active alert and the level it is measured against, or nothing when there is no number to show. */
function alertReading(alert) {
  const node = nodes.get(alert.hostname);
  const latest = node?.latest;
  if (!latest) return "";
  const limits = node.alertLevels ?? thresholds;
  const drive = latest.physicalDisks?.find((disk) => `${disk.name} #${disk.id}` === alert.subject);
  const solid = drive && (drive.mediaType === "SSD" || drive.mediaType === "SCM" || drive.interface === "NVMe");
  const celsius = (value) => `${decimal.format(value)} °C`;
  const [value, limit, format] = {
    highCpu: [latest.cpu?.usagePercent, limits.cpuPercent, percent],
    highMemory: [latest.memory?.usedPercent, limits.memoryPercent, percent],
    driveCapacity: [latest.disks?.find((disk) => disk.drive === alert.subject)?.usedPercent, limits.drivePercent, percent],
    cpuTemperature: [cpuTemperature(latest)?.celsius, limits.cpuTemperature, celsius],
    gpuTemperature: [latest.gpus?.find((gpu) => gpu.name === alert.subject)?.temperatureCelsius, limits.gpuTemperature, celsius],
    driveTemperature: [drive?.temperatureCelsius, solid ? limits.ssdTemperature : limits.hddTemperature, celsius],
    driveWear: [drive?.wearPercent, null, percent]
  }[alert.type] ?? [];
  if (!Number.isFinite(value)) return "";
  return Number.isFinite(limit) ? t("alerts.reading", { value: format(value), limit: format(limit) }) : format(value);
}

function healthBadge(health) {
  const label = { Healthy: t("status.healthy"), Warning: t("status.warning"), Unhealthy: t("status.unhealthy") }[health] ?? t("status.unknown");
  const badge = element("span", "badge", label);
  badge.dataset.status = { Healthy: "ONLINE", Warning: "Paused", Unhealthy: "Stopped" }[health] ?? "unknown";
  return badge;
}

let selectedDriveId = null;
let diskChartOpen = false;

function volumeIoText(disk) {
  const r = Number.isFinite(disk.readMbPerSecond) ? disk.readMbPerSecond : 0;
  const w = Number.isFinite(disk.writeMbPerSecond) ? disk.writeMbPerSecond : 0;
  if (r < 0.01 && w < 0.01) return t("storage.idle");
  const parts = [];
  if (r >= 0.01) parts.push(`R ${precise.format(r)}`);
  if (w >= 0.01) parts.push(`W ${precise.format(w)}`);
  return `${parts.join(" · ")} MB/s`;
}

function renderDriveDetails(physical) {
  const box = byId("drive-details");
  const disk = physical.find((entry) => entry.id === selectedDriveId);
  if (!disk) {
    box.hidden = true;
    box.replaceChildren();
    return;
  }
  box.hidden = false;
  const head = element("div", "drive-details-head");
  head.append(element("strong", null, disk.name), healthBadge(disk.health));
  const rows = [
    [disk.mediaType || disk.interface ? t("storage.type") : null, [disk.mediaType, disk.interface].filter(Boolean).join(" · ")],
    [t("storage.size"), Number.isFinite(disk.sizeGb) ? gigabytes(disk.sizeGb) : "—"],
    [t("storage.temperature"), Number.isFinite(disk.temperatureCelsius) ? `${decimal.format(disk.temperatureCelsius)} °C` : "—"],
    [t("storage.poweredOn"), Number.isFinite(disk.powerOnHours) ? `${count(disk.powerOnHours)} h` : "—"],
    [t("storage.startStop"), Number.isFinite(disk.startStopCycles) ? count(disk.startStopCycles) : "—"],
    [t("storage.wear"), Number.isFinite(disk.wearPercent) ? percent(disk.wearPercent) : "—"],
    [t("storage.errors"), disk.readErrors || disk.writeErrors ? `${count(disk.readErrors ?? 0)} / ${count(disk.writeErrors ?? 0)}` : "0"],
    [disk.firmware ? t("storage.firmware") : null, disk.firmware ?? ""]
  ].filter(([label]) => Boolean(label));
  box.replaceChildren(head, statistics(rows));
}

function tileButton(onClick) {
  const btn = element("button", "storage-tile");
  btn.type = "button";
  btn.addEventListener("click", onClick);
  return btn;
}

function createVolumeTile(drive) {
  return tileButton(() => {
    if (diskChartOpen && diskSelect.value === drive) {
      diskChartOpen = false;
    } else {
      diskChartOpen = true;
      diskSelect.value = drive;
      saveDeviceSelection("disk", drive);
    }
    queueRender(true);
  });
}

function createDriveTile(id) {
  return tileButton(() => {
    selectedDriveId = selectedDriveId === id ? null : id;
    renderDriveDetails(nodes.get(selectedHostname)?.latest?.physicalDisks ?? []);
    for (const tile of byId("storage-drives").children) tile.setAttribute("aria-pressed", String(tile.dataset.key === selectedDriveId));
  });
}

function renderStorage(node, activeDisk) {
  const latest = node.latest;
  const limits = node.alertLevels ?? thresholds;
  const disks = latest?.disks ?? [];
  const physical = latest?.physicalDisks ?? [];
  const panel = byId("storage-panel");
  if (!disks.length && !physical.length) {
    panel.hidden = true;
    return;
  }
  panel.hidden = false;
  const healthyCount = physical.filter((d) => d.health === "Healthy").length;
  const summaryParts = [];
  if (disks.length) summaryParts.push(disks.length === 1 ? t("storage.summaryVolumeOne") : t("storage.summaryVolumes", { count: disks.length }));
  if (physical.length) summaryParts.push(t(physical.length === 1 ? "storage.summaryDriveOne" : "storage.summaryDrives", { healthy: healthyCount, total: physical.length }));
  byId("storage-summary").textContent = summaryParts.join(" · ");

  const volSection = byId("storage-volumes-section");
  volSection.hidden = !disks.length;
  if (disks.length) {
    syncKeyed(byId("storage-volumes"), disks, (disk) => disk.drive, createVolumeTile, (btn, disk) => {
      btn.setAttribute("aria-pressed", String(diskChartOpen && disk.drive === activeDisk));
      const top = element("span", "storage-tile-top");
      const pct = element("span", "storage-tile-pct", percent(disk.usedPercent));
      pct.dataset.level = barLevel(disk.usedPercent, limits.drivePercent);
      top.append(element("strong", null, disk.drive), pct);
      const usedGb = Number.isFinite(disk.totalGb) && Number.isFinite(disk.freeGb) ? disk.totalGb - disk.freeGb : Number.NaN;
      const space = Number.isFinite(usedGb) && Number.isFinite(disk.totalGb)
        ? `${integer.format(Math.round(windowsGb(usedGb)))} / ${integer.format(Math.round(windowsGb(disk.totalGb)))} GB`
        : "—";
      btn.replaceChildren(top, usageBar(disk.usedPercent, limits.drivePercent), element("span", "storage-tile-meta", space), element("span", "storage-tile-io", volumeIoText(disk)));
    });
  }
  byId("disk-chart-shell").hidden = !diskChartOpen || !disks.length;

  const driveSection = byId("storage-drives-section");
  driveSection.hidden = !physical.length;
  if (physical.length) {
    if (selectedDriveId && !physical.some((d) => d.id === selectedDriveId)) selectedDriveId = null;
    syncKeyed(byId("storage-drives"), physical, (disk) => disk.id, createDriveTile, (btn, disk) => {
      btn.setAttribute("aria-pressed", String(selectedDriveId === disk.id));
      btn.title = disk.name;
      const subParts = [
        [disk.mediaType, disk.interface].filter(Boolean).join(" "),
        Number.isFinite(disk.sizeGb) ? `${integer.format(Math.round(disk.sizeGb))} GB` : null,
        Number.isFinite(disk.powerOnHours) ? `${count(disk.powerOnHours)} h` : null
      ].filter(Boolean);
      const bot = element("span", "storage-tile-bot");
      const tempText = Number.isFinite(disk.temperatureCelsius) ? `${decimal.format(disk.temperatureCelsius)} °C` : "—";
      const tempEl = element("span", "storage-tile-temp", tempText);
      tempEl.dataset.hot = String(disk.temperatureCelsius > (disk.mediaType === "SSD" || disk.mediaType === "SCM" || disk.interface === "NVMe" ? limits.ssdTemperature : limits.hddTemperature));
      bot.append(healthBadge(disk.health), tempEl);
      btn.replaceChildren(element("span", "storage-tile-name", disk.name), element("span", "storage-tile-meta", subParts.join(" · ") || "—"), bot);
    });
    renderDriveDetails(physical);
  }
}

// The same list the Hub builds for its charts and history: thermal zones, GPUs and drives that report a temperature.
function temperaturesOf(latest) {
  const result = [];
  for (const sensor of latest?.system?.sensors ?? []) if (Number.isFinite(sensor.celsius)) result.push({ id: `hw:${sensor.id}`, name: sensor.name, kind: sensor.kind, celsius: sensor.celsius, hot: sensor.kind === "CPU" ? 90 : 80 });
  for (const zone of latest?.thermal?.zones ?? []) if (Number.isFinite(zone.temperatureCelsius)) result.push({ id: `zone:${zone.name}`, name: zone.name, kind: "Thermal zone", celsius: zone.temperatureCelsius, hot: 85 });
  for (const gpu of latest?.gpus ?? []) if (Number.isFinite(gpu.temperatureCelsius)) result.push({ id: `gpu:${gpu.id}`, name: gpu.name, kind: "GPU", celsius: gpu.temperatureCelsius, hot: 85 });
  for (const disk of latest?.physicalDisks ?? []) if (Number.isFinite(disk.temperatureCelsius)) result.push({ id: `disk:${disk.id}`, name: disk.name, kind: disk.mediaType ?? "Drive", celsius: disk.temperatureCelsius, hot: 60 });
  return result;
}

function cpuTemperature(latest) {
  const cpuSensors = (latest?.system?.sensors ?? []).filter((s) => s.kind === "CPU" && Number.isFinite(s.celsius));
  if (!cpuSensors.length) return null;
  const preferred = cpuSensors.find((s) => /package|tctl|tdie/i.test(s.name)) ?? cpuSensors[0];
  return { id: `hw:${preferred.id}`, celsius: preferred.celsius, hot: 90 };
}

function otherSensorsPanel(latest) {
  const rows = temperaturesOf(latest).filter((entry) => entry.kind !== "CPU" && entry.kind !== "GPU" && !entry.id.startsWith("disk:"));
  if (!rows.length) return null;
  const panel = element("section", "panel side-panel");
  panel.append(element("h3", null, t("side.otherSensors")));
  panel.append(statistics(rows.map((entry) => [entry.name, `${decimal.format(entry.celsius)} °C`])));
  return panel;
}

function renderHardware(node) {
  const latest = node.latest;
  const key = `${node.hostname}|${latest?.sampledAtUtc}|${thresholds.drivePercent}`;
  if (key === lastHardwareKey) return;
  lastHardwareKey = key;
  const panels = [];
  const otherSensors = otherSensorsPanel(latest);
  if (otherSensors) panels.push(otherSensors);
  if (latest?.extras) {
    const panel = element("section", "panel side-panel");
    panel.append(element("h3", null, t("side.system")));
    panel.append(statistics([
      latest.extras.cpuModel ? [t("side.processor"), latest.extras.cpuModel] : null,
      Number.isFinite(latest.extras.pageFileUsedPercent) ? [t("side.pageFile"), percent(latest.extras.pageFileUsedPercent)] : null,
      Number.isFinite(latest.extras.processorQueueLength) ? [t("side.processorQueue"), count(latest.extras.processorQueueLength)] : null
    ].filter(Boolean)));
    panels.push(panel);
  }
  byId("hardware-panels").replaceChildren(...panels);
}

function availableDevices(current, points, key, idKey, labelKey) {
  const result = new Map();
  for (const device of current ?? []) result.set(device[idKey], device[labelKey]);
  for (let index = points.length - 1; index >= 0; index--) {
    for (const device of points[index][key] ?? []) {
      if (!result.has(device[idKey])) result.set(device[idKey], device[labelKey]);
    }
  }
  if (key !== "network") return result;
  return new Map([...result].sort((a, b) => virtualAdapter.test(a[1]) - virtualAdapter.test(b[1])));
}

function setDeviceOptions(select, devices, saved, emptyLabel) {
  const options = [...devices];
  const unchanged = select.options.length === options.length && options.every(([id, label], i) => {
    const option = select.options[i];
    return option.value === id && option.textContent === label;
  });
  if (!unchanged) {
    select.replaceChildren(...(options.length ? options.map(([id, label]) => new Option(label, id)) : [new Option(emptyLabel, "")]));
  }
  select.disabled = options.length === 0;
  select.value = devices.has(saved) ? saved : options[0]?.[0] ?? "";
  return select.value;
}

const diskSelect = byId("disk-select");
const networkSelect = byId("network-select");
const gpuSelect = byId("gpu-select");
// Only the picker that changed is remembered: the others keep following their defaults.
function saveDeviceSelection(kind, value) {
  deviceChoices.set(selectedHostname, { ...deviceChoices.get(selectedHostname), [kind]: value });
  setPref("devices", Object.fromEntries(deviceChoices));
  queueRender(true);
}
diskSelect.addEventListener("change", () => saveDeviceSelection("disk", diskSelect.value));
// Named "nic" because older versions stored "network" for every choice, also when nobody had picked an adapter.
networkSelect.addEventListener("change", () => saveDeviceSelection("nic", networkSelect.value));
gpuSelect.addEventListener("change", () => saveDeviceSelection("gpu", gpuSelect.value));

// The adapter shown until someone picks one: the physical adapter that carried the most traffic. Kept for the visit so the chart does not jump.
const busiestAdapters = new Map();
function busiestAdapter(hostname, devices, points, latest) {
  const known = busiestAdapters.get(hostname);
  if (devices.has(known)) return known;
  const traffic = new Map();
  for (const sample of [...points, latest]) {
    for (const nic of sample?.network ?? []) {
      if (virtualAdapter.test(devices.get(nic.id) ?? "")) continue;
      traffic.set(nic.id, (traffic.get(nic.id) ?? 0) + (nic.downloadMbPerSecond ?? 0) + (nic.uploadMbPerSecond ?? 0));
    }
  }
  const [best] = [...traffic].filter(([, total]) => total > 0).sort((a, b) => b[1] - a[1]);
  if (best) busiestAdapters.set(hostname, best[0]);
  return best?.[0];
}

// Fixed summary tiles so the row never jumps when readings appear or disappear. Power is added for a computer that has it.
function renderSummary(latest, levels, power) {
  const strip = byId("detail-summary");
  const cpuTemp = cpuTemperature(latest);
  const gpu = (latest?.gpus ?? []).reduce((best, entry) => (!best || (entry.usagePercent ?? 0) > (best.usagePercent ?? 0) ? entry : best), null);
  const net = networkTotals(latest);
  const physical = latest?.physicalDisks ?? [];
  const healthyCount = physical.filter((d) => d.health === "Healthy").length;
  const totalDiskIo = (latest?.disks ?? []).reduce((sum, entry) => sum + (entry.readMbPerSecond ?? 0) + (entry.writeMbPerSecond ?? 0), 0);

  const items = [
    [t("detail.summary.cpu"), latest ? [percent(latest.cpu.usagePercent), cpuTemp ? `${decimal.format(cpuTemp.celsius)} °C` : null].filter(Boolean).join(" · ") : "—", latest?.cpu.usagePercent > levels.cpuPercent || cpuTemp?.celsius > levels.cpuTemperature],
    [t("detail.summary.gpu"), gpu ? [percent(gpu.usagePercent), Number.isFinite(gpu.temperatureCelsius) ? `${decimal.format(gpu.temperatureCelsius)} °C` : null].filter(Boolean).join(" · ") : "—", gpu?.temperatureCelsius > levels.gpuTemperature],
    [t("detail.summary.memory"), latest && Number.isFinite(latest.memory?.usedGb) && Number.isFinite(latest.memory?.totalGb) ? `${integer.format(Math.round(windowsGb(latest.memory.usedGb)))} / ${integer.format(Math.round(windowsGb(latest.memory.totalGb)))} GB` : "—", latest?.memory.usedPercent > levels.memoryPercent],
    [t("detail.summary.network"), net ? `↓ ${precise.format(net.down)} ↑ ${precise.format(net.up)}` : "—", false],
    [t("detail.summary.drives"), physical.length || latest?.disks?.length ? `${physical.length ? t("detail.summary.healthy", { count: healthyCount }) : t("detail.summary.volumes", { count: latest.disks.length })} · ${precise.format(totalDiskIo)} MB/s` : "—", physical.length > 0 && healthyCount < physical.length]
  ];
  if (power) items.push([t("power.title"), watts(power.total), false]);
  strip.replaceChildren(...items.map(([label, value, warning]) => {
    const item = element("div", "summary-item");
    item.dataset.warning = String(Boolean(warning));
    item.append(element("span", "metric-label", label), element("strong", null, value));
    return item;
  }));
}

function renderDetail(node) {
  const latest = node.latest;
  byId("node-detail").hidden = false;
  byId("detail-name").textContent = labelOf(node);
  setBadge(byId("detail-status"), node.status);
  const detailWake = byId("detail-wake");
  if (detailWake) {
    const canWake = isAdminSession() && Boolean(node.canWake) && node.status === "OFFLINE";
    const waking = canWake && isHostWaking(node);
    detailWake.hidden = !canWake;
    detailWake.disabled = waking;
    detailWake.textContent = waking ? t("wol.waking") : t("wol.wake");
    detailWake.setAttribute("aria-label", t("wol.wakeFor", { name: labelOf(node) }));
  }
  byId("detail-meta").textContent = latest ? [
    latest.system?.ipAddresses?.join(", "), latest.osVersion, latest.extras?.cpuModel,
    Number.isFinite(latest.memory?.totalGb) ? t("detail.ram", { size: gigabytes(windowsGb(latest.memory.totalGb)) }) : null,
    uptime(latest.uptimeSeconds), latest.system?.agentVersion ? `${t("manage.agentVersion", { version: latest.system.agentVersion })}${agentOutdated(latest) ? ` ${t("detail.updateAvailable")}` : ""}` : null,
    lastSeen(node)].filter(Boolean).join(" · ") : lastSeen(node);
  byId("detail-name").title = node.fullName && node.fullName !== node.hostname ? `${node.fullName} (reports as ${node.hostname})` : node.hostname;
  const roles = rolesFor(node);
  const points = history.get(node.hostname) ?? [];
  if (!operations.updateNode(node, roles, chartsNeedRender, points)) return;
  renderRoles(node, roles);
  renderHardware(node);

  const saved = deviceChoices.get(node.hostname);
  const disk = setDeviceOptions(diskSelect, availableDevices(latest?.disks, points, "disks", "drive", "drive"), saved?.disk, t("chart.noDrives"));
  const adapters = availableDevices(latest?.network, points, "network", "id", "name");
  const network = setDeviceOptions(networkSelect, adapters, adapters.has(saved?.nic) ? saved.nic : busiestAdapter(node.hostname, adapters, points, latest), t("chart.noInterfaces"));
  const hasGpu = Boolean(latest?.gpus?.length) || points.some((point) => point.gpus?.length);
  byId("gpu-panel").hidden = !hasGpu;
  const gpu = hasGpu ? setDeviceOptions(gpuSelect, availableDevices(latest?.gpus, points, "gpus", "id", "name"), saved?.gpu, t("chart.noGpu")) : "";
  const cpuTemp = cpuTemperature(latest);
  const levels = node.alertLevels ?? thresholds;
  const power = powerOf(node, points);
  renderPower(power);
  renderSummary(latest, levels, power);
  renderStorage(node, disk);
  const currentGpu = latest?.gpus?.find((entry) => entry.id === gpu);
  byId("gpu-use").textContent = percent(currentGpu?.usagePercent);
  byId("gpu-memory").textContent = Number.isFinite(currentGpu?.memoryUsedGb)
    ? `${gigabytes(currentGpu.memoryUsedGb)}${Number.isFinite(currentGpu.memoryTotalGb) ? ` / ${gigabytes(currentGpu.memoryTotalGb)}` : ""}` : "—";
  const hasGpuTemp = Number.isFinite(currentGpu?.temperatureCelsius);
  byId("gpu-temp-item").hidden = !hasGpuTemp;
  byId("gpu-temp").textContent = hasGpuTemp ? `${decimal.format(currentGpu.temperatureCelsius)} °C` : "—";
  memoryTotalGb = windowsGb(latest?.memory?.totalGb) ?? memoryTotalGb;
  const currentDisk = latest?.disks?.find((sample) => sample.drive === disk);
  const currentNetwork = latest?.network?.find((sample) => sample.id === network);
  const cpuSupporting = latest?.cpu.logicalCoreCount ? t("chart.logicalCores", { count: count(latest.cpu.logicalCoreCount) }) : null;
  byId("cpu-use").textContent = percent(latest?.cpu.usagePercent);
  byId("cpu-temp-item").hidden = !cpuTemp;
  byId("cpu-temp").textContent = cpuTemp ? `${decimal.format(cpuTemp.celsius)} °C` : "—";
  byId("cpu-reading").textContent = cpuSupporting ?? "";
  byId("cpu-reading").dataset.warning = String(latest?.cpu.usagePercent > levels.cpuPercent || cpuTemp?.celsius > levels.cpuTemperature);
  elementReading("memory-reading", percent(latest?.memory.usedPercent), Number.isFinite(latest?.memory.usedGb) ? `${gigabytes(windowsGb(latest.memory.usedGb))} / ${gigabytes(windowsGb(latest.memory.totalGb))}` : null);
  byId("disk-read").textContent = throughput(currentDisk?.readMbPerSecond);
  byId("disk-write").textContent = throughput(currentDisk?.writeMbPerSecond);
  byId("network-download").textContent = throughput(currentNetwork?.downloadMbPerSecond);
  byId("network-upload").textContent = throughput(currentNetwork?.uploadMbPerSecond);
  if (chartsNeedRender) renderCharts(points, disk, network, gpu, cpuTemp?.id ?? "", Boolean(power));
}

// The watts of a computer now, or null when it never reported any and has no estimate.
function powerOf(node, points) {
  const known = powerUse.of(node.hostname);
  if (!known && !points.some((point) => point.power)) return null;
  const now = node.status === "ONLINE" ? points.at(-1)?.power : null;
  const rest = known?.restWatts ?? 0;
  const has = (key) => points.some((point) => Number.isFinite(point.power?.[key]));
  return { cpu: now?.cpuWatts, gpu: now?.gpuWatts, hasCpu: has("cpuWatts"), hasGpu: has("gpuWatts"), rest, today: known?.today,
    total: node.status === "ONLINE" && (now || rest) ? (now?.cpuWatts ?? 0) + (now?.gpuWatts ?? 0) + rest : null };
}

function renderPower(power) {
  byId("watts-panel").hidden = !power;
  if (!power) return;
  byId("watts-cpu-item").hidden = !power.hasCpu;
  byId("watts-gpu-item").hidden = !power.hasGpu;
  byId("watts-rest-item").hidden = !power.rest;
  byId("watts-cpu").textContent = watts(power.cpu);
  byId("watts-gpu").textContent = watts(power.gpu);
  byId("watts-rest").textContent = watts(power.rest);
  byId("watts-today").textContent = power.today ? t("power.todayOf", { amount: power.today }) : "";
}

function queueRender(renderChartsToo) {
  chartsNeedRender ||= renderChartsToo;
  if (pendingRender) return;
  pendingRender = true;
  requestAnimationFrame(() => {
    pendingRender = false;
    const online = [...nodes.values()].filter((node) => node.status === "ONLINE").length;
    byId("node-summary").textContent = nodes.size ? t("overview.summary", { online, offline: nodes.size - online }) : "";
    const ordered = sortedNodes();
    for (const node of ordered) renderCard(node);
    layoutNodeCards(ordered);
    applyNodeFilter();
    const empty = byId("empty-overview");
    if (empty) {
      empty.hidden = !snapshotReceived || nodes.size > 0;
      const admin = isAdminSession();
      byId("empty-overview-hint").textContent = t(admin ? "overview.emptyAdmin" : "overview.emptyViewer");
      byId("empty-manage-button").hidden = !admin;
    }
    const showDetail = view === "node";
    if (view === "overview") operations.renderAlerts();
    byId("overview-view").hidden = view !== "overview";
    alertHistory.show(view === "alerts");
    powerUse.show(view === "power");
    byId("nav-alerts").hidden = byId("alerts-panel").hidden;
    for (const [id, active] of [["nav-overview", view === "overview" || view === "node"], ["nav-alerts", view === "alerts"], ["nav-power", view === "power"]]) {
      const link = byId(id);
      if (active) link.setAttribute("aria-current", "page");
      else link.removeAttribute("aria-current");
    }
    const selected = showDetail ? nodes.get(selectedHostname) : null;
    if (selected) renderDetail(selected);
    else byId("node-detail").hidden = true;
    // A link to a computer that does not exist (any more) falls back to the overview.
    if (showDetail && nodes.size && !selected) location.replace("#/");
    document.title = selected ? `${labelOf(selected)} · ServerPulse` : view === "alerts" ? `${t("alerts.history")} · ServerPulse` : view === "power" ? `${t("power.page")} · ServerPulse` : "ServerPulse";
    chartsNeedRender = false;
    if (pendingScroll !== null) {
      window.scrollTo(0, pendingScroll);
      if (pendingPanel && view === "overview") {
        byId(pendingPanel).scrollIntoView({ block: "start" });
        pendingPanel = null;
      } else if (!showDetail && lastOpenedHost) cards.get(lastOpenedHost)?.querySelector(".card-open").focus({ preventScroll: true });
      pendingScroll = null;
    }
  });
}

const chartSpecs = [
  { id: "cpu", percent: true, hasTemp: true, series: [
    { label: "CPU", color: "--cpu", key: () => "cpu", read: (point) => point.cpuUsagePercent },
    { label: t("chart.temp"), color: "--temp", yAxisID: "yTemp", temp: true, key: (cpuTempId) => (cpuTempId ? `temp:${cpuTempId}` : ""), read: (point, cpuTempId) => (cpuTempId ? point.temperatures?.find((entry) => entry.id === cpuTempId)?.celsius : null) }
  ] },
  { id: "gpu", percent: true, hasTemp: true, series: [
    { label: t("chart.usage"), color: "--gpu", key: (gpu) => `gpu:${gpu}:use`, read: (point, gpu) => point.gpus?.find((entry) => entry.id === gpu)?.usagePercent },
    { label: t("chart.memoryLegend"), color: "--gpu-memory", key: (gpu) => `gpu:${gpu}:mem`, read: (point, gpu) => point.gpus?.find((entry) => entry.id === gpu)?.memoryUsedPercent },
    { label: t("chart.temp"), color: "--temp", yAxisID: "yTemp", temp: true, key: (gpu) => (gpu ? `temp:gpu:${gpu}` : ""), read: (point, gpu) => point.gpus?.find((entry) => entry.id === gpu)?.temperatureCelsius }
  ] },
  { id: "memory", percent: true, series: [{ label: t("chart.memoryLegend"), color: "--memory", key: () => "mem", read: (point) => point.memoryUsedPercent }] },
  { id: "network", series: [
    { label: t("chart.download"), color: "--network-download", key: (nic) => `net:${nic}:down`, read: (point, nic) => point.network?.find((entry) => entry.id === nic)?.downloadMbPerSecond },
    { label: t("chart.upload"), color: "--network-upload", key: (nic) => `net:${nic}:up`, read: (point, nic) => point.network?.find((entry) => entry.id === nic)?.uploadMbPerSecond }
  ] },
  { id: "watts", suggestedMax: 50, formatValue: watts, tick: (value) => `${integer.format(value)} W`, series: [
    { label: t("power.cpu"), color: "--power-cpu", key: () => "power:cpu", read: (point) => point.power?.cpuWatts },
    { label: t("power.gpu"), color: "--power-gpu", key: () => "power:gpu", read: (point) => point.power?.gpuWatts }
  ] },
  { id: "disk", series: [
    { label: t("chart.read"), color: "--disk-read", key: (disk) => `disk:${disk}:read`, read: (point, disk) => point.disks?.find((entry) => entry.drive === disk)?.readMbPerSecond },
    { label: t("chart.write"), color: "--disk-write", key: (disk) => `disk:${disk}:write`, read: (point, disk) => point.disks?.find((entry) => entry.drive === disk)?.writeMbPerSecond }
  ] }
];

const liveCharts = new Map();

// Chart.js needs rgba() for a see-through fill, so the theme's hex token is read and given an alpha.
function tint(color, alpha) {
  const match = /^#([0-9a-f]{6})$/i.exec(color);
  if (!match) return color;
  const value = parseInt(match[1], 16);
  return `rgba(${(value >> 16) & 255}, ${(value >> 8) & 255}, ${value & 255}, ${alpha})`;
}

// How a chart's numbers are scaled and written: memory can switch between percent and gigabytes.
function scaleOf(spec) {
  if (spec.id === "memory" && memoryUnit === "gb" && Number.isFinite(memoryTotalGb) && memoryTotalGb > 0) {
    // The top edge is the exact installed memory (31.78 GB); labelling it would sit on top of the 30 GB label.
    const total = memoryTotalGb;
    return { factor: total / 100, max: total, tick: (value) => (Math.abs(value - total) < 1e-6 ? "" : `${decimal.format(value)} GB`), tip: (value) => gigabytes(value) };
  }
  if (spec.percent) return { factor: 1, max: 100, tick: (value) => `${value}%`, tip: percent };
  return { factor: 1, max: undefined, tick: spec.tick ?? ((value) => precise.format(value)), tip: spec.formatValue ?? throughput };
}

function applyScale(spec) {
  const scale = scaleOf(spec);
  const y = spec.chart.options.scales.y;
  y.max = scale.max;
  y.suggestedMax = scale.max === undefined ? spec.suggestedMax ?? 1 : undefined;
  spec.currentScale = scale;
  return scale;
}

// Averages and peaks: on longer ranges the viewer can look at either line or both.
function applySeriesMode(spec) {
  const { read } = chartColors();
  const longRange = range !== "1h";
  spec.series.forEach(({ color }, index) => {
    const average = spec.chart.data.datasets[index];
    const peak = spec.chart.data.datasets[spec.series.length + index];
    average.hidden = longRange && seriesMode === "max";
    peak.hidden = !longRange || seriesMode === "avg";
    const solid = longRange && seriesMode === "max";
    peak.borderDash = [];
    peak.borderWidth = solid ? 2 : 1;
    peak.borderColor = solid ? read(color) : tint(read(color), 0.42);
  });
}

function chartColors() {
  const theme = getComputedStyle(document.documentElement);
  const read = (name) => theme.getPropertyValue(name).trim();
  return { text: read("--quiet"), grid: read("--chart-grid"), surface: read("--surface"), border: read("--border-hover"), ink: read("--text"), read };
}

// Chart.js keeps resolved colors, so a theme change repaints every chart that exists.
function applyChartTheme(chart, spec) {
  const { text, grid, surface, border, ink, read } = chartColors();
  chart.options.color = text;
  Object.assign(chart.options.plugins.tooltip, {
    backgroundColor: surface, borderColor: border, borderWidth: 1, padding: 10, boxPadding: 4,
    titleColor: ink, bodyColor: ink
  });
  for (const axis of Object.values(chart.options.scales)) {
    axis.grid.color = grid;
    axis.ticks.color = text;
  }
  spec.series.forEach(({ color, temp }, index) => {
    const lineColor = read(color);
    chart.data.datasets[index].borderColor = lineColor;
    chart.data.datasets[index].backgroundColor = temp ? "transparent" : tint(lineColor, spec.series.length === 1 ? 0.14 : 0.07);
    const solidPeak = range !== "1h" && seriesMode === "max";
    chart.data.datasets[index + spec.series.length].borderColor = solidPeak ? lineColor : tint(lineColor, 0.42);
  });
  chart.update("none");
}

document.addEventListener("themechange", () => {
  for (const [chart, spec] of liveCharts) applyChartTheme(chart, spec);
});

function newChart(spec) {
  const { text, grid, surface, border, ink, read } = chartColors();
  const formatValue = spec.formatValue ?? (spec.percent ? percent : throughput);
  const chart = new Chart(byId(`${spec.id}-chart`), {
    type: "line",
    data: {
      // The averages come first; the dashed peaks beside them stay empty on the live one-hour view.
      datasets: [
        ...spec.series.map(({ label, color, yAxisID, temp }) => ({
          label,
          data: [],
          yAxisID: yAxisID ?? "y",
          borderColor: read(color),
          backgroundColor: temp ? "transparent" : tint(read(color), spec.series.length === 1 ? 0.14 : 0.07),
          fill: temp ? false : "origin",
          borderWidth: 2,
          borderDash: [],
          pointRadius: ({ dataset, dataIndex }) => {
            const previous = dataset.data[dataIndex - 1];
            const next = dataset.data[dataIndex + 1];
            return previous?.y == null && next?.y == null ? 2.5 : 0;
          },
          pointHoverRadius: 3,
          spanGaps: false
        })),
        ...spec.series.map(({ label, color, yAxisID }) => ({
          label: t("chart.peak", { label }),
          data: [],
          yAxisID: yAxisID ?? "y",
          borderColor: tint(read(color), 0.42),
          borderWidth: 1,
          borderDash: [],
          pointRadius: 0,
          pointHoverRadius: 0,
          spanGaps: false
        }))
      ]
    },
    options: {
      responsive: true,
      maintainAspectRatio: false,
      animation: false,
      parsing: false,
      normalized: true,
      color: text,
      interaction: { mode: "index", axis: "x", intersect: false },
      plugins: {
        legend: { display: false },
        tooltip: {
          backgroundColor: surface,
          borderColor: border,
          borderWidth: 1,
          padding: 10,
          boxPadding: 4,
          titleColor: ink,
          bodyColor: ink,
          filter: (item) => item.parsed.y != null && !item.dataset.hidden,
          callbacks: {
            title: (items) => (spec.range ?? "1h") === "1h" ? timeLong.format(items[0].parsed.x) : dateAndTime.format(items[0].parsed.x),
            label: (item) => item.dataset.yAxisID === "yTemp"
              ? `${item.dataset.label} ${numberWith(item.parsed.y, " °C")}`
              : `${item.dataset.label} ${(spec.currentScale?.tip ?? formatValue)(item.parsed.y)}`,
            labelColor: (item) => {
              const color = item.dataset.borderColor;
              return { borderColor: color, backgroundColor: color };
            }
          }
        }
      },
      scales: {
        x: {
          type: "linear",
          grid: { color: grid },
          afterBuildTicks: (axis) => {
            const step = (axis.max - axis.min) / 4;
            axis.ticks = Array.from({ length: 5 }, (_, index) => ({ value: axis.min + index * step }));
          },
          ticks: { color: text, maxTicksLimit: 5, maxRotation: 0, callback: (value) => ["7d", "30d"].includes(spec.range) ? dayOnly.format(value) : timeShort.format(value), font: { size: 11 } }
        },
        y: {
          min: 0,
          max: spec.percent ? 100 : undefined,
          suggestedMax: spec.percent ? undefined : spec.suggestedMax ?? 1,
          grid: { color: grid },
          ticks: { color: text, maxTicksLimit: 5, callback: (value) => (spec.currentScale?.tick ?? ((v) => (spec.percent ? `${v}%` : precise.format(v))))(value), font: { size: 11 } }
        },
        ...(spec.hasTemp ? {
          yTemp: {
            position: "right",
            min: 0,
            suggestedMax: 100,
            grid: { display: false, color: grid },
            ticks: { color: text, maxTicksLimit: 5, callback: (value) => `${value}°`, font: { size: 11 } }
          }
        } : {})
      }
    }
  });
  liveCharts.set(chart, spec);
  return chart;
}

function seriesData(points, read, device, start, maximumGap) {
  const data = [];
  let lastTime;
  for (const point of points) {
    const x = Date.parse(point.receivedAtUtc);
    if (x < start) continue;
    if (lastTime !== undefined && x - lastTime > maximumGap) data.push({ x: lastTime + 1, y: null });
    data.push({ x, y: read(point, device) ?? null });
    lastTime = x;
  }
  return data;
}

function drawChart(spec, points, device, maximumGap = gapMs) {
  const end = hubNow();
  const start = end - historyWindowMs;
  spec.chart ??= newChart(spec);
  spec.range = "1h";
  spec.signature = null;
  const { factor } = applyScale(spec);
  applySeriesMode(spec);
  for (const [i, series] of spec.series.entries()) {
    spec.chart.data.datasets[i].data = seriesData(points, series.read, device, start, maximumGap).map((p) => (p.y == null ? p : { x: p.x, y: p.y * factor }));
    spec.chart.data.datasets[spec.series.length + i].data = [];
  }
  spec.chart.options.scales.x.min = start;
  spec.chart.options.scales.x.max = end;
  spec.chart.update("none");
}

// Longer ranges come from the Hub database: one-minute (24 h) or ten-minute (7 d, 30 d) averages with their peaks.
const historyView = { host: null, range: null, keys: "", data: null, fetchedAt: 0, loading: false, failed: null, controller: null };
const historyRefreshMs = 60 * 1000;

function loadHistory(host, keys) {
  const joined = keys.join(",");
  const same = historyView.host === host && historyView.range === range && historyView.keys === joined;
  if (same && (historyView.loading || Date.now() - historyView.fetchedAt < historyRefreshMs)) return;
  historyView.controller?.abort();
  const controller = new AbortController();
  Object.assign(historyView, { host, range, keys: joined, loading: true, controller, data: same ? historyView.data : null, failed: same ? historyView.failed : null });
  const url = `/api/nodes/${encodeURIComponent(host)}/history?range=${range}&keys=${encodeURIComponent(joined)}`;
  fetch(url, { signal: controller.signal, cache: "no-store" })
    .then(async (response) => {
      if (response.ok) return response.json();
      const body = await response.json().catch(() => null);
      throw new Error(translateError(body?.error) ?? t("detail.hubHttp", { status: response.status }));
    })
    .then((data) => {
      Object.assign(historyView, { data, loading: false, failed: null, fetchedAt: Date.now() });
      queueRender(true);
    })
    .catch((error) => {
      if (error.name === "AbortError") return;
      Object.assign(historyView, { loading: false, failed: error.message, fetchedAt: Date.now() });
      queueRender(true);
    });
}

function drawHistoryChart(spec, data, device) {
  spec.chart ??= newChart(spec);
  const signature = `${selectedHostname}|${range}|${device}|${historyView.fetchedAt}|${data ? "data" : "none"}|${seriesMode}|${memoryUnit}`;
  if (spec.signature === signature) return;
  spec.signature = signature;
  spec.range = range;
  const { factor } = applyScale(spec);
  applySeriesMode(spec);
  const maximumGap = (data?.stepSeconds ?? 60) * 1000 * 2.5;
  for (const [i, series] of spec.series.entries()) {
    const average = [];
    const peak = [];
    let last;
    for (const [seconds, mean, high] of data?.series[series.key(device)] ?? []) {
      const x = seconds * 1000;
      if (last !== undefined && x - last > maximumGap) {
        average.push({ x: last + 1, y: null });
        peak.push({ x: last + 1, y: null });
      }
      average.push({ x, y: mean * factor });
      peak.push({ x, y: high * factor });
      last = x;
    }
    spec.chart.data.datasets[i].data = average;
    spec.chart.data.datasets[spec.series.length + i].data = peak;
  }
  const end = hubNow();
  spec.chart.options.scales.x.min = end - rangeMs[range];
  spec.chart.options.scales.x.max = end;
  spec.chart.update("none");
}

function renderCharts(points, disk, network, gpu, cpuTempId, hasPower) {
  if (typeof Chart === "undefined") {
    byId("chart-error").hidden = false;
    return;
  }
  const devices = { cpu: cpuTempId, disk, network, gpu };
  const status = byId("history-status");
  const specs = chartSpecs.filter((spec) => (spec.id !== "gpu" || gpu) && (spec.id !== "watts" || hasPower) && (spec.id !== "disk" || (diskChartOpen && disk)));
  if (range === "1h") {
    status.hidden = true;
    for (const spec of specs) drawChart(spec, points, devices[spec.id]);
    return;
  }

  const keys = ["cpu", "mem"];
  if (cpuTempId) keys.push(`temp:${cpuTempId}`);
  if (diskChartOpen && disk) keys.push(`disk:${disk}:read`, `disk:${disk}:write`);
  if (network) keys.push(`net:${network}:down`, `net:${network}:up`);
  if (gpu) keys.push(`gpu:${gpu}:use`, `gpu:${gpu}:mem`, `temp:gpu:${gpu}`);
  if (hasPower) keys.push("power:cpu", "power:gpu");
  loadHistory(selectedHostname, keys);
  const current = historyView.host === selectedHostname && historyView.range === range ? historyView.data : null;
  for (const spec of specs) drawHistoryChart(spec, current, devices[spec.id]);
  let message = "";
  if (historyView.failed) message = current ? t("detail.historyRefreshFailed", { error: historyView.failed }) : historyView.failed;
  else if (!current) message = t("detail.historyLoading");
  else if (Object.values(current.series).every((rows) => rows.length === 0)) message = t("detail.historyEmpty");
  status.textContent = message;
  status.hidden = !message;
}

function setRange(next) {
  if (!Object.hasOwn(rangeMs, next)) return;
  range = next;
  setPref("range", next);
  for (const button of document.querySelectorAll("#range-picker button, #checks-range-picker button")) button.setAttribute("aria-pressed", String(button.dataset.range === next));
  byId("series-picker").hidden = next === "1h";
  ping?.redraw();
  connections?.redraw();
  queueRender(true);
}

function setSeriesMode(next) {
  seriesMode = next;
  setPref("seriesMode", next);
  for (const button of document.querySelectorAll("#series-picker button")) button.setAttribute("aria-pressed", String(button.dataset.series === next));
  queueRender(true);
}

function setMemoryUnit(next) {
  memoryUnit = next;
  setPref("memoryUnit", next);
  for (const button of document.querySelectorAll("#memory-unit button")) button.setAttribute("aria-pressed", String(button.dataset.unit === next));
  queueRender(true);
}

for (const button of document.querySelectorAll("#series-picker button")) button.addEventListener("click", () => setSeriesMode(button.dataset.series));
for (const button of document.querySelectorAll("#memory-unit button")) button.addEventListener("click", () => setMemoryUnit(button.dataset.unit));
setSeriesMode(seriesMode);
setMemoryUnit(memoryUnit);

for (const button of document.querySelectorAll("#range-picker button, #checks-range-picker button")) {
  button.addEventListener("click", () => setRange(button.dataset.range));
}
byId("empty-manage-button")?.addEventListener("click", () => openManage());
byId("detail-wake")?.addEventListener("click", () => { if (selectedHostname) triggerWakeHost(selectedHostname); });
setRange(range);

function trimHistory() {
  const oldest = hubNow() - historyWindowMs;
  for (const points of history.values()) {
    let expired = 0;
    while (expired < points.length && Date.parse(points[expired].receivedAtUtc) <= oldest) expired++;
    if (expired) points.splice(0, expired);
  }
}

const operations = createOperations({ selectNode, showCheck, invalidate: queueRender, now: hubNow, drawChart, setOptions: setDeviceOptions, nodes, labelOf, readingOf: alertReading, isAdmin: isAdminSession, mute: muteAlert, unmute: unmuteAlert, liveGap: gapMs });
const alertHistory = createAlertHistory({ nodes, labelOf, now: hubNow, isAdmin: isAdminSession, open: operations.openAlert, pause: pauseAlerts, resume: resumeAlerts, edit: editAlertEntry, remove: removeAlertEntry });
const powerUse = createPower({ nodes, labelOf, changed: () => queueRender(false) });
let stream;
function connect() {
  stream?.close();
  stream = new EventSource("/api/stream");
  stream.addEventListener("snapshot", (event) => {
    const data = JSON.parse(event.data);
    setClock(data.serverTimeUtc);
    thresholds = data.thresholds ?? thresholds;
    nodes.clear();
    history.clear();
    const ordered = [...data.nodes].sort((a, b) => nodeRank(a) - nodeRank(b) || a.hostname.localeCompare(b.hostname));
    for (const node of ordered) nodes.set(node.hostname, node);
    for (const [hostname, points] of Object.entries(data.history)) history.set(hostname, points);
    for (const [hostname, card] of cards) {
      if (nodes.has(hostname)) continue;
      card.remove();
      cards.delete(hostname);
    }
    operations.setSnapshot(data.alerts);
    alertHistory.setState(data.alerts);
    snapshotReceived = true;
    trimHistory();
    setConnection("live", t("header.live"));
    queueRender(true);
  });
  stream.addEventListener("sample", (event) => {
    const { node, point } = JSON.parse(event.data);
    nodes.set(node.hostname, node);
    const points = history.get(node.hostname) ?? [];
    if (points.at(-1)?.receivedAtUtc === point.receivedAtUtc) points.pop();
    points.push(point);
    history.set(node.hostname, points);
    trimHistory();
    queueRender(node.hostname === selectedHostname);
  });
  stream.addEventListener("status", (event) => {
    const { node } = JSON.parse(event.data);
    nodes.set(node.hostname, node);
    queueRender(false);
  });
  stream.addEventListener("alert", (event) => operations.announceAlert(JSON.parse(event.data)));
  stream.addEventListener("alerts", (event) => {
    const state = JSON.parse(event.data);
    operations.setAlerts(state);
    alertHistory.setState(state);
  });
  stream.addEventListener("roster", connect);
  stream.addEventListener("error", async () => {
    setConnection("reconnecting", t("header.reconnecting"));
    // The browser stops retrying when the Hub refuses the stream, for example after the session expired.
    if (stream.readyState !== EventSource.CLOSED) return;
    if (await sessionStillValid()) setTimeout(connect, 3000);
    else location.reload();
  });
}

const access = await startAccess();
applyRoute();
ping = startPing({ getRange: () => range });
connections = startConnect({ getRange: () => range });
refreshVersions();
setInterval(refreshVersions, 10 * 60 * 1000);
if (!access.locked) {
  connect();
  powerUse.start();
  startWol({ isAdmin: isAdminSession, wake: wakeDevice });
}

// Hidden tabs skip the redraw; returning to the tab redraws at once.
function refreshView() {
  if (document.hidden) return;
  trimHistory();
  queueRender(true);
}

setInterval(refreshView, 5000);
document.addEventListener("visibilitychange", refreshView);

const displayMenu = byId("display-menu");
if (displayMenu) {
  const langSetting = getLanguageSetting();
  for (const button of document.querySelectorAll("#lang-picker button")) {
    button.setAttribute("aria-pressed", String(button.dataset.lang === langSetting));
    button.addEventListener("click", () => {
      setLanguageSetting(button.dataset.lang);
      location.reload();
    });
  }
  const hourSetting = getHourCycle();
  for (const button of document.querySelectorAll("#hours-picker button")) {
    button.setAttribute("aria-pressed", String(button.dataset.hours === hourSetting));
    button.addEventListener("click", () => {
      setHourCycle(button.dataset.hours);
      location.reload();
    });
  }
  document.addEventListener("click", (event) => {
    if (displayMenu.open && !displayMenu.contains(event.target)) displayMenu.open = false;
  });
  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && displayMenu.open) {
      displayMenu.open = false;
      displayMenu.querySelector("summary")?.focus();
    }
  });
}
