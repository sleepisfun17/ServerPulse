// Serves the real dashboard with made-up computers, and holds what the videos say about the product.
import { mkdirSync, mkdtempSync, readFileSync } from "node:fs";
import { createServer } from "node:http";
import { extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

export const promo = fileURLToPath(new URL("./", import.meta.url));
const root = join(promo, "..");
const dashboard = join(root, "src/ServerPulse.Hub/wwwroot");
const version = /<Version>(.+?)<\/Version>/.exec(readFileSync(join(root, "Directory.Build.props"), "utf8"))[1];

/** With --ja the dashboard, the captions and the end card are Japanese. */
export const japanese = process.argv.includes("--ja");
export const clips = join(promo, japanese ? "clips/ja" : "clips");

export const product = {
  id: "serverpulse", name: "ServerPulse", icon: "icon.svg", sound: "ping", // one of the sets in sounds.mjs
  line: "Monitoring for the Windows<br>computers on your network.", more: "Free and open source.", link: "sleepisfun17.my.id/serverpulse",
};
if (japanese) Object.assign(product, { line: "ネットワーク上のWindows PCを<br>まとめて監視。", more: "無料・オープンソース。" });
/** The date and time the dashboard believes it is: a Tuesday morning at work. */
export const now = "2026-12-08T10:24:00+09:00";

export function newRun() {
  mkdirSync(join(promo, ".work"), { recursive: true });
  return mkdtempSync(join(promo, ".work/run-"));
}

const types = { ".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8", ".svg": "image/svg+xml" };
function page() {
  const html = readFileSync(join(dashboard, "index.html"), "utf8");
  const first = '<script src="/theme.js"></script>';
  if (html.split(first).length !== 2) throw new Error(`index.html changed: expected ${first} exactly once.`);
  return html.replace(first, `<script src="/promo-hub.js" data-version="${version}"></script>\n  ${first}`);
}

/** Only files of the dashboard and hub.js are served. No Hub runs and no real computer is read. */
export async function serve() {
  const server = createServer((request, response) => {
    const path = normalize(decodeURIComponent(new URL(request.url, "http://localhost").pathname)).replaceAll("\\", "/");
    try {
      const body = path === "/" ? page() : readFileSync(path === "/promo-hub.js" ? join(promo, "hub.js") : join(dashboard, path));
      response.writeHead(200, { "Content-Type": types[extname(path) || ".html"] ?? "application/octet-stream", "Cache-Control": "no-store" }).end(body);
    } catch (error) {
      if (path === "/") console.error(error.message);
      response.writeHead(404).end();
    }
  });
  await new Promise((done) => server.listen(0, "127.0.0.1", done));
  return { base: `http://127.0.0.1:${server.address().port}`, stop: () => { server.closeAllConnections(); server.close(); } };
}
