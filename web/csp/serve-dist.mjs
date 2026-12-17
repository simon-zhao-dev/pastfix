// Serves the built app the way Static Web Apps would for the CSP check (csp/csp.spec.ts): every response gets the
// globalHeaders from the generated staticwebapp.config.json, and app routes fall back to index.html. Offline; no deps.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';

const root = new URL('../dist/pastfix-web/browser/', import.meta.url).pathname;
const port = Number(process.env.CSP_PORT ?? 4300);
const config = JSON.parse(await readFile(join(root, 'staticwebapp.config.json'), 'utf8'));
const types = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json',
  '.ico': 'image/x-icon',
  '.svg': 'image/svg+xml',
};

createServer(async (request, response) => {
  const path = normalize(decodeURIComponent(new URL(request.url ?? '/', 'http://localhost').pathname));
  // As navigationFallback: a path with a file extension is a file (404 if missing); anything else is an app route.
  const file = path === '/' || !extname(path) ? '/index.html' : path;
  for (const [name, value] of Object.entries(config.globalHeaders)) {
    response.setHeader(name, value);
  }
  try {
    const body = await readFile(join(root, file));
    response.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream' }).end(body);
  } catch {
    response.writeHead(404).end();
  }
}).listen(port, () => console.log(`Serving ${root} with the Static Web Apps headers on http://localhost:${port}`));
