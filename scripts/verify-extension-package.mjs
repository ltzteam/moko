#!/usr/bin/env node
import { readFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';

const dir = resolve(process.argv[2] || new URL('../apps/extension', import.meta.url).pathname);
const manifestPath = join(dir, 'manifest.json');
if (!existsSync(manifestPath)) throw new Error(`Missing manifest.json in ${dir}`);
const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'));

const worker = manifest.background?.service_worker;
if (!worker || !existsSync(join(dir, worker))) throw new Error(`Missing background service worker: ${worker}`);

for (const script of manifest.content_scripts || []) {
  for (const file of script.js || []) {
    if (!existsSync(join(dir, file))) throw new Error(`Missing content script ${file}`);
  }
}

const bgSource = readFileSync(join(dir, worker), 'utf8');
const usesImportScripts = /importScripts\s*\(/.test(bgSource);
const isModule = manifest.background.type === 'module';
if (isModule && usesImportScripts) {
  throw new Error('MV3 background cannot mix type=module with importScripts');
}
const callMatches = bgSource.matchAll(/importScripts\s*\(([^)]+)\)/g);
for (const match of callMatches) {
  const fileMatches = match[1].matchAll(/['"]([^'"]+)['"]/g);
  for (const f of fileMatches) {
    const target = join(dir, f[1]);
    if (!existsSync(target)) throw new Error(`importScripts target missing: ${f[1]} in ${dir}`);
  }
}

for (const f of ['cdp-tools.js', 'cdp-network.js']) {
  if (!existsSync(join(dir, f))) throw new Error(`Missing ${f} in ${dir}`);
}
console.log(`Extension package check OK: ${dir}`);
