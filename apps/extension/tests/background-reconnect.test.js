import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const source = await readFile(new URL('../background.js', import.meta.url), 'utf8');

test('background reconnects after native host disconnects', () => {
  const ports = [];
  const timers = [];
  const chrome = {
    runtime: {
      lastError: null,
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
    tabs: {},
  };
  vm.runInNewContext(source, { chrome, console, setTimeout: (callback) => timers.push(callback) });

  ports[0].onDisconnect.callback();
  assert.equal(timers.length, 1);
  timers[0]();
  assert.equal(ports.length, 2);
});
