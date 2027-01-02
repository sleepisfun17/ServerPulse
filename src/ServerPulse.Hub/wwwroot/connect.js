// "New connections": the Hub opens a new TCP connection to every target and this panel shows how long that took and what failed.
import { getPref, setPref } from "./prefs.js";
import { t } from "./i18n.js";
import { syncKeyed } from "./ui.js";
import { dateAndTime, dayOnly, element, milliseconds, rangeSeconds, timeShort, tint } from "./ping.js";

const byId = (id) => document.getElementById(id);
const reasons = {
  timeout: () => t("connect.reason.timeout"),
  refused: () => t("connect.reason.refused"),
  unreachable: () => t("connect.reason.unreachable"),
  localPorts: () => t("connect.reason.localPorts"),
  other: () => t("connect.reason.other")
};

let states = [];
let selectedId = getPref("connectTarget");
let chart;
let loaded = null;
let loading = "";
let getRange = () => "1h";

const reasonText = (name) => (reasons[name] ?? reasons.other)();
const percent = (value) => `${value > 0 && value < 1 ? "<1" : Math.round(value)}%`;

function badgeOf(state) {
  if (state.up === null) return ["unknown", t("ping.checking")];
  if (state.failing) return ["OFFLINE", t("connect.failing")];
  return state.failures || state.occasional ? ["UNSTABLE", t("connect.unstable")] : ["ONLINE", t("ping.up")];
}

function renderRows() {
  const panel = byId("connect-panel");
  panel.hidden = states.length === 0;
  const toolbar = byId("checks-toolbar");
  if (toolbar) toolbar.hidden = panel.hidden && byId("ping-panel").hidden;
  const bad = states.filter((state) => state.failures > 0 || state.occasional).length;
  byId("connect-summary").textContent = bad ? t("connect.summaryFailing", { bad, total: states.length }) : t("connect.summaryOk", { total: states.length });
  syncKeyed(byId("connect-list"), states, (state) => state.id, createRow, (item, state) => {
    const button = item.firstElementChild;
    button.setAttribute("aria-pressed", String(state.id === selectedId));
    const [status, label] = badgeOf(state);
    const badge = element("span", "badge", label);
    badge.dataset.status = status;
    const name = element("span", "ping-name");
    name.append(element("strong", null, state.name), element("span", "muted quiet-detail", ` · ${state.address}`));
    if (state.failures && state.lastFailure)
      name.append(element("span", "connect-reason", t("connect.lastFailure", { reason: reasonText(state.lastFailure), time: timeShort.format(new Date(state.lastFailureUtc)) })));
    const { minutes, attempts, failed: lost, slow } = state.recent;
    if (lost + slow > 0)
      name.append(element("span", "connect-recent", t("connect.recent", { minutes, failed: lost, slow, total: attempts })));
    const failed = state.failures || lost ? t("connect.failedOf", { failed: state.failures, total: state.attempts }) : t("connect.noFailures");
    button.replaceChildren(badge, name, element("span", "ping-latency", state.up ? milliseconds(state.connectMs) : "—"),
      element("span", "muted quiet-detail ping-loss", state.up === null ? "" : failed));
  });
}

function createRow(id) {
  const item = element("li", "ping-row");
  const button = element("button", "ping-open");
  button.type = "button";
  button.addEventListener("click", () => {
    selectedId = id;
    setPref("connectTarget", id);
    renderRows();
    drawChart();
  });
  item.append(button);
  return item;
}

function colors() {
  const style = getComputedStyle(document.documentElement);
  const read = (name) => style.getPropertyValue(name).trim();
  return { line: read("--network-download"), failed: read("--danger"), text: read("--quiet"), grid: read("--chart-grid"), surface: read("--surface"), border: read("--border-hover"), ink: read("--text") };
}

async function loadHistory(id, range) {
  // The target, the range and the current five minutes: an open page picks up new history without asking every ten seconds.
  const key = `${id}|${range}|${Math.floor(Date.now() / 300000)}`;
  if (loading === key) return;
  loading = key;
  try {
    const response = await fetch(`/api/connect/${encodeURIComponent(id)}/history?range=${range}`, { cache: "no-store" });
    if (response.ok && loading === key) loaded = { id, range, data: await response.json() };
  } catch {
    // The chart stays empty; the rows above still show the live result.
  }
  drawChart();
}

// Seconds between the last two attempts, which follows the interval set on the Hub.
const gapOf = (points) => (points.length > 1 ? points.at(-1).t - points.at(-2).t : 0);

// Every point: time, mean connect time (null when nothing connected), failed share and the reasons seen.
function readPoints(state, range) {
  if (range === "1h")
    return { step: gapOf(state.points), points: state.points.map((point) => ({ x: point.t * 1000, ms: point.ms ?? null, failed: point.failure ? 100 : 0, reasons: point.failure ? [point.failure] : [] })) };
  loadHistory(state.id, range);
  if (loaded?.id !== state.id || loaded.range !== range) return { step: 0, points: [] };
  const series = (name) => loaded.data.series[`connect:${state.id}:${name}`] ?? [];
  const times = new Map(series("ms").map(([seconds, mean]) => [seconds, mean]));
  const seen = Object.keys(reasons).map((name) => [name, new Set(series(name).map(([seconds]) => seconds))]);
  return {
    step: loaded.data.stepSeconds,
    points: series("fail").map(([seconds, mean]) => ({ x: seconds * 1000, ms: times.get(seconds) ?? null, failed: mean,
      reasons: mean > 0 ? seen.filter(([, set]) => set.has(seconds)).map(([name]) => name) : [] }))
  };
}

function createChart() {
  return new Chart(byId("connect-chart"), {
    type: "line",
    data: { datasets: [
      { label: t("connect.time"), data: [], borderWidth: 2, fill: "origin", spanGaps: false, yAxisID: "y", order: 2 },
      // minBarLength keeps a small failure rate visible.
      { type: "bar", label: t("connect.failed"), data: [], yAxisID: "failed", grouped: false, minBarLength: 6, order: 1 }
    ] },
    options: {
      responsive: true, maintainAspectRatio: false, animation: false, parsing: false,
      interaction: { mode: "index", intersect: false },
      plugins: { legend: { display: false }, tooltip: { callbacks: {
        title: (items) => (items.length ? dateAndTime.format(items[0].parsed.x) : ""),
        label: (item) => {
          if (item.datasetIndex === 0) return Number.isFinite(item.parsed.y) ? `${t("connect.time")} ${milliseconds(item.parsed.y)}` : null;
          return `${t("connect.failed")} ${percent(item.parsed.y)}`;
        },
        afterBody: (items) => items.find((item) => item.datasetIndex === 1)?.raw.reasons.map(reasonText) ?? []
      } } },
      scales: {
        x: { type: "linear", offset: false, ticks: { maxTicksLimit: 5, maxRotation: 0, font: { size: 11 } } },
        y: { min: 0, suggestedMax: 20, ticks: { maxTicksLimit: 5, font: { size: 11 }, callback: (value) => `${value} ms` } },
        failed: { position: "right", min: 0, max: 100, grid: { drawOnChartArea: false }, ticks: { stepSize: 50, font: { size: 11 }, callback: (value) => `${value}%` } }
      }
    }
  });
}

function drawChart() {
  const shell = byId("connect-chart-shell");
  const state = states.find((entry) => entry.id === selectedId);
  shell.hidden = !state || typeof Chart === "undefined";
  if (shell.hidden) return;
  const range = getRange();
  const to = Date.now();
  const from = to - rangeSeconds[range] * 1000;
  const { step, points } = readPoints(state, range);
  const { line, failed, text, grid, surface, border, ink } = colors();
  chart ??= createChart();
  const [time, failures] = chart.data.datasets;
  time.data = points.map((point) => ({ x: point.x, y: point.ms }));
  time.borderColor = time.pointBackgroundColor = line;
  time.backgroundColor = tint(line, 0.14);
  // A success between two failures has no line to either side, so it gets a dot.
  time.pointRadius = points.map((point, index) => (point.ms !== null && points[index - 1]?.ms == null && points[index + 1]?.ms == null ? 2 : 0));
  failures.data = points.map((point) => ({ x: point.x, y: point.failed > 0 ? point.failed : null, reasons: point.reasons }));
  failures.backgroundColor = failed;
  failures.barThickness = Math.max(2, Math.floor((chart.chartArea?.width ?? 400) * step * 1000 / (to - from)));
  chart.options.color = text;
  Object.assign(chart.options.plugins.tooltip, {
    backgroundColor: surface, borderColor: border, borderWidth: 1, padding: 10, boxPadding: 4,
    titleColor: ink, bodyColor: ink
  });
  for (const axis of Object.values(chart.options.scales)) {
    axis.grid = { ...axis.grid, color: grid };
    axis.ticks.color = text;
  }
  chart.options.scales.x.min = from;
  chart.options.scales.x.max = to;
  chart.options.scales.x.ticks.callback = (value) => (["7d", "30d"].includes(range) ? dayOnly : timeShort).format(value);
  chart.update("none");
  byId("connect-chart-title").textContent = t("connect.chartOf", { name: state.name });
  const totals = points.filter((point) => point.failed > 0);
  byId("connect-chart").setAttribute("aria-label", totals.length ? t("connect.chartAriaFailures", { name: state.name }) : t("connect.chartAria"));
}

async function refresh() {
  if (document.hidden) return;
  try {
    const response = await fetch("/api/connect", { cache: "no-store" });
    if (!response.ok) return;
    states = await response.json();
    if (!states.some((state) => state.id === selectedId)) selectedId = states[0]?.id ?? null;
    renderRows();
    drawChart();
  } catch {
    // Keep the last result on screen.
  }
}

export function startConnect(options) {
  getRange = options.getRange;
  refresh();
  setInterval(refresh, 10000);
  document.addEventListener("visibilitychange", refresh);
  window.addEventListener("connect-changed", refresh);
  document.addEventListener("themechange", drawChart);
  return { redraw: drawChart };
}
