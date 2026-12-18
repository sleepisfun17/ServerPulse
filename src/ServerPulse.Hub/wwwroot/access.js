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
    const error = new Error(data?.error ?? `The Hub answered HTTP ${response.status}.`);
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
function askConfirm(message, confirmLabel = "Confirm") {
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
    account.textContent = `Sign out (${state.user})`;
    account.hidden = false;
  } else if (state.setupRequired) {
    account.textContent = "Set up sign-in";
    account.hidden = false;
  } else {
    account.textContent = "Sign in";
    account.hidden = false;
  }
}

function openAuth(mode) {
  authMode = mode;
  const setup = mode === "setup";
  byId("auth-title").textContent = setup ? "Create the administrator" : "Sign in";
  byId("auth-hint").textContent = setup
    ? "Enter the setup code from data\\setup-code.txt in the Hub's install folder (the Hub setup can show it), then choose a name and a password of at least 10 characters."
    : locked() ? "Sign in to view the dashboard." : "Administrators sign in here to approve and manage computers.";
  byId("auth-code-field").hidden = !setup;
  byId("auth-submit").textContent = setup ? "Create account" : "Sign in";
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
    pending.textContent = `${data.pending.length} waiting for approval`;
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

function machineRow(machine) {
  const row = element("li", "manage-row");
  const label = element("span", "grow");
  label.append(element("strong", null, machine.name), element("span", "muted quiet-detail", ` · ${machine.role}`));
  const input = element("input");
  input.type = "text";
  input.value = machine.displayName ?? "";
  input.placeholder = "Display name";
  input.maxLength = 64;
  input.setAttribute("aria-label", `Display name for ${machine.name}`);
  row.append(label, input,
    button("Save name", "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}`, { displayName: input.value })),
    button("Remove", "danger", async () => {
      if (await askConfirm(`Remove ${machine.name}? Its charts disappear until it is approved again.`, "Remove")) act("DELETE", `/api/admin/machines/${encodeURIComponent(machine.name)}`);
    }));
  const levels = element("span", "alert-levels");
  const fields = [["cpuRaisePercent", "CPU %"], ["memoryRaisePercent", "Memory %"], ["driveRaisePercent", "Drive %"]].map(([key, label]) => {
    const field = element("input");
    field.type = "number";
    field.min = "10";
    field.max = "99";
    field.placeholder = label;
    field.value = machine.alerts?.[key] ?? "";
    field.setAttribute("aria-label", `${label} alert level for ${machine.name} (empty uses the Hub default)`);
    return [key, field];
  });
  if (manage.update?.available) {
    const queued = manage.update.queued?.some((name) => name.toLowerCase() === machine.name.toLowerCase());
    row.append(queued ? element("span", "muted quiet-detail", "Update queued") : button("Update", "", () => act("POST", `/api/admin/machines/${encodeURIComponent(machine.name)}/update`)));
  }
  levels.append(element("span", "muted quiet-detail", "Alert at "), ...fields.map(([, field]) => field),
    button("Save alert levels", "", () => act("PUT", `/api/admin/machines/${encodeURIComponent(machine.name)}/alerts`,
      Object.fromEntries(fields.map(([key, field]) => [key, field.value === "" ? null : Number(field.value)])))));
  row.append(levels);
  return row;
}

function updateBanner() {
  const update = manage.update;
  const box = element("div", "update-banner");
  if (!update?.enabled) {
    box.append(element("span", "muted quiet-detail", "Update checks are turned off (Hub:Updates:Enabled)."));
    return box;
  }
  const status = update.available
    ? `Version ${update.latestVersion} is available (this Hub runs ${update.currentVersion}). Update the Hub first with its setup wizard, then update the computers here.`
    : update.latestVersion ? `Up to date (${update.currentVersion}).` : "No published release has been found yet.";
  box.append(element("span", update.available ? "" : "muted quiet-detail", status));
  if (update.error) box.append(element("span", "muted quiet-detail", ` ${update.error}`));
  box.append(button("Check now", "", () => act("POST", "/api/admin/updates/check")));
  if (update.available && manage.machines.length) {
    box.append(button("Update all computers", "primary", async () => {
      if (await askConfirm("Restart every Agent service to install the new version?", "Update all")) act("POST", "/api/admin/machines/all/update");
    }));
  }
  return box;
}

function pendingRow(pending) {
  const row = element("li", "manage-row");
  const label = element("span", "grow");
  label.append(element("strong", null, pending.fullName ?? pending.name));
  if (pending.fullName) label.append(element("span", "muted quiet-detail", ` · reports as ${pending.name}`));
  const input = element("input");
  input.type = "text";
  input.value = pending.fullName ?? "";
  input.placeholder = "Display name (optional)";
  input.maxLength = 64;
  input.setAttribute("aria-label", `Display name for ${pending.name}`);
  row.append(label, input,
    button("Approve", "primary", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/approve`, { displayName: input.value })),
    button("Reject", "", () => act("POST", `/api/admin/machines/${encodeURIComponent(pending.name)}/reject`)));
  return row;
}

function userRow(user) {
  const row = element("li", "manage-row");
  const label = element("span", "grow");
  label.append(element("strong", null, user.name), element("span", "muted quiet-detail", ` · ${user.role === "admin" ? "administrator" : "read-only viewer"}`));
  const password = element("input");
  password.type = "password";
  password.placeholder = "New password";
  password.autocomplete = "new-password";
  password.maxLength = 128;
  password.setAttribute("aria-label", `New password for ${user.name}`);
  row.append(label, password,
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

function renderManage() {
  if (!manage) return;
  const body = byId("manage-body");
  const parts = [];

  const waiting = section("Waiting for approval");
  if (manage.pending.length) waiting.list.append(...manage.pending.map(pendingRow));
  else waiting.list.append(element("li", "muted", "No computers are waiting. Install the Agent on a computer with the install code and it shows up here."));
  parts.push(waiting.heading, waiting.list);

  parts.push(updateBanner());
  const machines = section("Computers");
  if (manage.machines.length) machines.list.append(...manage.machines.map(machineRow));
  else machines.list.append(element("li", "muted", "No computers are approved yet."));
  parts.push(machines.heading, machines.list);

  const accounts = section("Accounts");
  accounts.list.append(...manage.users.map(userRow));
  parts.push(accounts.heading, accounts.list, addUserForm());

  const settings = section("Who can view the dashboard");
  const row = element("label", "check-row");
  const box = element("input");
  box.type = "checkbox";
  box.checked = manage.requireViewerLogin;
  box.addEventListener("change", () => act("PUT", "/api/admin/settings/view-mode", { requireViewerLogin: box.checked }));
  row.append(box, element("span", null, "Require a sign-in to view the dashboard (otherwise anyone on the network can look, only administrators can change things)"));
  parts.push(settings.heading, row);

  const megabytes = (manage.historyBytes ?? 0) / (1024 * 1024);
  parts.push(element("p", "muted quiet-detail", `Chart history database: ${megabytes.toFixed(1)} MB. One-minute detail is kept 7 days and ten-minute detail 30 days (Hub:History in the Hub settings).`));

  body.replaceChildren(...parts);
}

async function openManage() {
  showError("manage-error", "");
  await refreshManage();
  manageSnapshot = JSON.stringify(manage, (key, value) => (key === "lastSeenUtc" || key === "historyBytes" ? undefined : value));
  renderManage();
  const dialog = byId("manage-dialog");
  if (!dialog.open) dialog.showModal();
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
  byId("pending-button").addEventListener("click", openManage);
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