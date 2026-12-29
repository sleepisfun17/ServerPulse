// Makes ServerPulse's own sounds from sine waves and filtered noise: three sets to choose from. Usage: node sounds.mjs
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { promo } from "./app.mjs";

const RATE = 44_100;
const PEAK = 0.9;
/** The last part fades out, so no sound ends in a click. */
const FADE = 0.012;

let seed = 7;
const noise = () => {
  seed = (seed * 1_664_525 + 1_013_904_223) % 4_294_967_296;
  return seed / 2_147_483_648 - 1;
};
/** Noise through a band-pass filter. `hz` and `level` get how far along the sound is (0 to 1) and the seconds so far. */
function rustle(seconds, hz, width, level) {
  let low = 0, band = 0;
  return Float32Array.from({ length: Math.round(RATE * seconds) }, (_, i) => {
    const t = i / RATE;
    const f = 2 * Math.sin((Math.PI * hz(t / seconds)) / RATE);
    band += f * (noise() - low - band / width);
    low += f * band;
    return band * level(t / seconds, t);
  });
}
const swell = (part) => Math.sin(Math.PI * part ** 0.6) ** 2;
const tap = (length) => (_, t) => Math.exp(-t / length);
/** parts: [seconds from the start, volume, sound][] */
function mix(seconds, parts) {
  const out = new Float32Array(Math.round(RATE * seconds));
  for (const [at, volume, sound] of parts) sound.forEach((value, i) => { const k = Math.round(at * RATE) + i; if (k < out.length) out[k] += value * volume; });
  return out;
}
function save(name, sound) {
  const peak = sound.reduce((most, value) => Math.max(most, Math.abs(value)), 0);
  const data = Buffer.alloc(44 + sound.length * 2);
  data.write("RIFF", 0); data.writeUInt32LE(36 + sound.length * 2, 4); data.write("WAVEfmt ", 8);
  data.writeUInt32LE(16, 16); data.writeUInt16LE(1, 20); data.writeUInt16LE(1, 22);
  data.writeUInt32LE(RATE, 24); data.writeUInt32LE(RATE * 2, 28); data.writeUInt16LE(2, 32); data.writeUInt16LE(16, 34);
  data.write("data", 36); data.writeUInt32LE(sound.length * 2, 40);
  sound.forEach((value, i) => data.writeInt16LE(Math.round((value / peak) * PEAK * Math.min(1, (sound.length - 1 - i) / (FADE * RATE)) * 32_767), 44 + i * 2));
  mkdirSync(join(promo, "video/assets", name, ".."), { recursive: true });
  writeFileSync(join(promo, "video/assets", `${name}.wav`), data);
  console.log(`${name}: ${(sound.length / RATE).toFixed(2)}s`);
}

/** A tone that starts softly and rings out. `hz` gets the seconds so far; `ring` is how long it rings; `over` adds overtones. */
function tone(seconds, hz, ring, over = [], attack = 0.004) {
  let phase = 0;
  return Float32Array.from({ length: Math.round(RATE * seconds) }, (_, i) => {
    const t = i / RATE;
    phase += (2 * Math.PI * (typeof hz === "number" ? hz : hz(t))) / RATE;
    const wave = Math.sin(phase) + over.reduce((sum, [times, level]) => sum + level * Math.sin(phase * times) * Math.exp(-t * times / ring), 0);
    return wave * Math.min(1, t / attack, (seconds - t) / Math.min(0.12, seconds / 3)) * Math.exp(-t / ring);
  });
}

// "ping": round, sonar-like notes.
save("ping/tap", tone(0.09, 1320, 0.018));
save("ping/page", tone(0.4, (t) => 520 + 260 * Math.min(1, t / 0.12), 0.09, [], 0.03));
save("ping/alert", mix(0.7, [[0, 1, tone(0.5, 988, 0.1, [[2, 0.18]])], [0.16, 0.9, tone(0.5, 740, 0.15, [[2, 0.18]])]]));
save("ping/end", mix(1.4, [[0, 0.7, tone(1.3, 587, 0.3, [[2, 0.12]])], [0.13, 0.8, tone(1.2, 880, 0.34, [[2, 0.1]])]]));

// "pulse": a soft double beat, like the lines in the icon.
const beat = (hz, ring) => tone(0.3, (t) => hz * (1 + 0.9 * Math.exp(-t / 0.018)), ring, [[2, 0.35], [3, 0.15]], 0.003);
save("pulse/tap", tone(0.09, (t) => 330 + 260 * Math.exp(-t / 0.01), 0.018, [[2, 0.3]]));
save("pulse/page", mix(0.4, [[0, 0.8, beat(196, 0.05)], [0.13, 0.5, beat(165, 0.06)]]));
save("pulse/alert", mix(0.7, [[0, 1, beat(262, 0.06)], [0.13, 0.75, beat(220, 0.07)], [0.36, 0.8, beat(262, 0.06)], [0.49, 0.6, beat(220, 0.07)]]));
save("pulse/end", mix(1.4, [[0, 1, beat(220, 0.06)], [0.14, 0.8, beat(196, 0.08)], [0.3, 0.45, tone(1.1, 392, 0.28, [[1.5, 0.4]], 0.05)]]));

// "relay": small switches and a breath of cooling air.
const tick = (hz, length = 0.004) => rustle(0.06, () => hz, 3, tap(length));
save("relay/tap", mix(0.09, [[0, 1, tick(3400)], [0.028, 0.45, tick(2300)]]));
save("relay/page", mix(0.4, [[0, 0.35, rustle(0.36, (part) => 500 + 900 * Math.sin(Math.PI * part), 0.9, swell)], [0.02, 1, tick(2600)]]));
save("relay/alert", mix(0.7, [0, 0.09, 0.18].flatMap((at) => [[at, 1, tick(2900)], [at, 0.05, tone(0.07, 620, 0.03, [[3, 0.3]])]])));
save("relay/end", mix(1.4, [[0, 1, tick(1500, 0.009)], [0.05, 0.6, tick(900, 0.014)], [0.08, 0.16, rustle(1.1, (part) => 1100 - 700 * part, 0.9, swell)]]));
