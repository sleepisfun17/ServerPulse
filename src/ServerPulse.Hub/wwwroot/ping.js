import { timeFormat } from "./clock.js";
// "Network checks": the Hub pings targets the administrator chose (router, NAS, 1.1.1.1) and this panel shows the result.
import { getPref, setPref } from "./prefs.js";
import { t } from "./i18n.js";
import { syncKeyed } from "./ui.js";

const byId = (id) => document.getElementById(id);
export const timeShort = timeFormat({ hour: "2-digit", minute: "2-digit" });
export const dayOnly = timeFormat({ month: "short", day: "numeric" });
export const dateAndTime = timeFormat({ month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
export const rangeSeconds = { "1h": 3600, "24h": 86400, "7d": 7 * 86400, "30d": 30 * 86400 };

let states = [];
let selectedId = getPref("pingTarget");
let chart;
let historyKey = "";
let historyData = null;
let getRange = () => "1h";

export function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

export const milliseconds = (value) => (!Number.isFinite(value) ? "—" : value < 1 ? "<1 ms" : `${value < 10 ? value.toFixed(1) : Math.round(value)} ms`);

function renderRows() {
  const panel = byId("ping-panel");
  panel.hidden = states.length === 0;
  const toolbar = byId("checks-toolbar");
  if (toolbar) toolbar.hidden = panel.hidden && byId("connect-panel").hidden;
  const down = states.filter((state) => state.up === false).length;
  byId("ping-summary").textContent = states.length ? (down ? t("ping.summaryDown", { down, total: states.length }) : t("ping.summaryOk", { total: states.length })) : "";
  const list = byId("ping-list");
  syncKeyed(list, states, (state) => state.id, createRow, (item, state) => {
    const button = item.firstElementChild;
    button.setAttribute("aria-pressed", String(state.id === selectedId));
    const badge = element("span", "badge", state.up === null ? t("ping.checking") : state.up ? t("ping.up") : t("ping.down"));
    badge.dataset.status = state.up === null ? "unknown" : state.up ? "ONLINE" : "OFFLINE";
    const name = element("span", "ping-name");
    name.append(element("strong", null, state.name), element("span", "muted quiet-detail", ` · ${state.address}`));
    const loss = Number.isFinite(state.lossPercent) && state.lossPercent > 0 ? t("ping.loss", { pct: Math.round(state.lossPercent) }) : t("ping.noLoss");
    button.replaceChildren(badge, name, element("span", "ping-latency", state.up === false ? "—" : milliseconds(state.latencyMs)), element("span", "muted quiet-detail ping-loss", state.up === null ? "" : loss));
  });
}

function createRow(id) {
  const item = element("li", "ping-row");
  const button = element("button", "ping-open");
  button.type = "button";
  button.addEventListener("click", () => select(id));
  item.append(button);
  return item;
}

function select(id) {
  selectedId = id;
  setPref("pingTarget", id);
  renderRows();
  drawChart();
}

function colors() {
  const style = getComputedStyle(document.documentElement);
  const read = (name) => style.getPropertyValue(name).trim();
  return { line: read("--network-download"), text: read("--quiet"), grid: read("--chart-grid"), surface: read("--surface"), border: read("--border-hover"), ink: read("--text") };
}

export function tint(color, alpha) {
  const match = /^#([0-9a-f]{6})$/i.exec(color);
  if (!match) return color;
  const value = parseInt(match[1], 16);
  return `rgba(${(value >> 16) & 255}, ${(value >> 8) & 255}, ${value & 255}, ${alpha})`;
}

async function loadHistory(id, range) {
  const key = `${id}|${range}`;
  if (historyKey === key) return;
  historyKey = key;
  historyData = null;
  try {
    const response = await fetch(`/api/ping/${encodeURIComponent(id)}/history?range=${range}`, { cache: "no-store" });
    if (response.ok && historyKey === key) historyData = await response.json();
  } catch {
    // The chart stays empty; the rows above still show the live result.
  }
  drawChart();
}

function drawChart() {
  const shell = byId("ping-chart-shell");
  const state = states.find((entry) => entry.id === selectedId);
  shell.hidden = !state || typeof Chart === "undefined";
  if (shell.hidden) return;
  const range = getRange();
  const now = Date.now() / 1000;
  const from = now - rangeSeconds[range];
  let points;
  if (range === "1h") {
    points = state.points.map((point) => ({ x: point.t * 1000, y: point.ms ?? null }));
  } else {
    loadHistory(state.id, range);
    const rows = historyData?.series?.[`ping:${state.id}:ms`] ?? [];
    points = rows.map(([seconds, mean]) => ({ x: seconds * 1000, y: mean }));
  }
  const { line, text, grid, surface, border, ink } = colors();
  if (!chart) {
    chart = new Chart(byId("ping-chart"), {
      type: "line",
      data: { datasets: [{ label: t("ping.latency"), data: [], borderWidth: 2, pointRadius: 0, fill: "origin", spanGaps: false }] },
      options: {
        responsive: true, maintainAspectRatio: false, animation: false, parsing: false,
        interaction: { mode: "index", intersect: false },
        plugins: { legend: { display: false }, tooltip: { callbacks: {
          title: (items) => dateAndTime.format(items[0].parsed.x),
          label: (item) => `${t("ping.latency")} ${milliseconds(item.parsed.y)}`
        } } },
        scales: {
          x: { type: "linear", ticks: { maxTicksLimit: 5, maxRotation: 0, font: { size: 11 } } },
          y: { min: 0, suggestedMax: 20, ticks: { maxTicksLimit: 5, font: { size: 11 }, callback: (value) => `${value} ms` } }
        }
      }
    });
  }
  const dataset = chart.data.datasets[0];
  dataset.data = points;
  dataset.borderColor = line;
  dataset.backgroundColor = tint(line, 0.14);
  chart.options.color = text;
  Object.assign(chart.options.plugins.tooltip, {
    backgroundColor: surface, borderColor: border, borderWidth: 1, padding: 10, boxPadding: 4,
    titleColor: ink, bodyColor: ink
  });
  for (const axis of Object.values(chart.options.scales)) {
    axis.grid = { color: grid };
    axis.ticks.color = text;
  }
  chart.options.scales.x.min = from * 1000;
  chart.options.scales.x.max = now * 1000;
  chart.options.scales.x.ticks.callback = (value) => (["7d", "30d"].includes(range) ? dayOnly : timeShort).format(value);
  chart.update("none");
  byId("ping-chart-title").textContent = t("ping.latencyOf", { name: state.name });
}

async function refresh() {
  if (document.hidden) return;
  try {
    const response = await fetch("/api/ping", { cache: "no-store" });
    if (!response.ok) return;
    states = await response.json();
    if (!states.some((state) => state.id === selectedId)) selectedId = states[0]?.id ?? null;
    renderRows();
    drawChart();
  } catch {
    // Keep the last result on screen.
  }
}

export function startPing(options) {
  getRange = options.getRange;
  refresh();
  setInterval(refresh, 10000);
  document.addEventListener("visibilitychange", refresh);
  window.addEventListener("ping-changed", refresh);
  document.addEventListener("themechange", drawChart);
  return { redraw: drawChart };
}
