// Applies the saved theme before first paint; without a saved choice the page follows the system theme.
const storageKey = "serverpulse-theme";
const root = document.documentElement;
const system = matchMedia("(prefers-color-scheme: light)");

function saved() {
  try {
    const value = localStorage.getItem(storageKey);
    return value === "light" || value === "dark" ? value : null;
  } catch {
    return null;
  }
}

function current() {
  return saved() ?? (system.matches ? "light" : "dark");
}

function apply() {
  const choice = saved();
  if (choice) root.dataset.theme = choice;
  else delete root.dataset.theme;
  const active = current();
  root.dataset.resolvedTheme = active;
  const button = document.getElementById("theme-toggle");
  if (button) {
    const next = active === "light" ? "dark" : "light";
    button.textContent = next === "light" ? "Light theme" : "Dark theme";
    button.setAttribute("aria-label", `Switch to ${next} theme`);
  }
  document.dispatchEvent(new Event("themechange"));
}

apply();
system.addEventListener("change", apply);
document.addEventListener("DOMContentLoaded", () => {
  const button = document.getElementById("theme-toggle");
  button?.addEventListener("click", () => {
    try {
      localStorage.setItem(storageKey, current() === "light" ? "dark" : "light");
    } catch {
      // Without storage the choice lasts until reload.
      root.dataset.theme = current() === "light" ? "dark" : "light";
    }
    apply();
  });
  apply();
});
