// Plays the ServerPulse Hub while the videos are filmed. The dashboard is the real one from src/ServerPulse.Hub/wwwroot;
// its requests to /api are answered here with made-up computers. Copied from serverpulse/demo/hub.js in the website's
// repository, with these changes: every computer starts online, the connection drops are not reported yet, window.promo makes
// both happen on cue, and DESIGN-PC has been busier for nine days, so its history shows when that started.
(() => {
  "use strict";
  const version = document.currentScript.dataset.version;
  const root = document.documentElement;

  // ---- Language and theme: shared with the rest of the site ----
  const read = (key) => { try { return localStorage.getItem(key); } catch { return null; } };
  const write = (key, value) => { try { localStorage.setItem(key, value); } catch { /* lasts until reload */ } };
  const japanese = read("site-lang") === "jp";
  write("serverpulse-lang", japanese ? "ja" : "en");
  write("serverpulse-theme", read("color-theme") === "light" ? "light" : "dark");
  root.lang = japanese ? "ja" : "en";
  // Without storage the dashboard would follow the system; the site is dark by default.
  root.dataset.theme = read("color-theme") === "light" ? "light" : "dark";
  addEventListener("pagehide", () => {
    const theme = read("serverpulse-theme");
    if (theme) write("color-theme", theme);
    const setting = read("serverpulse-lang");
    if (setting) write("site-lang", setting === "ja" ? "jp" : "en");
    else write("site-lang", navigator.language?.toLowerCase().startsWith("ja") ? "jp" : "en");
  });

  const text = {
    notice: "架空のコンピューターを使ったデモです。実際の機器は監視していません。",
    back: "← ServerPulse について",
    download: "ダウンロード ↗"
  };
  if (japanese) document.addEventListener("DOMContentLoaded", () => {
    for (const element of document.querySelectorAll("[data-demo-text]")) element.textContent = text[element.dataset.demoText];
  });

  // ---- Readings ----
  const second = 1000, minute = 60 * second, hour = 60 * minute, day = 24 * hour;
  const opened = Date.now();
  const iso = (time) => new Date(time).toISOString();
  const clamp = (value, low, high) => Math.min(high, Math.max(low, value));
  const round = (value, digits = 1) => Number(value.toFixed(digits));

  function random(seed, index) {
    let h = Math.imul(seed ^ 0x9e3779b9, 0x85ebca6b) ^ Math.imul(index | 0, 0xc2b2ae35) ^ Math.imul(Math.floor(index / 4294967296), 0x27d4eb2f);
    h = Math.imul(h ^ (h >>> 15), 0x2c1b3c6d);
    h = Math.imul(h ^ (h >>> 12), 0x297a2d39);
    return ((h ^ (h >>> 15)) >>> 0) / 4294967296;
  }
  // Smooth noise between 0 and 1 that changes over about one period.
  function drift(seed, time, period) {
    const at = time / period;
    const index = Math.floor(at);
    const part = at - index;
    const ease = part * part * (3 - 2 * part);
    return random(seed, index) * (1 - ease) + random(seed, index + 1) * ease;
  }
  // Short bursts: now and then a period has one, with a quick rise and a slower fall.
  function burst(seed, time, period, chance) {
    const index = Math.floor(time / period);
    if (random(seed, index) > chance) return 0;
    const part = time / period - index;
    return part < 0.15 ? part / 0.15 : Math.max(0, 1 - (part - 0.15) / 0.6);
  }
  // Working hours in the visitor's own time zone; evenings and weekends are quieter but not silent.
  function workday(time) {
    const date = new Date(time);
    const clock = date.getHours() + date.getMinutes() / 60;
    const rise = clamp((clock - 7.5) / 1.5, 0, 1) * clamp((19 - clock) / 2, 0, 1);
    const lunch = 1 - 0.35 * Math.max(0, 1 - Math.abs(clock - 12.5) / 0.6);
    return 0.35 + 0.65 * rise * lunch * (date.getDay() % 6 === 0 ? 0.15 : 1);
  }
  const between = (time, from, to) => {
    const date = new Date(time);
    const clock = date.getHours() + date.getMinutes() / 60;
    return clock >= from && clock < to;
  };

  // The Agent reports memory and volumes in units of 1000³ bytes; the dashboard shows them as Windows does.
  const fromWindowsGb = (value) => value * 1.073741824;

  const load = (host, time) => {
    const noise = 0.5 * drift(host.seed, time, 4 * minute) + 0.3 * drift(host.seed + 1, time, 35 * second) + 0.2 * drift(host.seed + 2, time, 9 * second);
    const nightly = host.nightly && between(time, ...host.nightly) ? host.nightlyLoad : 0;
    const extra = host.harder && time > opened - host.harder.days * day ? host.harder.load * (0.8 + 0.4 * noise) : 0;
    return clamp(host.idle + extra + host.busy * workday(time) * (0.35 + 1.1 * noise) + host.peaks * burst(host.seed + 3, time, 6 * minute, 0.35) + nightly * (0.75 + 0.25 * noise), 0.4, 97);
  };
  const memory = (host, time) => clamp(host.memory + host.memorySwing * (workday(time) - 0.6) + 5 * (drift(host.seed + 4, time, 18 * minute) - 0.5) + 0.8 * drift(host.seed + 5, time, 40 * second), 5, 96);
  const temperature = (host, time) => host.cool + (host.hot - host.cool) * (0.7 * load(host, time - 20 * second) + 0.3 * load(host, time - minute)) / 100 + 1.5 * drift(host.seed + 6, time, 3 * minute);
  const gpuLoad = (host, time) => clamp(host.gpu.idle + host.gpu.busy * workday(time) * drift(host.seed + 7, time, 5 * minute) + 45 * burst(host.seed + 8, time, 8 * minute, host.gpu.bursts) + 3 * drift(host.seed + 9, time, 8 * second), 0, 99);
  const gpuMemory = (host, time) => clamp(host.gpu.memory + 14 * (drift(host.seed + 10, time, 25 * minute) - 0.5) + 0.12 * gpuLoad(host, time - 30 * second), 3, 95);
  const gpuTemperature = (host, time) => 38 + 0.36 * gpuLoad(host, time - 30 * second) + 2 * drift(host.seed + 11, time, 4 * minute);
  const traffic = (host, time, way) => {
    const seed = host.seed + (way === "down" ? 12 : 14);
    const night = host.nightly && between(time, ...host.nightly) ? host.nightlyTraffic ?? 0 : 0;
    return Math.max(0.01, host.net[way] * workday(time) * (0.15 + 1.2 * drift(seed, time, 50 * second)) + host.net[way] * 4 * burst(seed + 1, time, 3 * minute, 0.25) + night * (0.7 + 0.5 * drift(seed, time, 20 * second)));
  };
  const diskRate = (host, disk, time, way) => {
    const seed = host.seed + 20 + host.disks.indexOf(disk) * 4 + (way === "read" ? 0 : 2);
    const night = host.nightly && between(time, ...host.nightly) ? disk.night ?? 0 : 0;
    const rate = disk[way] * workday(time) * drift(seed, time, 30 * second) ** 2 * 2 + disk[way] * 6 * burst(seed + 1, time, 2 * minute, 0.2) + night * (0.7 + 0.5 * drift(seed, time, 25 * second));
    return rate < 0.01 ? 0 : rate;
  };
  const diskUsed = (disk, time) => clamp(disk.used + disk.growth * (time - opened) / day, 1, 99);
  const driveTemperature = (host, drive, time) => drive.celsius + 3 * (drift(host.seed + 40 + drive.id.length, time, 50 * minute) - 0.5) + 2 * (workday(time) - 0.6);
  const sensorCelsius = (host, sensor, time) => sensor.kind === "CPU" ? temperature(host, time) : sensor.celsius + 2 * (drift(host.seed + 50, time, 30 * minute) - 0.5);

  const packageSensor = { id: "cpu-package", name: "CPU Package", kind: "CPU" };
  const boardSensor = { id: "board", name: "System board", kind: "Board", celsius: 36 };
  const nvme = (id, name, sizeGb, celsius, wear, hours, health = "Healthy") => ({ id, name, mediaType: "SSD", interface: "NVMe", firmware: "1.0.4", sizeGb, celsius, wear, hours, health, starts: 184 });
  const hdd = (id, name, sizeGb, celsius, hours, health = "Healthy") => ({ id, name, mediaType: "HDD", interface: "SATA", firmware: "SC60", sizeGb, celsius, wear: null, hours, health, starts: 61 });

  const servers = japanese ? "サーバー" : "Servers";
  const office = japanese ? "オフィス" : "Office";
  const hosts = [
    {
      name: "FILES-01", role: "FileServer", group: servers, seed: 101, ip: "192.168.1.20", os: "Windows Server 2025 Standard", model: "Intel(R) Xeon(R) E-2436", cores: 12, up: 41.3 * day,
      idle: 3, busy: 17, peaks: 14, nightly: [1, 3.5], nightlyLoad: 28, nightlyTraffic: 62, memory: 47, memorySwing: 12, ram: 32, cool: 33, hot: 78, net: { down: 5.2, up: 11.5 },
      disks: [{ drive: "C:", size: 476, used: 38.4, growth: 0.02, read: 0.8, write: 1.6 }, { drive: "D:", size: 7452, used: 88.6, growth: 0.21, read: 14, write: 6, night: 70 }],
      drives: [nvme("0", "NVMe SSD 512GB", 476.9, 39, 6, 11873), hdd("1", "Enterprise HDD 8TB", 7452, 37, 20416), hdd("2", "Enterprise HDD 8TB", 7452, 38, 20416)],
      sensors: [packageSensor, boardSensor], services: ["LanmanServer", "VSS"], sessions: 23
    },
    {
      name: "HYPERV-01", role: "HyperV", group: servers, seed: 211, ip: "192.168.1.21", os: "Windows Server 2025 Standard", model: "Intel(R) Xeon(R) Silver 4514Y", cores: 32, up: 41.2 * day,
      idle: 9, busy: 34, peaks: 18, nightly: [2, 3], nightlyLoad: 22, memory: 71, memorySwing: 4, ram: 128, cool: 35, hot: 84, net: { down: 7.5, up: 9 },
      disks: [{ drive: "C:", size: 476, used: 29.7, growth: 0.01, read: 0.6, write: 1.2 }, { drive: "V:", size: 3725, used: 64.2, growth: 0.05, read: 22, write: 17, night: 45 }],
      drives: [nvme("0", "NVMe SSD 512GB", 476.9, 41, 9, 11902), nvme("1", "NVMe SSD 4TB", 3726, 46, 21, 11902)],
      sensors: [packageSensor, boardSensor], services: ["vmms", "vmcompute"],
      vms: [["SQL-01", "Running", 32, 0.55], ["WEB-TEST", "Running", 8, 0.2], ["ACCOUNTING", "Running", 16, 0.3], ["OLD-APP", "Off", 0, 0]]
    },
    {
      name: "SQL-01", role: "Sql", group: servers, seed: 307, ip: "192.168.1.22", os: "Windows Server 2022 Standard", model: "Intel(R) Xeon(R) Silver 4514Y", cores: 8, up: 12.6 * day,
      idle: 6, busy: 42, peaks: 22, nightly: [2, 2.6], nightlyLoad: 35, memory: 82, memorySwing: 3, ram: 32, net: { down: 2.1, up: 4.4 }, virtual: true,
      disks: [{ drive: "C:", size: 127, used: 51.8, growth: 0.02, read: 0.5, write: 0.9 }, { drive: "E:", size: 931, used: 57.3, growth: 0.08, read: 19, write: 11, night: 60 }],
      drives: [], sensors: [], services: ["MSSQLSERVER", "SQLSERVERAGENT"], connections: 46
    },
    {
      name: "DESIGN-PC", role: "General", group: office, seed: 401, ip: "192.168.1.51", os: "Windows 11 Pro", model: "Intel(R) Core(TM) i7-14700", cores: 28, up: 1.4 * day,
      idle: 5, busy: 34, peaks: 38, memory: 58, memorySwing: 18, ram: 64, cool: 36, hot: 88, net: { down: 3.4, up: 1.1 },
      disks: [{ drive: "C:", size: 931, used: 61.9, growth: 0.1, read: 6, write: 5 }, { drive: "D:", size: 1862, used: 72.4, growth: 0.15, read: 12, write: 8 }],
      drives: [nvme("0", "NVMe SSD 1TB", 931.5, 48, 12, 5210), nvme("1", "NVMe SSD 2TB", 1863, 45, 7, 5204)],
      sensors: [packageSensor], services: ["Spooler"], harder: { days: 9.2, load: 36 }, gpu: { id: "gpu0", name: "NVIDIA GeForce RTX 4070", total: 12, idle: 4, busy: 48, bursts: 0.4, memory: 42 }
    },
    {
      name: "RECEPTION-PC", role: "General", group: office, seed: 503, ip: "192.168.1.52", os: "Windows 11 Pro", model: "Intel(R) Core(TM) i5-1335U", cores: 12, up: 9.2 * hour,
      idle: 2, busy: 16, peaks: 20, memory: 55, memorySwing: 14, ram: 16, cool: 38, hot: 90, net: { down: 0.7, up: 0.15 },
      disks: [{ drive: "C:", size: 476, used: 44.1, growth: 0.04, read: 1.5, write: 1.2 }],
      drives: [nvme("0", "NVMe SSD 512GB", 476.9, 42, 4, 3118)],
      sensors: [packageSensor], services: ["Spooler"], gpu: { id: "gpu0", name: "Intel(R) Iris(R) Xe Graphics", total: 8, idle: 1, busy: 14, bursts: 0.15, memory: 12 }, battery: true
    },
    {
      name: "MEETING-PC", role: "General", group: office, seed: 601, ip: "192.168.1.53", os: "Windows 11 Pro", model: "Intel(R) Core(TM) i5-13400", cores: 16, up: 2.8 * hour,
      idle: 2, busy: 14, peaks: 16, memory: 41, memorySwing: 10, ram: 16, cool: 34, hot: 80, net: { down: 1.2, up: 0.5 },
      disks: [{ drive: "C:", size: 476, used: 33.8, growth: 0.02, read: 1, write: 0.8 }],
      drives: [nvme("0", "NVMe SSD 512GB", 476.9, 40, 3, 2466)],
      sensors: [packageSensor], services: ["Spooler"]
    }
  ];
  const interval = 5 * second;
  const ends = (host, time) => (host.offlineSince ? Math.min(host.offlineSince, time) : time);

  const network = (host, time) => [{ id: "eth0", name: "Ethernet", uploadMbPerSecond: round(traffic(host, time, "up"), 2), downloadMbPerSecond: round(traffic(host, time, "down"), 2) }];
  const vmList = (host, time) => host.vms.map(([name, state, ram, share], index) => ({
    name, state, assignedRamGb: fromWindowsGb(ram), cpuPercent: state === "Running" ? round(clamp(load(host, time) * share * (0.5 + drift(host.seed + 60 + index, time, 90 * second)), 0, 100)) : 0, vmId: `demo-vm-${index}`
  }));
  const connectionsAt = (host, time) => Math.round(host.connections * (0.4 + workday(time) * (0.6 + 0.3 * drift(host.seed + 70, time, 3 * minute))));
  const sessionsAt = (host, time) => Math.round(host.sessions * (0.2 + workday(time) * (0.75 + 0.2 * drift(host.seed + 71, time, 10 * minute))));

  function sampleOf(host, time) {
    const used = memory(host, time);
    const total = fromWindowsGb(host.ram);
    const roleTime = iso(Math.floor(time / (20 * second)) * 20 * second);
    return {
      schemaVersion: 4, hostname: host.name, nodeRole: host.role, sampledAtUtc: iso(time), osVersion: host.os,
      uptimeSeconds: Math.floor((host.up + time - opened) / second),
      cpu: { usagePercent: round(load(host, time)), logicalCoreCount: host.cores },
      memory: { usedGb: round(total * used / 100, 2), availableGb: round(total * (1 - used / 100), 2), totalGb: round(total, 2), usedPercent: round(used) },
      disks: host.disks.map((disk) => {
        const size = fromWindowsGb(disk.size);
        const percent = diskUsed(disk, time);
        return { drive: disk.drive, usedGb: round(size * percent / 100, 2), freeGb: round(size * (1 - percent / 100), 2), totalGb: round(size, 2), usedPercent: round(percent),
          readMbPerSecond: round(diskRate(host, disk, time, "read"), 2), writeMbPerSecond: round(diskRate(host, disk, time, "write"), 2) };
      }),
      network: network(host, time),
      services: host.services.map((name) => ({ name, status: "Running" })),
      hyperV: host.vms ? { sampledAtUtc: roleTime, status: "ok", vms: vmList(host, Date.parse(roleTime)) } : null,
      sql: host.connections ? { sampledAtUtc: roleTime, status: "ok", instanceName: "MSSQLSERVER", userConnections: connectionsAt(host, Date.parse(roleTime)), totalServerMemoryKb: 23068672, bufferCacheHitRatioPercent: 99.7 } : null,
      fileServer: host.sessions ? { sampledAtUtc: roleTime, status: "ok", smbSessions: sessionsAt(host, Date.parse(roleTime)) } : null,
      gpus: host.gpu ? [{ id: host.gpu.id, name: host.gpu.name, usagePercent: round(gpuLoad(host, time)), memoryUsedGb: round(host.gpu.total * gpuMemory(host, time) / 100, 2), memoryTotalGb: host.gpu.total, sharedMemoryUsedGb: 0.3, engines: null, temperatureCelsius: round(gpuTemperature(host, time)) }] : [],
      physicalDisks: host.drives.map((drive) => ({ id: drive.id, name: drive.name, mediaType: drive.mediaType, health: drive.health, temperatureCelsius: Math.round(driveTemperature(host, drive, time)), wearPercent: drive.wear,
        powerOnHours: drive.hours, readErrors: 0, writeErrors: 0, sizeGb: drive.sizeGb, interface: drive.interface, firmware: drive.firmware, startStopCycles: drive.starts })),
      extras: { pageFileUsedPercent: round(3 + used / 12), processorQueueLength: load(host, time) > 60 ? 2 : 0, cpuModel: host.model },
      system: {
        agentVersion: host.agent ?? version, ipAddresses: [host.ip], bootTimeUtc: iso(opened - host.up),
        battery: host.battery ? { percent: 100, charging: false, onAcPower: true, minutesRemaining: null } : null,
        sensors: host.sensors.map((sensor) => ({ id: sensor.id, name: sensor.name, kind: sensor.kind, celsius: round(sensorCelsius(host, sensor, time)) }))
      }
    };
  }

  function pointOf(host, time) {
    const temperatures = host.sensors.map((sensor) => ({ id: `hw:${sensor.id}`, name: sensor.name, kind: sensor.kind, celsius: round(sensorCelsius(host, sensor, time)) }));
    if (host.gpu) temperatures.push({ id: `gpu:${host.gpu.id}`, name: host.gpu.name, kind: "GPU", celsius: round(gpuTemperature(host, time)) });
    return {
      receivedAtUtc: iso(time), cpuUsagePercent: round(load(host, time)), memoryUsedPercent: round(memory(host, time)),
      disks: host.disks.map((disk) => ({ drive: disk.drive, readMbPerSecond: round(diskRate(host, disk, time, "read"), 2), writeMbPerSecond: round(diskRate(host, disk, time, "write"), 2) })),
      network: network(host, time),
      gpus: host.gpu ? [{ id: host.gpu.id, name: host.gpu.name, usagePercent: round(gpuLoad(host, time)), memoryUsedPercent: round(gpuMemory(host, time)) }] : null,
      temperatures
    };
  }

  // Samples fall on fixed five-second steps, a little apart per computer.
  const lastStep = (host, time) => Math.floor((ends(host, time) - host.seed * 7) / interval) * interval + host.seed * 7;
  function nodeOf(host, time) {
    const seen = lastStep(host, time);
    return { hostname: host.name, nodeRole: host.role, status: host.offlineSince ? "OFFLINE" : "ONLINE", lastSeenUtc: iso(seen), latest: sampleOf(host, seen), displayName: null, fullName: host.name, group: host.group, sortOrder: hosts.indexOf(host), alertLevels: null };
  }

  // ---- Network checks ----
  // The story of the demo: a few new connections fail while every ping is answered.
  const episodes = [[opened - 24 * minute, Infinity], [opened - 25.2 * hour, opened - 23.6 * hour], [opened - 4.1 * day, opened - 4 * day], [opened - 8.3 * day, opened - 8.15 * day]];
  const dropping = (time) => episodes.some(([from, to]) => time >= from && time <= to);
  const targets = [{ id: "cloudflare", name: "Cloudflare", address: "1.1.1.1:443", seed: 701, base: 9 }, { id: "google", name: "Google", address: "8.8.8.8:443", seed: 709, base: 12 }];
  const attemptEvery = 15 * second;
  function attempt(target, step) {
    const time = step * attemptEvery;
    // One failure somewhere in every 20 attempts, so an alert for one target (3 of 10) never applies.
    const fails = dropping(time) && step % 20 === Math.floor(random(target.seed, Math.floor(step / 20)) * 20);
    const slow = dropping(time) && step % 45 === Math.floor(random(target.seed + 1, Math.floor(step / 45)) * 45);
    if (fails) return { t: time / second, ms: null, failure: "timeout" };
    return { t: time / second, ms: round((slow ? 1010 : 0) + target.base + 3 * drift(target.seed, time, 6 * minute) + 2 * random(target.seed + 2, step)), failure: null };
  }
  function connectStates(time) {
    const now = Math.floor(time / attemptEvery);
    return targets.map((target) => {
      const points = Array.from({ length: 240 }, (_, index) => attempt(target, now - 239 + index));
      const window = points.slice(-10);
      const recent = points.slice(-120);
      const last = window.findLast((point) => point.failure);
      const lastPoint = points.at(-1);
      return {
        id: target.id, name: target.name, address: target.address, up: !lastPoint.failure, connectMs: lastPoint.ms,
        failures: window.filter((point) => point.failure).length, attempts: 10, failing: false,
        lastFailure: last?.failure ?? null, lastFailureUtc: last ? iso(last.t * second) : null, checkedUtc: iso(lastPoint.t * second), points,
        occasional: true, recent: { minutes: 30, attempts: recent.length, failed: recent.filter((point) => point.failure).length, slow: recent.filter((point) => point.ms >= 900).length }
      };
    });
  }
  const pings = [{ id: "router", name: japanese ? "ルーター" : "Router", address: "192.168.1.1", seed: 801, base: 0.6, swing: 0.7 }, { id: "cloudflare", name: "Cloudflare", address: "1.1.1.1", seed: 809, base: 8, swing: 3 }, { id: "google", name: "Google", address: "8.8.8.8", seed: 821, base: 11, swing: 3 }];
  const pingMs = (ping, time) => round(ping.base + ping.swing * drift(ping.seed, time, 5 * minute) + ping.swing * 0.5 * drift(ping.seed + 1, time, 30 * second), 2);
  function pingStates(time) {
    const every = 30 * second;
    const now = Math.floor(time / every) * every;
    return pings.map((ping) => ({ id: ping.id, name: ping.name, address: ping.address, up: true, latencyMs: pingMs(ping, now), lossPercent: 0, checkedUtc: iso(now), downSinceUtc: null,
      points: Array.from({ length: 120 }, (_, index) => { const at = now - (119 - index) * every; return { t: at / second, ms: pingMs(ping, at), loss: 0 }; }) }));
  }

  // ---- Alerts ----
  const drops = { id: "connect-occasional", hostname: "Internet", type: "connectOccasional", subject: "1.1.1.1:443, 8.8.8.8:443", cause: "onlyNew" };
  const alerts = {
    active: [
      { id: "demo-capacity", hostname: "FILES-01", type: "driveCapacity", subject: "D:", startedAtUtc: iso(opened - 16.4 * day), cause: null }
    ],
    muted: [],
    history: [
      { ...drops, startedAtUtc: iso(episodes[1][0]), endedAtUtc: iso(episodes[1][1] + 30 * minute) },
      { id: "demo-cpu", hostname: "DESIGN-PC", type: "highCpu", subject: null, startedAtUtc: iso(opened - 2.2 * day), endedAtUtc: iso(opened - 2.2 * day + 13 * minute), cause: null },
      { ...drops, startedAtUtc: iso(episodes[2][0]), endedAtUtc: iso(episodes[2][1] + 30 * minute) },
      { id: "demo-service", hostname: "SQL-01", type: "serviceStopped", subject: "SQLSERVERAGENT", startedAtUtc: iso(opened - 6.3 * day), endedAtUtc: iso(opened - 6.3 * day + 7 * minute), cause: null },
      { ...drops, startedAtUtc: iso(episodes[3][0]), endedAtUtc: iso(episodes[3][1] + 30 * minute) },
      { id: "demo-heat", hostname: "FILES-01", type: "driveTemperature", subject: "Enterprise HDD 8TB #2", startedAtUtc: iso(opened - 11.6 * day), endedAtUtc: iso(opened - 11.6 * day + 95 * minute), cause: null }
    ]
  };

  // ---- History ----
  const ranges = { "24h": [day, 180], "7d": [7 * day, 1200], "30d": [30 * day, 4800] };
  function seriesOf(range, value, until = Date.now()) {
    const [span, step] = ranges[range];
    const rows = [];
    for (let at = Math.ceil((Date.now() - span) / second / step) * step; at * second < until; at += step) {
      let sum = 0, peak = 0;
      for (let index = 0; index < 8; index++) {
        const reading = value((at + step * index / 8) * second);
        sum += reading;
        peak = Math.max(peak, reading);
      }
      rows.push([at, round(sum / 8, 2), round(peak, 2)]);
    }
    return rows;
  }
  function historyReader(host, key) {
    const [kind, ...rest] = key.split(":");
    if (kind === "cpu") return (time) => load(host, time);
    if (kind === "mem") return (time) => memory(host, time);
    if (kind === "net") return (time) => traffic(host, time, rest[1]);
    if (kind === "disk") {
      const disk = host.disks.find((entry) => `${entry.drive}` === `${rest[0]}:`);
      return disk && ((time) => diskRate(host, disk, time, rest.at(-1)));
    }
    if (kind === "gpu" && host.gpu) return rest[1] === "use" ? (time) => gpuLoad(host, time) : (time) => gpuMemory(host, time);
    if (kind === "temp" && rest[0] === "gpu" && host.gpu) return (time) => gpuTemperature(host, time);
    if (kind === "temp" && rest[0] === "hw") {
      const sensor = host.sensors.find((entry) => entry.id === rest[1]);
      return sensor && ((time) => sensorCelsius(host, sensor, time));
    }
    return undefined;
  }
  const historyReply = (name, range, series) => {
    const [span, step] = ranges[range];
    return { hostname: name, range, stepSeconds: step, fromUnix: Math.floor((Date.now() - span) / second), toUnix: Math.floor(Date.now() / second), series };
  };
  function connectHistory(target, range) {
    const [span, step] = ranges[range];
    const rows = { ms: [], fail: [], timeout: [] };
    for (let at = Math.ceil((Date.now() - span) / second / step) * step; at * second < Date.now(); at += step) {
      const count = step * second / attemptEvery;
      let failed = 0, sum = 0, high = 0;
      for (let index = 0; index < count; index++) {
        const result = attempt(target, at * second / attemptEvery + index);
        if (result.failure) failed++;
        else { sum += result.ms; high = Math.max(high, result.ms); }
      }
      rows.ms.push([at, round(sum / (count - failed), 1), high]);
      rows.fail.push([at, round(failed / count * 100, 2), failed ? 100 : 0]);
      if (failed) rows.timeout.push([at, 100, 100]);
    }
    return Object.fromEntries(Object.entries(rows).map(([name, values]) => [`connect:${target.id}:${name}`, values]));
  }
  function hourlyPeaks(host) {
    const now = ends(host, Date.now());
    const current = Math.floor(now / hour) * hour;
    const hours = [];
    for (let start = current - 7 * day; start <= current; start += hour) {
      const end = Math.min(now, start + hour);
      const stats = { cpu: [0, -1, 0], memory: [0, -1, 0], above: 0 };
      let count = 0;
      for (let time = start; time < end; time += 20 * second, count++) {
        for (const [name, value] of [["cpu", load(host, time)], ["memory", memory(host, time)]]) {
          stats[name][0] += value;
          if (value > stats[name][1]) [stats[name][1], stats[name][2]] = [value, time];
        }
        if (load(host, time) > 85) stats.above += 20;
      }
      if (!count) continue;
      const seconds = (end - start) / second;
      hours.push({
        hourStartUtc: iso(start), isPartial: end < start + hour,
        cpuAveragePercent: round(stats.cpu[0] / count), cpuPeakPercent: round(stats.cpu[1]), cpuPeakAtUtc: iso(stats.cpu[2]), cpuObservedSeconds: seconds, cpuThresholdPercent: 85, cpuAboveThresholdSeconds: stats.above,
        memoryAveragePercent: round(stats.memory[0] / count), memoryPeakPercent: round(stats.memory[1]), memoryPeakAtUtc: iso(stats.memory[2]), memoryObservedSeconds: seconds,
        temperaturePeakCelsius: null, temperaturePeakAtUtc: null, temperaturePeakZone: null, thermalObservedSeconds: 0, thermalThrottledSeconds: null
      });
    }
    return { hostname: host.name, storageStatus: "ready", hours };
  }
  function roleHistory(host) {
    const every = 20 * second;
    const times = [];
    for (let time = Math.ceil((Date.now() - hour) / every) * every; time <= Date.now(); time += every) times.push(time);
    const points = (values) => times.map((time) => ({ receivedAtUtc: iso(time), sampledAtUtc: iso(time), ...values(time) }));
    return {
      hostname: host.name,
      hyperV: host.vms ? points((time) => ({ vms: vmList(host, time) })) : [],
      sql: host.connections ? points((time) => ({ userConnections: connectionsAt(host, time) })) : [],
      fileServer: host.sessions ? points((time) => ({ smbSessions: sessionsAt(host, time) })) : []
    };
  }

  // ---- The Hub's addresses ----
  function answer(url) {
    const parts = url.pathname.slice("/api/".length).split("/").map(decodeURIComponent);
    const range = url.searchParams.get("range");
    if (url.pathname === "/api/auth/state") return { setupRequired: false, signedIn: false, user: null, role: null, requireViewerLogin: false };
    if (url.pathname === "/api/version") return { hubVersion: version, latestVersion: version };
    if (url.pathname === "/api/ping") return pingStates(Date.now());
    if (url.pathname === "/api/connect") return connectStates(Date.now());
    if (parts[2] === "history" && !Object.hasOwn(ranges, range)) return undefined;
    if (parts[0] === "ping" && parts[2] === "history") {
      const ping = pings.find((entry) => entry.id === parts[1]);
      return ping && historyReply("", range, { [`ping:${ping.id}:ms`]: seriesOf(range, (time) => pingMs(ping, time)), [`ping:${ping.id}:loss`]: seriesOf(range, () => 0) });
    }
    if (parts[0] === "connect" && parts[2] === "history") {
      const target = targets.find((entry) => entry.id === parts[1]);
      return target && historyReply("", range, connectHistory(target, range));
    }
    const host = parts[0] === "nodes" && hosts.find((entry) => entry.name === parts[1]);
    if (!host) return undefined;
    if (parts[2] === "hourly-peaks") return hourlyPeaks(host);
    if (parts[2] === "role-history") return roleHistory(host);
    if (parts[2] === "history") {
      const series = {};
      for (const key of url.searchParams.get("keys").split(",")) {
        const reader = historyReader(host, key);
        series[key] = reader ? seriesOf(range, reader, ends(host, Date.now())) : [];
      }
      return historyReply(host.name, range, series);
    }
    return undefined;
  }

  const realFetch = window.fetch.bind(window);
  window.fetch = async (input, options) => {
    const url = new URL(input instanceof Request ? input.url : input, location.href);
    if (url.origin !== location.origin || !url.pathname.startsWith("/api/")) return realFetch(input, options);
    options?.signal?.throwIfAborted();
    const body = (options?.method ?? "GET") === "GET" ? answer(url) : undefined;
    return new Response(JSON.stringify(body ?? { error: "Not part of this demo." }), { status: body ? 200 : 404, headers: { "Content-Type": "application/json" } });
  };

  window.EventSource = class DemoStream extends EventTarget {
    static CONNECTING = 0;
    static OPEN = 1;
    static CLOSED = 2;
    static current;
    readyState = 0;
    #sent = new Map();
    #timer;
    #wake = () => { if (!document.hidden) this.#snapshot(); };

    constructor() {
      super();
      DemoStream.current = this;
      setTimeout(() => {
        if (this.readyState === 2) return;
        this.readyState = 1;
        this.#snapshot();
        this.#timer = setInterval(() => this.#samples(), 500);
        // Timers sleep in a background tab: start over with a full picture, so the charts have no gap.
        document.addEventListener("visibilitychange", this.#wake);
      });
    }
    close() {
      this.readyState = 2;
      clearInterval(this.#timer);
      document.removeEventListener("visibilitychange", this.#wake);
    }
    #send(name, data) { this.dispatchEvent(new MessageEvent(name, { data: JSON.stringify(data) })); }
    push(name, data) { this.#send(name, data); }
    #snapshot() {
      const now = Date.now();
      const history = {};
      for (const host of hosts) {
        const last = lastStep(host, now);
        this.#sent.set(host, last);
        history[host.name] = [];
        for (let time = last - hour + interval; time <= last; time += interval) if (time > now - hour) history[host.name].push(pointOf(host, time));
      }
      this.#send("snapshot", { nodes: hosts.map((host) => nodeOf(host, now)), history, serverTimeUtc: iso(now), activeAlerts: alerts.active, alerts,
        thresholds: { cpuPercent: 85, memoryPercent: 90, drivePercent: 85, cpuTemperature: 90, gpuTemperature: 90, hddTemperature: 55, ssdTemperature: 70 } });
    }
    #samples() {
      if (document.hidden) return;
      const now = Date.now();
      for (const host of hosts) {
        const step = lastStep(host, now);
        if (host.offlineSince || step <= this.#sent.get(host)) continue;
        this.#sent.set(host, step);
        this.#send("sample", { node: nodeOf(host, now), point: pointOf(host, step) });
      }
    }
  };

  // ---- Cues for the recording ----
  function raise(alert) {
    const raised = { ...alert, startedAtUtc: iso(Date.now()) };
    alerts.active.unshift(raised);
    const stream = window.EventSource.current;
    stream.push("alert", { action: "raised", alert: raised });
    stream.push("alerts", alerts);
  }
  window.promo = {
    offline(name) {
      const host = hosts.find((entry) => entry.name === name);
      host.offlineSince = Date.now();
      window.EventSource.current.push("status", { node: nodeOf(host, Date.now()) });
      raise({ id: "promo-offline", hostname: name, type: "nodeOffline", subject: null, cause: null });
    },
    drops: () => raise(drops)
  };
})();
