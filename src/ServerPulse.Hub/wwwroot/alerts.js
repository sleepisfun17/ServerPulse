// The alert history page ("#/alerts"), planned pauses and the bar that shows a running pause.
import { timeFormat } from "./clock.js";
import { t, translateError } from "./i18n.js";
import { getPref, setPref } from "./prefs.js";
import { closeDialog, syncKeyed } from "./ui.js";
import { alertTypes, entryDetail, fillAlertRow, isCheck, longDuration, makeAlertRow, setText, textElement } from "./operations.js";

const byId = (id) => document.getElementById(id);
const pageSize = 100;
const periods = [7, 30, 90, 365];
const clock = timeFormat({ hour: "2-digit", minute: "2-digit" });
const dayAndTime = timeFormat({ month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
const dayName = timeFormat({ weekday: "short", month: "short", day: "numeric" });
const dayNameWithYear = timeFormat({ weekday: "short", year: "numeric", month: "short", day: "numeric" });

export function createAlertHistory({ nodes, labelOf, now, isAdmin, open, pause, resume, edit, remove }) {
  let days = periods.includes(getPref("alertDays")) ? getPref("alertDays") : 30;
  let limit = pageSize;
  let shown = false;
  let page = null;
  let problem = "";
  let request = null;
  let reloadTimer = 0;
  let editing = null;
  let pauses = [];
  let pauseMinutes = 30;

  const nodeName = (hostname) => (nodes.has(hostname) ? labelOf(nodes.get(hostname)) : hostname);
  const nameOf = (alert) => (isCheck(alert) ? alert.hostname : nodeName(alert.hostname));
  // "check:Router" or "node:PC-01"; the Hub keeps both apart because they can have the same name.
  const sourceName = ({ source, hostname }) => (source.startsWith("node:") ? nodeName(hostname)
    : page.sources.some((other) => other.source.startsWith("node:") && nodeName(other.hostname) === hostname)
      ? t("alerts.page.checkName", { name: hostname }) : hostname);

  async function load() {
    clearTimeout(reloadTimer);
    request?.abort();
    const controller = request = new AbortController();
    const query = new URLSearchParams({ days, limit, expected: byId("history-expected").checked });
    if (byId("history-source").value) query.set("source", byId("history-source").value);
    if (byId("history-type").value) query.set("type", byId("history-type").value);
    try {
      const response = await fetch(`/api/alerts/history?${query}`, { signal: controller.signal, cache: "no-store" });
      const data = await response.json().catch(() => null);
      if (!response.ok) throw new Error(translateError(data?.error) ?? t("error.http", { status: response.status }));
      page = data;
      problem = "";
    } catch (error) {
      if (controller.signal.aborted) return;
      problem = error instanceof TypeError ? t("alerts.page.loadFailed") : error.message;
    }
    if (request === controller) render();
  }

  function fillSelect(id, all, options) {
    const select = byId(id);
    const chosen = select.value;
    const wanted = [["", all], ...options];
    if (select.options.length === wanted.length && wanted.every(([value, label], index) => select.options[index].value === value && select.options[index].textContent === label)) return;
    select.replaceChildren(...wanted.map(([value, label]) => new Option(label, value)));
    select.value = wanted.some(([value]) => value === chosen) ? chosen : "";
  }

  function totalRow(total) {
    const row = document.createElement("tr");
    const name = textElement("button", sourceName(total), "alert-node");
    name.type = "button";
    name.addEventListener("click", () => {
      byId("history-source").value = total.source;
      limit = pageSize;
      load();
    });
    const heading = document.createElement("th");
    heading.scope = "row";
    heading.append(name);
    row.append(heading, textElement("td", String(total.count), "number"), textElement("td", longDuration(total.totalSeconds * 1000), "number"),
      textElement("td", longDuration(total.longestSeconds * 1000), "number"));
    return row;
  }

  function makeEntryRow() {
    const row = makeAlertRow(open);
    const button = textElement("button", t("alerts.edit"), "header-button");
    button.type = "button";
    button.addEventListener("click", () => openEdit(row.alert));
    row.append(button);
    return row;
  }

  function makeDay() {
    const item = textElement("li", "", "alert-day");
    item.append(document.createElement("h3"));
    return item;
  }

  function render() {
    for (const button of byId("history-period").children) button.setAttribute("aria-pressed", String(Number(button.dataset.days) === days));
    setText(byId("history-problem"), problem);
    byId("history-problem").hidden = !problem;
    byId("history-totals-panel").hidden = !page?.totals.length;
    byId("history-list-panel").hidden = !page;
    if (!page) return;

    fillSelect("history-source", t("alerts.page.allSources"), page.sources.map((entry) => [entry.source, sourceName(entry)]));
    fillSelect("history-type", t("alerts.page.allTypes"), page.types.map((type) => [type, alertTypes[type]?.() ?? t("alerts.type.default")]));
    byId("history-totals").replaceChildren(...page.totals.map(totalRow));
    setText(byId("history-left-out"), page.expectedCount ? t("alerts.page.leftOut", { count: page.expectedCount }) : "");
    setText(byId("history-count"), page.count === 0 ? t("alerts.page.empty") : page.count === 1 ? t("alerts.page.countOne") : t("alerts.page.count", { count: page.count }));

    const items = [];
    const thisYear = new Date(now()).getFullYear();
    let last;
    for (const alert of page.entries) {
      const started = new Date(alert.startedAtUtc);
      const day = started.toDateString();
      if (day !== last) items.push({ key: `day ${day}`, title: (started.getFullYear() === thisYear ? dayName : dayNameWithYear).format(started) });
      last = day;
      items.push({ key: `entry ${alert.key}`, alert });
    }
    const admin = isAdmin();
    syncKeyed(byId("history-list"), items, (item) => item.key, (key) => (key.startsWith("day") ? makeDay() : makeEntryRow()), (row, { title, alert }) => {
      if (title) {
        setText(row.firstElementChild, title);
        return;
      }
      fillAlertRow(row, alert, nameOf(alert), entryDetail(alert), t("alerts.lasted", {
        time: clock.format(new Date(alert.startedAtUtc)), duration: longDuration(Date.parse(alert.endedAtUtc) - Date.parse(alert.startedAtUtc)) }));
      row.lastElementChild.hidden = !admin;
      row.lastElementChild.setAttribute("aria-label", t("alerts.editFor", { name: describe(alert) }));
    });
    byId("history-more").hidden = page.entries.length >= page.count;
  }

  const describe = (alert) => `${nameOf(alert)} · ${alertTypes[alert.type]?.() ?? t("alerts.type.default")} · ${dayAndTime.format(new Date(alert.startedAtUtc))}`;

  function openEdit(alert) {
    editing = alert;
    byId("entry-name").textContent = describe(alert);
    byId("entry-note").value = alert.note ?? "";
    byId("entry-expected").checked = alert.expected;
    byId("entry-nearby").checked = false;
    byId("entry-nearby-field").hidden = alert.nearby === 0;
    byId("entry-nearby-text").textContent = alert.nearby === 1 ? t("alerts.nearbyOne") : t("alerts.nearby", { count: alert.nearby });
    askRemove(false);
    byId("entry-dialog").showModal();
    byId("entry-note").focus();
  }

  // The first press only asks; a second one removes.
  function askRemove(asked) {
    const button = byId("entry-remove");
    button.dataset.asked = String(asked);
    button.textContent = asked ? t("alerts.removeSure") : t("alerts.remove");
  }

  async function change(action, body) {
    byId("entry-dialog").close();
    await action({ key: editing.key, nearby: byId("entry-nearby").checked, ...body });
    load();
  }

  byId("entry-form").addEventListener("submit", (event) => {
    event.preventDefault();
    change(edit, { note: byId("entry-note").value, expected: byId("entry-expected").checked });
  });
  byId("entry-remove").addEventListener("click", () => {
    if (byId("entry-remove").dataset.asked === "true") change(remove, {});
    else askRemove(true);
  });
  byId("entry-cancel").addEventListener("click", () => closeDialog(byId("entry-dialog")));

  for (const button of byId("history-period").children) {
    button.addEventListener("click", () => {
      days = Number(button.dataset.days);
      setPref("alertDays", days);
      limit = pageSize;
      load();
    });
  }
  for (const id of ["history-source", "history-type", "history-expected"]) byId(id).addEventListener("change", () => { limit = pageSize; load(); });
  byId("history-more").addEventListener("click", () => { limit += pageSize; load(); });

  const pauseName = ({ scope, hostname }) => (scope === "all" ? t("alerts.pause.all") : scope === "checks" ? t("alerts.pause.checks") : nodeName(hostname));

  function makePause() {
    const bar = textElement("div", "", "notice pause-bar");
    const button = textElement("button", t("alerts.pause.end"), "header-button");
    button.type = "button";
    button.addEventListener("click", () => resume(bar.pause));
    bar.append(document.createElement("span"), button);
    return bar;
  }

  function renderPauses() {
    const admin = isAdmin();
    byId("pause-button").hidden = !admin;
    syncKeyed(byId("pause-bars"), pauses, (entry) => `${entry.scope}/${entry.hostname ?? ""}`, makePause, (bar, entry) => {
      bar.pause = { scope: entry.scope, hostname: entry.hostname };
      const text = t("alerts.pause.running", { name: pauseName(entry), time: clock.format(new Date(entry.untilUtc)) });
      setText(bar.firstElementChild, entry.note ? `${text} · ${entry.note}` : text);
      bar.lastElementChild.hidden = !admin;
      bar.lastElementChild.setAttribute("aria-label", t("alerts.pause.endFor", { name: pauseName(entry) }));
    });
  }

  function choosePauseLength(minutes) {
    pauseMinutes = minutes;
    for (const button of byId("pause-length").children) button.setAttribute("aria-pressed", String(Number(button.dataset.minutes) === minutes));
  }

  byId("pause-button").addEventListener("click", () => {
    const machines = [...nodes.values()].sort((a, b) => labelOf(a).localeCompare(labelOf(b)));
    byId("pause-scope").replaceChildren(new Option(t("alerts.pause.checks"), "checks"), new Option(t("alerts.pause.all"), "all"),
      ...machines.map((node) => new Option(labelOf(node), `node:${node.hostname}`)));
    byId("pause-scope").value = "checks";
    byId("pause-note").value = "";
    choosePauseLength(30);
    byId("pause-dialog").showModal();
  });
  for (const button of byId("pause-length").children) button.addEventListener("click", () => choosePauseLength(Number(button.dataset.minutes)));
  byId("pause-cancel").addEventListener("click", () => closeDialog(byId("pause-dialog")));
  byId("pause-form").addEventListener("submit", (event) => {
    event.preventDefault();
    byId("pause-dialog").close();
    const [scope, hostname] = byId("pause-scope").value.split(/:(.*)/s);
    pause({ scope, hostname, minutes: pauseMinutes, note: byId("pause-note").value });
  });

  return {
    /** Shows or hides the page; it is loaded when it appears. */
    show(visible) {
      byId("history-view").hidden = !visible;
      if (visible && !shown) load();
      shown = visible;
    },
    setState(state) {
      pauses = state?.pauses ?? [];
      renderPauses();
      if (!shown) return;
      // The Hub tells browsers a moment before it has stored the entry.
      clearTimeout(reloadTimer);
      reloadTimer = setTimeout(load, 700);
    }
  };
}
