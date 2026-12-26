import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const source = await readFile(new URL('../background.js', import.meta.url), 'utf8');
const manifest = JSON.parse(await readFile(new URL('../manifest.json', import.meta.url), 'utf8'));

export function createBackgroundHarness(overrides = {}) {
  const ports = [];
  const timers = [];
  const sentToTabs = [];
  const state = {
    tabs: overrides.tabs || [
      { id: 1, windowId: 10, title: 'XHS', url: 'https://creator.xiaohongshu.com/publish/publish?source=x', active: true, status: 'complete' },
      { id: 2, windowId: 10, title: 'Restricted', url: 'chrome://extensions', active: false, status: 'complete' },
      { id: 3, windowId: 11, title: 'Local', url: 'http://localhost:9123/fixtures/local-editor.html', active: false, status: 'loading' },
      { id: 4, windowId: 11, title: 'Other', url: 'https://example.com/page?token=abc', active: false, status: 'complete' },
    ],
  };
  const chrome = {
    runtime: {
      lastError: null,
      getManifest: () => manifest,
      connectNative() {
        const port = {
          messages: [],
          callbacks: [],
          disconnectCallbacks: [],
          onMessage: { addListener(cb) { port.callbacks.push(cb); } },
          onDisconnect: { addListener(cb) { port.disconnectCallbacks.push(cb); } },
          postMessage(msg) { port.messages.push(msg); },
        };
        ports.push(port);
        return port;
      },
    },
    tabs: {
      query: overrides.tabsQuery || (async (q) => q.active ? state.tabs.filter((t) => t.active) : state.tabs.slice()),
      get: overrides.tabsGet || (async (id) => {
        const found = state.tabs.find((t) => t.id === id);
        if (!found) throw new Error(`No tab with id ${id}`);
        return found;
      }),
      sendMessage: async (tabId, msg) => {
        sentToTabs.push({ tabId, msg });
        return overrides.tabsSendMessage ? overrides.tabsSendMessage(tabId, msg) : { ok: true };
      },
      remove: overrides.tabsRemove || (() => { throw new Error('tabs.remove must never be called'); }),
    },
    debugger: overrides.debuggerApi,
  };
  const context = {
    chrome, console, URL,
    setTimeout: overrides.setTimeout || setTimeout,
    clearTimeout: overrides.clearTimeout || clearTimeout,
    Promise, JSON, Math, Date, Array, Object, String, Number, RegExp, Error, Map, Set,
  };
  Object.assign(context, overrides.extraGlobals || {});
  vm.runInNewContext(source, context);

  const port = ports[0];
  async function dispatch(msg) {
    port.messages.length = 0;
    await Promise.all(port.callbacks.map((cb) => cb(msg)));
    return port.messages[0];
  }
  return { chrome, port, ports, timers, sentToTabs, dispatch, state, context };
}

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
