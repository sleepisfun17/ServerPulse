import { timeFormat } from "./clock.js";
import { t } from "./i18n.js";
import { syncKeyed } from "./ui.js";
const byId = (id) => document.getElementById(id);

const hourMs = 60 * 60 * 1000;
const slowSampleGapMs = 60 * 1000;
const activeShown = 4;
const dayLabel = timeFormat({ month: "short", day: "numeric" });
const minuteLabel = timeFormat({ hour: "2-digit", minute: "2-digit" });
const offsetLabel = timeFormat({ hour: "2-digit", minute: "2-digit", timeZoneName: "shortOffset" });
const secondLabel = timeFormat({ hour: "2-digit", minute: "2-digit", second: "2-digit" });
const alertTime = timeFormat({ month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
const decimal = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const integer = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });

export const alertTypes = {
  nodeOffline: () => t("alerts.type.nodeOffline"),
  highCpu: () => t("alerts.type.highCpu"),
  highMemory: () => t("alerts.type.highMemory"),
  driveCapacity: () => t("alerts.type.driveCapacity"),
  serviceStopped: () => t("alerts.type.serviceStopped"),
  cpuTemperature: () => t("alerts.type.cpuTemperature"),
  gpuTemperature: () => t("alerts.type.gpuTemperature"),
  driveTemperature: () => t("alerts.type.driveTemperature"),
  driveHealth: () => t("alerts.type.driveHealth"),
  driveWear: () => t("alerts.type.driveWear"),
  pingDown: () => t("alerts.type.pingDown"),
  connectFailing: () => t("alerts.type.connectFailing"),
  connectOccasional: () => t("alerts.type.connectOccasional")
};

// Alerts of the Hub's own network checks name a target instead of a computer. Each type has its panel.
const checkPanels = { pingDown: "ping-panel", connectFailing: "connect-panel", connectOccasional: "connect-panel" };
export const isCheck = (alert) => alert.type in checkPanels;
const causes = {
  localPorts: () => t("connect.cause.localPorts"),
  localNetwork: () => t("connect.cause.localNetwork"),
  internetDown: () => t("connect.cause.internetDown"),
  newConnections: () => t("connect.cause.newConnections"),
  oneTarget: () => t("connect.cause.oneTarget"),
  localLoss: () => t("connect.cause.localLoss"),
  internetLoss: () => t("connect.cause.internetLoss"),
  onlyNew: () => t("connect.cause.onlyNew"),
  unknown: () => t("connect.cause.unknown")
};
const checkDetail = (alert) => [alert.subject, causes[alert.cause]?.()].filter(Boolean).join(" · ");

export function textElement(tag, content, className) {
  const result = document.createElement(tag);
  result.textContent = content;
  if (className) result.className = className;
  return result;
}

function timeElement(value, formatter) {
  const time = textElement("time", formatter.format(new Date(value)));
  time.dateTime = value;
  return time;
}

function numberWith(value, unit) {
  return Number.isFinite(value) ? `${decimal.format(value)}${unit}` : "—";
}

function duration(seconds) {
  if (!Number.isFinite(seconds)) return "—";
  return seconds >= 60 ? t("unit.minutes", { value: decimal.format(seconds / 60) }) : t("unit.seconds", { value: integer.format(seconds) });
}

function alertLabel(alert) {
  const title = alertTypes[alert.type]?.() ?? t("alerts.type.default");
  return alert.subject ? `${title} · ${alert.subject}` : title;
}

export function longDuration(milliseconds) {
  const minutes = Math.max(0, Math.floor(milliseconds / 60000));
  if (minutes < 1) return t("alerts.underMinute");
  if (minutes < 60) return t("unit.minutes", { value: minutes });
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return minutes % 60 ? t("unit.hoursMinutes", { hours, minutes: minutes % 60 }) : t("unit.hours", { hours });
  return hours % 24 ? t("unit.daysHours", { days: Math.floor(hours / 24), hours: hours % 24 }) : t("unit.days", { days: hours / 24 });
}

const percentAlerts = new Set(["highCpu", "highMemory", "driveCapacity", "driveWear"]);

/** What is known about a finished alert: the highest reading, or what a network check found. Entries from before 3.8.0 have no reading. */
export function entryDetail(alert) {
  const value = Number.isFinite(alert.value) ? decimal.format(alert.value) : null;
  if (isCheck(alert)) {
    const share = value === null ? "" : t(alert.type === "connectOccasional" ? "alerts.shareSlow" : "alerts.share", { value });
    return [checkDetail(alert), share].filter(Boolean).join(" · ");
  }
  if (value === null || !Number.isFinite(alert.limit)) return "";
  const unit = percentAlerts.has(alert.type) ? "%" : " °C";
  return t("alerts.reading", { value: value + unit, limit: decimal.format(alert.limit) + unit });
}

// Rows are kept and updated in place, so a live reading never takes the focus away from a button.
export function makeAlertRow(open) {
  const row = document.createElement("li");
  row.className = "alert-row";
  const name = textElement("button", "", "alert-node");
  name.type = "button";
  name.addEventListener("click", () => open(row.alert));
  const what = textElement("span", "", "alert-what");
  what.append(textElement("strong", "", "alert-state"), " ", textElement("span", "", "alert-detail"), " ", textElement("span", t("alerts.expected"), "alert-tag"), textElement("span", "", "alert-note"));
  row.append(name, what, textElement("span", "", "alert-time"));
  return row;
}

export function fillAlertRow(row, alert, name, detail, time) {
  row.alert = alert;
  const button = row.querySelector(".alert-node");
  setText(button, name);
  button.setAttribute("aria-label", isCheck(alert) ? t("alerts.viewCheck", { name }) : t("alerts.viewMetrics", { name }));
  setText(row.querySelector(".alert-state"), isCheck(alert) ? alertTypes[alert.type]() : alertLabel(alert));
  setText(row.querySelector(".alert-detail"), detail);
  setText(row.querySelector(".alert-time"), time);
  row.classList.toggle("expected", Boolean(alert.expected));
  row.querySelector(".alert-tag").hidden = !alert.expected;
  setText(row.querySelector(".alert-note"), alert.note ?? "");
  row.querySelector(".alert-note").hidden = !alert.note;
}

export function setText(element, text) {
  if (element.textContent !== text) element.textContent = text;
}

function compareHours(sort) {
  const key = { peak: "cpuPeakPercent", duration: "cpuAboveThresholdSeconds" }[sort];
  return (first, second) => {
    const age = Date.parse(second.hourStartUtc) - Date.parse(first.hourStartUtc);
    if (!key) return age;
    const left = sort === "duration" && first.cpuObservedSeconds <= 0 ? -1 : first[key] ?? -1;
    const right = sort === "duration" && second.cpuObservedSeconds <= 0 ? -1 : second[key] ?? -1;
    return right - left || age;
  };
}

function addPeak(row, value, unit, atUtc, highlight = false) {
  const cell = row.insertCell();
  cell.className = "number";
  cell.append(textElement("span", numberWith(value, unit), highlight ? "metric-high" : null));
  if (Number.isFinite(value) && atUtc) {
    const time = timeElement(atUtc, secondLabel);
    time.className = "quiet-detail";
    cell.append(time);
  }
  return cell;
}

function hourRow(hour) {
  const row = document.createElement("tr");
  const start = new Date(hour.hourStartUtc);
  const end = new Date(start.getTime() + hourMs);
  const clock = start.getTimezoneOffset() === end.getTimezoneOffset() ? minuteLabel : offsetLabel;
  const heading = document.createElement("th");
  heading.scope = "row";
  heading.append(textElement("span", `${clock.format(start)}–${clock.format(end)}`));
  const date = timeElement(hour.hourStartUtc, dayLabel);
  date.className = "quiet-detail";
  heading.append(date);
  if (hour.isPartial) heading.append(textElement("span", t("hourly.inProgress"), "quiet-detail partial-label"));
  row.append(heading);

  const number = (value) => {
    const cell = row.insertCell();
    cell.className = "number";
    cell.textContent = value;
    return cell;
  };
  number(numberWith(hour.cpuAveragePercent, "%"));
  addPeak(row, hour.cpuPeakPercent, "%", hour.cpuPeakAtUtc, hour.cpuPeakPercent > hour.cpuThresholdPercent);
  const above = number(duration(hour.cpuObservedSeconds > 0 ? hour.cpuAboveThresholdSeconds : null));
  if (hour.cpuObservedSeconds > 0) above.append(textElement("span", t("hourly.aboveThreshold", { pct: hour.cpuThresholdPercent }), "quiet-detail"));
  number(numberWith(hour.memoryAveragePercent, "%"));
  addPeak(row, hour.memoryPeakPercent, "%", hour.memoryPeakAtUtc);

  const coverage = number(`CPU ${duration(hour.cpuObservedSeconds)}`);
  coverage.append(textElement("span", `RAM ${duration(hour.memoryObservedSeconds)}`, "quiet-detail"));
  const temperature = addPeak(row, hour.temperaturePeakCelsius, " °C", hour.temperaturePeakAtUtc);
  if (hour.temperaturePeakZone) temperature.append(textElement("span", hour.temperaturePeakZone, "quiet-detail zone-label"));
  const thermal = number(hour.thermalObservedSeconds > 0 ? duration(hour.thermalThrottledSeconds) : t("hourly.unavailable"));
  if (hour.thermalObservedSeconds > 0) {
    thermal.append(textElement("span", t("hourly.observed", { duration: duration(hour.thermalObservedSeconds) }), "quiet-detail"));
  }
  return row;
}

function vmKey(vm) {
  return vm.vmId ? `id:${vm.vmId}` : `name:${vm.name}`;
}

function vmReading(point, key) {
  const matches = point.vms?.filter((vm) => vmKey(vm) === key) ?? [];
  return matches.length === 1 ? matches[0].cpuPercent : null;
}

function vmOptions(points) {
  const options = new Map();
  for (const point of [...points].reverse()) {
    for (const vm of point.vms ?? []) {
      const key = vmKey(vm);
      if (!options.has(key)) options.set(key, vm.name);
    }
  }
  const countByName = new Map();
  for (const name of options.values()) countByName.set(name, (countByName.get(name) ?? 0) + 1);
  for (const [key, name] of options) {
    if (countByName.get(name) > 1) options.set(key, `${name} (${key.startsWith("id:") ? key.slice(3, 11) : "legacy"})`);
  }
  return options;
}

function liveGapMarkers(points, maximumGap) {
  const markers = [];
  for (let index = 1; index < points.length; index++) {
    const previous = Date.parse(points[index - 1].receivedAtUtc);
    const current = Date.parse(points[index].receivedAtUtc);
    if (current - previous > maximumGap) markers.push({ receivedAtUtc: new Date(previous + 1).toISOString() });
  }
  return markers;
}

function markRoleGaps(points, markers) {
  if (points.length < 2 || !markers.length) return points;
  const start = Date.parse(points[0].receivedAtUtc);
  const end = Date.parse(points.at(-1).receivedAtUtc);
  const contained = markers.filter((point) => {
    const time = Date.parse(point.receivedAtUtc);
    return time > start && time < end;
  });
  return contained.length ? [...points, ...contained].sort((a, b) => Date.parse(a.receivedAtUtc) - Date.parse(b.receivedAtUtc)) : points;
}

const roleCharts = [
  { id: "vm-trend", role: "hyperV", percent: true, series: [{ label: t("role.seriesVm"), color: "--cpu", read: vmReading }] },
  { id: "sql-trend", role: "sql", formatValue: (value) => integer.format(value), series: [{ label: t("role.seriesConnections"), color: "--memory", read: (point) => point.userConnections }] },
  { id: "smb-trend", role: "fileServer", formatValue: (value) => integer.format(value), series: [{ label: t("role.seriesSessions"), color: "--network-upload", read: (point) => point.smbSessions }] }
];

import { getPref, setPref } from "./prefs.js";

export function createOperations({ selectNode, showCheck, invalidate, now, drawChart, setOptions, nodes, labelOf, readingOf, isAdmin, mute, unmute, liveGap }) {
  const nameOf = (alert) => alert.type === "connectOccasional" ? t("connect.internet") : (!isCheck(alert) && nodes.has(alert.hostname) ? labelOf(nodes.get(alert.hostname)) : alert.hostname);
  const hourly = { endpoint: "hourly-peaks", intervalMs: 15000 };
  const roles = { endpoint: "role-history", intervalMs: 60000 };
  const vmChoices = new Map(Object.entries(getPref("vm", {})));
  const liveTab = byId("live-tab");
  const hourlyTab = byId("hourly-tab");
  const sort = byId("hourly-sort");
  const vmSelect = byId("vm-select");
  let currentView = "live";
  let currentNode;
  let alerts = { active: [], muted: [], history: [] };
  let alertsKnown = false;
  let showAllActive = false;
  let lastHours;
  let lastSort;

  const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  byId("hourly-timezone").textContent = t("hourly.timesIn", { zone: timeZone || t("hourly.browserZone") });

  function resetReads() {
    for (const query of [hourly, roles]) {
      query.controller?.abort();
      query.controller = null;
      query.value = null;
      query.failed = false;
      query.started = undefined;
      query.revision = undefined;
    }
  }

  function refresh(query, revision = "") {
    if (query.controller || !currentNode) return;
    const elapsed = performance.now() - (query.started ?? -Infinity);
    if (query.failed ? elapsed < 15000 : query.revision === revision && elapsed < query.intervalMs) return;

    const controller = new AbortController();
    query.controller = controller;
    query.started = performance.now();
    query.revision = revision;
    const timeout = setTimeout(() => controller.abort(), 8000);
    const path = `/api/nodes/${encodeURIComponent(currentNode.hostname)}/${query.endpoint}`;
    fetch(path, { signal: controller.signal, cache: "no-store" }).then((response) => {
      if (!response.ok) throw new Error(`history: HTTP ${response.status}`);
      return response.json();
    }).then((value) => {
      if (query.controller !== controller) return;
      query.value = value;
      query.failed = false;
    }).catch(() => {
      if (query.controller !== controller) return;
      query.failed = true;
    }).finally(() => {
      clearTimeout(timeout);
      if (query.controller !== controller) return;
      query.controller = null;
      invalidate(true);
    });
  }

  function renderHourly() {
    if (lastHours !== hourly.value || lastSort !== sort.value) {
      lastHours = hourly.value;
      lastSort = sort.value;
      const hours = [...(hourly.value?.hours ?? [])].sort(compareHours(lastSort));
      byId("hourly-rows").replaceChildren(...hours.map(hourRow));
      byId("hourly-tablescroll").hidden = !hours.length;
      byId("hourly-coverage-note").hidden = !hours.length;
    }
    byId("hourly-storage-warning").hidden = hourly.value?.storageStatus !== "unavailable";
    const hours = hourly.value?.hours;
    let message = "";
    if (hourly.failed) message = hours?.length ? t("hourly.refreshFailed") : t("hourly.loadFailed");
    else if (!hourly.value) message = t("hourly.loading");
    else if (!hours?.length) message = t("hourly.empty");
    byId("hourly-status").textContent = message;
  }

  function renderRoleHistory(enabledRoles, renderCharts, livePoints) {
    byId("role-trends").hidden = enabledRoles.length === 0;
    if (!enabledRoles.length) return;
    const revision = enabledRoles.map((role) => currentNode.latest?.[role]?.sampledAtUtc ?? role).join("|");
    refresh(roles, revision);
    let message = "";
    if (roles.failed) message = roles.value ? t("role.refreshFailed") : t("role.loadFailed");
    else if (!roles.value) message = t("role.loading");
    else if (typeof Chart === "undefined") message = t("role.chartsFailed");
    byId("role-history-status").textContent = message;

    const start = now() - hourMs;
    const gapMarkers = renderCharts ? liveGapMarkers(livePoints, liveGap) : [];
    for (const spec of roleCharts) {
      const panel = byId(spec.id);
      panel.hidden = !enabledRoles.includes(spec.role);
      if (panel.hidden) continue;
      const points = (roles.value?.[spec.role] ?? []).filter((point) => Date.parse(point.receivedAtUtc) >= start);
      const vm = spec.role === "hyperV" ? setOptions(vmSelect, vmOptions(points), vmChoices.get(currentNode.hostname), t("side.noVms")) : undefined;
      const hasReadings = typeof Chart !== "undefined" && points.some((point) => Number.isFinite(spec.series[0].read(point, vm)));
      panel.querySelector(".plot").hidden = !hasReadings;
      panel.querySelector("[data-trend-empty]").hidden = !roles.value || hasReadings || typeof Chart === "undefined";
      if (hasReadings && renderCharts) drawChart(spec, markRoleGaps(points, gapMarkers), vm, slowSampleGapMs);
    }
  }

  function activate(view) {
    if (view === currentView) return;
    currentView = view;
    const isLive = view === "live";
    for (const [tab, selected] of [[liveTab, isLive], [hourlyTab, !isLive]]) {
      tab.setAttribute("aria-selected", String(selected));
      tab.tabIndex = selected ? 0 : -1;
    }
    byId("live-view").hidden = !isLive;
    byId("hourly-view").hidden = isLive;
    byId("range-picker").hidden = !isLive;
    byId("detail-window").hidden = isLive;
    setPref("tab", view);
    invalidate(true);
  }

  for (const [tab, view] of [[liveTab, "live"], [hourlyTab, "hourly"]]) {
    tab.addEventListener("click", () => activate(view));
    tab.addEventListener("keydown", (event) => {
      const target = { Home: "live", End: "hourly", ArrowLeft: view === "live" ? "hourly" : "live", ArrowRight: view === "live" ? "hourly" : "live" }[event.key];
      if (!target) return;
      event.preventDefault();
      activate(target);
      (target === "live" ? liveTab : hourlyTab).focus();
    });
  }
  const savedSort = getPref("hourlySort");
  if ([...sort.options].some((option) => option.value === savedSort)) sort.value = savedSort;
  sort.addEventListener("change", () => {
    setPref("hourlySort", sort.value);
    renderHourly();
  });
  vmSelect.addEventListener("change", () => {
    vmChoices.set(currentNode.hostname, vmSelect.value);
    setPref("vm", Object.fromEntries(vmChoices));
    invalidate(true);
  });

  const open = (alert) => {
    if (isCheck(alert)) showCheck(checkPanels[alert.type]);
    else if (nodes.has(alert.hostname)) selectNode(alert.hostname);
  };

  function actionRow(label, action) {
    return () => {
      const row = makeAlertRow(open);
      const button = textElement("button", label, "header-button");
      button.type = "button";
      button.addEventListener("click", () => action(row.alert));
      row.append(button);
      return row;
    };
  }

  function askMute(alert) {
    const dialog = byId("mute-dialog");
    byId("mute-name").textContent = `${nameOf(alert)} · ${alertLabel(alert)}`;
    dialog.returnValue = "";
    dialog.addEventListener("close", () => {
      if (dialog.returnValue) mute(alert.id, dialog.returnValue === "clear" ? null : Number(dialog.returnValue));
    }, { once: true });
    dialog.showModal();
  }
  const activeRow = actionRow(t("alerts.mute"), askMute);
  const mutedRow = actionRow(t("alerts.unmute"), (alert) => unmute(alert.id));

  const detailOf = (alert) => {
    if (isCheck(alert)) return checkDetail(alert);
    // The last readings of a computer that stopped reporting say nothing about now.
    if (alert.type !== "nodeOffline" && nodes.get(alert.hostname)?.status === "OFFLINE") return t("alerts.stale");
    return readingOf(alert);
  };

  function renderAlerts() {
    byId("alerts-panel").hidden = !alertsKnown;
    if (!alertsKnown) return;
    const mutedIds = new Set(alerts.muted.map((entry) => entry.id));
    const activeIds = new Set(alerts.active.map((alert) => alert.id));
    const current = alerts.active.filter((alert) => !mutedIds.has(alert.id)).sort((a, b) => Date.parse(b.startedAtUtc) - Date.parse(a.startedAtUtc));
    const admin = isAdmin();

    byId("active-alerts-panel").hidden = current.length === 0;
    setText(byId("active-alerts-title"), t(current.length === 1 ? "alerts.activeOne" : "alerts.activeMany", { count: current.length }));
    syncKeyed(byId("active-alerts"), showAllActive ? current : current.slice(0, activeShown), (alert) => alert.id, activeRow, (row, alert) => {
      fillAlertRow(row, alert, nameOf(alert), detailOf(alert), t("alerts.since", { duration: longDuration(now() - Date.parse(alert.startedAtUtc)) }));
      row.lastElementChild.hidden = !admin;
      row.lastElementChild.setAttribute("aria-label", t("alerts.muteFor", { name: `${nameOf(alert)} · ${alertLabel(alert)}` }));
    });
    const more = byId("active-alerts-more");
    more.hidden = current.length <= activeShown;
    setText(more, showAllActive ? t("alerts.showLess") : t("alerts.showAll", { count: current.length }));

    // The muted list sits with the active alerts, or with the history when nothing else is active.
    const muted = byId("muted-alerts");
    const home = current.length ? byId("active-alerts-panel") : byId("alerts-panel");
    if (muted.parentElement !== home) {
      if (current.length) home.append(muted);
      else byId("alert-history").before(muted);
    }
    muted.hidden = alerts.muted.length === 0;
    setText(byId("muted-alerts-title"), t("alerts.mutedCount", { count: alerts.muted.length }));
    syncKeyed(byId("muted-alert-list"), alerts.muted, (alert) => alert.id, mutedRow, (row, alert) => {
      fillAlertRow(row, alert, nameOf(alert), activeIds.has(alert.id) ? detailOf(alert) : t("alerts.notActive"),
        alert.untilUtc ? t("alerts.mutedUntil", { time: alertTime.format(new Date(alert.untilUtc)) }) : t("alerts.mutedUntilClear"));
      row.lastElementChild.hidden = !admin;
      row.lastElementChild.setAttribute("aria-label", t("alerts.unmuteFor", { name: `${nameOf(alert)} · ${alertLabel(alert)}` }));
    });

    setText(byId("alerts-status"), current.length === 0 ? t("alerts.none") : alerts.history.length === 0 ? t("alerts.noHistory") : "");
    syncKeyed(byId("alert-history"), alerts.history, (alert) => `${alert.id}|${alert.endedAtUtc}`, () => makeAlertRow(open), (row, alert) =>
      fillAlertRow(row, alert, nameOf(alert), entryDetail(alert), t("alerts.lasted", {
        time: alertTime.format(new Date(alert.startedAtUtc)), duration: longDuration(Date.parse(alert.endedAtUtc) - Date.parse(alert.startedAtUtc)) })));
  }

  byId("active-alerts-more").addEventListener("click", () => { showAllActive = !showAllActive; renderAlerts(); });

  if (getPref("tab") === "hourly") activate("hourly");

  return {
    updateNode(node, enabledRoles, renderCharts, livePoints) {
      if (node.hostname !== currentNode?.hostname) resetReads();
      currentNode = node;
      if (currentView === "hourly") {
        refresh(hourly);
        renderHourly();
        return false;
      }
      renderRoleHistory(enabledRoles, renderCharts, livePoints);
      return true;
    },
    setSnapshot(state) {
      resetReads();
      if (state) alerts = state;
      alertsKnown = Boolean(state);
      renderAlerts();
    },
    setAlerts(state) {
      alerts = state;
      renderAlerts();
    },
    announceAlert({ action, alert }) {
      if (alerts.muted.some((entry) => entry.id === alert.id)) return;
      byId("alert-announcement").textContent = `${nameOf(alert)} · ${alertLabel(alert)}${action === "recovered" ? ` · ${t("alerts.recovered")}` : ""}`;
    },
    renderAlerts,
    openAlert: open
  };
}
