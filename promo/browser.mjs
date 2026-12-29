// Drives Microsoft Edge (or CHROME_PATH) through DevTools: real taps, screenshots and screen recordings. Needs Node 22+.
import { spawn } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const EXE = process.env.CHROME_PATH ?? "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe";
export const sleep = (ms) => new Promise((done) => setTimeout(done, ms));

/** `now` is the made-up date and time the page sees. */
export async function openBrowser({ port, now, width, height, scale = 1, mobile = false }) {
  const profile = mkdtempSync(join(tmpdir(), "serverpulse-promo-"));
  // Edge holds on to its files for a moment after it closes.
  const tidy = () => { browser.kill(); try { rmSync(profile, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 }); } catch { /* left for the system to clear */ } };
  const browser = spawn(EXE, ["--headless=new", "--no-first-run", "--hide-scrollbars",
    "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows", "--force-color-profile=srgb",
    // With the graphics card, a hidden browser sometimes stops drawing for seconds.
    "--disable-gpu",
    // Recordings only come out at full sharpness when the browser itself runs at this scale.
    `--force-device-scale-factor=${scale}`, `--window-size=${width},${height}`,
    `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, "about:blank"], { stdio: "ignore" });
  let target;
  for (let tries = 0; tries < 100 && !target; tries += 1) {
    await sleep(150);
    target = await fetch(`http://127.0.0.1:${port}/json`).then((r) => r.json()).then((list) => list.find(({ type }) => type === "page")).catch(() => null);
  }
  // Also when the script stops early, so no browser is left running.
  process.once("exit", tidy);
  if (!target) { browser.kill(); throw new Error("The browser did not start."); }
  const socket = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise((done) => { socket.onopen = done; });
  const waiting = new Map();
  const errors = [];
  let last = 0;
  let onFrame = null;
  const send = (method, params = {}) => new Promise((done, fail) => {
    waiting.set(++last, ({ result, error }) => (error ? fail(new Error(`${method}: ${error.message}`)) : done(result)));
    socket.send(JSON.stringify({ id: last, method, params }));
  });
  socket.onmessage = ({ data }) => {
    const message = JSON.parse(data);
    if (message.id) { waiting.get(message.id)?.(message); waiting.delete(message.id); return; }
    if (message.method === "Page.screencastFrame") {
      send("Page.screencastFrameAck", { sessionId: message.params.sessionId }).catch(() => {});
      onFrame?.(message.params);
    }
    if (message.method === "Runtime.exceptionThrown") errors.push(message.params.exceptionDetails.exception?.description ?? "exception");
    if (message.method === "Log.entryAdded" && message.params.entry.level === "error") errors.push(`${message.params.entry.text} ${message.params.entry.url ?? ""}`);
  };
  for (const domain of ["Page", "Runtime", "Log", "Network"]) await send(`${domain}.enable`);
  await send("Page.addScriptToEvaluateOnNewDocument", { source: `{
    const Real = Date, offset = ${Date.parse(now)} - ${Date.now()};
    window.Date = class Date extends Real { constructor(...a) { if (a.length) super(...a); else super(Real.now() + offset); } static now() { return Real.now() + offset; } };
  }` });

  await send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: scale, mobile });
  await send("Emulation.setTouchEmulationEnabled", { enabled: mobile });

  const evaluate = async (expression) => {
    const { result, exceptionDetails } = await send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
    if (exceptionDetails) throw new Error(`${expression}\n${exceptionDetails.exception?.description}`);
    return result.value;
  };
  const until = async (expression, timeout = 10_000) => {
    for (const end = performance.now() + timeout; performance.now() < end; await sleep(50)) if (await evaluate(expression).catch(() => false)) return;
    throw new Error(`Never became true: ${expression}`);
  };
  return {
    send, evaluate, until, errors,
    onFrame: (handler) => { onFrame = handler; },
    /** `still` asks for reduced motion, so charts appear finished. */
    theme: (value, still = false) => send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-color-scheme", value }, { name: "prefers-reduced-motion", value: still ? "reduce" : "no-preference" }] }),
    open: async (url) => {
      await send("Page.navigate", { url });
      await until(`location.href === ${JSON.stringify(url)} && document.readyState === "complete" && !!document.querySelector("h1")`);
      await evaluate("document.fonts.ready.then(() => true)");
      await sleep(1200);
    },
    screenshot: async () => Buffer.from((await send("Page.captureScreenshot", { format: "png" })).data, "base64"),
    close: () => { socket.close(); tidy(); },
  };
}
