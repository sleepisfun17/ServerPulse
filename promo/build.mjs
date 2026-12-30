// Cuts the recorded scenes and renders a video. Usage: node build.mjs <short | tour> [--draft] [--ja]
import { execFile, spawnSync } from "node:child_process";
import { cpSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { promisify } from "node:util";
import { clips, japanese, newRun, product, promo } from "./app.mjs";

const draft = process.argv.includes("--draft");
const FPS = 30;
const OUTRO = 3.6;
/** How long a scene stays under the next one while that slides in. */
const TAIL = 0.4;

/**
 * Adapt. from, to: seconds of the recording. speed: how much faster it plays. hold: extra seconds on the last picture.
 * camera: [seconds of the recording, zoom, x, y]. x and y are places on the recorded screen.
 */
const short = [
  { id: "pings", heading: "Pings fine. Internet<br>still drops?", detail: "Every check answers, yet pages keep failing.", camera: [[0, 1.04, 295, 300]] },
  { id: "overview", heading: "Every computer<br>on one page.", detail: "Processor, memory, drives and temperature, live.", camera: [[0, 1, 400, 385]] },
  { id: "offline", heading: "One goes offline.<br>It tells you.", detail: "Alerts show here, and in Discord if you connect it.", camera: [[0, 1.6, 220, 385], [2.8, 1.3, 330, 260]] },
  { id: "drops", heading: "The fault that<br>ping misses.", detail: "It opens new connections too, and counts the failures.", hold: 0.3, camera: [[0, 1.06, 295, 200], [4.4, 1.04, 295, 360]] },
  { id: "history", heading: "See when<br>it started.", detail: "One hour, a day, a week or 30 days.", hold: 0.3, camera: [[0, 1, 400, 385], [1.3, 1.45, 270, 400], [5.3, 1.95, 205, 590]] },
  { id: "phone", heading: "Check it from<br>your phone.", detail: "The same dashboard, on your own network.", camera: [[0, 1, 195, 350]] },
];
const tour = [
  { id: "tour-pings", heading: "Pings fine. Internet still drops?", detail: "Every check answers, yet pages keep failing.", camera: [[0, 1, 401, 250]] },
  { id: "tour-overview", heading: "Every computer on one page.", detail: "Processor, memory, drives and temperature, live.", camera: [[0, 1, 550, 343], [0.8, 1.3, 400, 402], [3.9, 1, 550, 343]] },
  { id: "tour-offline", heading: "One goes offline.<br>It tells you.", detail: "Alerts show here, and in Discord if you connect it.", camera: [[0, 1.7, 880, 300], [4, 1.35, 420, 250]] },
  { id: "tour-drops", heading: "The fault that ping misses.", detail: "It opens new connections too, and counts the failures.", hold: 0.4, camera: [[0, 1, 401, 250]] },
  { id: "tour-history", heading: "See when it started.", detail: "One hour, a day, a week or 30 days.", hold: 0.3, camera: [[0, 1, 550, 343], [7.3, 1.85, 295, 540]] },
  { id: "tour-hyperv", heading: "Virtual machines, too.", detail: "Hyper-V, SQL Server and file servers get their own details.", hold: 0.6, camera: [[0, 1, 550, 343], [4.9, 1.7, 200, 170], [7.2, 1, 550, 343]] },
  { id: "tour-hourly", heading: "Your busiest hours, listed.", detail: "Peaks for every hour of the last seven days.", camera: [[0, 1, 550, 343], [4.6, 1.5, 330, 520]] },
  { id: "tour-language", heading: "English or <span style='white-space:nowrap'>日本語,</span> dark or light.", detail: "Switch any time.", camera: [[0, 1.35, 750, 200], [3, 1, 550, 343]] },
  { id: "phone", heading: "Check it from your phone.", detail: "The same dashboard, on your own network.", hold: 0.6, camera: [[0, 1, 195, 350]] },
];

/** The same scenes in Japanese: [heading, line below it]. A tour heading fits about 8 letters on a line. */
const translated = {
  pings: ["pingは正常。<br>でもつながらない？", "応答はあるのに、ページの読み込みに失敗し続ける。"],
  overview: ["すべてのPCを<br>1ページで。", "CPU、メモリ、ドライブ、温度をリアルタイムに表示。"],
  offline: ["PCが落ちたら、<br>お知らせ。", "画面に表示。連携すればDiscordにも届きます。"],
  drops: ["pingでは<br>見つからない障害も。", "新しい接続も試し、失敗した回数を数えます。"],
  history: ["いつ始まったか、<br>すぐわかる。", "1時間、24時間、7日、30日で確認。"],
  phone: ["スマホからも<br>確認できる。", "同じ画面を、自分のネットワーク内で。"],
  "tour-pings": ["pingは正常。<br>でも<br>つながらない？", "応答はあるのに、ページの読み込みに失敗し続ける。"],
  "tour-drops": ["pingでは<br>見つからない<br>障害も。", "新しい接続も試し、失敗した回数を数えます。"],
  "tour-hyperv": ["仮想マシンも。", "Hyper-V、SQL Server、ファイルサーバーの詳細も表示。"],
  "tour-hourly": ["負荷の高い<br>時間帯を一覧で。", "過去7日間の1時間ごとのピーク。"],
  "tour-language": ["日本語でも<br>英語でも。", "ダークとライトも、いつでも切り替え。"],
};
if (japanese) for (const scene of [...short, ...tour]) [scene.heading, scene.detail] = translated[scene.id] ?? translated[scene.id.replace("tour-", "")];

/** frames: the size of each kind of screen in the video. leave, arrive: where they move when the phone takes over. */
const phone = { width: 500, height: 897 };
const formats = {
  short: { scenes: short, size: [1080, 1920], frames: { desktop: { width: 1000, height: 960 }, phone }, leave: { x: -1100 }, arrive: { x: 860 } },
  tour: { scenes: tour, size: [1920, 1080], frames: { desktop: { width: 1360, height: 848 }, phone }, leave: { x: 1500 }, arrive: { y: 1050 } },
};
const name = process.argv[2] ?? "";
if (!Object.hasOwn(formats, name)) throw new Error(`Choose what to build: ${Object.keys(formats).join(" or ")}.`);
const { scenes, size: fullSize, frames, leave, arrive } = formats[name];

const run = newRun();
const folder = join(run, name);
cpSync(join(promo, "video"), folder, { recursive: true });
mkdirSync(join(folder, "assets"), { recursive: true });
cpSync(join(promo, "node_modules/gsap/dist/gsap.min.js"), join(folder, "assets/gsap.min.js"));

const frame = (seconds) => Math.round(seconds * FPS) / FPS;
let clock = 0;
const plan = scenes.map((scene) => {
  const { from = 0, speed = 1, hold = 0 } = scene;
  const info = JSON.parse(readFileSync(join(clips, `${scene.id}.json`), "utf8"));
  const to = Math.min(scene.to ?? info.length, info.length);
  const start = clock;
  clock = frame(start + (to - from) / speed + hold);
  return {
    ...scene, from, to, speed, start, end: clock, kind: info.mobile ? "phone" : "desktop", size: [info.width, info.height], pointer: info.pointer,
    moves: info.moves.filter(({ t }) => t >= from && t < to).map(({ t, length, x, y }) => ({ t: (t - from) / speed, length: length / speed, x, y })),
    cues: info.cues.filter(({ t }) => t >= from && t <= to).map(({ t }) => ({ t: (t - from) / speed })),
    camera: scene.camera.map(([t, ...rest]) => [(t - from) / speed, ...rest]),
    taps: info.taps.filter(({ t }) => t >= from && t <= to).map(({ t, x, y }) => ({ t: (t - from) / speed, x, y })),
  };
});
const outro = clock;
const total = frame(outro + OUTRO);

await Promise.all(plan.map(({ id, from, to, speed, start, end }) => promisify(execFile)("ffmpeg", ["-v", "error", "-y", "-ss", String(from), "-t", String(to - from), "-i", join(clips, `${id}.mp4`),
  "-vf", `setpts=(PTS-STARTPTS)/${speed},fps=${FPS},tpad=stop_mode=clone:stop_duration=6`, "-t", (end - start + TAIL).toFixed(3),
  "-an", "-c:v", "libx264", "-crf", "12", "-g", String(FPS), "-pix_fmt", "yuv420p", join(folder, "assets", `${id}.mp4`)])));

const time = (seconds) => seconds.toFixed(4);
const shot = ({ id, kind, size, pointer, taps, start, end }, index) => {
  const pixel = frames[kind].width / size[0];
  return `<div class="shot" id="shot-${id}"><div class="camera" style="width:${frames[kind].width}px;height:${size[1] * pixel}px">
  <video id="video-${id}" class="clip" src="assets/${id}.mp4" data-start="${time(start)}" data-duration="${time(end - start + TAIL)}" data-track-index="${1 + (index % 2)}" muted playsinline></video>
  ${taps.map(({ x, y }) => `<span class="tap" style="left:${(x * pixel).toFixed(1)}px;top:${(y * pixel).toFixed(1)}px"></span>`).join("")}
  ${pointer ? '<svg class="pointer" viewBox="0 0 24 24"><path d="M5 2.5v16.2l4.3-4 2.7 6.3 3-1.3-2.7-6.1h5.9z" /></svg>' : ""}</div></div>`;
};
const shots = (kind) => plan.map((scene, index) => (scene.kind === kind ? shot(scene, index) : "")).join("\n");
const captions = plan.map(({ id, heading, detail, start, end }) => `<section id="caption-${id}" class="clip caption" data-start="${time(start)}" data-duration="${time(end - start)}" data-track-index="3"><span class="heading">${heading}</span><span class="detail">${detail}</span></section>`);
/** Length and volume of each sound in video/assets/<product.sound>. */
const mixer = { tap: [0.09, 0.12], page: [0.4, 0.09], alert: [0.7, 0.17], end: [1.4, 0.15] };
const sounds = [
  ...plan.slice(1).map(({ start }) => ["page", start]),
  ...plan.flatMap(({ start, taps }) => taps.map(({ t }) => ["tap", start + t])),
  ...plan.flatMap(({ start, cues }) => cues.map(({ t }) => ["alert", start + t])),
  ["end", outro],
].map(([sound, start], index) => `<audio id="sound-${index}" class="clip" src="assets/${product.sound}/${sound}.wav" data-start="${time(start)}" data-duration="${mixer[sound][0]}" data-volume="${mixer[sound][1]}" data-track-index="${{ page: 5, end: 5, tap: 6, alert: 7 }[sound]}"></audio>`);

const [width, height] = draft ? fullSize.map((side) => side / 2) : fullSize;
const data = JSON.stringify({ outro, frames, leave, arrive, scenes: plan.map(({ id, start, end, kind, size, pointer, camera, moves, taps }) => ({ id, start, end, kind, size, pointer, camera, moves, taps })) });
writeFileSync(join(folder, "index.html"), `<!doctype html>
<html lang="${japanese ? "ja" : "en"}">
<head><meta charset="utf-8"><title>${product.name}</title><link rel="stylesheet" href="style.css">${draft ? "<style>:root { --canvas-scale: .5; } main#film { width: ${width}px; height: ${height}px; }</style>" : ""}</head>
<body>
<main id="film" class="${name}" data-composition-id="${product.id}-${name}" data-start="0" data-duration="${time(total)}" data-width="${width}" data-height="${height}" data-fps="${FPS}" data-plan='${data}'>
<div class="canvas">
<div class="steps" aria-hidden="true">${plan.map(() => "<i><b></b></i>").join("")}</div>
${captions.join("\n")}
<div class="desktop"><div class="screen">
${shots("desktop")}
</div></div>
<div class="phone"><div class="screen">
${shots("phone")}
</div></div>
<section id="outro" class="clip outro" data-start="${time(outro)}" data-duration="${time(OUTRO)}" data-track-index="4">
<img src="assets/${product.icon}" alt=""><div class="name">${product.name}</div>
<div class="line">${product.line}</div>
<div class="more">${product.more}<br><b>${product.link}</b></div>
</section>
${sounds.join("\n")}
</div>
</main>
<script src="assets/gsap.min.js"></script><script src="timeline.js"></script>
</body>
</html>
`);

mkdirSync(join(promo, "out"), { recursive: true });
const file = join(promo, "out", `${product.id}-${name}${japanese ? "-ja" : ""}${draft ? "-draft" : ""}.mp4`);
console.log(`${total.toFixed(1)} seconds: ${plan.map(({ id, start }) => `${id} ${start.toFixed(1)}`).join(", ")}, outro ${outro.toFixed(1)}`);
// Fast capture is off because it leaves single empty frames where a scene should be.
const { status } = spawnSync(process.execPath, [join(promo, "node_modules/hyperframes/bin/hyperframes.mjs"), "render", folder, "-o", file, "--fps", String(FPS),
  "--quality", draft ? "draft" : "delivery", "--video-frame-format", "png", "--experimental-fast-capture=false", "--quiet"], { stdio: "inherit", env: { ...process.env, HYPERFRAMES_NO_TELEMETRY: "1" } });
if (status) process.exit(status);
console.log(file);
