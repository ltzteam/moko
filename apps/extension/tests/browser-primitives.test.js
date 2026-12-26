import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { createBackgroundHarness } from './helpers/background-harness.js';

function envelope(overrides = {}) {
  return {
    type: 'browser_primitive',
    protocol_version: 1,
    request_id: overrides.request_id || 'req-1',
    primitive: 'list_tabs',
    mode: 'standard',
    params: {},
    timeout_ms: 5000,
    ...overrides,
  };
}

test('extension_info reports version and protocol capabilities', async () => {
  const h = createBackgroundHarness();
  const response = await h.dispatch(envelope({ primitive: 'extension_info' }));
  assert.equal(response.type, 'browser_primitive_result');
  assert.equal(response.protocol_version, 1);
  assert.equal(response.request_id, 'req-1');
  assert.equal(response.ok, true);
  assert.equal(response.primitive, 'extension_info');
  assert.equal(response.result.protocol_version, 1);
  assert.equal(response.result.cdp_available, false);
  assert.ok(response.result.supported_primitives.includes('list_tabs'));
  assert.equal(typeof response.result.extension_version, 'string');
});

test('list_tabs returns tab metadata, restricted flags and content script match preview without mutating tabs', async () => {
  const h = createBackgroundHarness();
  const response = await h.dispatch(envelope());
  assert.equal(response.ok, true);
  const tabs = response.result.tabs;
  assert.equal(tabs.length, 4);
  const restricted = tabs.find((t) => t.tab_id === 2);
  assert.equal(restricted.restricted, true);
  assert.equal(restricted.observable_by_content_script, false);
  const xhs = tabs.find((t) => t.tab_id === 1);
  assert.equal(xhs.restricted, false);
  assert.equal(xhs.observable_by_content_script, true);
  assert.equal(xhs.origin, 'https://creator.xiaohongshu.com');
  const local = tabs.find((t) => t.tab_id === 3);
  assert.equal(local.observable_by_content_script, true);
  assert.equal(local.url, 'http://localhost:9123/fixtures/local-editor.html');
  assert.ok(tabs.find((t) => t.tab_id === 4).observable_by_content_script === false);
});

test('primitive validation rejects missing tab_id, unknown/cdp primitive and unknown mode', async () => {
  const h = createBackgroundHarness();
  const noTab = await h.dispatch(envelope({ primitive: 'snapshot' }));
  assert.equal(noTab.ok, false);
  assert.equal(noTab.error.code, 'tab_id_required');

  const cdp = await h.dispatch(envelope({ primitive: 'cdp', tab_id: 1 }));
  assert.equal(cdp.ok, false);
  assert.equal(cdp.error.code, 'unsupported_primitive');

  const unknown = await h.dispatch(envelope({ primitive: 'does_not_exist' }));
  assert.equal(unknown.ok, false);
  assert.equal(unknown.error.code, 'unsupported_primitive');

  const badMode = await h.dispatch(envelope({ mode: 'telepathy', tab_id: 1 }));
  assert.equal(badMode.ok, false);
  assert.equal(badMode.error.code, 'unsupported_mode');
  assert.equal(h.sentToTabs.length, 0);
});

test('legacy observe and unknown legacy messages keep prior behavior', async () => {
  const h = createBackgroundHarness({
    tabsSendMessage: async (tabId, msg) => ({ type: 'observation', protocol_version: 1, request_id: msg.request_id, observation: { url: 'https://x.com' } }),
  });
  const observed = await h.dispatch({ type: 'observe', protocol_version: 1, request_id: 'obs-1', query: { tab_id: 4, selectors: [] } });
  assert.equal(observed.type, 'observation');
  assert.equal(observed.observation.tab_id, 4);
  assert.equal(h.sentToTabs[0].tabId, 4);

  const unknown = await h.dispatch({ type: 'legacy_unknown', protocol_version: 1, request_id: 'old-1' });
  assert.equal(unknown.type, 'error');
  assert.match(unknown.error, /Unsupported request/);
});
