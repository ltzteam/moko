import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const source = await readFile(new URL('../background.js', import.meta.url), 'utf8');

test('observation waits for the content script after navigation', async () => {
  let onMessage;
  let attempts = 0;
  const port = {
    onMessage: { addListener(callback) { onMessage = callback; } },
    onDisconnect: { addListener() {} },
    postMessage() {},
  };
  const chrome = {
    runtime: { connectNative() { return port; }, lastError: null },
    tabs: {
      async query() { return [{ id: 7 }]; },
      async sendMessage() {
        attempts += 1;
        if (attempts < 3) throw new Error('Receiving end does not exist');
        return { type: 'observation', protocol_version: 1, observation: {} };
      },
    },
  };
  vm.runInNewContext(source, {
    chrome, console,
    setTimeout(callback) { callback(); return 1; },
  });
  await onMessage({ type: 'observe', protocol_version: 1, request_id: 'r', query: {} });
  assert.equal(attempts, 3);
});
