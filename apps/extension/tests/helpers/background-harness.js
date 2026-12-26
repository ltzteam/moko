import { readFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../../background.js', import.meta.url), 'utf8');
const defaultManifest = JSON.parse(await readFile(new URL('../../manifest.json', import.meta.url), 'utf8'));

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
      getManifest: () => overrides.manifest || defaultManifest,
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
      onRemoved: { addListener() {} },
    },
    debugger: overrides.debuggerApi || { onDetach: { addListener() {} }, onEvent: { addListener() {} } },
  };
  const context = {
    chrome, console, URL,
    setTimeout: overrides.setTimeout || setTimeout,
    clearTimeout: overrides.clearTimeout || clearTimeout,
    Promise, JSON, Math, Date, Array, Object, String, Number, RegExp, Error, Map, Set,
  };
  Object.assign(context, overrides.extraGlobals || {});
  context.importScripts = (...files) => {
    for (const file of files) {
      const code = readFileSync(new URL(file, new URL('../../', import.meta.url)), 'utf8');
      vm.runInContext(code, ctx);
    }
  };
  const ctx = vm.createContext(context);
  vm.runInContext(source, ctx);

  const port = ports[0];
  async function dispatch(msg) {
    port.messages.length = 0;
    await Promise.all(port.callbacks.map((cb) => cb(msg)));
    return port.messages[0];
  }
  return { chrome, port, ports, timers, sentToTabs, dispatch, state, context };
}

