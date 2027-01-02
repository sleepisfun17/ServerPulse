import { timeFormat } from "./clock.js";
import { t, dictionaries, getLanguage, translateError } from "./i18n.js";
import { closeDialog } from "./ui.js";
// Sign-in, first-time setup and the Manage panel. Everything here talks to /api/auth and /api/admin.
const byId = (id) => document.getElementById(id);
const requestHeaders = { "Content-Type": "application/json", "X-ServerPulse-Request": "1" };

let state = { setupRequired: false, signedIn: false, user: null, role: null, requireViewerLogin: false };
let manage = null;
let manageSnapshot = "";
let manageDirty = false;
let statusTimer = 0;
let authMode = "login";

async function api(method, path, body) {
  const response = await fetch(path, {
    method,
    headers: requestHeaders,
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: "no-store"
  });
  let data = null;
  if (response.status !== 204) {
    try { data = await response.json(); } catch { data = null; }
  }
  if (!response.ok) {
    const codeKey = data?.code ? `error.${data.code}` : null;
    const dict = dictionaries[getLanguage()];
    const translated = codeKey && dict && Object.hasOwn(dict, codeKey) ? t(codeKey) : null;
    const error = new Error(translated ?? translateError(data?.error) ?? t("error.http", { status: response.status }));
    error.status = response.status;
    throw error;
  }
  return data;
}

function element(tag, className, content) {
  const result = document.createElement(tag);
  if (className) result.className = className;
  if (content !== undefined) result.textContent = content;
  return result;
}

function button(label, className, handler) {
  const result = element("button", `header-button ${className ?? ""}`.trim(), label);
  result.type = "button";
  result.addEventListener("click", handler);
  return result;
}

// A page dialog instead of window.confirm: it matches the theme, traps focus and Escape means "cancel".
function askConfirm(message, confirmLabel = t("dialog.confirm"), onlyOk = false) {
  const dialog = byId("confirm-dialog");
  byId("confirm-message").textContent = message;
  byId("confirm-ok").textContent = confirmLabel;
  byId("confirm-ok").classList.toggle("danger", !onlyOk);
  byId("confirm-cancel").hidden = onlyOk;
  return new Promise((resolve) => {
    dialog.addEventListener("close", () => resolve(dialog.returnValue === "ok"), { once: true });
    dialog.returnValue = "cancel";
    dialog.showModal();
    byId(onlyOk ? "confirm-ok" : "confirm-cancel").focus();
  });
}

function showError(id, message) {
  const target = byId(id);
  target.textContent = message ?? "";
  target.hidden = !message;
}

function showStatus(message) {
  clearTimeout(statusTimer);
  const target = byId("manage-status");
  if (!target) return;
  target.textContent = message ?? "";
  target.hidden = !message;
  if (message) statusTimer = setTimeout(() => { target.hidden = true; target.textContent = ""; }, 3000);
}

const isAdmin = () => state.signedIn && state.role === "admin";
const locked = () => state.requireViewerLogin && !state.signedIn;

function renderHeader() {
  document.body.toggleAttribute("data-locked", locked());
  const account = byId("account-button");
  const manageButton = byId("manage-button");
  manageButton.hidden = !isAdmin();
  if (state.signedIn) {
    account.textContent = t("dialog.signOut", { user: state.user });
    account.hidden = false;
  } else if (state.setupRequired) {
    account.textContent = t("dialog.setupSignIn");
    account.hidden = false;
  } else {
    account.textContent = t("dialog.signIn");
    account.hidden = false;
  }
}

function openAuth(mode) {
  authMode = mode;
  const setup = mode === "setup";
  byId("auth-title").textContent = setup ? t("dialog.createAdmin") : t("dialog.signIn");
  byId("auth-hint").textContent = setup
    ? t("dialog.authHintSetup")
    : locked() ? t("dialog.authHintLocked") : t("dialog.authHintAdmin");
  byId("auth-code-field").hidden = !setup;
  byId("auth-submit").textContent = setup ? t("dialog.createAccount") : t("dialog.signIn");
  byId("auth-password").autocomplete = setup ? "new-password" : "current-password";
  byId("auth-cancel").hidden = locked();
  showError("auth-error", "");
  byId("auth-password").value = "";
  const dialog = byId("auth-dialog");
  if (!dialog.open) dialog.showModal();
  (setup ? byId("auth-code") : byId("auth-name")).focus();
}

async function submitAuth(event) {
  event.preventDefault();
  const name = byId("auth-name").value.trim();
  const password = byId("auth-password").value;
  try {
    if (authMode === "setup") await api("POST", "/api/auth/setup", { code: byId("auth-code").value, name, password });
    else await api("POST", "/api/auth/login", { name, password });
    location.reload();
  } catch (error) {
    showError("auth-error", error.message);
  }
}

async function signOut() {
  try { await api("POST", "/api/auth/logout"); } catch { /* the page reloads either way */ }
  location.reload();
}

function onAccountClick() {
  if (state.signedIn) signOut();
  else openAuth(state.setupRequired ? "setup" : "login");
}

async function refreshManage() {
  if (!isAdmin()) return;
  try {
    const data = await api("GET", "/api/admin/manage");
    const snapshot = JSON.stringify(data, (key, value) => (key === "lastSeenUtc" || key === "historyBytes" ? undefined : value));
    manage = data;
    const pending = byId("pending-button");
    pending.hidden = data.pending.length === 0;
    pending.textContent = t("dialog.pendingApproval", { count: data.pending.length });
    const body = byId("manage-body");
    const active = document.activeElement;
    const editing = body.contains(active) && /^(INPUT|TEXTAREA|SELECT)$/.test(active.tagName);
    if (byId("manage-dialog").open && snapshot !== manageSnapshot && !editing && !manageDirty) renderManage();
    manageSnapshot = snapshot;
  } catch (error) {
    if (error.status === 401 || error.status === 403) location.reload();
  }
}

async function act(method, path, body, { trigger, saved } = {}) {
  showError("manage-error", "");
  showStatus("");
  if (trigger) trigger.disabled = true;
  try {
    await api(method, path, body);
    manageDirty = false;
    manageSnapshot = "";
    await refreshManage();
    renderManage();
    if (saved) showStatus(t("manage.saved"));
  } catch (error) {
    showError("manage-error", error.message);
  } finally {
    if (trigger) trigger.disabled = false;
  }
}

function section(title) {
  const heading = element("h3", null, title);
  const list = element("ul", "manage-list");
  return { heading, list };
}

const manageTabs = [
  ["computers", t("manage.tab.computers")],
  ["wol", t("wol.title")],
  ["checks", t("manage.tab.checks")],
  ["accounts", t("manage.tab.accounts")],
  ["power", t("power.title")],
  ["updates", t("manage.tab.updates")],
  ["settings", t("manage.tab.settings")]
];
let manageTab = "computers";
const openAlertEditors = new Set();
const openWolEditors = new Set();

function rowHead(title, detail) {
  const label = element("span", "grow");
  label.append(element("strong", null, title));
  if (detail) label.append(element("span", "muted quiet-detail", ` · ${detail}`));
  return label;
}

function textField(type, value, placeholder, ariaLabel, maxLength) {
  const input = element("input");
  input.type = type;
  input.value = value ?? "";
  input.placeholder = placeholder;
  if (maxLength != null) input.maxLength = maxLength;
  input.setAttribute("aria-label", ariaLabel);
  return input;
}

function alertEditor(machine) {
  const defaults = manage.alertDefaults ?? {};
  const custom = Object.entries(machine.alerts ?? {}).some(([key, value]) => key !== "offlineAlert" && value !== null && value !== undefined);
  const details = element("details", "alert-editor");
  details.open = openAlertEditors.has(machine.name);
  details.addEventListener("toggle", () => (details.open ? openAlertEditors.add(machine.name) : openAlertEditors.delete(machine.name)));
  details.append(element("summary", null, custom ? t("manage.alertsCustom") : t("manage.alertsDefault")));
  const grid = element("div", "alert-fields");
  const driveDefault = defaults.hddTemperature ? `${defaults.hddTemperature} / ${defaults.ssdTemperature}` : undefined;
  const fields = [["cpuRaisePercent", "CPU", defaults.cpuPercent], ["memoryRaisePercent", t("detail.summary.memory"), defaults.memoryPercent], ["driveRaisePercent", t("manage.drive"), defaults.drivePercent],
    ["cpuTemperatureCelsius", "CPU", defaults.cpuTemperature, true], ["gpuTemperatureCelsius", "GPU", defaults.gpuTemperature, true], ["driveTemperatureCelsius", t("manage.drive"), driveDefault, true]]
    .map(([key, name, fallback, celsius]) => {
      const label = element("label", null, t(celsius ? "manage.alertAtTemp" : "manage.alertAt", { name }));
      const input = textField("number", machine.alerts?.[key], fallback ? t("manage.defaultValue", { value: fallback }) : t("manage.default"), t("manage.alertAria", { name, machine: machine.name }));
      input.min = celsius ? "30" : "10";
      input.max = celsius ? "120" : "99";
      label.append(input);
      grid.append(label);
      return [key, input];
    });
  const saveAlerts = button(t("manage.saveAlerts"), "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}/alerts`,
    { ...Object.fromEntries(fields.map(([key, input]) => [key, input.value === "" ? null : Number(input.value)])), offlineAlert: machine.alerts?.offlineAlert ?? null },
    { trigger: saveAlerts, saved: true }));
  grid.append(saveAlerts);
  details.append(grid, element("p", "muted quiet-detail", `${t("manage.alertsHint")} ${t("manage.alertsTempHint")}`));
  return details;
}

function wolEditor(machine) {
  const details = element("details", "alert-editor");
  details.open = openWolEditors.has(machine.name);
  details.addEventListener("toggle", () => (details.open ? openWolEditors.add(machine.name) : openWolEditors.delete(machine.name)));
  details.append(element("summary", null, machine.wol?.mac ? t("manage.wolSet", { mac: machine.wol.mac }) : t("manage.wolNone")));
  const grid = element("div", "wol-fields");
  const macLabel = element("label", null, t("wol.mac"));
  const mac = textField("text", machine.wol?.mac, "AA:BB:CC:DD:EE:FF", t("wol.mac"), 32);
  mac.className = "mono-input";
  macLabel.append(mac);
  const broadcastLabel = element("label", null, t("wol.broadcastOptional"));
  const broadcast = textField("text", machine.wol?.broadcast, "192.168.1.255", t("wol.broadcastOptional"), 45);
  broadcast.className = "mono-input";
  broadcastLabel.append(broadcast);
  const saveWol = button(t("manage.saveWol"), "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}/wol`,
    { mac: mac.value.trim(), broadcast: broadcast.value.trim() || null }, { trigger: saveWol, saved: true }));
  grid.append(macLabel, broadcastLabel, saveWol);
  details.append(grid, element("p", "muted quiet-detail", t("manage.wolHint")));
  return details;
}

const sameName = (a, b) => a.toLowerCase() === b.toLowerCase();

function versionAtLeast(version, target) {
  const left = String(version).split(".").map(Number);
  const right = String(target).split(".").map(Number);
  for (let i = 0; i < Math.max(left.length, right.length); i++) {
    const difference = (left[i] ?? 0) - (right[i] ?? 0);
    if (difference) return difference > 0;
  }
  return true;
}

// What an Agent is doing about the newest release: done, waiting for its next check, installing, or ready to be told.
function updateState(machine) {
  const update = manage.update;
  const reported = Object.entries(manage.agentVersions ?? {}).find(([name]) => sameName(name, machine.name))?.[1];
  if (!update?.latestVersion) return { text: reported ? t("manage.agentVersion", { version: reported }) : "" };
  if (reported && versionAtLeast(reported, update.latestVersion)) return { text: t("manage.upToDate", { version: reported }) };
  if (update.waiting?.some((name) => sameName(name, machine.name))) return { text: t("manage.notAsking") };
  if (update.queued?.some((name) => sameName(name, machine.name))) return { text: t("manage.queued") };
  if (update.installing?.some((name) => sameName(name, machine.name))) return { text: t("manage.installing") };
  const refused = Object.entries(update.refused ?? {}).find(([name]) => sameName(name, machine.name))?.[1];
  if (refused) return { text: t(refused === "signature" ? "manage.refusedSignature" : "manage.refusedContent"), problem: true, canUpdate: true };
  const stalled = Object.entries(update.stalled ?? {}).find(([name]) => sameName(name, machine.name))?.[1];
  if (stalled && reported) {
    const when = timeFormat({ hour: "2-digit", minute: "2-digit" }).format(new Date(stalled));
    return { text: t("manage.stalled", { time: when, version: reported }), problem: true, canUpdate: true };
  }
  // The newest release is for this Agent when it reports an older version, whatever version the Hub runs.
  if (!reported) return { text: t("manage.waitingReport") };
  return { text: t("manage.agentVersion", { version: reported }), canUpdate: true };
}

// The button when there is something to do, and the text when there is nothing to do or the last attempt went wrong.
function updateControl(machine) {
  const state = updateState(machine);
  const parts = [];
  if (state.text && (state.problem || !state.canUpdate)) parts.push(element("span", state.problem ? "form-error" : "muted quiet-detail", state.text));
  if (state.canUpdate) parts.push(button(t("manage.update"), "", () => act("POST", `/api/admin/machines/${encodeURIComponent(machine.name)}/update`)));
  return parts;
}

function ensureGroupDatalist() {
  let list = document.getElementById("manage-groups-list");
  if (!list) {
    list = document.createElement("datalist");
    list.id = "manage-groups-list";
    document.body.append(list);
  }
  const names = new Set(["Servers", "Main PC", "Work PC"]);
  for (const m of manage.machines ?? []) if (m.group) names.add(m.group);
  list.replaceChildren(...[...names].map((name) => {
    const opt = document.createElement("option");
    opt.value = name;
    return opt;
  }));
}

function moveMachine(index, delta) {
  const list = (manage.machines ?? []).map((m) => m.name);
  const target = index + delta;
  if (target < 0 || target >= list.length) return;
  [list[index], list[target]] = [list[target], list[index]];
  act("PUT", "/api/admin/machines/order", { order: list });
}

function machineRow(machine) {
  ensureGroupDatalist();
  const list = manage.machines ?? [];
  const index = list.findIndex((m) => m.name === machine.name);
  const row = element("li", "manage-row");
  const input = textField("text", machine.displayName, t("manage.displayName"), t("manage.displayNameFor", { name: machine.name }), 64);
  const groupInput = textField("text", machine.group, t("manage.groupOptional"), t("manage.groupFor", { name: machine.name }), 40);
  groupInput.setAttribute("list", "manage-groups-list");
  const orderWrap = element("span", "order-buttons");
  const up = button("↑", "", () => moveMachine(index, -1));
  up.setAttribute("aria-label", t("manage.moveUp", { name: machine.name }));
  up.disabled = index <= 0;
  const down = button("↓", "", () => moveMachine(index, 1));
  down.setAttribute("aria-label", t("manage.moveDown", { name: machine.name }));
  down.disabled = index < 0 || index >= list.length - 1;
  orderWrap.append(up, down);
  const saveMachine = button(t("manage.save"), "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}`, { displayName: input.value, group: groupInput.value }, { trigger: saveMachine, saved: true }));
  row.append(rowHead(machine.name, machine.role), input, groupInput, saveMachine, orderWrap);
  row.append(...updateControl(machine));
  row.append(button(t("manage.remove"), "danger", async () => {
    if (await askConfirm(t("manage.removeMachine", { name: machine.name }), t("manage.remove"))) act("DELETE", `/api/admin/machines/${encodeURIComponent(machine.name)}`);
  }), offlineAlertRow(machine), wolEditor(machine), alertEditor(machine));
  return row;
}

// Off for a computer that sleeps or is switched off often. Its card still shows it as offline.
function offlineAlertRow(machine) {
  const row = element("label", "check-row offline-alert");
  const box = element("input");
  box.type = "checkbox";
  box.checked = machine.alerts?.offlineAlert !== false;
  box.setAttribute("aria-label", t("manage.offlineAlertFor", { name: machine.displayName ?? machine.name }));
  box.addEventListener("change", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}/alerts`, { ...machine.alerts, offlineAlert: box.checked ? null : false }));
  row.append(box, element("span", null, t("manage.offlineAlert")));
  return row;
}

function pendingRow(pending) {
  const row = element("li", "manage-row");
  const input = textField("text", pending.fullName, t("manage.displayNameOptional"), t("manage.displayNameFor", { name: pending.name }), 64);
  row.append(rowHead(pending.fullName ?? pending.name, pending.fullName ? t("manage.reportsAs", { name: pending.name }) : null), input,
    button(t("manage.approve"), "primary", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/approve`, { displayName: input.value })),
    button(t("manage.reject"), "", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/reject`)));
  return row;
}

function userRow(user) {
  const row = element("li", "manage-row");
  const password = textField("password", "", t("manage.newPassword"), t("manage.newPasswordFor", { name: user.name }), 128);
  password.autocomplete = "new-password";
  const setPwd = button(t("manage.setPassword"), "", () => {
    if (!password.value) {
      showError("manage-error", t("manage.enterPassword"));
      password.focus();
      return;
    }
    act("PUT", `/api/admin/users/${encodeURIComponent(user.name)}/password`, { newPassword: password.value }, { trigger: setPwd, saved: true });
  });
  row.append(rowHead(user.name, user.role === "admin" ? t("manage.roleAdmin") : t("manage.roleViewer")), password, setPwd,
    button(t("manage.remove"), "danger", async () => {
      if (await askConfirm(t("manage.removeAccount", { name: user.name }), t("manage.remove"))) act("DELETE", `/api/admin/users/${encodeURIComponent(user.name)}`);
    }));
  return row;
}

function addUserForm() {
  const form = element("form", "inline-form");
  const make = (label, type, autocomplete) => {
    const field = element("label", null, label);
    const input = element("input");
    input.type = type;
    input.autocomplete = autocomplete;
    input.required = true;
    input.maxLength = type === "password" ? 128 : 32;
    field.append(input);
    return [field, input];
  };
  const [nameField, name] = make(t("dialog.name"), "text", "off");
  const [passwordField, password] = make(t("manage.passwordHint"), "password", "new-password");
  const roleField = element("label", null, t("manage.can"));
  const role = element("select");
  role.append(new Option(t("manage.onlyView"), "viewer"), new Option(t("manage.everything"), "admin"));
  roleField.append(role);
  const submit = button(t("manage.addAccount"), "primary", () => {});
  submit.type = "submit";
  form.append(nameField, passwordField, roleField, submit);
  form.addEventListener("submit", (event) => {
    event.preventDefault();
    act("POST", "/api/admin/users", { name: name.value.trim(), password: password.value, role: role.value });
  });
  return form;
}

function updateStatus(update) {
  if (!update?.enabled) return t("manage.updatesOff");
  if (update.error) return translateError(update.error);
  if (update.available) return t("manage.available", { latest: update.latestVersion, current: update.currentVersion });
  if (update.latestVersion) return t("manage.latest", { current: update.currentVersion });
  return t("manage.notChecked");
}

// Built once and moved into each render, so a live refresh does not reset a running download or a shown code.
let addComputer = null;

function addComputerBlock() {
  if (!addComputer) {
    const steps = element("ol", "install-steps");
    const status = element("p", "update-status");
    status.setAttribute("role", "status");
    const code = textField("text", "", "", t("manage.installCode"), 4096);
    code.className = "mono-input";
    code.readOnly = true;
    code.hidden = true;
    code.addEventListener("focus", () => code.select());

    const download = button(t("manage.downloadAgent"), "primary", async () => {
      showError("manage-error", "");
      download.disabled = true;
      status.textContent = t("manage.preparingAgent");
      try {
        const { version } = await api("POST", "/api/admin/agent-setup");
        const link = element("a");
        link.href = "/api/admin/agent-setup";
        link.download = "";
        link.click();
        status.textContent = t("manage.agentDownloading", { version });
      } catch (error) {
        status.textContent = "";
        showError("manage-error", error.message);
      } finally {
        download.disabled = false;
      }
    });
    const copy = button(t("manage.copyCode"), "primary", async () => {
      showError("manage-error", "");
      try {
        const reply = await api("POST", "/api/admin/install-code");
        try {
          await navigator.clipboard.writeText(reply.code);
          code.hidden = true;
          code.value = "";
          status.textContent = t("manage.codeCopied");
        } catch {
          // Clipboard access can be refused: show the code, selected, to copy by hand.
          code.value = reply.code;
          code.hidden = false;
          code.focus();
          status.textContent = t("manage.codeShown");
        }
      } catch (error) {
        status.textContent = "";
        showError("manage-error", error.message);
      }
    });
    const step = (text, ...controls) => {
      const item = element("li");
      item.append(element("span", null, text), ...controls);
      steps.append(item);
      return item;
    };
    const setupStep = step(t("manage.stepDownload"), download);
    const setupOff = element("span", "muted quiet-detail", t("manage.downloadOff"));
    setupStep.append(setupOff);
    step(t("manage.stepCode"), copy, code);
    step(t("manage.stepApprove"));
    const nodes = [element("h3", null, t("manage.addComputer")), steps, status, element("p", "muted quiet-detail", t("manage.installHint"))];
    byId("manage-dialog").addEventListener("close", () => {
      code.value = "";
      code.hidden = true;
      if (!download.disabled) status.textContent = "";
    });
    addComputer = { nodes, download, setupOff };
  }
  const enabled = Boolean(manage.update?.enabled);
  addComputer.download.hidden = !enabled;
  addComputer.setupOff.hidden = enabled;
  return addComputer.nodes;
}

function computersTab() {
  const parts = [];
  if (manage.pending.length) {
    const waiting = section(t("manage.waitingApproval"));
    waiting.list.append(...manage.pending.map(pendingRow));
    parts.push(waiting.heading, waiting.list);
  }
  const machines = section(t("manage.computers"));
  if (manage.machines.length) machines.list.append(...manage.machines.map(machineRow));
  else machines.list.append(element("li", "muted", t("manage.noComputers")));
  parts.push(machines.heading, machines.list);
  parts.push(...addComputerBlock());
  return parts;
}

function wolTab() {
  const list = section(t("wol.title"));
  const devices = manage.wol ?? [];
  if (devices.length) {
    for (const device of devices) {
      const row = element("li", "manage-row");
      const detail = [device.address, device.mac, device.broadcast].filter(Boolean).join(" · ");
      const wakeBtn = button(t("wol.wake"), "", async () => {
        wakeBtn.disabled = true;
        try {
          await wakeDevice(device.id);
          window.dispatchEvent(new Event("wol-changed"));
        } finally {
          wakeBtn.disabled = false;
        }
      });
      row.append(rowHead(device.name, detail), wakeBtn, button(t("manage.remove"), "danger", async () => {
        if (await askConfirm(t("wol.removeConfirm", { name: device.name }), t("manage.remove"))) {
          await act("DELETE", `/api/admin/wol/${encodeURIComponent(device.id)}`);
          window.dispatchEvent(new Event("wol-changed"));
        }
      }));
      list.list.append(row);
    }
  } else {
    list.list.append(element("li", "muted", t("wol.noDevices")));
  }

  const form = element("form", "inline-form");
  const make = (label, placeholder, max, required, mono = false) => {
    const field = element("label", null, label);
    const input = element("input");
    input.type = "text";
    input.placeholder = placeholder;
    input.maxLength = max;
    input.required = required;
    if (mono) input.className = "mono-input";
    field.append(input);
    return [field, input];
  };
  const [nameField, name] = make(t("dialog.name"), t("wol.nameExample"), 40, true);
  const [macField, mac] = make(t("wol.mac"), "AA:BB:CC:DD:EE:FF", 32, true, true);
  const [addressField, address] = make(t("wol.addressOptional"), "192.168.1.50", 253, false, true);
  const [broadcastField, broadcast] = make(t("wol.broadcastOptional"), "192.168.1.255", 45, false, true);
  const submit = button(t("wol.addDevice"), "primary", () => {});
  submit.type = "submit";
  form.append(nameField, macField, addressField, broadcastField, submit);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    await act("POST", "/api/admin/wol", {
      name: name.value.trim(),
      mac: mac.value.trim(),
      address: address.value.trim() || null,
      broadcast: broadcast.value.trim() || null
    }, { trigger: submit, saved: true });
    window.dispatchEvent(new Event("wol-changed"));
  });
  return [list.heading, list.list, element("h3", null, t("wol.addTitle")), form, element("p", "muted quiet-detail", t("wol.hint"))];
}

function checksTab() {
  return [
    ...checkList({ title: t("manage.checks"), targets: manage.ping ?? [], path: "/api/admin/ping", changed: "ping-changed", empty: t("manage.noChecks"),
      addTitle: t("manage.addCheck"), nameHint: t("manage.router"), addressLabel: t("manage.address"), addressHint: "192.168.1.1", hint: t("manage.checksHint") }),
    ...checkList({ title: t("connect.title"), targets: manage.connect ?? [], path: "/api/admin/connect", changed: "connect-changed", empty: t("manage.noConnections"),
      addTitle: t("manage.addConnection"), nameHint: "Cloudflare", addressLabel: t("manage.addressPort"), addressHint: "1.1.1.1:443", hint: t("manage.connectionsHint") })
  ];
}

function checkList({ title, targets, path, changed, empty, addTitle, nameHint, addressLabel, addressHint, hint }) {
  const list = section(title);
  if (targets.length) {
    for (const target of targets) {
      const row = element("li", "manage-row");
      row.append(rowHead(target.name, target.address), button(t("manage.remove"), "danger", async () => {
        if (await askConfirm(t("manage.stopChecking", { name: target.name }), t("manage.remove"))) {
          await act("DELETE", `${path}/${encodeURIComponent(target.id)}`);
          window.dispatchEvent(new Event(changed));
        }
      }));
      list.list.append(row);
    }
  } else {
    list.list.append(element("li", "muted", empty));
  }
  const form = element("form", "inline-form");
  const make = (label, placeholder, max) => {
    const field = element("label", null, label);
    const input = element("input");
    input.type = "text";
    input.placeholder = placeholder;
    input.required = true;
    input.maxLength = max;
    field.append(input);
    return [field, input];
  };
  const [nameField, name] = make(t("dialog.name"), nameHint, 40);
  const [addressField, address] = make(addressLabel, addressHint, 253);
  const submit = button(t("manage.addCheckButton"), "primary", () => {});
  submit.type = "submit";
  form.append(nameField, addressField, submit);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    await act("POST", path, { name: name.value.trim(), address: address.value.trim() });
    window.dispatchEvent(new Event(changed));
  });
  return [list.heading, list.list, element("h3", null, addTitle), form,
    element("p", "muted quiet-detail", hint)];
}

function accountsTab() {
  const accounts = section(t("manage.accounts"));
  accounts.list.append(...manage.users.map(userRow));
  return [accounts.heading, accounts.list, element("h3", null, t("manage.addAccountTitle")), addUserForm()];
}

// Updating the Hub itself: the Hub prepares a verified package and a SYSTEM task installed by the Hub setup swaps the files.
function hubUpdateBlock() {
  const update = manage.update;
  const hub = manage.hubUpdate;
  const parts = [];
  if (hub?.resultState && hub.resultState !== "ok") {
    parts.push(element("p", "form-error", hub.message ?? t("manage.hubUpdateFailed")));
  } else if (hub?.resultState === "ok") {
    parts.push(element("p", "update-status", t("manage.hubUpdated", { version: hub.resultVersion })));
  }
  // Said even without a newer version: the old updater trusts files the Hub account can change.
  if (hub?.updaterOutdated) return [...parts, element("p", "form-error", t("manage.updaterOutdated"))];
  if (!update?.available) return parts;
  if (hub?.pending) {
    parts.push(element("p", "update-status", t("manage.hubPending")));
  } else if (hub?.updaterInstalled) {
    const actions = element("div", "inline-form");
    actions.append(button(t("manage.updateHubTo", { version: update.latestVersion }), "primary", async () => {
      if (await askConfirm(t("manage.confirmHubUpdate"), t("manage.updateHub"))) act("POST", "/api/admin/hub/update");
    }));
    parts.push(actions);
  } else {
    parts.push(element("p", "muted quiet-detail", t("manage.installerNeeded")));
  }
  return parts;
}

function updatesTab() {
  const update = manage.update;
  const parts = [element("h3", null, t("manage.version")), element("p", "update-status", updateStatus(update))];
  if (update?.checkedUtc) parts.push(element("p", "muted quiet-detail", t("manage.lastChecked", { time: timeFormat({ year: "numeric", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" }).format(new Date(update.checkedUtc)) })));
  parts.push(...hubUpdateBlock());
  const actions = element("div", "inline-form");
  if (update?.enabled) actions.append(button(t("manage.checkNow"), "", () => act("POST", "/api/admin/updates/check")));
  if (update?.latestVersion && manage.machines.some((machine) => updateState(machine).canUpdate)) {
    actions.append(button(t("manage.updateAll"), "primary", async () => {
      if (await askConfirm(t("manage.confirmUpdateAll"), t("manage.updateAllShort"))) act("POST", "/api/admin/machines/all/update");
    }));
  }
  if (actions.childElementCount) parts.push(actions);
  if (update?.latestVersion) {
    const list = section(t("manage.computers"));
    for (const machine of manage.machines) {
      const row = element("li", "manage-row");
      row.append(rowHead(machine.displayName ?? machine.name, machine.displayName ? machine.name : null), ...updateControl(machine));
      list.list.append(row);
    }
    parts.push(list.heading, list.list);
  }
  parts.push(element("p", "muted quiet-detail", t("manage.packageHint")));
  return parts;
}

// Hubs from before 3.6 were open to the whole network unless someone changed it, so say it once Manage is open.
function openViewingNotice() {
  if (manage.requireViewerLogin) return [];
  const notice = element("div", "notice open-viewing");
  notice.append(element("p", null, t("manage.openViewing")),
    button(t("manage.requireLoginNow"), "", () => act("PUT", "/api/admin/settings/view-mode", { requireViewerLogin: true })));
  return [notice];
}

function powerTab() {
  const settings = manage.power;
  const field = (label, input) => {
    const wrap = element("label", null, label);
    wrap.append(input);
    return wrap;
  };
  const amount = (value, placeholder, ariaLabel, max) => {
    const input = textField("number", value, placeholder, ariaLabel, 12);
    input.min = "0";
    input.max = String(max);
    input.step = "any";
    return input;
  };
  const form = element("form", "power-form");
  const price = amount(settings.price, "", t("power.price"), 1000000);
  const currency = textField("text", settings.currency, "¥", t("power.currency"), 5);
  const shared = element("div", "inline-form");
  shared.append(field(t("power.price"), price), field(t("power.currency"), currency));
  const rows = element("div", "power-rows");
  const computers = manage.machines.map((machine) => {
    const saved = settings.computers.find((entry) => sameName(entry.name, machine.name));
    const name = machine.displayName ?? machine.name;
    const rest = amount(saved?.restWatts ?? 0, "0", t("power.restFor", { name }), 5000);
    const own = amount(saved?.price, t("power.samePrice"), t("power.ownPriceFor", { name }), 1000000);
    const row = element("div", "power-row");
    row.append(element("strong", null, name), field(t("power.restWatts"), rest), field(t("power.ownPrice"), own));
    rows.append(row);
    return { name: machine.name, rest, own };
  });
  const past = element("input");
  past.type = "checkbox";
  const pastRow = element("label", "check-row");
  pastRow.append(past, element("span", null, t("power.pastDays")));
  const save = button(t("manage.save"), "primary", () => {});
  save.type = "submit";
  form.append(shared, element("p", "muted quiet-detail", t("power.priceHint")), element("h3", null, t("manage.computers")), rows,
    element("p", "muted quiet-detail", t("power.restHint")), pastRow, element("p", "muted quiet-detail", t("power.pastHint")), save);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const priceOf = (input) => (input.value === "" ? null : Number(input.value));
    await act("PUT", "/api/admin/power", { currency: currency.value, price: priceOf(price), pastDays: past.checked,
      computers: computers.map(({ name, rest, own }) => ({ name, restWatts: Number(rest.value), price: priceOf(own) })) }, { trigger: save, saved: true });
    window.dispatchEvent(new Event("power-changed"));
  });
  return [element("h3", null, t("power.costs")), form];
}

function settingsTab() {
  const row = element("label", "check-row");
  const box = element("input");
  box.type = "checkbox";
  box.checked = manage.requireViewerLogin;
  box.addEventListener("change", () => act("PUT", "/api/admin/settings/view-mode", { requireViewerLogin: box.checked }));
  row.append(box, element("span", null, t("manage.requireLogin")));
  const megabytes = (manage.historyBytes ?? 0) / (1024 * 1024);
  return [element("h3", null, t("manage.whoCanView")), row, element("h3", null, t("manage.history")),
    element("p", "muted quiet-detail", t("manage.historyHint", { size: megabytes.toFixed(1) }))];
}

function renderManage() {
  if (!manage) return;
  manageDirty = false;
  const visibleTabs = manageTabs.filter(([id]) => id !== "power" || manage.power);
  const tabs = element("div", "manage-tabs");
  tabs.setAttribute("role", "tablist");
  tabs.setAttribute("aria-label", t("manage.sectionsAria"));
  const switchTab = (nextId) => {
    manageTab = nextId;
    renderManage();
    byId("manage-body").querySelector('[aria-selected="true"]')?.focus();
  };
  for (const [index, [id, label]] of visibleTabs.entries()) {
    const text = id === "computers" && manage.pending.length ? t("manage.tabWaiting", { label, count: manage.pending.length }) : label;
    const selected = id === manageTab;
    const tab = element("button", null, text);
    tab.type = "button";
    tab.id = `manage-tab-${id}`;
    tab.setAttribute("role", "tab");
    tab.setAttribute("aria-selected", String(selected));
    tab.setAttribute("aria-controls", "manage-tabpanel");
    tab.tabIndex = selected ? 0 : -1;
    tab.addEventListener("click", () => switchTab(id));
    tab.addEventListener("keydown", (event) => {
      const targetIndex = {
        Home: 0,
        End: visibleTabs.length - 1,
        ArrowLeft: (index - 1 + visibleTabs.length) % visibleTabs.length,
        ArrowRight: (index + 1) % visibleTabs.length
      }[event.key];
      if (targetIndex === undefined) return;
      event.preventDefault();
      switchTab(visibleTabs[targetIndex][0]);
    });
    tabs.append(tab);
  }
  const panel = element("div", "manage-panel");
  panel.id = "manage-tabpanel";
  panel.setAttribute("role", "tabpanel");
  panel.setAttribute("aria-labelledby", `manage-tab-${manageTab}`);
  panel.append(...{ computers: computersTab, wol: wolTab, checks: checksTab, accounts: accountsTab, power: powerTab, updates: updatesTab, settings: settingsTab }[manageTab]());
  byId("manage-body").replaceChildren(...openViewingNotice(), tabs, panel);
}

export async function openManage() {
  showError("manage-error", "");
  showStatus("");
  manageDirty = false;
  await refreshManage();
  manageSnapshot = JSON.stringify(manage, (key, value) => (key === "lastSeenUtc" || key === "historyBytes" ? undefined : value));
  renderManage();
  const dialog = byId("manage-dialog");
  if (!dialog.open) dialog.showModal();
}

/** True for a signed-in administrator; the dashboard shows administrator-only shortcuts on that. */
export const isAdminSession = () => isAdmin();

async function alertAction(path, body) {
  try {
    await api("POST", path, body);
  } catch (error) {
    await askConfirm(error.message, t("dialog.ok"), true);
  }
}

/** Mutes an alert for a number of hours, or until it clears when hours is null. The live stream brings the new list. */
export const muteAlert = (id, hours) => alertAction("/api/admin/alerts/mute", { id, hours });
export const unmuteAlert = (id) => alertAction("/api/admin/alerts/unmute", { id });
export const pauseAlerts = (pause) => alertAction("/api/admin/alerts/pause", pause);
export const resumeAlerts = (pause) => alertAction("/api/admin/alerts/resume", pause);
export const editAlertEntry = (entry) => alertAction("/api/admin/alerts/history/edit", entry);
export const removeAlertEntry = (entry) => alertAction("/api/admin/alerts/history/remove", entry);
export const wakeMachine = (hostname) => alertAction(`/api/admin/machines/${encodeURIComponent(hostname)}/wake`);
export const wakeDevice = (id) => alertAction(`/api/admin/wol/${encodeURIComponent(id)}/wake`);

/** Opens Manage on the Computers tab with this computer's alert levels expanded. */
export function openAlertLevels(hostname) {
  manageTab = "computers";
  openAlertEditors.add(hostname);
  return openManage();
}

/** Reads who is signed in. Resolves to the state; `locked` means the dashboard must not start. */
export async function startAccess() {
  try {
    state = await api("GET", "/api/auth/state");
  } catch {
    // An old Hub without sign-in: behave as before.
    state = { setupRequired: false, signedIn: false, user: null, role: null, requireViewerLogin: false };
    return { locked: false };
  }
  renderHeader();
  byId("account-button").addEventListener("click", onAccountClick);
  byId("manage-button").addEventListener("click", openManage);
  byId("pending-button").addEventListener("click", () => { manageTab = "computers"; openManage(); });
  byId("manage-close").addEventListener("click", () => closeDialog(byId("manage-dialog")));
  byId("manage-body").addEventListener("input", () => { manageDirty = true; });
  byId("manage-dialog").addEventListener("close", () => { manageDirty = false; showStatus(""); });
  byId("auth-form").addEventListener("submit", submitAuth);
  byId("auth-cancel").addEventListener("click", () => closeDialog(byId("auth-dialog")));
  byId("auth-dialog").addEventListener("cancel", (event) => { if (locked()) event.preventDefault(); });
  if (locked()) {
    // On a new Hub nobody can sign in yet: start with creating the administrator.
    openAuth(state.setupRequired ? "setup" : "login");
    return { locked: true };
  }
  if (isAdmin()) {
    refreshManage();
    setInterval(() => { if (!document.hidden) refreshManage(); }, 5000);
  }
  return { locked: false };
}

/** Called when the live connection was refused: the session may have expired. */
export async function sessionStillValid() {
  try {
    const current = await api("GET", "/api/auth/state");
    return !(current.requireViewerLogin && !current.signedIn);
  } catch {
    return true;
  }
}