// Records the scenes in a real browser. Usage: node record.mjs [scene ...] [--ja]
// Writes clips/<scene>.mp4 and <scene>.json, or clips/ja with --ja (when and where it clicked and moved). Needs FFmpeg and sharp.
import { execFileSync } from "node:child_process";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import sharp from "sharp";
import { clips, japanese, newRun, now, serve } from "./app.mjs";
import { openBrowser, sleep } from "./browser.mjs";

/** Width and height times scale must be even numbers, or the video cannot be saved. */
const desktop = { width: 800, height: 768, scale: 2 };
/** A narrow window gives larger text, for scenes about one panel. */
const narrow = { width: 600, height: 576, scale: 2.5 };
const wide = { width: 1100, height: 686, scale: 2 };
const wideNarrow = { width: 802, height: 500, scale: 2 };
const phone = { width: 390, height: 700, scale: 3, mobile: true };
const FPS = 60;

/** Elements are found by CSS selector, and by visible text when given. */
const find = (selector, text) => `[...document.querySelectorAll(${JSON.stringify(selector)})].find((e) => e.getClientRects().length && ${text ? `new RegExp(${JSON.stringify(text)}, "i").test(e.getAttribute("aria-label") + " " + e.textContent)` : "true"})`;
const card = (name) => find(".node-card", name);
const hide = (selector) => `document.querySelectorAll(${JSON.stringify(selector)}).forEach((e) => { e.style.visibility = "hidden"; })`;

/**
 * One entry per scene. `before` prepares the page off camera, `act` is what gets filmed.
 * Desktop scenes need `pointer`, where the mouse starts; phone scenes use `tap` and have no pointer.
 * `cue` makes the made-up network do something (see the end of hub.js) and marks the time for the sound.
 */
const scenes = {
  // The panels around the pings stay out of the picture: they give away the answer.
  pings: {
    screen: narrow, pointer: [470, 500],
    async before({ evaluate, glide }) { await evaluate(hide("#alerts-panel, #connect-panel")); await glide("document.querySelector('#ping-panel')", 105, 1); },
    async act({ click, rest }) {
      await rest(700);
      await click(find("#ping-list button", "Cloudflare"), 600);
      await rest(700);
      await click(find("#ping-list button", "Google"), 400);
      await rest(1300);
    },
  },
  overview: {
    pointer: [610, 560],
    async act({ glide, rest }) {
      await rest(1700);
      await glide(card("DESIGN-PC"), 130, 1700);
      await rest(2300);
    },
  },
  offline: {
    pointer: [600, 520],
    async before({ glide }) { await glide(card("MEETING-PC"), 270, 1); },
    async act({ cue, glide, rest }) {
      await rest(1200);
      await cue("offline", "MEETING-PC");
      await rest(1700);
      await glide("document.querySelector('h1, h2')", 110, 1500);
      await rest(2300);
    },
  },
  drops: {
    screen: narrow, pointer: [330, 520],
    async before({ evaluate, glide, rest }) { await evaluate("promo.offline('MEETING-PC')"); await rest(400); await glide("document.querySelector('#active-alerts')", 90, 1); },
    async act({ cue, click, rest }) {
      await rest(900);
      await cue("drops");
      await rest(2900);
      await click(find("button.alert-node", "Internet|インターネット"), 600);
      await rest(2300);
      await click(find("#connect-list button", "Google"), 600);
      await rest(1900);
    },
  },
  history: {
    pointer: [420, 420],
    async before({ glide }) { await glide(card("DESIGN-PC"), 260, 1); },
    async act({ click, rest, until }) {
      await rest(350);
      await click(`${card("DESIGN-PC")}.querySelector("a, button")`, 500);
      await until("location.hash.includes('DESIGN-PC')");
      await rest(700);
      await click(find("[data-range='24h']"), 450);
      await rest(650);
      await click(find("[data-range='7d']"), 260);
      await rest(650);
      await click(find("[data-range='30d']"), 260);
      await rest(2300);
    },
  },
  phone: {
    screen: phone,
    async before({ evaluate, rest }) { await evaluate("promo.offline('MEETING-PC'); promo.drops()"); await rest(400); },
    async act({ glide, rest }) { await rest(900); await glide(card("FILES-01"), 90, 1500); await rest(1300); },
  },
};

// The wide tour: the same story with more time, and three scenes more.
const overviewTitle = "document.querySelector('#overview-title')";
Object.assign(scenes, {
  "tour-pings": {
    ...scenes.pings, screen: wideNarrow, pointer: [640, 450],
    async before({ evaluate, glide }) { await evaluate(hide("#alerts-panel, #connect-panel")); await glide("document.querySelector('#ping-panel')", 66, 1); },
    async act({ click, rest }) {
      await rest(1300);
      await click(find("#ping-list button", "Cloudflare"), 600);
      await rest(1300);
      await click(find("#ping-list button", "Google"), 400);
      await rest(2000);
    },
  },
  "tour-overview": {
    screen: wide, pointer: [800, 560],
    async act({ glide, rest }) { await rest(4200); await glide(card("DESIGN-PC"), 200, 1600); await rest(3000); },
  },
  "tour-offline": {
    screen: wide, pointer: [560, 600],
    async before({ glide }) { await glide(card("MEETING-PC"), 200, 1); },
    async act({ cue, glide, rest }) { await rest(1900); await cue("offline", "MEETING-PC"); await rest(2300); await glide(overviewTitle, 110, 1400); await rest(3800); },
  },
  "tour-drops": {
    ...scenes.drops, screen: wideNarrow, pointer: [470, 440],
    async act({ cue, click, rest }) {
      await rest(1300);
      await cue("drops");
      await rest(4300);
      await click(find("button.alert-node", "Internet|インターネット"), 700);
      await rest(3400);
      await click(find("#connect-list button", "Google"), 600);
      await rest(2600);
    },
  },
  "tour-history": {
    screen: wide, pointer: [560, 520],
    async before({ glide }) { await glide(card("DESIGN-PC"), 260, 1); },
    async act({ click, rest, until }) {
      await rest(600);
      await click(`${card("DESIGN-PC")}.querySelector("a, button")`, 600);
      await until("location.hash.includes('DESIGN-PC')");
      await rest(1300);
      await click(find("[data-range='24h']"), 700);
      await rest(900);
      // On this width the buttons move to their own row once there are more of them.
      await click(find("[data-range='7d']"), 750);
      await rest(900);
      await click(find("[data-range='30d']"), 260);
      await rest(3400);
    },
  },
  "tour-hyperv": {
    screen: wide, pointer: [700, 560],
    async act({ click, glide, rest, until }) {
      await rest(500);
      await click(`${card("HYPERV-01")}.querySelector("a, button")`, 700);
      await until("location.hash.includes('HYPERV-01')");
      await rest(1300);
      await glide("[...document.querySelectorAll('h3')].find((e) => /Hyper-V (virtual|仮想)/.test(e.textContent))", 60, 2000);
      await rest(4200);
    },
  },
  "tour-hourly": {
    screen: wide, pointer: [420, 430],
    async before({ evaluate, rest }) { await evaluate("location.hash = '#/node/SQL-01'"); await rest(900); },
    async act({ click, choose, rest, until }) {
      await rest(400);
      await click(find("#hourly-tab"), 500);
      await until("document.querySelectorAll('#hourly-rows tr').length > 100");
      await rest(1900);
      await choose("document.querySelector('#hourly-sort')", "peak", 800);
      await rest(3300);
    },
  },
  "tour-language": {
    screen: wide, pointer: [560, 300],
    async act({ click, rest, until }) {
      await rest(500);
      await click(find("#display-menu summary"), 600);
      await rest(500);
      const other = japanese ? "en" : "ja";
      await click(find(`[data-lang='${other}']`), 450);
      await until(`document.documentElement.lang === '${other}' && document.querySelectorAll('.node-card').length === 6`);
      await rest(1500);
      await click(find("#theme-toggle"), 450);
      await rest(2300);
    },
  },
});

/** The percentage of the screen that clearly differs. The same screen gives up to 0.3 (compression, text cursor), one missed step 0.8 or more. */
async function difference(...pictures) {
  const [a, b] = await Promise.all(pictures.map((picture) => sharp(picture).resize(195, 350, { fit: "fill" }).greyscale().raw().toBuffer()));
  return (a.filter((value, i) => Math.abs(value - b[i]) > 45).length / a.length) * 100;
}

async function record(run, name, index, attempt) {
  const { before, act, screen = desktop, pointer } = scenes[name];
  const limit = setTimeout(() => { console.error(`${name}: took too long`); process.exit(1); }, 45_000);
  const app = await serve();
  const page = await openBrowser({ port: 9510 + index, now, ...screen });
  try {
    const { send, evaluate, until } = page;
    await page.theme("dark");
    // Only when nothing is chosen yet: one scene switches the language.
    if (japanese) await send("Page.addScriptToEvaluateOnNewDocument", { source: 'try { localStorage.getItem("site-lang") ?? localStorage.setItem("site-lang", "jp"); } catch { /* about:blank */ }' });
    await page.open(`${app.base}/`);
    let started = null;
    const taps = [];
    const moves = [];
    const cues = [];
    const elapsed = () => (performance.now() - started) / 1000;
    let mouse = pointer;
    const middle = async (element) => {
      await until(`!!(${element})`);
      const [x, y] = await evaluate(`(() => { const r = (${element}).getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()`);
      if (y < 0 || y > screen.height) throw new Error(`Off screen (${Math.round(y)}): ${element}`);
      return [Math.round(x), Math.round(y)];
    };
    /** Glides the mouse to the element. The video draws the pointer itself, with the same easing. */
    const move = async (element, ms = 420) => {
      const [x, y] = await middle(element);
      const [fromX, fromY] = mouse;
      const begin = performance.now();
      if (started) moves.push({ t: elapsed(), length: ms / 1000, x, y });
      for (let p = 0; p < 1;) {
        p = Math.min(1, (performance.now() - begin) / ms);
        const eased = p < 0.5 ? 2 * p * p : 1 - (2 - 2 * p) ** 2 / 2;
        send("Input.dispatchMouseEvent", { type: "mouseMoved", x: fromX + (x - fromX) * eased, y: fromY + (y - fromY) * eased });
        await sleep(16);
      }
      mouse = [x, y];
    };
    const click = async (element, ms) => {
      await move(element, ms);
      const [x, y] = mouse;
      if (started) taps.push({ t: elapsed(), x, y });
      send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 1 });
      await sleep(60);
      send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 1 });
      await sleep(180);
    };
    const tap = async (element) => {
      const [x, y] = await middle(element);
      if (started) taps.push({ t: elapsed(), x, y });
      // Not awaited: the browser can hold back its answer while it is recording.
      send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [{ x, y }] });
      await sleep(60);
      send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
      await sleep(220);
    };
    const tools = {
      evaluate, until, tap, click, move, rest: sleep,
      /** Picks from a list. The open list is drawn by the system and can't be filmed, so only the click and the result show. */
      choose: async (element, value, ms) => {
        await move(element, ms);
        taps.push({ t: elapsed(), x: mouse[0], y: mouse[1] });
        await sleep(180);
        await evaluate(`(() => { const list = ${element}; list.value = ${JSON.stringify(value)}; list.dispatchEvent(new Event("change", { bubbles: true })); })()`);
      },
      cue: async (name, ...values) => { cues.push({ t: elapsed(), name }); await evaluate(`promo[${JSON.stringify(name)}](...${JSON.stringify(values)})`); },
      type: async (text) => { for (const letter of text) { await send("Input.insertText", { text: letter }); await sleep(85); } },
      press: async (key) => {
        for (const type of ["keyDown", "keyUp"]) await send("Input.dispatchKeyEvent", { type, key, code: key, windowsVirtualKeyCode: 13, text: type === "keyDown" ? "\r" : undefined });
        await sleep(150);
      },
      /** Scrolls until the element is `top` pixels below the top of the screen. */
      glide: (element, top, ms) => evaluate(`new Promise((done) => {
        const target = ${element};
        let box = target.parentElement;
        while (box && !(box.scrollHeight > box.clientHeight + 1 && /auto|scroll/.test(getComputedStyle(box).overflowY))) box = box.parentElement;
        box ??= document.scrollingElement;
        const from = box.scrollTop, by = target.getBoundingClientRect().top - ${top}, start = performance.now();
        // An idle headless browser can stop drawing. The timer keeps the scroll going, and scrolling makes it draw again.
        const soon = (next) => { const timer = setTimeout(run, 50); const frame = requestAnimationFrame(run); function run() { clearTimeout(timer); cancelAnimationFrame(frame); next(); } };
        soon(function step() {
          const p = Math.max(0, Math.min(1, (performance.now() - start) / ${ms}));
          box.scrollTo({ top: from + by * (p < .5 ? 4 * p ** 3 : 1 - (2 - 2 * p) ** 3 / 2), behavior: "instant" });
          p < 1 ? soon(step) : done(true);
        });
      })`),
    };
    await before?.(tools);
    mouse = pointer;
    await sleep(500);

    const folder = join(run, `${name}-frames-${attempt}`);
    mkdirSync(folder);
    const frames = [];
    /** `until`: only for a screenshot, when it was ready. */
    const keep = (data, time, until) => {
      const file = `${String(frames.length).padStart(5, "0")}.jpg`;
      frames.push({ file, time, until });
      writeFileSync(join(folder, file), Buffer.from(data, "base64"));
    };
    page.onFrame(({ data, metadata }) => keep(data, metadata.timestamp));
    const cast = () => send("Page.startScreencast", { format: "jpeg", quality: 92, everyNthFrame: 1 });
    await cast();
    while (!frames.length) await sleep(10);
    const clockStart = Date.now() / 1000;
    started = performance.now();
    // The stream sometimes goes quiet while the page still moves. A screenshot fills the hole and makes the browser draw again.
    let looking = false;
    const watchdog = setInterval(async () => {
      if (looking || Date.now() / 1000 - frames.at(-1).time < 0.15) return;
      looking = true;
      const time = Date.now() / 1000;
      // A page that reloads never answers, so the wait has an end.
      await Promise.race([send("Page.captureScreenshot", { format: "jpeg", quality: 92 }).then(({ data }) => keep(data, time, Date.now() / 1000), () => {}), sleep(400)]);
      looking = false;
    }, 50);
    await act(tools);
    const length = (performance.now() - started) / 1000;
    clearInterval(watchdog);
    while (looking) await sleep(10);
    await send("Page.stopScreencast");
    // When the stream woke up during a screenshot, the screenshot may show a later moment than the frame after it: a jump back. The stream is enough then.
    const streamed = frames.filter(({ until }) => !until);
    frames.splice(0, frames.length, ...frames.filter(({ time, until }) => !until || !streamed.some((frame) => frame.time > time && frame.time <= until)));
    frames.sort((a, b) => a.time - b.time);
    const gap = Math.max(...frames.map(({ time }, i) => (frames[i + 1]?.time ?? clockStart + length) - time));
    // Quiet moments are photographed too, so a long gap means the recording froze.
    if (gap > 0.6) throw new Error(`the recording froze for ${gap.toFixed(1)} seconds, record it again`);
    const off = await difference(join(folder, frames.at(-1).file), await page.screenshot());
    if (off > 0.6) throw new Error(`the recording stopped before the scene did (${off.toFixed(1)}% differs)`);

    // Frames only arrive when something moves, so each one is held until the next.
    const at = frames.map(({ time }, i) => (i ? Math.max(0, time - clockStart) : 0));
    const list = frames.map(({ file }, i) => `file '${file}'\nduration ${Math.max(0.001, (at[i + 1] ?? length) - at[i]).toFixed(4)}`).join("\n");
    writeFileSync(join(folder, "frames.txt"), `${list}\nfile '${frames.at(-1).file}'\n`);
    mkdirSync(clips, { recursive: true });
    execFileSync("ffmpeg", ["-v", "error", "-y", "-f", "concat", "-i", join(folder, "frames.txt"), "-vf", `fps=${FPS},tpad=stop_mode=clone:stop_duration=5`, "-t", length.toFixed(3),
      "-c:v", "libx264", "-preset", "fast", "-crf", "14", "-g", String(FPS / 2), "-pix_fmt", "yuv420p", "-movflags", "+faststart", join(clips, `${name}.mp4`)]);
    writeFileSync(join(clips, `${name}.json`), JSON.stringify({ length, ...screen, pointer, moves, taps, cues }, null, 1));
    console.log(`${name}: ${length.toFixed(1)}s, ${frames.length} frames, longest gap ${Math.round(Math.max(...[...at.slice(1), length].map((time, i) => time - at[i])) * 1000)}ms, ${taps.length} taps${page.errors.length ? `, page errors: ${page.errors.join("; ")}` : ""}`);
  } catch (error) {
    writeFileSync(join(run, `${name}-failed.png`), await page.screenshot());
    throw new Error(`${name}: ${error.message}\nSee ${join(run, `${name}-failed.png`)}`);
  } finally {
    clearTimeout(limit);
    page.close();
    app.stop();
  }
}

process.setMaxListeners(200);
const chosen = process.argv.slice(2).filter((word) => !word.startsWith("--"));
const names = chosen.length ? chosen : Object.keys(scenes);
const unknown = names.filter((name) => !Object.hasOwn(scenes, name));
if (unknown.length) throw new Error(`Unknown scene: ${unknown.join(", ")}. Choose from ${Object.keys(scenes).join(", ")}.`);
const run = newRun();
let failed = false;
// One at a time: recordings side by side make each other stall for seconds.
for (const [index, name] of names.entries()) {
  // A freeze is bad luck, so the scene gets three tries.
  for (let attempt = 1; ; attempt += 1) {
    const error = await record(run, name, index, attempt).then(() => null, (reason) => reason);
    if (!error) break;
    console.error(error.message);
    if (attempt === 3 || !/recording/.test(error.message.split("\n")[0])) { failed = true; break; }
  }
}
process.exit(failed ? 1 : 0);
