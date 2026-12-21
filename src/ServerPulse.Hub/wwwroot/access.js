import { timeFormat } from "./clock.js";
import { t, dictionaries, getLanguage } from "./i18n.js";
// Sign-in, first-time setup and the Manage panel. Everything here talks to /api/auth and /api/admin.
const byId = (id) => document.getElementById(id);
const requestHeaders = { "Content-Type": "application/json", "X-ServerPulse-Request": "1" };

let state = { setupRequired: false, signedIn: false, user: null, role: null, requireViewerLogin: false };
let manage = null;
let manageSnapshot = "";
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
    const error = new Error(translated ?? data?.error ?? t("error.http", { status: response.status }));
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
function askConfirm(message, confirmLabel = t("dialog.confirm")) {
  const dialog = byId("confirm-dialog");
  byId("confirm-message").textContent = message;
  byId("confirm-ok").textContent = confirmLabel;
  return new Promise((resolve) => {
    dialog.addEventListener("close", () => resolve(dialog.returnValue === "ok"), { once: true });
    dialog.returnValue = "cancel";
    dialog.showModal();
    byId("confirm-cancel").focus();
  });
}

function showError(id, message) {
  const target = byId(id);
  target.textContent = message ?? "";
  target.hidden = !message;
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
    if (byId("manage-dialog").open && snapshot !== manageSnapshot) renderManage();
    manageSnapshot = snapshot;
  } catch (error) {
    if (error.status === 401 || error.status === 403) location.reload();
  }
}

async function act(method, path, body) {
  showError("manage-error", "");
  try {
    await api(method, path, body);
    manageSnapshot = "";
    await refreshManage();
    renderManage();
  } catch (error) {
    showError("manage-error", error.message);
  }
}

function section(title) {
  const heading = element("h3", null, title);
  const list = element("ul", "manage-list");
  return { heading, list };
}

const manageTabs = [
  ["computers", t("manage.tab.computers")],
  ["checks", t("manage.tab.checks")],
  ["accounts", t("manage.tab.accounts")],
  ["updates", t("manage.tab.updates")],
  ["settings", t("manage.tab.settings")]
];
let manageTab = "computers";
const openAlertEditors = new Set();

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
  input.maxLength = maxLength;
  input.setAttribute("aria-label", ariaLabel);
  return input;
}

function alertEditor(machine) {
  const defaults = manage.alertDefaults ?? {};
  const custom = Object.values(machine.alerts ?? {}).some((value) => value !== null && value !== undefined);
  const details = element("details", "alert-editor");
  details.open = openAlertEditors.has(machine.name);
  details.addEventListener("toggle", () => (details.open ? openAlertEditors.add(machine.name) : openAlertEditors.delete(machine.name)));
  details.append(element("summary", null, custom ? "Alert levels: custom" : "Alert levels: Hub defaults"));
  const grid = element("div", "alert-fields");
  const fields = [["cpuRaisePercent", "CPU", defaults.cpuPercent], ["memoryRaisePercent", "Memory", defaults.memoryPercent], ["driveRaisePercent", "Drive", defaults.drivePercent]]
    .map(([key, name, fallback]) => {
      const label = element("label", null, `${name} alert at (%)`);
      const input = textField("number", machine.alerts?.[key], fallback ? `${fallback} (default)` : "Default", `${name} alert level for ${machine.name}`, 2);
      input.min = "10";
      input.max = "99";
      label.append(input);
      grid.append(label);
      return [key, input];
    });
  grid.append(button("Save alert levels", "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}/alerts`,
    Object.fromEntries(fields.map(([key, input]) => [key, input.value === "" ? null : Number(input.value)])))));
  details.append(grid, element("p", "muted quiet-detail", "Leave a box empty to use the Hub default. An alert clears 5 points below its level."));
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
  if (!update?.latestVersion) return { text: reported ? `Agent ${reported}` : "" };
  if (reported && versionAtLeast(reported, update.latestVersion)) return { text: `Up to date (${reported})` };
  if (update.queued?.some((name) => sameName(name, machine.name))) return { text: "Update queued: the Agent picks it up within a minute or two" };
  if (update.installing?.some((name) => sameName(name, machine.name))) return { text: "Installing: the Agent is restarting" };
  const stalled = Object.entries(update.stalled ?? {}).find(([name]) => sameName(name, machine.name))?.[1];
  if (stalled && reported) {
    const when = timeFormat({ hour: "2-digit", minute: "2-digit" }).format(new Date(stalled));
    return { text: `The update sent at ${when} did not finish (still ${reported}). See C:\\ProgramData\\ServerPulse\\update.log on that computer.`, canUpdate: true };
  }
  // The newest release is for this Agent when it reports an older version, whatever version the Hub runs.
  if (!reported) return { text: "Waiting for this computer's first report" };
  return { text: `Agent ${reported}`, canUpdate: true };
}

function updateControl(machine) {
  const state = updateState(machine);
  if (state.canUpdate) return button("Update", "", () => act("POST", `/api/admin/machines/${encodeURIComponent(machine.name)}/update`));
  return state.text ? element("span", "muted quiet-detail", state.text) : null;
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
  const input = textField("text", machine.displayName, "Display name", `Display name for ${machine.name}`, 64);
  const groupInput = textField("text", machine.group, "Group (optional)", `Group for ${machine.name}`, 40);
  groupInput.setAttribute("list", "manage-groups-list");
  const orderWrap = element("span", "order-buttons");
  const up = button("↑", "", () => moveMachine(index, -1));
  up.setAttribute("aria-label", `Move ${machine.name} up`);
  up.disabled = index <= 0;
  const down = button("↓", "", () => moveMachine(index, 1));
  down.setAttribute("aria-label", `Move ${machine.name} down`);
  down.disabled = index < 0 || index >= list.length - 1;
  orderWrap.append(up, down);
  row.append(rowHead(machine.name, machine.role), input, groupInput,
    button("Save", "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}`, { displayName: input.value, group: groupInput.value })),
    orderWrap);
  const update = updateControl(machine);
  if (update) row.append(update);
  row.append(button("Remove", "danger", async () => {
    if (await askConfirm(`Remove ${machine.name}? Its charts disappear until it is approved again.`, "Remove")) act("DELETE", `/api/admin/machines/${encodeURIComponent(machine.name)}`);
  }), alertEditor(machine));
  return row;
}

function pendingRow(pending) {
  const row = element("li", "manage-row");
  const input = textField("text", pending.fullName, "Display name (optional)", `Display name for ${pending.name}`, 64);
  row.append(rowHead(pending.fullName ?? pending.name, pending.fullName ? `reports as ${pending.name}` : null), input,
    button("Approve", "primary", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/approve`, { displayName: input.value })),
    button("Reject", "", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/reject`)));
  return row;
}

function userRow(user) {
  const row = element("li", "manage-row");
  const password = textField("password", "", "New password", `New password for ${user.name}`, 128);
  password.autocomplete = "new-password";
  row.append(rowHead(user.name, user.role === "admin" ? "administrator" : "read-only viewer"), password,
    button("Set password", "", () => {
      if (password.value) act("PUT", `/api/admin/users/${encodeURIComponent(user.name)}/password`, { newPassword: password.value });
    }),
    button("Remove", "danger", async () => {
      if (await askConfirm(`Remove the account ${user.name}?`, "Remove")) act("DELETE", `/api/admin/users/${encodeURIComponent(user.name)}`);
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
    input.maxLength = type === "password" ? 128 : 32;
    field.append(input);
    return [field, input];
  };
  const [nameField, name] = make("Name", "text", "off");
  const [passwordField, password] = make("Password (10+ characters)", "password", "new-password");
  const roleField = element("label", null, "Can");
  const role = element("select");
  role.append(new Option("Only view", "viewer"), new Option("Manage everything", "admin"));
  roleField.append(role);
  const submit = button("Add account", "primary", () => {});
  submit.type = "submit";
  form.append(nameField, passwordField, roleField, submit);
  form.addEventListener("submit", (event) => {
    event.preventDefault();
    act("POST", "/api/admin/users", { name: name.value.trim(), password: password.value, role: role.value });
  });
  return form;
}

function updateStatus(update) {
  if (!update?.enabled) return "Update checks are turned off (Hub:Updates:Enabled in the Hub settings).";
  if (update.error) return update.error;
  if (update.available) return `Version ${update.latestVersion} is available. This Hub runs ${update.currentVersion}. Update the Hub first, then the computers below.`;
  if (update.latestVersion) return `Up to date: this Hub runs ${update.currentVersion}, the latest release.`;
  return "Not checked yet. The Hub checks GitHub once a day.";
}

function computersTab() {
  const parts = [];
  if (manage.pending.length) {
    const waiting = section("Waiting for approval");
    waiting.list.append(...manage.pending.map(pendingRow));
    parts.push(waiting.heading, waiting.list);
  }
  const machines = section("Computers");
  if (manage.machines.length) machines.list.append(...manage.machines.map(machineRow));
  else machines.list.append(element("li", "muted", "No computers yet. Install the Agent on a computer with the install code, then approve it here."));
  parts.push(machines.heading, machines.list);
  if (!manage.pending.length) parts.push(element("p", "muted quiet-detail", "New computers appear here for approval after their Agent is installed with the install code."));
  return parts;
}

function checksTab() {
  const list = section("Network checks");
  const targets = manage.ping ?? [];
  if (targets.length) {
    for (const target of targets) {
      const row = element("li", "manage-row");
      row.append(rowHead(target.name, target.address), button("Remove", "danger", async () => {
        if (await askConfirm(`Stop checking ${target.name}? Its history is kept for 30 days.`, "Remove")) {
          await act("DELETE", `/api/admin/ping/${encodeURIComponent(target.id)}`);
          window.dispatchEvent(new Event("ping-changed"));
        }
      }));
      list.list.append(row);
    }
  } else {
    list.list.append(element("li", "muted", "Nothing is being checked yet. Add your router, a NAS or a public DNS server to see when the network drops."));
  }
  const form = element("form", "inline-form");
  const make = (label, placeholder, max) => {
    const field = element("label", null, label);
    const input = element("input");
    input.type = "text";
    input.placeholder = placeholder;
    input.maxLength = max;
    field.append(input);
    return [field, input];
  };
  const [nameField, name] = make("Name", "Router", 40);
  const [addressField, address] = make("Address", "192.168.1.1", 253);
  const submit = button("Add check", "primary", () => {});
  submit.type = "submit";
  form.append(nameField, addressField, submit);
  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    await act("POST", "/api/admin/ping", { name: name.value.trim(), address: address.value.trim() });
    window.dispatchEvent(new Event("ping-changed"));
  });
  return [list.heading, list.list, element("h3", null, "Add a check"), form,
    element("p", "muted quiet-detail", "The Hub sends three pings every 30 seconds. It only checks addresses on your network (10.x, 172.16-31.x, 192.168.x), Tailscale (100.64-127.x) and the public resolvers 1.1.1.1, 8.8.8.8 and 9.9.9.9. A target that does not answer three checks in a row raises one alert.")];
}

function accountsTab() {
  const accounts = section("Accounts");
  accounts.list.append(...manage.users.map(userRow));
  return [accounts.heading, accounts.list, element("h3", null, "Add an account"), addUserForm()];
}

// Updating the Hub itself: the Hub prepares a verified package and a SYSTEM task installed by the Hub setup swaps the files.
function hubUpdateBlock() {
  const update = manage.update;
  const hub = manage.hubUpdate;
  const parts = [];
  if (hub?.resultState && hub.resultState !== "ok") {
    parts.push(element("p", "form-error", hub.message ?? "The last Hub update did not finish."));
  } else if (hub?.resultState === "ok") {
    parts.push(element("p", "update-status", `The Hub was updated to ${hub.resultVersion}.`));
  }
  if (!update?.available) return parts;
  if (hub?.pending) {
    parts.push(element("p", "update-status", "The Hub update is ready. It is applied within a minute: the Hub restarts and this page reconnects. If the new version does not stay running, the old one is put back."));
  } else if (hub?.updaterInstalled) {
    const actions = element("div", "inline-form");
    actions.append(button(`Update the Hub to ${update.latestVersion}`, "primary", async () => {
      if (await askConfirm("The Hub restarts for about half a minute. Agents keep collecting and reconnect on their own.", "Update the Hub")) act("POST", "/api/admin/hub/update");
    }));
    parts.push(actions);
  } else {
    parts.push(element("p", "muted quiet-detail", "To update this Hub from here, run the Hub setup of the newest version once; it installs a small updater. After that this button does the rest."));
  }
  return parts;
}

function updatesTab() {
  const update = manage.update;
  const parts = [element("h3", null, "Version"), element("p", "update-status", updateStatus(update))];
  if (update?.checkedUtc) parts.push(element("p", "muted quiet-detail", `Last checked ${new Date(update.checkedUtc).toLocaleString()}.`));
  parts.push(...hubUpdateBlock());
  const actions = element("div", "inline-form");
  if (update?.enabled) actions.append(button("Check now", "", () => act("POST", "/api/admin/updates/check")));
  if (update?.latestVersion && manage.machines.some((machine) => updateState(machine).canUpdate)) {
    actions.append(button("Update all computers", "primary", async () => {
      if (await askConfirm("Restart every Agent service to install the new version?", "Update all")) act("POST", "/api/admin/machines/all/update");
    }));
  }
  if (actions.childElementCount) parts.push(actions);
  if (update?.latestVersion) {
    const list = section("Computers");
    for (const machine of manage.machines) {
      const row = element("li", "manage-row");
      row.append(rowHead(machine.displayName ?? machine.name, machine.displayName ? machine.name : null), ...[updateControl(machine)].filter(Boolean));
      list.list.append(row);
    }
    parts.push(list.heading, list.list);
  }
  parts.push(element("p", "muted quiet-detail", "An Agent downloads the package from this Hub, checks its SHA-256 and restarts itself. If the new version does not stay running, it puts the old one back."));
  return parts;
}

function settingsTab() {
  const row = element("label", "check-row");
  const box = element("input");
  box.type = "checkbox";
  box.checked = manage.requireViewerLogin;
  box.addEventListener("change", () => act("PUT", "/api/admin/settings/view-mode", { requireViewerLogin: box.checked }));
  row.append(box, element("span", null, "Require a sign-in to view the dashboard (otherwise anyone on the network can look; only administrators can change things)"));
  const megabytes = (manage.historyBytes ?? 0) / (1024 * 1024);
  return [element("h3", null, "Who can view the dashboard"), row, element("h3", null, "Chart history"),
    element("p", "muted quiet-detail", `Database size ${megabytes.toFixed(1)} MB. One-minute detail is kept 7 days and ten-minute detail 30 days (Hub:History in the Hub settings).`)];
}

function renderManage() {
  if (!manage) return;
  const tabs = element("div", "manage-tabs");
  tabs.setAttribute("role", "tablist");
  tabs.setAttribute("aria-label", "Manage sections");
  for (const [id, label] of manageTabs) {
    const text = id === "computers" && manage.pending.length ? `${label} (${manage.pending.length} waiting)` : label;
    const tab = element("button", null, text);
    tab.type = "button";
    tab.setAttribute("role", "tab");
    tab.setAttribute("aria-selected", String(id === manageTab));
    tab.addEventListener("click", () => {
      manageTab = id;
      renderManage();
      byId("manage-body").querySelector('[aria-selected="true"]')?.focus();
    });
    tabs.append(tab);
  }
  const panel = element("div", "manage-panel");
  panel.setAttribute("role", "tabpanel");
  panel.append(...{ computers: computersTab, checks: checksTab, accounts: accountsTab, updates: updatesTab, settings: settingsTab }[manageTab]());
  byId("manage-body").replaceChildren(tabs, panel);
}

async function openManage() {
  showError("manage-error", "");
  await refreshManage();
  manageSnapshot = JSON.stringify(manage, (key, value) => (key === "lastSeenUtc" || key === "historyBytes" ? undefined : value));
  renderManage();
  const dialog = byId("manage-dialog");
  if (!dialog.open) dialog.showModal();
}

/** True for a signed-in administrator; the dashboard shows administrator-only shortcuts on that. */
export const isAdminSession = () => isAdmin();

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
  byId("manage-close").addEventListener("click", () => byId("manage-dialog").close());
  byId("auth-form").addEventListener("submit", submitAuth);
  byId("auth-cancel").addEventListener("click", () => byId("auth-dialog").close());
  byId("auth-dialog").addEventListener("cancel", (event) => { if (locked()) event.preventDefault(); });
  if (locked()) {
    openAuth("login");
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