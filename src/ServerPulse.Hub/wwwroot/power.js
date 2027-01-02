// Power and energy: the panel on the overview, the page "#/power" and the numbers a computer page needs.
import { timeFormat } from "./clock.js";
import { getLocale, t, translateError } from "./i18n.js";
import { getPref, setPref } from "./prefs.js";
import { setText, textElement } from "./operations.js";

const byId = (id) => document.getElementById(id);
const periods = ["7d", "30d", "12m"];
const refreshMs = 30 * 1000;
const dayShort = timeFormat({ month: "short", day: "numeric" });
const dayLong = timeFormat({ weekday: "short", year: "numeric", month: "short", day: "numeric" });
const monthShort = timeFormat({ month: "short" });
const monthLong = timeFormat({ month: "long", year: "numeric" });
const number = (value, digits) => new Intl.NumberFormat(getLocale(), { minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value);

export const watts = (value) => (Number.isFinite(value) ? `${number(value, value < 10 ? 1 : 0)} W` : "—");
const energy = (kwh) => `${number(kwh, kwh < 10 ? 2 : kwh < 100 ? 1 : 0)} kWh`;

function money(amount, currency) {
  const text = number(amount, /[¥円₩元]|JPY|KRW/i.test(currency) ? 0 : 2);
  if (!currency) return text;
  if (/^\p{Sc}$/u.test(currency)) return `${currency}${text}`;
  return currency === "円" ? `${text}${currency}` : `${text} ${currency}`;
}

const withCost = ({ kwh, cost }, currency) => (Number.isFinite(cost) ? `${energy(kwh)} · ${money(cost, currency)}` : energy(kwh));
// "2027-01-31" is a day where the Hub is, not a moment in UTC.
const dateOf = (text) => new Date(...text.split("-").map((part, index) => Number(part) - (index === 1 ? 1 : 0)));

export function createPower({ nodes, labelOf, changed }) {
  let period = periods.includes(getPref("powerPeriod")) ? getPref("powerPeriod") : "30d";
  let hostname = "";
  let shown = false;
  let overview = null;
  let page = null;
  let request = null;
  let chart = null;

  const nameOf = (host) => (nodes.has(host) ? labelOf(nodes.get(host)) : host);

  async function get(query, signal) {
    const response = await fetch(`/api/power?${new URLSearchParams(query)}`, { signal, cache: "no-store" });
    const data = await response.json().catch(() => null);
    if (!response.ok) throw new Error(translateError(data?.error) ?? t("error.http", { status: response.status }));
    return data;
  }

  function tiles(target, report, label) {
    const items = [[t("power.now"), watts(report.nowWatts)], [t("power.today"), withCost(report.today, report.currency)], [label, withCost(report.total, report.currency)]];
    target.replaceChildren(...items.map(([name, value]) => {
      const item = textElement("div", "", "summary-item");
      item.append(textElement("span", name, "metric-label"), textElement("strong", value));
      return item;
    }));
  }

  async function loadOverview() {
    try {
      overview = await get({ period: "30d" });
    } catch {
      return;   // The panel keeps the last numbers; an older or broken history simply shows nothing.
    }
    const empty = overview.computers.length === 0;
    byId("power-panel").hidden = empty;
    const nav = byId("nav-power");
    if (nav) nav.hidden = empty;
    tiles(byId("power-summary"), overview, t("power.last30"));
    changed();
  }

  async function loadPage() {
    request?.abort();
    const controller = request = new AbortController();
    let problem = "";
    try {
      page = await get({ period, hostname }, controller.signal);
    } catch (error) {
      if (controller.signal.aborted) return;
      problem = error instanceof TypeError ? t("power.loadFailed") : error.message;
    }
    if (request !== controller) return;
    setText(byId("power-problem"), problem);
    byId("power-problem").hidden = !problem;
    renderPage();
  }

  function fillComputers() {
    const select = byId("power-computer");
    const wanted = [["", t("power.allComputers")], ...page.computers.map((computer) => [computer.hostname, nameOf(computer.hostname)]).sort((a, b) => a[1].localeCompare(b[1]))];
    if (hostname && !wanted.some(([value]) => value === hostname)) wanted.push([hostname, nameOf(hostname)]);
    if (select.options.length !== wanted.length || wanted.some(([value, label], index) => select.options[index].value !== value || select.options[index].textContent !== label))
      select.replaceChildren(...wanted.map(([value, label]) => new Option(label, value)));
    select.value = hostname;
  }

  function computerRow(computer, hasCost) {
    const row = document.createElement("tr");
    const heading = document.createElement("th");
    heading.scope = "row";
    if (nodes.has(computer.hostname)) {
      const link = textElement("a", nameOf(computer.hostname), "power-name");
      link.href = `#/node/${encodeURIComponent(computer.hostname)}`;
      heading.append(link);
    } else {
      heading.append(textElement("span", computer.hostname));
    }
    const missing = !computer.hasCpu && !computer.hasGpu ? t("power.onlyEstimate") : !computer.hasCpu ? t("power.noCpu") : !computer.hasGpu ? t("power.noGpu") : "";
    if (missing) heading.append(textElement("span", missing, "muted quiet-detail power-missing"));
    row.append(heading, textElement("td", watts(computer.nowWatts), "number"), textElement("td", watts(computer.averageWatts), "number power-average"),
      textElement("td", energy(computer.total.kwh), "number"));
    if (hasCost) row.append(textElement("td", Number.isFinite(computer.total.cost) ? money(computer.total.cost, page.currency) : "—", "number"));
    return row;
  }

  function renderPage() {
    for (const button of byId("power-period").children) button.setAttribute("aria-pressed", String(button.dataset.period === period));
    byId("power-content").hidden = !page;
    if (!page) return;
    fillComputers();
    tiles(byId("power-totals"), page, t({ "7d": "power.last7", "30d": "power.last30", "12m": "power.last12" }[page.period]));
    setText(byId("power-chart-title"), t(page.period === "12m" ? "power.perMonth" : "power.perDay"));
    setText(byId("power-since"), page.since ? t("power.since", { date: dayLong.format(dateOf(page.since)) }) : "");
    byId("power-rest-item").hidden = !page.bars.some((bar) => bar.restKwh > 0);
    const rows = page.computers.filter((computer) => !hostname || computer.hostname === hostname);
    const hasCost = page.computers.some((computer) => Number.isFinite(computer.total.cost));
    byId("power-cost-heading").hidden = !hasCost;
    byId("power-rows").replaceChildren(...rows.map((computer) => computerRow(computer, hasCost)));
    byId("power-computers").hidden = rows.length === 0;
    setText(byId("power-not-measured"), page.notMeasured.length && !hostname ? t("power.notMeasured", { names: page.notMeasured.map(nameOf).join(", ") }) : "");
    drawChart();
  }

  function drawChart() {
    if (!page || !shown || typeof Chart === "undefined") return;
    const style = getComputedStyle(document.documentElement);
    const color = (name) => style.getPropertyValue(name).trim();
    const monthly = page.period === "12m";
    const series = [["cpuKwh", "power.cpu", "--power-cpu"], ["gpuKwh", "power.gpu", "--power-gpu"], ["restKwh", "power.restShort", "--power-rest"]];
    const isTop = ({ datasetIndex, dataIndex }) => series.slice(datasetIndex + 1).every(([key]) => !page.bars[dataIndex]?.[key]);
    chart ??= new Chart(byId("power-chart"), {
      type: "bar",
      data: { labels: [], datasets: [] },
      options: {
        responsive: true, maintainAspectRatio: false, animation: false,
        interaction: { mode: "index", intersect: false },
        plugins: { legend: { display: false }, tooltip: { callbacks: {} } },
        scales: {
          x: { stacked: true, grid: { display: false }, ticks: { maxRotation: 0, autoSkipPadding: 14, font: { size: 11 } } },
          y: { stacked: true, min: 0, ticks: { maxTicksLimit: 5, font: { size: 11 } } }
        }
      }
    });
    chart.data.labels = page.bars.map((bar) => (monthly ? monthShort : dayShort).format(dateOf(bar.from)));
    chart.data.datasets = series.map(([key, label, token]) => ({
      label: t(label), data: page.bars.map((bar) => bar[key]), backgroundColor: color(token), borderColor: color("--surface"),
      borderWidth: (context) => ({ top: isTop(context) ? 0 : 2 }), borderRadius: (context) => (isTop(context) ? 4 : 0), maxBarThickness: 24, categoryPercentage: 0.9, barPercentage: 0.9
    }));
    const { options } = chart;
    options.scales.x.ticks.color = options.scales.y.ticks.color = color("--quiet");
    options.scales.y.grid = { color: color("--chart-grid") };
    options.scales.y.suggestedMax = 0.1;
    options.scales.y.ticks.callback = (value) => `${new Intl.NumberFormat(getLocale(), { maximumFractionDigits: 2 }).format(value)} kWh`;
    Object.assign(options.plugins.tooltip, {
      backgroundColor: color("--surface"), borderColor: color("--border-hover"), borderWidth: 1, padding: 10, boxPadding: 4,
      titleColor: color("--text"), bodyColor: color("--text"), footerColor: color("--text")
    });
    options.plugins.tooltip.filter = (item) => item.parsed.y > 0;
    options.plugins.tooltip.callbacks = {
      title: (items) => (items.length ? (monthly ? monthLong : dayLong).format(dateOf(page.bars[items[0].dataIndex].from)) : ""),
      label: (item) => `${item.dataset.label} ${energy(item.parsed.y)}`,
      labelColor: (item) => ({ borderColor: item.dataset.backgroundColor, backgroundColor: item.dataset.backgroundColor }),
      footer: (items) => {
        if (!items.length) return "";
        const bar = page.bars[items[0].dataIndex];
        return t("power.totalOf", { amount: withCost({ kwh: bar.cpuKwh + bar.gpuKwh + bar.restKwh, cost: bar.cost }, page.currency) });
      }
    };
    chart.update("none");
  }

  function refresh() {
    if (document.hidden) return;
    loadOverview();
    if (shown) loadPage();
  }

  for (const button of byId("power-period").children) {
    button.addEventListener("click", () => {
      period = button.dataset.period;
      setPref("powerPeriod", period);
      loadPage();
    });
  }
  byId("power-computer").addEventListener("change", () => {
    hostname = byId("power-computer").value;
    loadPage();
  });
  document.addEventListener("themechange", drawChart);
  document.addEventListener("visibilitychange", refresh);
  window.addEventListener("power-changed", refresh);

  return {
    start() {
      refresh();
      setInterval(refresh, refreshMs);
    },
    /** Shows or hides the page; it is loaded when it appears. */
    show(visible) {
      byId("power-view").hidden = !visible;
      const appeared = visible && !shown;
      shown = visible;
      if (appeared) loadPage();
    },
    /** What is known about one computer, or null when it reports no power and has no estimate. */
    of(host) {
      const computer = overview?.computers.find((entry) => entry.hostname === host);
      return computer ? { restWatts: computer.restWatts, today: withCost(computer.today, overview.currency) } : null;
    }
  };
}
