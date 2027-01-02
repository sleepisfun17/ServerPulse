// Small themed replacements for controls the browser draws itself. The real <select> stays in the page (hidden) as the single
// source of truth, so the rest of the code keeps using select.value, options, disabled and the change event unchanged.

const nativeValue = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, "value");
let uid = 0;
let openMenu = null;

function closeMenu(immediate = false) {
  if (!openMenu) return;
  const { list, button, onOutside } = openMenu;
  openMenu = null;
  document.removeEventListener("pointerdown", onOutside, true);
  window.removeEventListener("resize", closeMenuNow);
  window.removeEventListener("scroll", closeOnPageScroll, true);
  button.setAttribute("aria-expanded", "false");
  list.classList.remove("open");
  if (immediate || matchMedia("(prefers-reduced-motion: reduce)").matches) list.remove();
  else setTimeout(() => list.remove(), 120);
}
const closeMenuNow = () => closeMenu(true);
// The page scrolling away from the button closes the menu; the menu scrolling its own options does not.
const closeOnPageScroll = (event) => { if (!openMenu?.list.contains(event.target)) closeMenu(true); };

function enhance(select) {
  if (select.dataset.enhanced || select.multiple || select.size > 1) return;
  select.dataset.enhanced = "true";
  const wrapper = document.createElement("div");
  wrapper.className = "ui-select";
  const button = document.createElement("button");
  button.type = "button";
  button.className = "ui-select-button";
  button.setAttribute("aria-haspopup", "listbox");
  button.setAttribute("aria-expanded", "false");
  const text = document.createElement("span");
  text.className = "ui-select-text";
  button.append(text);
  select.before(wrapper);
  wrapper.append(button, select);
  select.classList.add("ui-select-native");
  select.tabIndex = -1;
  select.setAttribute("aria-hidden", "true");

  const label = () => select.getAttribute("aria-label") ?? select.labels?.[0]?.textContent?.trim() ?? "";
  const refresh = () => {
    const option = select.options[select.selectedIndex];
    text.textContent = option?.textContent ?? "";
    button.disabled = select.disabled;
    wrapper.dataset.disabled = String(select.disabled);
    button.setAttribute("aria-label", `${label()}${label() ? ": " : ""}${option?.textContent ?? ""}`.trim());
  };

  // Code sets select.value directly; that raises no event, so the button is refreshed from the setter.
  Object.defineProperty(select, "value", {
    configurable: true,
    get() { return nativeValue.get.call(this); },
    set(value) { nativeValue.set.call(this, value); refresh(); }
  });
  new MutationObserver(refresh).observe(select, { childList: true, subtree: true, attributes: true, attributeFilter: ["disabled", "label"] });
  select.addEventListener("change", refresh);
  select.labels?.forEach((node) => node.addEventListener("click", () => button.focus()));

  const choose = (index) => {
    if (index < 0 || index >= select.options.length || select.options[index].disabled) return;
    const changed = select.selectedIndex !== index;
    select.selectedIndex = index;
    refresh();
    if (changed) select.dispatchEvent(new Event("change", { bubbles: true }));
  };

  const open = () => {
    if (select.disabled || openMenu?.button === button) return;
    closeMenu(true);
    const list = document.createElement("div");
    list.className = "ui-listbox";
    list.setAttribute("role", "listbox");
    list.tabIndex = -1;
    list.id = `ui-list-${++uid}`;
    list.setAttribute("aria-label", label());
    let active = Math.max(0, select.selectedIndex);
    const items = [...select.options].map((option, index) => {
      const item = document.createElement("div");
      item.className = "ui-option";
      item.id = `${list.id}-${index}`;
      item.setAttribute("role", "option");
      item.setAttribute("aria-selected", String(index === select.selectedIndex));
      item.setAttribute("aria-disabled", String(option.disabled));
      item.textContent = option.textContent;
      item.addEventListener("pointermove", () => setActive(index));
      item.addEventListener("click", () => { choose(index); closeMenu(); button.focus(); });
      list.append(item);
      return item;
    });
    function setActive(index) {
      active = Math.min(items.length - 1, Math.max(0, index));
      items.forEach((item, i) => item.classList.toggle("active", i === active));
      list.setAttribute("aria-activedescendant", items[active]?.id ?? "");
      const item = items[active];
      if (item) {
        // Scroll only the menu itself (scrollIntoView could move the whole page).
        if (item.offsetTop < list.scrollTop) list.scrollTop = item.offsetTop - 4;
        else if (item.offsetTop + item.offsetHeight > list.scrollTop + list.clientHeight) list.scrollTop = item.offsetTop + item.offsetHeight - list.clientHeight + 4;
      }
    }
    let typed = "";
    let typedAt = 0;
    list.addEventListener("keydown", (event) => {
      if (event.key === "ArrowDown") setActive(active + 1);
      else if (event.key === "ArrowUp") setActive(active - 1);
      else if (event.key === "Home") setActive(0);
      else if (event.key === "End") setActive(items.length - 1);
      else if (event.key === "Enter" || event.key === " ") { choose(active); closeMenu(); button.focus(); }
      else if (event.key === "Escape") { closeMenu(); button.focus(); }
      else if (event.key === "Tab") closeMenu();
      else if (event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
        typed = Date.now() - typedAt > 700 ? event.key.toLowerCase() : typed + event.key.toLowerCase();
        typedAt = Date.now();
        const found = [...select.options].findIndex((option) => option.textContent.trim().toLowerCase().startsWith(typed));
        if (found >= 0) setActive(found);
      } else return;
      event.preventDefault();
      event.stopPropagation();   // an Escape here must not also close the dialog the menu sits in
    });

    // Inside a modal dialog the menu has to live in the dialog, or the page behind it would swallow the clicks.
    (select.closest("dialog") ?? document.body).append(list);
    const rect = button.getBoundingClientRect();
    const room = (below) => (below ? innerHeight - rect.bottom : rect.top) - 12;
    const below = room(true) >= Math.min(220, list.scrollHeight) || room(true) >= room(false);
    list.style.minWidth = `${Math.min(rect.width, innerWidth - 16)}px`;
    list.style.maxWidth = `${innerWidth - 16}px`;
    list.style.maxHeight = `${Math.max(120, Math.min(320, room(below)))}px`;
    list.style.left = `${Math.max(8, Math.min(rect.left, innerWidth - Math.max(rect.width, list.offsetWidth) - 8))}px`;
    list.style[below ? "top" : "bottom"] = below ? `${rect.bottom + 4}px` : `${innerHeight - rect.top + 4}px`;
    const onOutside = (event) => { if (!list.contains(event.target) && !button.contains(event.target)) closeMenu(); };
    document.addEventListener("pointerdown", onOutside, true);
    window.addEventListener("resize", closeMenuNow);
    window.addEventListener("scroll", closeOnPageScroll, true);
    openMenu = { list, button, onOutside };
    button.setAttribute("aria-expanded", "true");
    setActive(active);
    requestAnimationFrame(() => list.classList.add("open"));
    list.focus({ preventScroll: true });
  };

  button.addEventListener("click", () => (openMenu?.button === button ? closeMenu() : open()));
  button.addEventListener("keydown", (event) => {
    if (["ArrowDown", "ArrowUp"].includes(event.key)) { event.preventDefault(); open(); }
  });
  refresh();
}

function enhanceAll(root) {
  if (root.matches?.("select")) enhance(root);
  root.querySelectorAll?.("select").forEach(enhance);
}

enhanceAll(document);
// Selects the page creates later (Manage builds its forms on demand) get the same treatment.
new MutationObserver((records) => {
  for (const record of records) for (const node of record.addedNodes) if (node.nodeType === 1) enhanceAll(node);
}).observe(document.documentElement, { childList: true, subtree: true });

// Keeps one element per key and only changes what is inside it, so keyboard focus and clicks survive live updates.
export function syncKeyed(container, items, keyOf, create, update) {
  const existing = new Map([...container.children].map((child) => [child.dataset.key, child]));
  const wanted = items.map((item) => {
    const key = String(keyOf(item));
    const node = existing.get(key) ?? create(key);
    node.dataset.key = key;
    update(node, item);
    return node;
  });
  for (const child of [...container.children]) if (!wanted.includes(child)) child.remove();
  wanted.forEach((node, index) => {
    if (container.children[index] !== node) container.insertBefore(node, container.children[index] ?? null);
  });
}

// Smooth exit for <dialog> modals (140ms asymmetric exit, skipped under reduced motion).
export function closeDialog(dialog, returnValue) {
  if (!dialog?.open || dialog.classList.contains("closing")) return;
  if (matchMedia("(prefers-reduced-motion: reduce)").matches) {
    dialog.close(returnValue);
    return;
  }
  dialog.classList.add("closing");
  const finish = () => {
    dialog.classList.remove("closing");
    if (dialog.open) dialog.close(returnValue);
  };
  dialog.addEventListener("animationend", finish, { once: true });
  setTimeout(finish, 180);
}

// Backdrop click closes modal dialogs unless the page is locked behind sign-in.
document.addEventListener("click", (event) => {
  const dialog = event.target;
  if (dialog?.tagName !== "DIALOG" || !dialog.open) return;
  if (dialog.id === "auth-dialog" && document.body.hasAttribute("data-locked")) return;
  const rect = dialog.getBoundingClientRect();
  if (event.clientX < rect.left || event.clientX > rect.right || event.clientY < rect.top || event.clientY > rect.bottom) {
    closeDialog(dialog, dialog.id === "confirm-dialog" ? "cancel" : "");
  }
});

// Smooth height reveal for inline <details> elements (200ms in, 140ms out); skips popover menus and reduced motion.
const sliding = new WeakMap();
function slideDetails(details, open) {
  const from = details.offsetHeight;
  sliding.get(details)?.anim.cancel();
  sliding.delete(details);
  details.open = open;
  if (matchMedia("(prefers-reduced-motion: reduce)").matches || !details.animate) return;
  const to = details.offsetHeight;
  if (!open) details.open = true;
  details.style.overflow = "hidden";
  const anim = details.animate([{ height: `${from}px` }, { height: `${to}px` }], {
    duration: open ? 200 : 140,
    easing: open ? "cubic-bezier(0.22, 1, 0.36, 1)" : "cubic-bezier(0.4, 0, 1, 1)",
    fill: "forwards"
  });
  sliding.set(details, { anim, open });
  anim.onfinish = () => {
    details.open = open;
    anim.cancel();
    details.style.overflow = "";
    sliding.delete(details);
  };
}
document.addEventListener("click", (event) => {
  const summary = event.target.closest?.("summary");
  const details = summary?.parentElement;
  if (!details || details.tagName !== "DETAILS" || details.classList.contains("display-menu")) return;
  event.preventDefault();
  const next = !(sliding.has(details) ? sliding.get(details).open : details.open);
  slideDetails(details, next);
});
