#!/usr/bin/env node
// Serves Builds/Web on http://localhost:5003 for the real Firebase project (open /?firebase=live), and forwards
// /hypa/* to the deployed proxy. The proxy answers its own site only (no CORS), so a localhost page reaches it
// through here, as Hosting's rewrite does on hypa-firebase.web.app. The sign-in and App Check headers pass through
// unchanged; the proxy checks them. Needs hypa_client_config_local.json with proxyBaseUrl blank.
//   node tools/live-web.mjs        (PROXY=https://… and PORT=… override)
// APPCHECK_DEBUG_TOKEN=<a token from App Check → Hypa Stories Web → Manage debug tokens → Generate> gives every browser,
// Incognito window and port on this machine that one token, instead of each making its own. It is put into the page as
// it is served, never into the build or Git. Set it in your shell, or put APPCHECK_DEBUG_TOKEN=… in .env.local at the
// repository root (git-ignored, like functions/.secret.local).
import { createServer } from "node:http";
import { readFile, stat } from "node:fs/promises";
import { extname, join, normalize, resolve } from "node:path";

const repo = new URL("..", import.meta.url).pathname;
const root = resolve(repo, "Builds/Web");
try { process.loadEnvFile(join(repo, ".env.local")); } catch {} // optional; a variable already set in the shell wins
const proxy = process.env.PROXY || "https://hypa-firebase.web.app";
const port = Number(process.env.PORT || 5003);
const types = {
  ".html": "text/html; charset=utf-8", ".js": "text/javascript", ".mjs": "text/javascript", ".css": "text/css",
  ".json": "application/json", ".wasm": "application/wasm", ".data": "application/octet-stream",
  ".png": "image/png", ".jpg": "image/jpeg", ".svg": "image/svg+xml", ".ico": "image/x-icon",
};
const passHeaders = ["authorization", "x-firebase-appcheck", "content-type", "accept"];
const debugToken = process.env.APPCHECK_DEBUG_TOKEN || "";
if (debugToken && !/^[0-9a-f-]{36}$/i.test(debugToken)) throw new Error("APPCHECK_DEBUG_TOKEN should look like 8-4-4-4-12 hex");

createServer(async (req, res) => {
  try {
    const url = new URL(req.url, "http://localhost");
    if (url.pathname.startsWith("/hypa/")) {
      const headers = {};
      for (const h of passHeaders) if (req.headers[h]) headers[h] = req.headers[h];
      const body = ["GET", "HEAD"].includes(req.method) ? undefined : Buffer.concat(await Array.fromAsync(req));
      const upstream = await fetch(proxy + url.pathname + url.search, { method: req.method, headers, body });
      res.writeHead(upstream.status, { "content-type": upstream.headers.get("content-type") || "application/octet-stream" });
      res.end(Buffer.from(await upstream.arrayBuffer()));
      return;
    }
    let path = normalize(join(root, decodeURIComponent(url.pathname)));
    if (!path.startsWith(root)) { res.writeHead(403).end(); return; }
    if ((await stat(path).catch(() => null))?.isDirectory()) path = join(path, "index.html");
    let file = await readFile(path).catch(() => null);
    if (!file) { res.writeHead(404).end("Not found"); return; }
    if (debugToken && path === join(root, "index.html"))
      file = file.toString().replace("<head>", `<head><script>self.HYPA_APPCHECK_DEBUG_TOKEN = "${debugToken}";</script>`);
    res.writeHead(200, { "content-type": types[extname(path)] || "application/octet-stream", "cache-control": "no-cache" });
    res.end(file);
  } catch (e) {
    console.error(e);
    if (!res.headersSent) res.writeHead(502);
    res.end();
  }
}).listen(port, "127.0.0.1", () => console.log(`Hypa web (real Firebase): http://localhost:${port}/?firebase=live  · /hypa/* → ${proxy}` +
  (debugToken ? "  · shared App Check debug token on" : "")));
