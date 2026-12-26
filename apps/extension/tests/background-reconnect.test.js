import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const base = new URL('../', import.meta.url);
const source = readFileSync(new URL('background.js', base), 'utf8');
const cdpSource = readFileSync(new URL('cdp-tools.js', base), 'utf8');

test('background reconnects after native host disconnects', () => {
  const ports = [];
  const timers = [];
  const chrome = {
    runtime: {
      lastError: null,
      getManifest: () => ({ version: '0.1.0', content_scripts: [] }),
      connectNative() {
        const port = {
          onMessage: { addListener() {} },
          onDisconnect: { addListener(callback) { this.callback = callback; } },
          postMessage() {},
        };
        ports.push(port);
        return port;
      },
    },
    debugger: { onDetach: { addListener() {} }, onEvent: { addListener() {} } },
    tabs: { onRemoved: { addListener() {} } },
  };
  const ctx = vm.createContext({
    chrome, console: { warn() {} },
    setTimeout: (cb) => { timers.push(cb); return timers.length; },
    clearTimeout: () => {}, URL, Promise,
  });
  ctx.importScripts = () => { vm.runInContext(cdpSource, ctx); };
  vm.runInContext(source, ctx);

  ports[0].onDisconnect.callback();
  assert.equal(timers.length, 1);
  timers[0]();
  assert.equal(ports.length, 2);
});
