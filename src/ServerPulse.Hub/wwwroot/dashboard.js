import { createOperations } from "./operations.js";
import { startAccess, sessionStillValid, isAdminSession, openAlertLevels } from "./access.js";
import { getPref, setPref } from "./prefs.js";
import { startPing } from "./ping.js";
import "./ui.js";

const historyWindowMs = 60 * 60 * 1000;
const gapMs = 15 * 1000;
const roleStaleMs = 60 * 1000;
// Replaced by the Hub's Hub:Alerts values in each snapshot; these match the Hub defaults until it arrives.
let thresholds = { cpuPercent: 85, memoryPercent: 90, drivePercent: 85 };
const thresholdKeys = { cpu: "cpuPercent", memory: "memoryPercent", disk: "drivePercent" };

const nodes = new Map();
const history = new Map();
const cards = new Map();
const deviceChoices = new Map(Object.entries(getPref("devices", {})));
let selectedHostname = null;
let view = "overview";
let lastOpenedHost = null;
let pendingScroll = null;
let overviewScroll = 0;
const rangeMs = { "1h": 60 * 60 * 1000, "24h": 24 * 60 * 60 * 1000, "7d": 7 * 24 * 60 * 60 * 1000, "30d": 30 * 24 * 60 * 60 * 1000 };
let range = Object.hasOwn(rangeMs, getPref("range")) ? getPref("range") : "1h";
let seriesMode = ["both", "avg", "max"].includes(getPref("seriesMode")) ? getPref("seriesMode") : "both";
let memoryUnit = getPref("memoryUnit") === "gb" ? "gb" : "percent";
let memoryTotalGb = null;
let ping = null;
let newestVersion = null;   // the newer of this Hub and the latest published release; Agents below it get an "Update" badge
let chartStartTime;
let chartStartTick;
let pendingRender = false;
let chartsNeedRender = true;
let lastRoleInputs;

const byId = (id) => document.getElementById(id);
const timeShort = new Intl.DateTimeFormat(undefined, { hour: "2-digit", minute: "2-digit" });
const timeLong = new Intl.DateTimeFormat(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit" });
const dayOnly = new Intl.DateTimeFormat(undefined, { month: "short", day: "numeric" });
const dateAndTime = new Intl.DateTimeFormat(undefined, { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", second: "2-digit" });
const decimal = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const precise = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });
const integer = new Intl.NumberFormat();

const roleNames = new Map([["hyperv", "Hyper-V host"], ["sql", "SQL Server"], ["fileserver", "File server"]]);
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
const throughput = (value) => numberWith(value, " MB/s", precise);
const count = (value) => numberWith(value, "", integer);

function localTimestamp(value) {
  const date = new Date(value);
  const sameDay = date.toDateString() === new Date(hubNow()).toDateString();
  return (sameDay ? timeLong : dateAndTime).format(date);
}

function uptime(seconds) {
  if (!Number.isFinite(seconds)) return "Uptime unavailable";
  const days = Math.floor(seconds / 86400);
  const hours = Math.floor(seconds / 3600) % 24;
  const minutes = Math.floor(seconds / 60) % 60;
  if (days) return `Up ${days}d ${hours}h`;
  if (hours) return `Up ${hours}h ${minutes}m`;
  return `Up ${minutes}m`;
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
  const label = { ONLINE: "Online", OFFLINE: "Offline", unknown: "Unknown" }[status] ?? status.replace(/Pending$/, " pending");
  const dot = element("span", "status-dot");
  dot.setAttribute("aria-hidden", "true");
  badge.replaceChildren(dot, document.createTextNode(label));
}

function lastSeen(node) {
  return node.lastSeenUtc ? `Last seen ${localTimestamp(node.lastSeenUtc)}` : "Awaiting first report";
}

// The address decides what is shown: "#/" is the overview, "#/node/<name>" one computer. Back and forward work as in any site.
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
  if (host) {
    if (view === "overview") overviewScroll = window.scrollY;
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

// A display name set by an administrator wins, then the full computer name, then what Windows reports (15 characters at most).
const labelOf = (node) => node.displayName || node.fullName || node.hostname;

const virtualAdapter = /vethernet|vswitch|default switch|virtual|loopback|bluetooth|vmware|vpn|tap|wsl|hyper-v|pseudo/i;
const cardBars = [["cpu", "CPU"], ["memory", "RAM"], ["disk", "Disk"], ["gpu", "GPU"], ["temp", "Temp"]];

function makeCard(hostname) {
  const card = byId("node-card-template").content.firstElementChild.cloneNode(true);
  card.querySelector(".hostname").textContent = hostname;
  card.querySelector(".card-open").addEventListener("click", () => selectNode(hostname));
  const bell = card.querySelector(".card-bell");
  bell.addEventListener("click", () => openAlertLevels(hostname));
  const bars = card.querySelector(".card-bars");
  for (const [metric, label] of cardBars) {
    const row = element("span", "card-bar");
    row.dataset.metric = metric;
    const track = element("span", "bar-track");
    track.setAttribute("aria-hidden", "true");
    track.append(element("span"));
    row.append(element("span", "bar-label", label), track, element("span", "bar-value", "—"));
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
  byId("overview-tools").hidden = nodes.size < 3 && !nodeFilter;
  byId("filter-status").textContent = nodeFilter ? `${shown} of ${nodes.size} shown` : "";
}

function applyNodeLayout() {
  byId("node-cards").dataset.layout = nodeLayout;
  const toggle = byId("layout-toggle");
  toggle.textContent = nodeLayout === "list" ? "Card view" : "List view";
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
  if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === "k" && view === "overview" && !byId("overview-tools").hidden) {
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
    h.textContent = "Other";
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
  const diskValues = (latest?.disks ?? []).map((disk) => disk.usedPercent).filter(Number.isFinite);
  const gpuValue = (latest?.gpus ?? []).reduce((best, gpu) => (Number.isFinite(gpu.usagePercent) && gpu.usagePercent > best ? gpu.usagePercent : best), Number.NaN);
  const readings = {
    cpu: [latest?.cpu.usagePercent, levels.cpuPercent],
    memory: [latest?.memory.usedPercent, levels.memoryPercent],
    disk: [diskValues.length ? Math.max(...diskValues) : null, levels.drivePercent],
    gpu: [latest?.gpus?.length ? (Number.isFinite(gpuValue) ? gpuValue : 0) : null, 90],
    temp: [hottestTemperature(latest)?.celsius ?? null, hottestTemperature(latest)?.hot ?? 85]
  };
  for (const [metric, [value, limit]] of Object.entries(readings)) {
    const row = card.querySelector(`.card-bar[data-metric="${metric}"]`);
    row.hidden = (metric === "gpu" || metric === "temp") && value === null;
    const level = barLevel(value, limit);
    row.dataset.level = level;
    const text = row.querySelector(".bar-value");
    text.textContent = metric === "temp" ? numberWith(value, " °C") : percent(value);
    if (level === "over") text.append(element("span", "visually-hidden", metric === "temp" ? ` (above ${limit} °C)` : ` (above ${limit}%)`));
    row.querySelector(".bar-track > span").style.width = `${Math.min(100, Math.max(0, value ?? 0))}%`;
  }

  const facts = [];
  const net = networkTotals(latest);
  if (net) facts.push(`↓ ${precise.format(net.down)} ↑ ${precise.format(net.up)} MB/s`);
  if (latest && Number.isFinite(latest.uptimeSeconds)) facts.push(uptime(latest.uptimeSeconds));
  if (latest?.system?.battery && Number.isFinite(latest.system.battery.percent)) facts.push(`Battery ${percent(latest.system.battery.percent)}${latest.system.battery.charging ? " charging" : ""}`);
  if (latest?.system?.agentVersion) facts.push(`v${latest.system.agentVersion}`);
  card.querySelector(".card-facts").textContent = facts.join(" · ");
  const outdated = agentOutdated(latest);
  const badge = card.querySelector(".update-badge");
  badge.hidden = !outdated;
  if (outdated) badge.title = `This Agent runs ${latest.system.agentVersion}; ${newestVersion} is available`;

  const bell = card.querySelector(".card-bell");
  bell.hidden = !isAdminSession();
  bell.setAttribute("aria-label", `Alert levels for ${labelOf(node)}`);
  bell.title = "Alert levels";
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
    panel.append(element("p", "empty-message", node.latest ? "Collection disabled." : "Awaiting a report."));
    return panel;
  }

  const status = {
    warmingUp: "Collecting first readings…",
    ok: "Sampled",
    partial: "Some readings unavailable",
    unavailable: "Collection unavailable"
  }[module.status];
  const stale = module.sampledAtUtc && hubNow() - Date.parse(module.sampledAtUtc) > roleStaleMs;
  const time = module.sampledAtUtc ? localTimestamp(module.sampledAtUtc) : null;
  const meta = element("p", "side-meta", [status, time, stale ? "Stale" : null].filter(Boolean).join(" · "));
  meta.dataset.warning = String(Boolean(stale) || module.status === "unavailable" || module.status === "partial");
  panel.append(meta);
  return panel;
}

const rolePanels = {
  hyperV(module, node) {
    const panel = modulePanel("Hyper-V virtual machines", module, node);
    if (module?.vms?.length) {
      const rows = module.vms.map((vm) => [
        [vm.name], [vm.state, vm.state === "Running" ? "vm-running" : vm.state === "Off" ? "vm-off" : null],
        [gigabytes(vm.assignedRamGb), "number"], [percent(vm.cpuPercent), "number"]
      ]);
      panel.append(table([["VM"], ["State"], ["Assigned", "number"], ["CPU", "number"]], rows));
    } else if (module?.vms) {
      panel.append(element("p", "empty-message", "No virtual machines found."));
    }
    return panel;
  },
  sql(module, node) {
    const panel = modulePanel("SQL Server", module, node);
    if (module) {
      panel.append(statistics([
        ["Instance", module.instanceName],
        ["User connections", count(module.userConnections)],
        ["Total server memory", numberWith(module.totalServerMemoryKb, " KB", integer)],
        ["Buffer cache hit ratio", percent(module.bufferCacheHitRatioPercent)]
      ]));
    }
    return panel;
  },
  fileServer(module, node) {
    const panel = modulePanel("File server", module, node);
    if (module) panel.append(statistics([["Active SMB sessions", count(module.smbSessions)]]));
    if (node.latest?.disks?.length) {
      panel.append(element("h4", "disk-title", "Drive capacity"));
      const rows = node.latest.disks.map((disk) => [
        [disk.drive], [gigabytes(disk.freeGb), "number"], [gigabytes(disk.totalGb), "number"],
        [percent(disk.usedPercent), disk.usedPercent > thresholds.drivePercent ? "number drive-warning" : "number"]
      ]);
      panel.append(table([["Drive"], ["Free", "number"], ["Total", "number"], ["Used", "number"]], rows));
    } else if (node.latest) {
      panel.append(element("p", "empty-message", "Drive capacity unavailable."));
    }
    return panel;
  }
};

function thermalPanel(thermal, node) {
  const panel = modulePanel("Windows thermal zones", thermal, node);
  const reasons = { none: "Clear", thermal: "Thermal", electrical: "Electrical" };
  if (thermal.zones?.length) {
    const rows = thermal.zones.map((zone) => [
      [zone.name], [numberWith(zone.temperatureCelsius, " °C"), "number"],
      [percent(zone.passiveLimitPercent), "number"],
      [reasons[zone.throttleReason] ?? "—", zone.throttleReason === "thermal" ? "drive-warning" : null]
    ]);
    panel.append(table([["Zone"], ["Temp", "number"], ["Passive limit", "number"], ["Limiting"]], rows));
  }
  return panel;
}

const diagnosticReasons = {
  warmingUp: "Collecting first readings",
  providerMissing: "Provider or counter unavailable",
  accessDenied: "Access denied",
  readFailed: "Read failed"
};

function diagnosticsPanel(diagnostics) {
  const panel = element("section", "panel side-panel");
  // Readings that could not be taken; folded away because they explain gaps rather than show data.
  const details = element("details", "diagnostics-details");
  details.append(element("summary", null, `Collector diagnostics · ${count(diagnostics.length)} ${diagnostics.length === 1 ? "reading" : "readings"} unavailable`));
  const list = element("ul", "diagnostics-list");
  for (const diagnostic of diagnostics) {
    const row = element("li");
    const metric = diagnostic.metric.replace(/([a-z])([A-Z])/g, "$1 $2").replaceAll(".", " · ");
    const name = diagnostic.subject ? `${metric} · ${diagnostic.subject}` : metric;
    const reason = diagnosticReasons[diagnostic.reason] ?? "Reading unavailable";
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
    services.replaceChildren(element("p", "empty-message", "Awaiting a report."));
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
  bar.dataset.warning = String(value > limit);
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

function healthBadge(health) {
  const badge = element("span", "badge", health ?? "Unknown");
  badge.dataset.status = { Healthy: "ONLINE", Warning: "Paused", Unhealthy: "Stopped" }[health] ?? "unknown";
  return badge;
}

function drivesPanel(latest) {
  const panel = element("section", "panel side-panel wide-panel");
  panel.append(element("h3", null, "Drives"));
  const rows = latest.disks.map((disk) => [
    [disk.drive],
    ["", "used-cell"],
    [gigabytes(disk.freeGb), "number"], [gigabytes(disk.totalGb), "number"],
    [throughput(disk.readMbPerSecond), "number"], [throughput(disk.writeMbPerSecond), "number"]
  ]);
  const grid = table([["Drive"], ["Used"], ["Free", "number"], ["Total", "number"], ["Read", "number"], ["Write", "number"]], rows);
  // A bar beside the percentage keeps the "how full" reading quick to scan.
  [...grid.querySelectorAll("tbody tr")].forEach((row, index) => {
    const disk = latest.disks[index];
    const inner = element("div", "used-line");
    const text = element("span", disk.usedPercent > thresholds.drivePercent ? "metric-high" : null, percent(disk.usedPercent));
    inner.append(usageBar(disk.usedPercent, thresholds.drivePercent), text);
    row.cells[1].append(inner);
  });
  panel.append(grid);
  return panel;
}

function physicalDrivesPanel(physical) {
  const panel = element("section", "panel side-panel wide-panel");
  panel.append(element("h3", null, "Physical drives (S.M.A.R.T.)"));
  const hot = (disk) => (disk.temperatureCelsius >= 60 ? " metric-high" : "");
  const worn = (disk) => (disk.wearPercent >= 80 ? " metric-high" : "");
  const rows = physical.map((disk) => [
    [disk.name],
    [[disk.mediaType, disk.interface].filter(Boolean).join(" · ") || "—"],
    [Number.isFinite(disk.sizeGb) ? gigabytes(disk.sizeGb) : "—", "number"],
    [disk.health ?? "Unknown", "health"],
    [Number.isFinite(disk.temperatureCelsius) ? `${decimal.format(disk.temperatureCelsius)} °C` : "—", `number${hot(disk)}`],
    [Number.isFinite(disk.powerOnHours) ? `${count(disk.powerOnHours)} h` : "—", "number"],
    [Number.isFinite(disk.startStopCycles) ? count(disk.startStopCycles) : "—", "number"],
    [Number.isFinite(disk.wearPercent) ? percent(disk.wearPercent) : "—", `number${worn(disk)}`],
    [disk.readErrors || disk.writeErrors ? `${count(disk.readErrors ?? 0)} / ${count(disk.writeErrors ?? 0)}` : "0", `number${disk.readErrors || disk.writeErrors ? " metric-high" : ""}`]
  ]);
  const grid = table([["Drive"], ["Type"], ["Size", "number"], ["Health"], ["Temp", "number"], ["Powered on", "number"], ["Start/stop", "number"], ["Wear", "number"], ["Errors r/w", "number"]], rows);
  [...grid.querySelectorAll("tbody tr")].forEach((row, index) => {
    row.cells[3].replaceChildren(healthBadge(physical[index].health));
    if (physical[index].firmware) row.cells[0].append(element("span", "quiet-detail muted", `Firmware ${physical[index].firmware}`));
  });
  panel.append(grid);
  if (!physical.some((disk) => Number.isFinite(disk.temperatureCelsius) || Number.isFinite(disk.powerOnHours))) {
    panel.append(element("p", "empty-message", "Temperature, hours and wear are hidden from non-administrators by Windows: run the Agent service as LocalSystem (the default) to see them."));
  }
  return panel;
}

function gpuPanel(gpus) {
  const panel = element("section", "panel side-panel");
  panel.append(element("h3", null, "Graphics"));
  for (const gpu of gpus) {
    const memory = Number.isFinite(gpu.memoryUsedGb) ? `${gigabytes(gpu.memoryUsedGb)}${Number.isFinite(gpu.memoryTotalGb) ? ` / ${gigabytes(gpu.memoryTotalGb)}` : ""} memory` : null;
    const busy = (gpu.engines ?? []).filter((engine) => engine.usagePercent >= 1).sort((a, b) => b.usagePercent - a.usagePercent).slice(0, 4)
      .map((engine) => `${engine.type} ${percent(engine.usagePercent)}`).join(" · ");
    const power = [Number.isFinite(gpu.powerWatts) ? `${decimal.format(gpu.powerWatts)} W` : null, Number.isFinite(gpu.fanPercent) ? `fan ${percent(gpu.fanPercent)}` : null,
      Number.isFinite(gpu.coreClockMhz) ? `${count(gpu.coreClockMhz)} MHz` : null].filter(Boolean).join(" · ");
    panel.append(hardwareRow(gpu.name, percent(gpu.usagePercent), usageBar(gpu.usagePercent, 90), [memory, busy, power]));
  }
  return panel;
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

function hottestTemperature(latest) {
  return temperaturesOf(latest).reduce((best, entry) => (!best || entry.celsius > best.celsius ? entry : best), null);
}

function temperaturesPanel(latest) {
  const rows = temperaturesOf(latest);
  if (!rows.length) {
    const panel = element("section", "panel side-panel");
    panel.append(element("h3", null, "Temperatures"));
    panel.append(element("p", "empty-message", "No sensor reports a temperature. The CPU temperature needs the PawnIO driver (tick \"Install PawnIO\" when you run the Agent setup again) and the Agent service running as LocalSystem; drive temperatures need LocalSystem too."));
    return panel;
  }
  // A table like Drives, so any number of sensors lines up instead of making a tall, ragged card.
  const panel = element("section", "panel side-panel wide-panel");
  panel.append(element("h3", null, "Temperatures"));
  panel.append(table([["Sensor"], ["Type"], ["Temperature", "number"]], rows.map((entry) => [
    [entry.name], [entry.kind], [`${decimal.format(entry.celsius)} °C`, `number${entry.celsius >= entry.hot ? " metric-high" : ""}`]
  ])));
  return panel;
}

function renderHardware(node) {
  const latest = node.latest;
  const key = `${node.hostname}|${latest?.sampledAtUtc}|${thresholds.drivePercent}`;
  if (key === lastHardwareKey) return;
  lastHardwareKey = key;
  const panels = [];
  // Full-width tables first, then the small cards side by side.
  if (latest?.disks?.length) panels.push(drivesPanel(latest));
  if (latest) panels.push(temperaturesPanel(latest));
  if (latest?.physicalDisks?.length) panels.push(physicalDrivesPanel(latest.physicalDisks));
  if (latest?.gpus?.length) panels.push(gpuPanel(latest.gpus));
  if (latest?.extras) {
    const panel = element("section", "panel side-panel");
    panel.append(element("h3", null, "System"));
    panel.append(statistics([
      latest.extras.cpuModel ? ["Processor", latest.extras.cpuModel] : null,
      Number.isFinite(latest.extras.pageFileUsedPercent) ? ["Page file in use", percent(latest.extras.pageFileUsedPercent)] : null,
      Number.isFinite(latest.extras.processorQueueLength) ? ["Processor queue", count(latest.extras.processorQueueLength)] : null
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
const tempSelect = byId("temp-select");
function saveDeviceSelection() {
  deviceChoices.set(selectedHostname, { disk: diskSelect.value, network: networkSelect.value, gpu: gpuSelect.value, temp: tempSelect.value });
  setPref("devices", Object.fromEntries(deviceChoices));
  queueRender(true);
}
diskSelect.addEventListener("change", saveDeviceSelection);
networkSelect.addEventListener("change", saveDeviceSelection);
gpuSelect.addEventListener("change", saveDeviceSelection);
tempSelect.addEventListener("change", saveDeviceSelection);

// One line of the numbers that matter most, so they are visible without scrolling to each chart.
function renderSummary(latest) {
  const strip = byId("detail-summary");
  if (!latest) {
    strip.replaceChildren();
    return;
  }
  const items = [
    ["CPU", percent(latest.cpu.usagePercent), latest.cpu.usagePercent > thresholds.cpuPercent],
    ["Memory", percent(latest.memory.usedPercent), latest.memory.usedPercent > thresholds.memoryPercent]
  ];
  const gpu = (latest.gpus ?? []).reduce((best, entry) => (!best || (entry.usagePercent ?? 0) > (best.usagePercent ?? 0) ? entry : best), null);
  if (gpu) items.push(["GPU", percent(gpu.usagePercent), false]);
  const battery = latest.system?.battery;
  if (battery && Number.isFinite(battery.percent)) items.push([battery.charging ? "Battery · charging" : battery.onAcPower ? "Battery · on AC" : "Battery", percent(battery.percent), battery.percent < 20 && !battery.charging && !battery.onAcPower]);
  const hottest = hottestTemperature(latest);
  if (hottest) items.push([`Hottest · ${hottest.kind}`, `${decimal.format(hottest.celsius)} °C`, hottest.celsius >= hottest.hot]);
  const fullest = (latest.disks ?? []).reduce((best, entry) => (!best || entry.usedPercent > best.usedPercent ? entry : best), null);
  if (fullest) items.push([`Fullest drive · ${fullest.drive}`, percent(fullest.usedPercent), fullest.usedPercent > thresholds.drivePercent]);
  const busiest = (latest.disks ?? []).reduce((best, entry) => {
    const total = (entry.readMbPerSecond ?? 0) + (entry.writeMbPerSecond ?? 0);
    return !best || total > best.total ? { drive: entry.drive, total } : best;
  }, null);
  if (busiest) items.push([`Busiest drive · ${busiest.drive}`, throughput(busiest.total), false]);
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
  byId("detail-meta").textContent = latest ? [
    latest.system?.ipAddresses?.join(", "), latest.osVersion, latest.extras?.cpuModel,
    Number.isFinite(latest.memory?.totalGb) ? `${gigabytes(latest.memory.totalGb)} RAM` : null,
    uptime(latest.uptimeSeconds), latest.system?.agentVersion ? `Agent ${latest.system.agentVersion}${agentOutdated(latest) ? " (update available)" : ""}` : null,
    lastSeen(node)].filter(Boolean).join(" · ") : lastSeen(node);
  byId("detail-name").title = node.fullName && node.fullName !== node.hostname ? `${node.fullName} (reports as ${node.hostname})` : node.hostname;
  const roles = rolesFor(node);
  const points = history.get(node.hostname) ?? [];
  if (!operations.updateNode(node, roles, chartsNeedRender, points)) return;
  renderRoles(node, roles);
  renderHardware(node);

  const saved = deviceChoices.get(node.hostname);
  const disk = setDeviceOptions(diskSelect, availableDevices(latest?.disks, points, "disks", "drive", "drive"), saved?.disk, "No drives");
  const network = setDeviceOptions(networkSelect, availableDevices(latest?.network, points, "network", "id", "name"), saved?.network, "No interfaces");
  const hasGpu = Boolean(latest?.gpus?.length) || points.some((point) => point.gpus?.length);
  byId("gpu-panel").hidden = !hasGpu;
  const gpu = hasGpu ? setDeviceOptions(gpuSelect, availableDevices(latest?.gpus, points, "gpus", "id", "name"), saved?.gpu, "No GPU") : "";
  const sensors = new Map(temperaturesOf(latest).map((entry) => [entry.id, `${entry.name} (${entry.kind})`]));
  for (let index = points.length - 1; index >= 0; index--) {
    for (const entry of points[index].temperatures ?? []) if (!sensors.has(entry.id)) sensors.set(entry.id, `${entry.name} (${entry.kind})`);
  }
  byId("temp-panel").hidden = sensors.size === 0;
  const temp = sensors.size ? setDeviceOptions(tempSelect, sensors, saved?.temp, "No sensors") : "";
  const currentTemp = temperaturesOf(latest).find((entry) => entry.id === temp);
  byId("temp-now").textContent = currentTemp ? `${decimal.format(currentTemp.celsius)} °C` : "—";
  renderSummary(latest);
  const currentGpu = latest?.gpus?.find((entry) => entry.id === gpu);
  byId("gpu-use").textContent = percent(currentGpu?.usagePercent);
  byId("gpu-memory").textContent = Number.isFinite(currentGpu?.memoryUsedGb)
    ? `${gigabytes(currentGpu.memoryUsedGb)}${Number.isFinite(currentGpu.memoryTotalGb) ? ` / ${gigabytes(currentGpu.memoryTotalGb)}` : ""}` : "—";
  memoryTotalGb = latest?.memory?.totalGb ?? memoryTotalGb;
  const currentDisk = latest?.disks?.find((sample) => sample.drive === disk);
  const currentNetwork = latest?.network?.find((sample) => sample.id === network);
  elementReading("cpu-reading", percent(latest?.cpu.usagePercent), latest?.cpu.logicalCoreCount ? `${count(latest.cpu.logicalCoreCount)} logical cores` : null);
  byId("cpu-reading").dataset.warning = String(latest?.cpu.usagePercent > thresholds.cpuPercent);
  elementReading("memory-reading", percent(latest?.memory.usedPercent), Number.isFinite(latest?.memory.usedGb) ? `${gigabytes(latest.memory.usedGb)} / ${gigabytes(latest.memory.totalGb)}` : null);
  byId("disk-read").textContent = throughput(currentDisk?.readMbPerSecond);
  byId("disk-write").textContent = throughput(currentDisk?.writeMbPerSecond);
  byId("network-download").textContent = throughput(currentNetwork?.downloadMbPerSecond);
  byId("network-upload").textContent = throughput(currentNetwork?.uploadMbPerSecond);
  if (chartsNeedRender) renderCharts(points, disk, network, gpu, temp);
}

function queueRender(renderChartsToo) {
  chartsNeedRender ||= renderChartsToo;
  if (pendingRender) return;
  pendingRender = true;
  requestAnimationFrame(() => {
    pendingRender = false;
    const online = [...nodes.values()].filter((node) => node.status === "ONLINE").length;
    byId("node-summary").textContent = nodes.size ? `${online} online · ${nodes.size - online} offline` : "";
    const ordered = sortedNodes();
    for (const node of ordered) renderCard(node);
    layoutNodeCards(ordered);
    applyNodeFilter();
    const showDetail = view === "node";
    byId("overview-view").hidden = showDetail;
    const selected = showDetail ? nodes.get(selectedHostname) : null;
    if (selected) renderDetail(selected);
    else byId("node-detail").hidden = true;
    // A link to a computer that does not exist (any more) falls back to the overview.
    if (showDetail && nodes.size && !selected) location.replace("#/");
    document.title = selected ? `${labelOf(selected)} · ServerPulse` : "ServerPulse";
    chartsNeedRender = false;
    if (pendingScroll !== null) {
      window.scrollTo(0, pendingScroll);
      if (!showDetail && lastOpenedHost) cards.get(lastOpenedHost)?.querySelector(".card-open").focus({ preventScroll: true });
      pendingScroll = null;
    }
  });
}

const chartSpecs = [
  { id: "cpu", percent: true, series: [{ label: "CPU", color: "--cpu", key: () => "cpu", read: (point) => point.cpuUsagePercent }] },
  { id: "memory", percent: true, series: [{ label: "Memory", color: "--memory", key: () => "mem", read: (point) => point.memoryUsedPercent }] },
  { id: "disk", series: [
    { label: "Read", color: "--disk-read", key: (disk) => `disk:${disk}:read`, read: (point, disk) => point.disks?.find((entry) => entry.drive === disk)?.readMbPerSecond },
    { label: "Write", color: "--disk-write", key: (disk) => `disk:${disk}:write`, read: (point, disk) => point.disks?.find((entry) => entry.drive === disk)?.writeMbPerSecond }
  ] },
  { id: "gpu", percent: true, series: [
    { label: "Usage", color: "--gpu", key: (gpu) => `gpu:${gpu}:use`, read: (point, gpu) => point.gpus?.find((entry) => entry.id === gpu)?.usagePercent },
    { label: "Memory", color: "--gpu-memory", key: (gpu) => `gpu:${gpu}:mem`, read: (point, gpu) => point.gpus?.find((entry) => entry.id === gpu)?.memoryUsedPercent }
  ] },
  { id: "temp", suggestedMax: 60, formatValue: (value) => numberWith(value, " °C"), series: [
    { label: "Temperature", color: "--temp", key: (sensor) => `temp:${sensor}`, read: (point, sensor) => point.temperatures?.find((entry) => entry.id === sensor)?.celsius }
  ] },
  { id: "network", series: [
    { label: "Download", color: "--network-download", key: (nic) => `net:${nic}:down`, read: (point, nic) => point.network?.find((entry) => entry.id === nic)?.downloadMbPerSecond },
    { label: "Upload", color: "--network-upload", key: (nic) => `net:${nic}:up`, read: (point, nic) => point.network?.find((entry) => entry.id === nic)?.uploadMbPerSecond }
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
    // The top edge is the exact installed memory (34.13 GB); labelling it would sit on top of the 30 GB label.
    const total = memoryTotalGb;
    return { factor: total / 100, max: total, tick: (value) => (Math.abs(value - total) < 1e-6 ? "" : `${decimal.format(value)} GB`), tip: (value) => gigabytes(value) };
  }
  if (spec.percent) return { factor: 1, max: 100, tick: (value) => `${value}%`, tip: percent };
  return { factor: 1, max: undefined, tick: (value) => precise.format(value), tip: spec.formatValue ?? throughput };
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
  const longRange = range !== "1h";
  spec.series.forEach((_, index) => {
    const average = spec.chart.data.datasets[index];
    const peak = spec.chart.data.datasets[spec.series.length + index];
    average.hidden = longRange && seriesMode === "max";
    peak.hidden = !longRange || seriesMode === "avg";
    const solid = longRange && seriesMode === "max";
    peak.borderDash = solid ? [] : [4, 3];
    peak.borderWidth = solid ? 2 : 1;
  });
}

function chartColors() {
  const theme = getComputedStyle(document.documentElement);
  const read = (name) => theme.getPropertyValue(name).trim();
  return { text: read("--quiet"), grid: read("--chart-grid"), read };
}

// Chart.js keeps resolved colors, so a theme change repaints every chart that exists.
function applyChartTheme(chart, spec) {
  const { text, grid, read } = chartColors();
  chart.options.color = text;
  for (const axis of Object.values(chart.options.scales)) {
    axis.grid.color = grid;
    axis.ticks.color = text;
  }
  spec.series.forEach(({ color }, index) => {
    chart.data.datasets[index].borderColor = read(color);
    chart.data.datasets[index].backgroundColor = tint(read(color), spec.series.length === 1 ? 0.14 : 0.07);
    chart.data.datasets[index + spec.series.length].borderColor = read(color);
  });
  chart.update("none");
}

document.addEventListener("themechange", () => {
  for (const [chart, spec] of liveCharts) applyChartTheme(chart, spec);
});

function newChart(spec) {
  const { text, grid, read } = chartColors();
  const formatValue = spec.formatValue ?? (spec.percent ? percent : throughput);
  const chart = new Chart(byId(`${spec.id}-chart`), {
    type: "line",
    data: {
      // The averages come first; the dashed peaks beside them stay empty on the live one-hour view.
      datasets: [
        ...spec.series.map(({ label, color }) => ({
          label,
          data: [],
          borderColor: read(color),
          backgroundColor: tint(read(color), spec.series.length === 1 ? 0.14 : 0.07),
          fill: "origin",
          borderWidth: 2,
          pointRadius: ({ dataset, dataIndex }) => {
            const previous = dataset.data[dataIndex - 1];
            const next = dataset.data[dataIndex + 1];
            return previous?.y == null && next?.y == null ? 2.5 : 0;
          },
          pointHoverRadius: 3,
          spanGaps: false
        })),
        ...spec.series.map(({ label, color }) => ({
          label: `${label} peak`,
          data: [],
          borderColor: read(color),
          borderWidth: 1,
          borderDash: [4, 3],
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
          filter: (item) => item.parsed.y != null && !item.dataset.hidden,
          callbacks: {
            title: (items) => (spec.range ?? "1h") === "1h" ? timeLong.format(items[0].parsed.x) : dateAndTime.format(items[0].parsed.x),
            label: (item) => `${item.dataset.label} ${(spec.currentScale?.tip ?? formatValue)(item.parsed.y)}`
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
        }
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
      throw new Error(response.status === 503 ? "History is not available on this Hub." : body?.error ?? `The Hub answered HTTP ${response.status}.`);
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

function renderCharts(points, disk, network, gpu, temp) {
  if (typeof Chart === "undefined") {
    byId("chart-error").hidden = false;
    return;
  }
  const devices = { disk, network, gpu, temp };
  const status = byId("history-status");
  const specs = chartSpecs.filter((spec) => (spec.id !== "gpu" || gpu) && (spec.id !== "temp" || temp));
  if (range === "1h") {
    status.hidden = true;
    for (const spec of specs) drawChart(spec, points, devices[spec.id]);
    return;
  }

  const keys = ["cpu", "mem"];
  if (disk) keys.push(`disk:${disk}:read`, `disk:${disk}:write`);
  if (network) keys.push(`net:${network}:down`, `net:${network}:up`);
  if (gpu) keys.push(`gpu:${gpu}:use`, `gpu:${gpu}:mem`);
  if (temp) keys.push(`temp:${temp}`);
  loadHistory(selectedHostname, keys);
  const current = historyView.host === selectedHostname && historyView.range === range ? historyView.data : null;
  for (const spec of specs) drawHistoryChart(spec, current, devices[spec.id]);
  let message = "";
  if (historyView.failed) message = current ? `Could not refresh history (${historyView.failed}). Showing the last update.` : historyView.failed;
  else if (!current) message = "Loading history…";
  else if (Object.values(current.series).every((rows) => rows.length === 0)) message = "No history is recorded for this range yet. It builds up while the Hub keeps running.";
  status.textContent = message;
  status.hidden = !message;
}

function setRange(next) {
  if (!Object.hasOwn(rangeMs, next)) return;
  range = next;
  setPref("range", next);
  for (const button of document.querySelectorAll("#range-picker button")) button.setAttribute("aria-pressed", String(button.dataset.range === next));
  byId("series-picker").hidden = next === "1h";
  ping?.redraw();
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

for (const button of document.querySelectorAll("#range-picker button")) {
  button.addEventListener("click", () => setRange(button.dataset.range));
}
setRange(range);

function trimHistory() {
  const oldest = hubNow() - historyWindowMs;
  for (const points of history.values()) {
    let expired = 0;
    while (expired < points.length && Date.parse(points[expired].receivedAtUtc) <= oldest) expired++;
    if (expired) points.splice(0, expired);
  }
}

const operations = createOperations({ selectNode, invalidate: queueRender, now: hubNow, drawChart, setOptions: setDeviceOptions, nodes, liveGap: gapMs });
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
    operations.setSnapshot(data.activeAlerts);
    trimHistory();
    setConnection("live", "Live connection");
    queueRender(true);
  });
  stream.addEventListener("sample", (event) => {
    const { node, point } = JSON.parse(event.data);
    const statusChanged = nodes.get(node.hostname)?.status !== node.status;
    nodes.set(node.hostname, node);
    if (statusChanged) operations.updateAlertReadings(node.hostname);
    const points = history.get(node.hostname) ?? [];
    if (points.at(-1)?.receivedAtUtc === point.receivedAtUtc) points.pop();
    points.push(point);
    history.set(node.hostname, points);
    trimHistory();
    queueRender(node.hostname === selectedHostname);
  });
  stream.addEventListener("status", (event) => {
    const { node } = JSON.parse(event.data);
    const statusChanged = nodes.get(node.hostname)?.status !== node.status;
    nodes.set(node.hostname, node);
    if (statusChanged) operations.updateAlertReadings(node.hostname);
    queueRender(false);
  });
  stream.addEventListener("alert", (event) => operations.handleAlert(JSON.parse(event.data)));
  stream.addEventListener("roster", connect);
  stream.addEventListener("error", async () => {
    setConnection("reconnecting", "Reconnecting…");
    // The browser stops retrying when the Hub refuses the stream, for example after the session expired.
    if (stream.readyState !== EventSource.CLOSED) return;
    if (await sessionStillValid()) setTimeout(connect, 3000);
    else location.reload();
  });
}

const access = await startAccess();
applyRoute();
ping = startPing({ getRange: () => range });
refreshVersions();
setInterval(refreshVersions, 10 * 60 * 1000);
if (!access.locked) connect();

// Hidden tabs skip the redraw; returning to the tab redraws at once.
function refreshView() {
  if (document.hidden) return;
  trimHistory();
  queueRender(true);
}

setInterval(refreshView, 5000);
document.addEventListener("visibilitychange", refreshView);
